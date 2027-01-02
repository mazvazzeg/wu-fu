using System.Text.Json;

namespace WuFu.Native;

// A null selection means fresh scan. Empty or invalid selections must never
// turn into permission to install every pending update.
internal sealed record PlanTarget(string Name, string Address, bool Local,
    Patch[]? Updates = null, UpdateRoute? Source = null, bool VerifyOnly = false, bool? Restart = null, SshBinding? Ssh = null)
{
    internal Target? Match(ILookup<string, Target> inventory, bool allowSsh = false)
    {
        var host = inventory[Name].SingleOrDefault();
        if (host == null || host.SkipReason != null || host.Local != Local ||
            !host.Address.Equals(Address, StringComparison.OrdinalIgnoreCase)) return null;
        if (allowSsh) return host;
        if (Ssh == null) return host.Ssh == null ? host : null;
        if (Local || host.Ssh != Ssh.Settings || host.Credential != Ssh.Login) return null;
        try { return SshBinding.Capture(host) == Ssh ? Ssh.Bind(host) : null; }
        catch (InvalidDataException) { return null; }
    }
}
internal sealed record PlanBinding(Guid Id, bool RemoveCompleted, Guid? LastRun);

// A host and a revision together identify one unit of work. Keep the original
// scope separate from the shrinking queue, including across retries.
internal sealed record PlanHostCount(string Name, PatchId[]? Scope, PatchId[] Installed, bool Complete = false)
{
    internal PlanHostCount Include(IEnumerable<PatchId> ids) =>
        this with { Scope = (Scope ?? []).Union(ids).ToArray() };
}

internal sealed record PlanStats(PlanHostCount[] Hosts, DateTimeOffset? Started = null, string? Result = null)
{
    internal static PlanStats Initial(NamedPlan plan) => new(plan.Hosts.Select(h =>
        new PlanHostCount(h.Name, h.Updates?.Select(p => p.Identity!).ToArray(), [])).ToArray());
    internal int Completed => Hosts.Count(h => h.Complete);
    internal int Installed => Hosts.Sum(h => h.Installed.Length);
    internal int Total => Hosts.Sum(h => h.Scope?.Length ?? 0);
    internal bool PendingScans => Hosts.Any(h => h.Scope == null);
    internal string Updates => $"{Installed}/" + (PendingScans && Total == 0 ? "?" : Total + (PendingScans ? "+" : ""));
}

