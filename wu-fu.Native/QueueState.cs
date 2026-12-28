namespace WuFu.Native;

// Installation payloads have exactly one owner, the receipt journal. Queue
// metadata only supplies their relative priority across independent runs.
internal sealed record HeldQueue(PlanTarget[] Hosts, string[] Unmarked, string? Name,
    PlanBinding? Binding, bool? Prune)
{
    internal bool Contains(Target host) => Hosts.Any(h => h.Name.Equals(host.Name, StringComparison.OrdinalIgnoreCase) ||
        h.Address.Equals(host.Address, StringComparison.OrdinalIgnoreCase));
}
internal sealed record PendingTask(Dashboard.TreeAction Action, string Name, string Address, bool Local)
{
    internal Target Resolve(Options options)
    {
        if (Action is not (Dashboard.TreeAction.Assess or Dashboard.TreeAction.Deploy or Dashboard.TreeAction.Scan) ||
            Action == Dashboard.TreeAction.Deploy && (Local || options.Module is not IAgentDeployment))
            throw new InvalidDataException("Unavailable queue action.");
        return new PlanTarget(Name, Address, Local).Match(options.Targets.ToLookup(t => t.Name, StringComparer.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"Missing or changed target {Name}. Check inventory or run discovery.");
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
                step.VerifyOnly, step.Restart);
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
