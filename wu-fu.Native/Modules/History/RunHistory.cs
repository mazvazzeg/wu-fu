using System.Text.Json;
using System.Text.Json.Serialization;

namespace WuFu.Native;

internal sealed record ReportPackage(PatchId Id, string Kb, string Title, string Outcome);

internal sealed class HostReport
{
    public required string Name { get; init; }
    public required string Before { get; set; }
    public string? After { get; set; }
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Ended { get; set; }
    public string Outcome { get; set; } = "Queued";
    public string Detail { get; set; } = "";
    public bool PartialRepositories { get; set; }
    public RestoreOutcome? RestorePoint { get; set; }
    public List<ReportPackage> Packages { get; init; } = [];
    public TimeSpan Observed { get; set; }
    public int Restarts { get; set; }
    public int Measured { get; set; }
    [JsonIgnore] private DateTimeOffset? offline;
    [JsonIgnore] private bool measuredThisRestart;

    internal void BeginRestart()
    {
        Restarts++;
        offline = null;
        measuredThisRestart = false;
    }

    // Only count complete observed outages. Never charge the countdown,
    // a controller interruption or the post-boot AD checks as downtime.
    internal void Probe(bool reachable, DateTimeOffset now)
    {
        if (!reachable) offline ??= now;
        else if (offline is { } start)
        {
            if (now > start) Observed += now - start;
            if (!measuredThisRestart) Measured++;
            measuredThisRestart = true;
            offline = null;
        }
    }

    internal void Select(IEnumerable<Patch> patches, string status = "Selected")
    {
        foreach (var p in patches)
            if (p.Identity is { } id && !Packages.Any(a => a.Id == id))
                Packages.Add(new(id, p.Kb, p.Title, status));
    }

    internal void RemoveFromQueue(bool deferred)
    {
        Ended = Started == null ? null : DateTimeOffset.UtcNow;
        Outcome = deferred ? "Restart deferred" : "Skipped";
        Detail = deferred ? "Removed from queue. Verify pending reboot and remaining updates." : "Removed from queue before execution.";
        for (int i = 0; i < Packages.Count; i++)
            if (Packages[i].Outcome == "Selected")
                Packages[i] = Packages[i] with { Outcome = "Skipped" };
    }

    internal void Record(PatchId[] ids, ScanResult pass)
    {
        var requested = ids.ToHashSet();
        bool complete = pass.SuccessfulPass(ids) || pass.Installed;
        for (int i = 0; i < Packages.Count; i++)
        {
            var p = Packages[i];
            if (!requested.Contains(p.Id)) continue;
            var result = pass.Packages?.FirstOrDefault(r => r.Identity == p.Id);
            string status = result != null && AptPreview.Deferred(result) ? $"Skipped ({result.Error})" :
                result is { Interactive: true } ? $"Skipped (INTERACTIVE) {result.Error}" :
                result is { Skipped: true } ? result.Error == "Batch aborted" ?
                "Skipped (batch aborted)" : $"Skipped (MANUAL) {result.Error}" :
                result != null ? result.Installed ? "Installed" : "Failed " + result.Error :
                pass.RestorePoint is { Blocked: true } ? "Skipped (restore point required)" :
                complete && !(pass.Remaining?.Contains(p.Id) ?? false) ? "Installed" :
                pass.Remaining?.Contains(p.Id) == true ? "Selected" : "Unconfirmed";
            Packages[i] = p with { Outcome = status };
        }
    }
}

internal sealed class RunReport
{
    public required Guid Id { get; init; }
    public required string Operation { get; init; }
    public required DateTimeOffset Started { get; init; }
    public DateTimeOffset? Ended { get; set; }
    public List<HostReport> Hosts { get; init; } = [];
    [JsonIgnore] public int Success => Hosts.Count(h => h.Outcome == "Success");
    [JsonIgnore] public string Outcome => Ended == null ? "Incomplete" :
        Hosts.All(h => h.Outcome == "Failed") ? "Failed" : Success == Hosts.Count ? "Success" : "Warning";
    [JsonIgnore] public string Summary => $"{Outcome}  {Success}/{Hosts.Count} successful";
    internal HostReport Find(Target target) => Hosts.Single(h => h.Name.Equals(target.Name, StringComparison.OrdinalIgnoreCase));
}

internal sealed class RunArchive(string directory)
{
    internal static readonly RunArchive Default = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wu-fu", "History"));
    private static ReadOnlySpan<byte> Magic => "WU-FU-HISTORY-1\n"u8;
    private string FileName(Guid id) => Path.Combine(directory, $"{id:N}.run");

    internal RunReport Read(Guid id)
    {
        var data = File.ReadAllBytes(FileName(id));
        if (!data.AsSpan().StartsWith(Magic)) throw new InvalidDataException("Unknown report format.");
        var report = JsonSerializer.Deserialize<RunReport>(UserProtection.Transform(data[Magic.Length..], false));
        if (report?.Id != id || report.Hosts.Count == 0) throw new InvalidDataException("Invalid update report.");
        return report;
    }