internal sealed record NamedPlan(string Name, PlanTarget[] Hosts,
    [property: System.Text.Json.Serialization.JsonPropertyName("OneShotId")] Guid? Id = null,
    bool? RemoveCompleted = null, Guid? LastRun = null, PlanStats? Stats = null)
{
    internal bool Prune => RemoveCompleted ?? Hosts.Any(h => h.Updates != null);
    internal PlanBinding Binding => new(Id ?? Guid.Empty, Prune, LastRun);
    internal string Kind => Hosts.All(h => h.Updates == null) ? "Automatic" :
        Hosts.All(h => h.Updates != null) ? "Manual" : "Mixed";

    // Older partially consumed plans may still have the linked report.
    // This reconstructs counters only. It never removes queued work.
    internal NamedPlan WithHistory(RunArchive? archive = null)
    {
        if (Stats != null || LastRun is not { } id) return this;
        RunReport report;
        try { report = (archive ?? RunArchive.Default).Read(id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or System.ComponentModel.Win32Exception) { return this; }
        var counts = PlanStats.Initial(this).Hosts.ToDictionary(h => h.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var host in report.Hosts)
        {
            bool retained = counts.TryGetValue(host.Name, out var count);
            count ??= new(host.Name, null, []);
            if (host.Packages.Count > 0 || host.Outcome == "Success")
                count = count.Include(host.Packages.Select(p => p.Id));
            counts[host.Name] = count with {
                Complete = !retained && host.Outcome == "Success",
                Installed = host.Packages.Where(p => p.Outcome is "Installed" or "Installed (HOLD)")
                    .Select(p => p.Id).Distinct().ToArray()
            };
        }
        return this with { Stats = new(counts.Values.ToArray(), report.Started, report.Outcome) };
    }

    internal NamedPlan PreserveProgress(NamedPlan saved)
    {
        if (Hosts.Length != saved.Hosts.Length) return this;
        var prior = saved.Hosts.ToDictionary(h => h.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var host in Hosts)
        {
            if (!prior.TryGetValue(host.Name, out var old) || old.Local != host.Local ||
                !host.Address.Equals(old.Address, StringComparison.OrdinalIgnoreCase) ||
                old.Source != host.Source || old.VerifyOnly != host.VerifyOnly || old.Ssh != host.Ssh ||
                (host.Updates == null) != (old.Updates == null) ||
                host.Updates != null && !host.Updates.Select(p => p.Identity).ToHashSet()
                    .SetEquals(old.Updates!.Select(p => p.Identity))) return this;
        }
        return this with { Stats = saved.Stats, LastRun = saved.LastRun };
    }

    internal void Validate()
    {
        if (Hosts is not { Length: > 0 } || Hosts.Any(h => h == null) ||
            Id == Guid.Empty || Id == null && (Prune || Hosts.Any(h => h.Updates != null)))
            throw new InvalidDataException("Invalid queue type or empty plan.");
        foreach (var host in Hosts)
        {
            if (host.VerifyOnly)
            {
                if (host.Updates is not { Length: 0 } || host.Source is not { Valid: true })
                    throw new InvalidDataException("Invalid verification step.");
                continue;
            }
            if (host.Updates == null && host.Source == null) continue;
            if (host.Updates == null || host.Source == null || host.Updates.Any(p => p == null || p.Reoffered) ||
                !new Request("install-stream", host.Source, Updates: host.Updates.Select(p => p.Identity!).ToArray()).ValidOperation)
                throw new InvalidDataException($"Invalid saved revisions or source for {host.Name}.");
        }
    }

    internal static NamedPlan Capture(string name, Target[] targets, InstallChoice[] steps, bool? removeCompleted = null)
    {
        var plan = Create(name, targets);
        if (steps.Length != targets.Length) throw new InvalidDataException("Queue length changed.");
        for (int i = 0; i < steps.Length; i++)
        {
            var step = steps[i];
            plan.Hosts[i] = plan.Hosts[i] with { Restart = step.Restart };
            if (step.NeedsScan) continue;
            plan.Hosts[i] = plan.Hosts[i] with { Updates = step.Patches.ToArray(), VerifyOnly = step.VerifyOnly,
                Source = new(step.Route.Online, step.Route.Proxy) };
        }
        plan = plan with { Id = Guid.NewGuid(), RemoveCompleted = removeCompleted ?? steps.Any(s => !s.NeedsScan) };
        plan.Validate();
        return plan;
    }

    internal static NamedPlan Create(string name, IEnumerable<Target> targets)
    {
        name = name.Trim();
        if (name.Length is 0 or > 60 || name.Any(char.IsControl))
            throw new InvalidDataException("Enter a plan name of 1 to 60 characters.");
        var hosts = targets.Select(t => t.SkipReason == null ? new PlanTarget(t.Name, t.Address, t.Local, Ssh: SshBinding.Capture(t)) :
            throw new InvalidDataException($"Unavailable host {t.Name}.")).ToArray();
        if (hosts.Length == 0 || hosts.SkipLast(1).Any(t => t.Local) ||
            hosts.DistinctBy(t => t.Name, StringComparer.OrdinalIgnoreCase).Count() != hosts.Length ||
            hosts.DistinctBy(t => t.Address, StringComparer.OrdinalIgnoreCase).Count() != hosts.Length)
            throw new InvalidDataException("Include unique hosts and put this computer last.");
        return new(name, hosts);
    }

    internal Target[] Resolve(IEnumerable<Target> inventory)
    {
        Validate();
        var current = inventory.ToLookup(t => t.Name, StringComparer.OrdinalIgnoreCase);
        var targets = Hosts.Select(h =>
        {
            return h.Match(current) ??
                throw new InvalidDataException($"Missing or changed host {h.Name}. Check inventory or run discovery.");
        }).ToArray();
        Create(Name, targets);
        return targets;
    }
}

internal sealed record PlanLibrary(Guid Generation, NamedPlan[] Plans)
{
    internal static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wu-fu", "plans.dat");
    private static ReadOnlySpan<byte> Magic => "WU-FU-LIBRARY-1\n"u8;
    // Older builds interpret every entry as scan-all. Keep them out of exact queues.
    private static ReadOnlySpan<byte> ExactMagic => "WU-FU-LIBRARY-2\n"u8;

    public static PlanLibrary Read(string path)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new(Guid.Empty, []); }
        var magic = bytes.AsSpan().StartsWith(ExactMagic) ? ExactMagic : Magic;
        if (!bytes.AsSpan().StartsWith(magic)) throw new InvalidDataException("Invalid plan library.");
        var library = JsonSerializer.Deserialize<PlanLibrary>(UserProtection.Transform(bytes[magic.Length..], false));
        return library is { Plans: not null } && library.Generation != Guid.Empty ? library :
            throw new InvalidDataException("Cannot read named plans.");
    }

    internal NamedPlan? Find(string name) =>
        Plans.SingleOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    internal PlanLibrary Change(string path, NamedPlan item, bool delete = false)
    {
        using var lease = PlanStore.Lock(path);
        if (Read(path).Generation != Generation)
            throw new IOException("Named plans changed. Reopen the library and try again.");
        return WriteChange(path, item, delete);
    }

    internal PlanLibrary WriteChange(string path, NamedPlan item, bool delete)
    {
        if (!delete) item.Validate();
        var remaining = Plans.Where(p => !p.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
        if (!delete) remaining = remaining.Append(item);
        var next = new PlanLibrary(Guid.NewGuid(), remaining.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray());
        PlanStore.WriteProtected(path, next.Plans.Any(p => p.Id.HasValue) ? ExactMagic : Magic,
            JsonSerializer.SerializeToUtf8Bytes(next), Generation != Guid.Empty);
        return next;
    }

    internal static PlanRun Begin(string path, InstallPlan plan, Options options, PlanStore? concurrent = null,
        QueueChange? edit = null)
    {
        FileStream? lease = null;
        PlanStore? journal = null;
        try
        {
            if (plan.Binding is not { } link)
                return new(options.StateFile is { } state ? new PlanStore(state, plan, options.Port, concurrent, edit) : null, null, null);
            lease = PlanStore.Lock(path + "." + link.Id.ToString("N"));
            using var gate = PlanStore.Lock(path);
            var library = Read(path);
            var saved = library.Find(plan.Sequence!);
            // Host-only plans from before per-plan IDs receive one on first use.
            Guid id = link.Id == Guid.Empty ? plan.RunId : link.Id;
            bool same = saved != null && (saved.Id == id || saved.Id == null && link.Id == Guid.Empty);
            if (!same && plan.Saved == null || same && saved!.LastRun != link.LastRun &&
                (plan.Saved == null || saved.LastRun != plan.RunId))
                throw new InvalidDataException("The saved queue changed. Reload it before starting.");
            if (options.StateFile is { } file) journal = new PlanStore(file, plan, options.Port, concurrent, edit);
            // An already completed or independently replaced plan cannot be
            // edited by recovery of the previous run.
            if (!same) return new(journal, lease, null);
            bool resume = saved!.LastRun == plan.RunId;
            var totals = (saved.Prune || resume ? saved.WithHistory().Stats : null) ?? PlanStats.Initial(saved);
            totals = totals with { Started = resume ? totals.Started ?? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow,
                Result = "Incomplete" };
            library.WriteChange(path, saved with { Id = id, LastRun = plan.RunId, Stats = totals }, false);
            return new(journal, lease, new PlanProgress(path, id, plan.RunId, link.RemoveCompleted));
        }
        catch { journal?.Dispose(); lease?.Dispose(); throw; }
    }
}

