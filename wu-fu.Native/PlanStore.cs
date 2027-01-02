using System.Text.Json;

namespace WuFu.Native;

internal enum PlanPhase { Ready, Installing, Queued, Restarting, Finished, AwaitScan, Failed }
internal sealed record SavedHost(string Name, string Address, bool Local, string? Pin, MachineRole? Role,
    UpdateRoute Route, Patch[] Patches, PlanPhase Phase, Guid? Operation = null, ScanResult? Pass = null,
    BootMarker? Before = null, UpdateCycle? Cycle = null, PatchId[]? Completed = null, bool RestoreHandled = false,
    PatchId[]? Interactive = null, bool? Restart = null, DateTimeOffset? QueuedAt = null, bool AgentOnly = false,
    SshBinding? Ssh = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool Removable => Phase is PlanPhase.Ready or PlanPhase.Queued or PlanPhase.AwaitScan;
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool Movable => !Local && Removable;
}

internal sealed record SavedPlan(Guid Generation, DateTimeOffset Created, string Computer, int Port,
    string? Controller, bool Restart, bool PendingOnly, SavedHost[] Hosts, string? Sequence = null, bool AlwaysRestart = false,
    Guid? RunId = null, RestorePolicy Restore = RestorePolicy.Off, PlanBinding? Binding = null,
    bool QueueJob = false, bool OrderedRestarts = false, bool AutoUninstallRda = false)
{
    internal bool WaitingJob => QueueJob && RunId != null && Hosts.All(h =>
        h.Phase is PlanPhase.Finished or PlanPhase.Queued ||
        h.Phase is PlanPhase.Ready or PlanPhase.AwaitScan && h.Operation == null);
    internal static SavedPlan Capture(InstallPlan plan, int port)
    {
        var hosts = plan.Choices.Select(choice =>
        {
            var host = choice.Row.Host;
            return new SavedHost(host.Name, host.Address, host.Local, host.Local || host.Ssh != null ? null : Identity.Known(host.Name),
                host.ReportedRole ?? host.DirectoryRole, choice.Route, choice.Patches,
                choice.NeedsScan ? PlanPhase.AwaitScan : PlanPhase.Ready, Cycle: choice.Cycle, Completed: choice.Completed,
                Interactive: choice.Interactive, Restart: choice.Restart, AgentOnly: host.AgentOnly, Ssh: SshBinding.Capture(host));
        }).ToArray();
        return new(Guid.NewGuid(), DateTimeOffset.UtcNow, Environment.MachineName, port,
            hosts.Any(h => !h.Local && h.Ssh == null) ? Identity.ControllerPin : null, plan.Restart, plan.PendingOnly, hosts, plan.Sequence,
            plan.AlwaysRestart, plan.RunId, plan.Restore, plan.Binding, OrderedRestarts: plan.OrderedRestarts,
            AutoUninstallRda: plan.AutoUninstallRda);
    }

    internal InstallPlan Review(Options options)
    {
        if (Computer != Environment.MachineName || Port != options.Port ||
            Controller != null && Controller != Identity.ControllerPin)
            throw new InvalidDataException("Controller, PC or RDA port changed. Restore the original settings.");
        var choices = new List<InstallChoice>();
        foreach (var saved in Hosts.Where(h => h.Phase != PlanPhase.Finished))
        {
            bool fresh = saved.Phase == PlanPhase.AwaitScan;
            if (saved.Phase == PlanPhase.Failed)
                throw new InvalidDataException($"Verify failed installation on {saved.Name}. Discard recovery before a new run.");
            if (fresh && (PendingOnly || saved.Patches.Length != 0 || saved.Route != options.Route))
                throw new InvalidDataException($"Restore the saved source and proxy before scanning {saved.Name}.");
            var target = options.Targets.FirstOrDefault(t => t.Name.Equals(saved.Name, StringComparison.OrdinalIgnoreCase));
            if (target == null && saved.Ssh == null && Sequence == null && !options.RestrictedHosts && !options.Targets.Any(t =>
                t.Address.Equals(saved.Address, StringComparison.OrdinalIgnoreCase)))
                target = new(saved.Name, saved.Address, saved.Local, ["Recovered plan"]) { AgentOnly = saved.AgentOnly };
            if (saved.Ssh != null)
            {
                if (target == null || target.Local || saved.Local || target.SkipReason != null ||
                    !target.Address.Equals(saved.Address, StringComparison.OrdinalIgnoreCase) ||
                    SshBinding.Capture(target) != saved.Ssh)
                    throw new InvalidDataException($"SSH endpoint, login or trust changed for {saved.Name}.");
                target = saved.Ssh.Bind(target);
            }
            else if (target == null || target.Ssh != null || target.SkipReason != null || target.Local != saved.Local ||
                !target.Address.Equals(saved.Address, StringComparison.OrdinalIgnoreCase) ||
                (saved.Local ? saved.Name != Environment.MachineName :
                    !AdModule.IsName(saved.Name) || !AdModule.IsName(saved.Address) ||
                    saved.AgentOnly && !target.AgentOnly || !target.AgentOnly && System.Net.IPAddress.TryParse(saved.Address, out _) ||
                    !fresh && saved.Pin == null || Identity.Known(saved.Name) != saved.Pin))
                throw new InvalidDataException($"Cannot verify saved target or agent pin for {saved.Name}.");
            if (saved.Restart == true && !Restart || saved.Restart == false &&
                (PendingOnly || saved.Phase is PlanPhase.Queued or PlanPhase.Restarting) ||
                saved.Route.Exact && (fresh || PendingOnly || saved.Cycle != null) ||
                saved.Cycle != null && (!saved.Cycle.Valid || PendingOnly) ||
                !saved.Route.Valid || !fresh && (PendingOnly ? !Restart || saved.Patches.Length != 0 :
                !new Request("install-stream", saved.Route, Updates: saved.Patches.Select(p => p.Identity!).ToArray()).ValidOperation) ||
                !Enum.IsDefined(saved.Phase) || saved.Phase == PlanPhase.Installing && saved.Operation == null ||
                saved.Phase == PlanPhase.Restarting && saved.Before == null ||
                saved.Phase is PlanPhase.Queued or PlanPhase.Restarting && (!Restart || saved.Pass?.Info?.Route != saved.Route))
                throw new InvalidDataException($"Invalid saved step for {saved.Name}.");
            if (saved.Role?.IsDc == true && !target.IsDc) target.ReportedRole = saved.Role;
            var scan = new ScanResult(saved.Patches, PendingOnly,
                Info: new(saved.Route, "saved", "-", "-", "-", false));
            choices.Add(new(new(target, saved.Phase.ToString(), Result: scan, Done: true), saved.Patches, saved.Restart ?? Restart,
                fresh, saved.Cycle, saved.Completed, Interactive: saved.Interactive));
        }
        return InstallPlan.Resume(this, choices);
    }
}

