namespace WuFu.Native;

// One pass covers a complete set of offers, including any intermediate
// restarts needed to finish those exact revisions. Null means no expansion.
internal sealed record UpdateCycle(int Number, int Limit)
{
    internal const int Maximum = 20;
    internal bool Valid => Number >= 1 && Number <= Limit && Limit <= Maximum;
    internal string Label => $"Pass {Number}/{Limit}";

    internal UpdateCycle? Next(ScanResult scan, UpdateRoute route, out string? limitWarning)
    {
        limitWarning = null;
        if (scan.Error != null || scan.Warning != null || scan.RestartScheduled || scan.RebootRequired)
            return null;
        if (!Valid || !route.Valid || scan.Info?.Route != route || scan.Remaining != null ||
            !(scan.Installed || scan.RestartVerified))
            throw new InvalidDataException("Cannot verify the completed pass or update route. Rescan before continuing.");
        if (scan.Updates.Length == 0) return null;
        if (Number == Limit)
        {
            limitWarning = $"Pass limit {Limit} reached. {scan.Updates.Length} pending. Review before continuing.";
            return null;
        }
        var ids = scan.Updates.Select(p => p.Identity!).ToArray();
        if (!new Request("install-stream", route, Updates: ids).ValidOperation)
            throw new InvalidDataException("Invalid or oversized follow-up update selection. Review before continuing.");
        return this with { Number = Number + 1 };
    }
}

// Per-host, per-run history. A KB may describe several independent updates.
internal sealed class InstallHistory(PatchId[]? completed = null, HoldStore? holds = null, Target? host = null,
    PatchId[]? interactive = null)
{
    internal RunRecorder? Recorder { get; init; }
    internal PlanProgress? Progress { get; init; }
    private readonly HashSet<PatchId> installed = new(completed ?? []);
    private readonly HashSet<PatchId> keptBack = [];
    private readonly HashSet<PatchId> requiresInput = new(interactive ?? []);
    internal PatchId[]? Interactive => requiresInput.Count == 0 ? null : requiresInput.ToArray();
    internal PatchId[] Snapshot() => installed.ToArray();
    internal static string HoldWarning(int count) => $"Held after successful install: {count}. Automatic retry skipped.";

    internal void Record(PatchId[] ids, ScanResult pass)
    {
        if (pass.Packages != null)
            foreach (var receipt in pass.Packages)
                if (receipt is { Interactive: true, Skipped: true }) requiresInput.Add(receipt.Identity);
                else if (AptPreview.Deferred(receipt)) keptBack.Add(receipt.Identity);
        if (pass.SuccessfulPass(ids))
            installed.UnionWith(ids.Except(pass.Remaining ?? [])
                .Except(pass.Packages?.Where(p => p.Skipped).Select(p => p.Identity) ?? []));
    }

    internal ScanResult Flag(ScanResult scan, Action<string> report)
    {
        if (scan is PackageScan linux && keptBack.Count != 0)
            scan = linux with { KeptBack = linux.KeptBack.Union(keptBack).ToHashSet() };
        if (scan.Error != null || scan.Warning != null || scan.RestartScheduled || scan.Updates.Length == 0) return scan;
        if (requiresInput.Count > 0)
            scan = scan with { Updates = scan.Updates.Select(p => p.Identity is { } id && requiresInput.Contains(id)
                ? p with { Interactive = true } : p).ToArray() };
        if (scan.RebootRequired) return holds?.Apply(host!, scan) ?? scan;
        var offers = scan.Updates.ToArray();
        var newlyHeld = new List<PatchId>();
        for (int i = 0; i < offers.Length; i++)
        {
            var patch = offers[i];
            if (patch.Identity is not { } id || !installed.Contains(id)) continue;
            offers[i] = patch with { Reoffered = true };
            newlyHeld.Add(id);
            report($"REOFFERED after successful install. Skipping {patch.Kb} | {id.Id:D}/{id.Revision} | {patch.Title}");
        }
        return holds?.Apply(host!, scan, newlyHeld) ?? scan with { Updates = offers };
    }

    internal static ScanResult Eligible(ScanResult scan) => !scan.Updates.Any(p => p.Reoffered || p.PackageHeld) ? scan :
        scan with { Updates = scan.Updates.Where(p => !p.Reoffered && !p.PackageHeld).ToArray() };

    internal ScanResult FollowUp(ScanResult scan, Action<string> report)
    {
        var eligible = Eligible(scan);
        if (keptBack.Count != 0)
            eligible = eligible with { Updates = eligible.Updates.Where(p => p.Identity == null || !keptBack.Contains(p.Identity)).ToArray() };
        if (requiresInput.Count > 0)
            eligible = eligible with { Updates = eligible.Updates.Where(p =>
                p.Identity == null || !requiresInput.Contains(p.Identity)).ToArray() };
        if (scan.Info?.Route is not { AbortInteractive: false } policy) return eligible;
        var manual = eligible.Updates.Where(p => p.ManualReason(policy) != null).ToArray();
        if (manual.Length == 0) return eligible;
        foreach (var p in manual)
            report($"Skipped (MANUAL) | {p.ManualReason(policy)} | {p.Kb} {p.Title}");
        if (host != null) Recorder?.Change(host, h =>
        {
            foreach (var group in manual.GroupBy(p => p.ManualReason(policy)))
                h.Select(group, $"Skipped (MANUAL) {group.Key}");
        });
        return eligible with { Updates = eligible.Updates.Where(p => p.ManualReason(policy) == null).ToArray() };
    }
}