internal sealed record PlanRun(PlanStore? Journal, FileStream? Lease, PlanProgress? Progress) : IDisposable
{
    public void Dispose()
    {
        Journal?.Dispose();
        Lease?.Dispose();
    }
}

// Each edit is a read-modify-write against the current protected library.
// The name alone never authorizes edits to a replacement plan.
internal sealed class PlanProgress(string path, Guid planId, Guid runId, bool removeCompleted = true)
{
    internal Guid PlanId => planId;
    internal Guid RunId => runId;
    internal bool RemoveCompleted => removeCompleted;
    private readonly HashSet<string> skipped = new(StringComparer.OrdinalIgnoreCase);

    internal void Scanned(Target host, IEnumerable<Patch> updates) =>
        Change(host, (step, count) => (step, count.Include(updates.Select(p => p.Identity).OfType<PatchId>())));

    internal void Record(Target host, PatchId[] requested, ScanResult pass)
    {
        if (pass.Packages?.Any(p => p.Skipped || !p.Installed) == true) skipped.Add(host.Name);
        var installed = Confirmed(requested, pass);
        Change(host, (step, count) =>
        {
            count = count.Include(requested) with { Installed = count.Installed.Union(installed).ToArray() };
            if (!removeCompleted || step.Updates == null || installed.Count == 0) return (step, count);
            var left = step.Updates.Where(p => !installed.Contains(p.Identity!)).ToArray();
            return (left.Length == step.Updates.Length ? step :
                step with { Updates = left, VerifyOnly = left.Length == 0 }, count);
        });
    }

