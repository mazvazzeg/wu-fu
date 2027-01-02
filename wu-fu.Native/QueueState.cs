namespace WuFu.Native;

// Installation payloads have exactly one owner, the receipt journal. Queue
// metadata only supplies their relative priority across independent runs.
internal sealed record HeldQueue(PlanTarget[] Hosts, string[] Unmarked, string? Name,
    PlanBinding? Binding, bool? Prune)
{
    internal bool Contains(Target host) => Hosts.Any(h => h.Name.Equals(host.Name, StringComparison.OrdinalIgnoreCase) ||
        h.Address.Equals(host.Address, StringComparison.OrdinalIgnoreCase));
}
internal sealed record PendingTask(Dashboard.TreeAction Action, string Name, string Address, bool Local,
    SshSettings? Ssh = null, string? SshLogin = null, SshPin? DeployKey = null, string? DeployAgent = null,
    RdaRemoval? Removal = null)
{
    internal Target Resolve(Options options)
    {
        if (Action == Dashboard.TreeAction.Uninstall)
        {
            var host = options.Targets.SingleOrDefault(t => t.Name.Equals(Name, StringComparison.OrdinalIgnoreCase));
            if (host == null || Local || Removal == null || options.Module is not IAgentRemoval ||
                !host.Address.Equals(Address, StringComparison.OrdinalIgnoreCase) || host.Ssh != Ssh ||
                host.Credential != SshLogin || DeployKey != null || DeployAgent != null)
                throw new InvalidDataException($"Changed uninstall target or credentials for {Name}.");
            Removal.Verify(host);
            return host;
        }
        if (Removal != null || Action is not (Dashboard.TreeAction.Assess or Dashboard.TreeAction.Deploy or Dashboard.TreeAction.Scan) ||
            Action == Dashboard.TreeAction.Deploy && (Local || options.Module is not IAgentDeployment))
            throw new InvalidDataException("Unavailable queue action.");
        var target = new PlanTarget(Name, Address, Local).Match(options.Targets.ToLookup(t => t.Name, StringComparer.OrdinalIgnoreCase),
            allowSsh: Action is Dashboard.TreeAction.Assess or Dashboard.TreeAction.Scan || DeployKey != null || DeployAgent != null)
            ?? throw new InvalidDataException($"Missing or changed target {Name}. Check inventory or run discovery.");
        if (DeployAgent != null)
        {
            if (Action != Dashboard.TreeAction.Deploy || DeployKey != null || Ssh == null || Ssh.Port != target.Ssh?.Port ||
                !Protocol.IsPin(DeployAgent) || LinuxPairing.Find(target)?.Binding != DeployAgent)
                throw new InvalidDataException("Linux RDA pairing changed. Review the saved upgrade.");
            return target with { LinuxBindingSet = true, RequiredLinuxAgent = DeployAgent };
        }
        if (Ssh != target.Ssh || Ssh != null && SshLogin != target.Credential)
            throw new InvalidDataException($"SSH endpoint or credentials changed for {Name}. Review the queue.");
        if (Action == Dashboard.TreeAction.Deploy && Ssh != null)
        {
            if (DeployKey == null || LinuxPairing.Find(target) != null || SshPinStore.Default.Read(Ssh.Endpoint(target)) != DeployKey)
                throw new InvalidDataException("SSH deployment trust changed. Reassess this host.");
            return target with { OfferedKey = DeployKey, RequiredKey = DeployKey };
        }
        return target;
    }
}