internal static class InstallFlow
{
    // Install workers hand off at the first required reboot. Once admitted to
    // the serial queue, this host keeps its slot through verification and any
    // follow-up passes. Each actual install still acquires an install slot.
    internal static async Task<(ScanResult Result, bool Queued, bool LimitReached)> Run(
        InstallChoice choice, ScanResult? queued, bool alwaysRestart, bool verifyPrevious,
        Func<PatchId[], Task<ScanResult>> install, Func<ScanResult, Task<ScanResult>> restart,
        Action<InstallChoice> advance, Action<string> report, CancellationToken ct, InstallHistory? history = null)
    {
        history ??= new(choice.Completed, interactive: choice.Interactive);
        async Task<ScanResult> TrackedInstall(PatchId[] ids)
        {
            var pass = await install(ids);
            history.Record(ids, pass);
            return pass;
        }
        bool inRestartQueue = queued != null;
        if (queued != null && !choice.PendingOnly) history.Record(choice.Ids, queued);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var result = queued ?? await TrackedInstall(choice.Ids);
            if (queued == null && (result.Error != null || result.Warning != null || result.OnlyManual))
                return (result, false, false);
            if (choice.Restart && (queued != null || RestartFlow.NeedsRestart(result, alwaysRestart)))
            {
                if (!inRestartQueue) return (result, true, false);
                result = await RestartFlow.Run(choice, result, restart, TrackedInstall, report, ct, alwaysRestart, verifyPrevious);
                verifyPrevious = false;
                queued = null;
            }
            else if (!result.Installed || result.RestartScheduled)
                result = result with { Warning = "Installation incomplete or missing restart confirmation." };
            else if (choice.Restart)
                result = RestartFlow.FinishWithoutRestart(result, report);

            ct.ThrowIfCancellationRequested();
            result = history.Flag(result, report);
            if (result.OnlyManual) return (result, false, false);
            var eligible = choice.Cycle == null ? InstallHistory.Eligible(result) : history.FollowUp(result, report);
            string? warning = null;
            var next = choice.Cycle?.Next(eligible, choice.Route, out warning);
            if (next == null)
            {
                bool limited = warning != null;
                if (result.ReofferedCount > 0)
                    warning = InstallHistory.HoldWarning(result.ReofferedCount) + " " + warning;
                return (warning == null ? result : result with { Warning = warning.TrimEnd() }, false, limited);
            }
            choice = choice with { Patches = eligible.Updates, Cycle = next, Completed = history.Snapshot(), Interactive = history.Interactive,
                Row = choice.Row with { Result = result } };
            advance(choice);
        }
    }
}