    internal static HashSet<PatchId> Confirmed(PatchId[] requested, ScanResult pass)
    {
        // Never infer success from disappearance, progress text or a download.
        var ids = requested.ToHashSet();
        return (pass.Packages ?? []).Where(p => ids.Contains(p.Identity))
            .GroupBy(p => p.Identity).Where(g => g.Count() == 1 && g.First() is
                { Installed: true, Skipped: false, Error: null } && pass.Remaining?.Contains(g.Key) != true)
            .Select(g => g.Key).ToHashSet();
    }

    internal static SavedHost AfterFailure(SavedHost host, ScanResult result)
    {
        var failed = host with { Phase = PlanPhase.Failed, Pass = null, Before = null };
        if (!host.Route.Exact || result.Info?.Route != host.Route || result.RebootRequired ||
            result.RestartScheduled || result.Warning != null || result.Packages == null) return failed;
        var ids = host.Patches.Select(p => p.Identity!).ToArray();
        var installed = Confirmed(ids, result);
        var left = host.Patches.Where(p => !installed.Contains(p.Identity!)).ToArray();
        // Resume a known partial result only when every remaining item has
        // explicit negative evidence. Never retry an ambiguous operation.
        if (left.Length == 0 || left.Any(p =>
            result.Packages.Where(r => r.Identity == p.Identity).ToArray() is not [{ Installed: false }])) return failed;
        return failed with { Phase = PlanPhase.Ready, Operation = null, Patches = left,
            Completed = (host.Completed ?? []).Union(installed).ToArray() };
    }

    internal void Finish(Target host, ScanResult scan)
    {
        if (scan.Error != null || scan.Warning != null || scan.RestartScheduled ||
            scan.Remaining != null || scan.ReofferedCount != 0 || scan.OnlyManual) return;
        Change(host, (step, count) =>
        {
            bool complete = step.VerifyOnly || (step.Updates == null ?
                !skipped.Contains(host.Name) && scan.Updates.Length == 0 :
                step.Updates.All(p => count.Installed.Contains(p.Identity!)));
            if (!complete) return (step, count);
            return (removeCompleted ? null : step, count with { Complete = true, Scope = count.Scope ?? [] });
        });
    }

    internal void End(string result) => Edit(plan => plan with { Stats = plan.Stats! with { Result = result } });

    private void Change(Target host, Func<PlanTarget, PlanHostCount, (PlanTarget? Step, PlanHostCount Count)> update)
        => Edit(plan =>
        {
            int i = Array.FindIndex(plan.Hosts, h => h.Name.Equals(host.Name, StringComparison.OrdinalIgnoreCase) &&
                h.Address.Equals(host.Address, StringComparison.OrdinalIgnoreCase) && h.Local == host.Local);
            if (i < 0) return plan;
            var totals = plan.Stats!.Hosts;
            int j = Array.FindIndex(totals, h => h.Name.Equals(host.Name, StringComparison.OrdinalIgnoreCase));
            if (j < 0) return plan;
            var (step, count) = update(plan.Hosts[i], totals[j]);
            if (step == plan.Hosts[i] && count == totals[j]) return plan;
            totals[j] = count;
            var hosts = plan.Hosts.ToList();
            if (step == null) hosts.RemoveAt(i);
            else hosts[i] = step;
            return plan with { Hosts = hosts.ToArray() };
        });

    private void Edit(Func<NamedPlan, NamedPlan> update)
    {
        using var gate = PlanStore.Lock(path);
        var library = PlanLibrary.Read(path);
        var plan = library.Plans.SingleOrDefault(p => p.Id == planId);
        if (plan?.Stats == null || plan.LastRun != runId) return;
        var next = update(plan);
        if (!ReferenceEquals(next, plan)) library.WriteChange(path, next, next.Hosts.Length == 0);
    }
}