internal sealed record QueueState(Guid Generation, string Computer, int Port, HeldQueue? Hold,
    PendingTask[] Tasks, string[] Order, string[] Reboots)
{
    internal static QueueState Empty(int port) => new(Guid.Empty, Environment.MachineName, port, null, [], [], []);

    internal void Verify(Options options)
    {
        if (Computer != Environment.MachineName || Port != options.Port)
            throw new InvalidDataException("Queue belongs to a different PC or RDA port. Restore the original settings.");
    }

    internal QueueState Add(IEnumerable<string> names)
    {
        var added = names.ToArray();
        return this with { Order = Order.Except(added).Concat(added).ToArray(),
            Reboots = Reboots.Except(added).ToArray() };
    }

    internal QueueState Remove(string name) => this with {
        Tasks = Tasks.Where(t => t.Name != name).ToArray(),
        Order = Order.Where(n => n != name).ToArray(), Reboots = Reboots.Where(n => n != name).ToArray()
    };

    // Apply edits within each phase, preserving fixed steps and controller-last.
    internal SavedPlan Prioritize(SavedPlan plan)
    {
        if (!plan.QueueJob || plan.Sequence != null) return plan;
        var hosts = plan.Hosts.ToArray();
        void Sort(bool reboot, string[] names)
        {
            var positions = Enumerable.Range(0, hosts.Length).Where(i => hosts[i].Movable &&
                (hosts[i].Phase == PlanPhase.Queued) == reboot).ToArray();
            var ranked = positions.Select(i => hosts[i]).OrderBy(h =>
                Array.IndexOf(names, h.Name) is >= 0 and var rank ? rank : int.MaxValue).ToArray();
            for (int i = 0; i < positions.Length; i++) hosts[positions[i]] = ranked[i];
        }
        Sort(false, Order);
        Sort(true, Reboots);
        return plan with { Hosts = hosts };
    }
}

internal sealed record QueueChange(Guid Expected, QueueState Next)
{
    internal static QueueChange Create(QueueState previous, QueueState next) =>
        new(previous.Generation, next with { Generation = Guid.NewGuid() });
}

internal sealed record RecoveryState(List<SavedPlan> Plans, QueueState? Queue = null)
{
    internal bool Empty => Plans.Count == 0 && Queue == null;
}

internal sealed partial class PlanQueue
{
    internal HeldQueue? CaptureHold(int[]? omit = null, InstallChoice? prepend = null,
        IReadOnlyDictionary<int, InstallChoice>? remainders = null)
    {
        var positions = order.Where(i => (remainders?.ContainsKey(i) == true || omit == null || !omit.Contains(i)) &&
            (prepend == null || !SameTarget(Choice(i)!.Row.Host, prepend.Row.Host))).ToArray();
        var steps = positions.Select(i => remainders?.GetValueOrDefault(i) ?? Choice(i)!);
        if (prepend != null) steps = steps.Prepend(prepend);
        var hosts = steps.Select(step =>
        {
            var t = step.Row.Host;
            return new PlanTarget(t.Name, t.Address, t.Local, step.NeedsScan ? null : step.Patches,
                step.NeedsScan ? null : new UpdateRoute(step.Route.Online, step.Route.Proxy),
                step.VerifyOnly, step.Restart, SshBinding.Capture(t));
        }).ToArray();
        if (hosts.Length == 0) return null;
        return new(hosts, positions.Where(excluded.Contains).Select(i => Choice(i)!.Row.Host.Name).ToArray(),
            original, binding, removeCompleted);
    }

    internal static PlanQueue RestoreHold(HeldQueue? held, Options options)
    {
        if (held == null) return new(InstallPlan.EmptyDraft(), null);
        // A transfer can temporarily place this PC first in HOLD. Named plans
        // require it last, so resolve in safe order then restore the editor order.
        var sorted = held.Hosts.OrderBy(t => t.Local).ToArray();
        var named = new NamedPlan(held.Name ?? "Queue", sorted, Guid.NewGuid());
        var result = new PlanQueue(named, options.Route, options.Targets)
        {
            original = held.Name, binding = held.Binding, removeCompleted = held.Prune
        };
        result.order.Clear();
        foreach (var target in held.Hosts)
        {
            int i = Array.IndexOf(sorted, target);
            result.order.Add(i);
            if (held.Unmarked.Contains(target.Name)) result.excluded.Add(i);
        }
        return result;
    }
}