    internal IEnumerable<Guid> List()
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (string file in Directory.EnumerateFiles(directory, "*.run"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out Guid id)) yield return id;
    }

    internal void Write(RunReport run)
    {
        var path = FileName(run.Id);
        using var lease = PlanStore.Lock(path);
        PlanStore.WriteProtected(path, Magic, JsonSerializer.SerializeToUtf8Bytes(run), File.Exists(path));
    }

    // Called while the recovery file is still locked so a resume cannot
    // overwrite the removal with an older history snapshot.
    internal bool Removed(Guid id, IEnumerable<SavedHost> removed, bool complete)
    {
        try
        {
            if (!File.Exists(FileName(id))) return true;
            var report = Read(id);
            foreach (var host in removed)
                report.Hosts.Single(h => h.Name.Equals(host.Name, StringComparison.OrdinalIgnoreCase))
                    .RemoveFromQueue(host.Phase == PlanPhase.Queued);
            if (complete) report.Ended = DateTimeOffset.UtcNow;
            Write(report);
            return true;
        }
        catch (Exception) { return false; }
    }

    internal RunRecorder Begin(InstallPlan plan)
    {
        var run = plan.Saved != null && File.Exists(FileName(plan.RunId)) ? Read(plan.RunId) :
            new RunReport { Id = plan.RunId, Started = plan.Saved?.Created ?? DateTimeOffset.UtcNow,
                Operation = (plan.Sequence == null ? "" : plan.Sequence + " / ") +
                    (plan.PendingOnly ? "Reboot pending" : plan.Restart ? "Install and restart" : "Install") };
        run.Ended = null;
        foreach (var choice in plan.Choices)
        {
            var target = choice.Row.Host;
            var host = run.Hosts.FirstOrDefault(h => h.Name.Equals(target.Name, StringComparison.OrdinalIgnoreCase));
            if (host == null)
            {
                host = new() { Name = target.Name, Before = target.WindowsLabel(release: true) };
                run.Hosts.Add(host);
            }
            host.Outcome = "Queued";
            host.Ended = null;
            host.Detail = "";
            host.Select(choice.Patches);
            if (!plan.PendingOnly && choice.Row.Result != null)
                host.Select(choice.Row.Result.Updates.Where(p => p.Reoffered), "Skipped (HOLD)");
        }
        foreach (var (target, reason, patches) in plan.Skipped)
        {
            var skipped = new HostReport { Name = target.Name, Before = target.WindowsLabel(release: true),
                Outcome = "Skipped", Detail = reason };
            skipped.Select(patches.Where(p => p.Reoffered), "Skipped (HOLD)");
            skipped.Select(patches, "Skipped");
            run.Hosts.Add(skipped);
        }
        var recorder = new RunRecorder(this, run);
        recorder.Save();
        return recorder;
    }
}

// One writer per confirmed run. Only durable checkpoints, never progress ticks.
// History I/O failures must not turn a successful install into a retry.
internal sealed class RunRecorder(RunArchive archive, RunReport run)
{
    private readonly object gate = new();
    public Guid Id => run.Id;
    internal RunReport Report => run;
    internal bool Confirmed(Target target)
    {
        lock (gate)
        {
            var host = run.Find(target);
            return Error == null && host.RestorePoint is not { Created: false } &&
                host.Packages.All(p => p.Outcome == "Installed");
        }
    }
    public string? Error { get; private set; }

    internal void Save()
    {
        try { archive.Write(run); }
        catch (Exception ex) { Error = ex.Message; }
    }

    internal void Change(Target host, Action<HostReport> edit, bool save = true)
    {
        lock (gate)
        {
            try
            {
                edit(run.Find(host));
                if (save) Save();
            }
            catch (Exception ex) { Error = ex.Message; }
        }
    }

    internal void Start(Target host) => Change(host, h =>
    {
        h.Started ??= DateTimeOffset.UtcNow;
        h.Ended = null;
        run.Ended = null;
        h.Outcome = "In progress";
    });

    internal void Pass(Target target, PatchId[] ids, ScanResult pass) => Change(target, h =>
    {
        h.Record(ids, pass);
        h.PartialRepositories |= pass is PackageScan { PartialRepositories: true };
        h.RestorePoint ??= pass.RestorePoint;
        h.After = target.WindowsLabel(release: true);
    });

    internal void Finish(Row row, bool skipped = false) => Change(row.Host, h =>
    {
        h.Ended = h.Started == null ? null : DateTimeOffset.UtcNow;
        h.Detail = row.State;
        h.PartialRepositories |= row.Result is PackageScan { PartialRepositories: true };
        if (h.PartialRepositories) h.Detail += " | " + PackageScan.RepositoryWarning;
        if (skipped && h.Started == null)
            for (int i = 0; i < h.Packages.Count; i++)
                if (h.Packages[i].Outcome == "Selected")
                    h.Packages[i] = h.Packages[i] with { Outcome = "Skipped" };
        if (row.Result?.RestartScheduled == true) h.After = null;
        else if (row.Result != null && h.Started != null && !skipped)
            h.After = row.Host.WindowsLabel(release: true);
        if (row.Result is { } scan)
        {
            h.Select(scan.Updates.Where(p => p.Reoffered), "Skipped (HOLD)");
            for (int i = 0; i < h.Packages.Count; i++)
            {
                var p = h.Packages[i];
                if (p.Outcome == "Installed" && scan.Updates.Any(a => a.Identity == p.Id && a.Reoffered))
                    h.Packages[i] = p with { Outcome = "Installed (HOLD)" };
            }
        }
        h.Outcome = skipped && h.Started != null ? "Restart deferred" :
            skipped || row.Result?.OnlyManual == true && !h.Packages.Any(p => p.Outcome == "Installed") ? "Skipped" :
            row.LimitReached || row.OnlyReoffers || row.CleanupWarning ? "Warning" :
            row.Failed ? "Failed" : row.Result?.RestartScheduled == true ? "Restart scheduled" :
            row.Result?.RebootRequired == true ? "Reboot pending" :
            h.PartialRepositories || h.RestorePoint is { Created: false } || h.Packages.Any(p => p.Outcome != "Installed") ? "Warning" : "Success";
    });

    internal void End()
    {
        lock (gate)
        {
            run.Ended = DateTimeOffset.UtcNow;
            Save();
        }
    }
}