// Only write at operation boundaries. Other threads may continue reporting
// progress, but no host can dispatch work until its record is durable.
internal sealed class PlanStore : IDisposable
{
    private readonly string path;
    // Concurrent runs in this dashboard share one exclusive file handle.
    // Each run still owns its own generation, history and recovery policy.
    private sealed class Writer(string path) : IDisposable
    {
        private readonly FileStream lease = Lock(path);
        internal readonly HashSet<Guid> Active = [];
        public void Dispose() => lease.Dispose();
    }
    private readonly Writer gate;
    private bool disposed;
    private SavedPlan current;
    private static ReadOnlySpan<byte> Magic => "WU-FU-PLAN-1\n"u8;
    private static ReadOnlySpan<byte> Multiple => "WU-FU-PLAN-2\n"u8;
    private static ReadOnlySpan<byte> Unified => "WU-FU-QUEUE-1\n"u8;

    internal static SavedPlan? Read(string path) => ReadAll(path).FirstOrDefault();

    internal static SavedPlan[] ReadAll(string path) => ReadState(path).Plans.ToArray();

    internal static RecoveryState ReadState(string path)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new([]); }
        if (bytes.AsSpan().StartsWith(Unified))
        {
            var state = JsonSerializer.Deserialize<RecoveryState>(UserProtection.Transform(bytes[Unified.Length..], false));
            if (state?.Queue is not { } queue || queue.Generation == Guid.Empty || state.Plans == null ||
                queue.Order == null || queue.Reboots == null || queue.Tasks == null || queue.Tasks.Any(t => t == null) ||
                queue.Order.Distinct().Count() != queue.Order.Length || queue.Order.Any(string.IsNullOrWhiteSpace) ||
                queue.Hold is { } hold && (hold.Hosts is not { Length: > 0 } || hold.Unmarked == null) ||
                state.Plans.Any(p => p == null || p.Hosts.Length == 0 || p.Generation == Guid.Empty) ||
                state.Plans.DistinctBy(p => p.Generation).Count() != state.Plans.Count)
                throw new InvalidDataException("Invalid WU-FU queue.");
            // Reconcile an uncertain operation before dispatching waiting work.
            return new(state.Plans.Select(queue.Prioritize)
                .OrderByDescending(p => p.Hosts.Any(h => h.Phase == PlanPhase.Restarting))
                .ThenBy(p => p.WaitingJob).ToList(), queue);
        }
        bool many = bytes.AsSpan().StartsWith(Multiple);
        if (!many && !bytes.AsSpan().StartsWith(Magic)) throw new InvalidDataException("Not a WU-FU state file. Choose another path.");
        var data = UserProtection.Transform(bytes[(many ? Multiple.Length : Magic.Length)..], false);
        SavedPlan[]? plans = many ? JsonSerializer.Deserialize<SavedPlan[]>(data) : [JsonSerializer.Deserialize<SavedPlan>(data)!];
        if (plans is not { Length: > 0 } || plans.Any(p => p == null || p.Hosts.Length == 0 || p.Generation == Guid.Empty)
            || plans.DistinctBy(p => p.Generation).Count() != plans.Length)
            throw new InvalidDataException("Invalid WU-FU plan.");
        // Verify a potentially in-flight restart before allowing another.
        return new(plans.OrderByDescending(p => p.Hosts.Any(h => h.Phase == PlanPhase.Restarting)).ToList());
    }

    internal static FileStream Lock(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            1, FileOptions.DeleteOnClose);
    }

    public PlanStore(string path, InstallPlan plan, int port, PlanStore? concurrent = null, QueueChange? edit = null)
    {
        this.path = path;
        gate = concurrent?.gate ?? new Writer(path);
        lock (gate)
        {
            try
            {
                var state = ReadState(path);
                var records = state.Plans;
                if (plan.RestoredWaiting)
                {
                    if (concurrent != null && (concurrent.path != path || gate.Active.Count == 0) ||
                        records.Any(p => !p.WaitingJob) || !records.Any(p => p.Generation == plan.Saved!.Generation &&
                            p.RunId == plan.RunId) || !gate.Active.Add(plan.RunId))
                        throw new IOException("Queue changed. Review it again.");
                    current = records.Single(p => p.RunId == plan.RunId);
                    return;
                }
                if (concurrent == null)
                {
                    if (records.FirstOrDefault()?.Generation != plan.Saved?.Generation)
                        throw new IOException("Recovery file changed. Press J to review the saved plan first.");
                }
                else if (concurrent.path != path || gate.Active.Count == 0 || plan.Saved != null ||
                    records.Any(p => p.RunId == null || !gate.Active.Contains(p.RunId.Value)))
                    throw new IOException("Recovery changed. Review unfinished work before starting another run.");
                bool replace = !state.Empty;
                if (plan.Saved != null)
                    current = records[0] = records[0] with { RunId = plan.RunId };
                else
                {
                    current = SavedPlan.Capture(plan, port) with { QueueJob = edit != null };
                    if (records.Any(p => p.RunId == plan.RunId) || records.SelectMany(p => p.Hosts)
                        .Any(h => h.Phase != PlanPhase.Finished && current.Hosts.Any(c =>
                            c.Name.Equals(h.Name, StringComparison.OrdinalIgnoreCase) ||
                            c.Address.Equals(h.Address, StringComparison.OrdinalIgnoreCase))))
                        throw new IOException("Host already has an unfinished operation.");
                    records.Add(current);
                }
                Save(path, state, replace, edit);
                gate.Active.Add(plan.RunId);
            }
            catch { if (concurrent == null) gate.Dispose(); throw; }
        }
    }

    public static void Discard(string path, SavedPlan expected)
    {
        using var exclusive = Lock(path);
        var state = ReadState(path);
        var records = state.Plans;
        if (records.FirstOrDefault()?.Generation != expected.Generation)
            throw new IOException("Recovery file changed. Review it again.");
        records.RemoveAt(0);
        Save(path, state, true);
    }

    public SavedHost Get(string name)
    {
        lock (gate) return current.Hosts.Single(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    public void Change(string name, Func<SavedHost, SavedHost> change)
    {
        lock (gate)
        {
            var hosts = current.Hosts.ToArray();
            int i = Array.FindIndex(hosts, h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            hosts[i] = change(hosts[i]);
            Commit(hosts);
        }
    }

    internal void SetWaitingPatches(string name, Patch[] patches, QueueChange? edit = null)
    {
        lock (gate)
        {
            var host = Get(name);
            if (host.Phase != PlanPhase.Ready || host.Operation != null || !host.Route.Exact ||
                !new Request("install-stream", host.Route, Updates: patches.Select(p => p.Identity!).ToArray()).ValidOperation)
                throw new InvalidOperationException("Only unstarted exact updates can be edited.");
            var hosts = current.Hosts.ToArray();
            hosts[Array.IndexOf(hosts, host)] = host with { Patches = patches };
            Commit(hosts, edit: edit);
        }
    }

    internal void Remove(string name, QueueChange? edit = null)
    {
        lock (gate)
        {
            var host = Get(name);
            if (!host.Removable) throw new InvalidOperationException("This step needs verification or has finished.");
            Commit(current.Hosts.Where(h => h != host).ToArray(), edit: edit);
        }
    }

    internal void SwapWaiting(string first, string second)
    {
        lock (gate)
        {
            var hosts = current.Hosts.ToArray();
            int a = Array.IndexOf(hosts, Get(first)), b = Array.IndexOf(hosts, Get(second));
            if (current.Sequence == null || !hosts[a].Movable || !hosts[b].Movable ||
                hosts[a].Phase == PlanPhase.Queued || hosts[b].Phase == PlanPhase.Queued)
                throw new InvalidOperationException("Cannot move a started step.");
            (hosts[a], hosts[b]) = (hosts[b], hosts[a]);
            Commit(hosts);
        }
    }

    internal void SetRestart(string name, bool enabled, bool always)
    {
        lock (gate)
        {
            if (Get(name).Phase is not (PlanPhase.Ready or PlanPhase.AwaitScan))
                throw new InvalidOperationException("This host has already started.");
            var hosts = current.Hosts.Select(h => h with { Restart = h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                ? enabled : h.Restart ?? current.Restart }).ToArray();
            bool restart = hosts.Any(h => h.Restart == true);
            Commit(hosts, current with { Restart = restart, AlwaysRestart = restart && always });
        }
    }

    private void Commit(SavedHost[] hosts, SavedPlan? updated = null, QueueChange? edit = null)
    {
        var next = (updated ?? current) with { Hosts = hosts, Generation = Guid.NewGuid(),
            Controller = current.Controller == "not enrolled" ? Identity.ControllerPin : current.Controller };
        var state = ReadState(path);
        var records = state.Plans;
        int index = records.FindIndex(p => p.Generation == current.Generation);
        if (disposed || index < 0)
            throw new IOException("Recovery file changed during this plan. Verify the saved file.");
        if (hosts.All(h => h.Phase == PlanPhase.Finished)) records.RemoveAt(index);
        else records[index] = next;
        Save(path, state, true, edit);
        current = next;
    }

    public static bool Reorder(string path, SavedPlan expected, int[] order, int[]? removed = null, RunArchive? archive = null)
    {
        using var exclusive = Lock(path);
        var state = ReadState(path);
        var records = state.Plans;
        var saved = records.FirstOrDefault();
        if (saved == null || saved.Generation != expected.Generation)
            throw new IOException("Recovery file changed. Review the saved plan again.");
        var hosts = saved.Hosts;
        removed ??= [];
        if (!order.Concat(removed).Order().SequenceEqual(Enumerable.Range(0, hosts.Length)) ||
            removed.Any(i => !hosts[i].Removable))
            throw new InvalidDataException("Invalid queue edit. Only waiting steps can be removed.");
        // Validate against the original order of retained steps. Never move a
        // step across a fixed host or into another phase.
        var retained = order.Order().ToArray();
        int first = 0;
        for (int i = 0; i < order.Length; i++)
        {
            int prior = retained[i];
            if (!hosts[prior].Movable || i > 0 && hosts[prior].Phase != hosts[retained[i - 1]].Phase) first = prior;
            if (!hosts[prior].Movable && order[i] != prior || order[i] < first)
                throw new InvalidDataException("Cannot cross a fixed queue position.");
        }
        var next = saved with { Generation = Guid.NewGuid(), Hosts = order.Select(i => hosts[i]).ToArray() };
        bool complete = next.Hosts.All(h => h.Phase == PlanPhase.Finished);
        if (complete) records.RemoveAt(0);
        else records[0] = next;
        if (state.Queue is { } queue)
        {
            // Keep a deliberate recovery edit from being reversed by an older live order.
            var names = saved.Hosts.Select(h => h.Name).ToHashSet();
            state = state with { Queue = queue with { Order = queue.Order.Where(n => !names.Contains(n)).ToArray(),
                Reboots = queue.Reboots.Where(n => !names.Contains(n)).ToArray() } };
        }
        Save(path, state, true);
        if (removed.Length > 0 && saved.RunId is { } id && archive != null)
            return archive.Removed(id, removed.Select(i => hosts[i]), complete);
        return true;
    }

    internal static void EditQueue(string path, QueueChange edit, PlanStore? concurrent = null)
    {
        void Write(bool shared)
        {
            using var lease = shared ? null : Lock(path);
            var state = ReadState(path);
            Save(path, state, !state.Empty, edit);
        }
        if (concurrent == null) Write(false);
        else lock (concurrent.gate) Write(concurrent.path == path && concurrent.gate.Active.Count > 0);
    }

    internal static void DiscardQueue(string path, RecoveryState expected)
    {
        using var lease = Lock(path);
        var state = ReadState(path);
        if (state.Queue == null || state.Queue.Generation != expected.Queue?.Generation || state.Plans.Any(p => !p.WaitingJob) ||
            !state.Plans.Select(p => p.Generation).SequenceEqual(expected.Plans.Select(p => p.Generation)))
            throw new IOException("Queue changed. Review it again.");
        File.Delete(path);
    }

    private static void Save(string path, RecoveryState state, bool replace, QueueChange? edit = null)
    {
        var plans = state.Plans;
        if (edit != null)
        {
            if ((state.Queue?.Generation ?? Guid.Empty) != edit.Expected)
                throw new IOException("Queue changed. Reopen WU-FU to review it.");
            state = state with { Queue = edit.Next };
        }
        if (state.Queue is { } queue && (queue.Hold != null || queue.Tasks.Length > 0 || plans.Any(p => p.QueueJob)))
        {
            WriteProtected(path, Unified, JsonSerializer.SerializeToUtf8Bytes(state), replace);
            return;
        }
        if (plans.Count == 0) File.Delete(path);
        else if (plans.Count == 1) WriteProtected(path, Magic, JsonSerializer.SerializeToUtf8Bytes(plans[0]), replace);
        else WriteProtected(path, Multiple, JsonSerializer.SerializeToUtf8Bytes(plans), replace);
    }

    internal static void WriteProtected(string path, ReadOnlySpan<byte> magic, byte[] payload, bool replace)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var data = UserProtection.Transform(payload, true);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(magic);
                stream.Write(data);
                stream.Flush(true);
            }
            File.Move(temp, path, replace);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            gate.Active.Remove(current.RunId!.Value);
            if (gate.Active.Count == 0) gate.Dispose();
        }
    }
}
