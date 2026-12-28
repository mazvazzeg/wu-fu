namespace WuFu.Native;

// One counter for the serial restart queue in a confirmed run. Transport
// retries inside a restart never count as separate host failures.
internal sealed class RestartFailures(Options options)
{
    private int count;
    internal (bool Continue, string Message) Record()
    {
        count++;
        bool proceed = options.ContinueOnRestartFailure || count < options.RestartFailureThreshold;
        var total = options.ContinueOnRestartFailure ? count.ToString() : $"{count}/{options.RestartFailureThreshold}";
        return (proceed, $"Restart failure {total}. Queue {(proceed ? "continuing" : "stopped")}.");
    }
}

internal static class RestartFlow
{
    // Apply the policy only after validating the Windows Update result.
    // An intermediate pass always requires a reboot to continue.
    internal static bool NeedsRestart(ScanResult pass, bool alwaysRestart) =>
        alwaysRestart || pass.RebootRequired || pass.Remaining != null;

    internal static ScanResult FinishWithoutRestart(ScanResult pass, Action<string> report)
    {
        report("Installed. Windows Update reports no restart required.");
        return pass with { RestartTicket = null };
    }

    internal static void RequirePass(ScanResult pass, PatchId[] requested, UpdateRoute route, bool local)
    {
        if (pass.Info?.Route != route || !pass.SuccessfulPass(requested) ||
            !local && (pass.RestartTicket == null || pass.RestartTicket == Guid.Empty))
            throw new InvalidDataException(pass.Error ?? pass.Warning ?? "Invalid installation result or restart authorization.");
    }

    internal static void RequireRescan(ScanResult scan, UpdateRoute route, PatchId[]? remaining)
    {
        if (scan.Error != null || scan.Warning != null || scan.Info?.Route != route ||
            !scan.RestartVerified || scan.RestartScheduled || scan.RebootRequired)
            throw new InvalidDataException(scan.Error ?? scan.Warning ?? "Restart or rescan incomplete. Verify this computer.");
        if (remaining == null) return;
        var available = scan.Updates.Select(p => p.Identity).ToHashSet();
        if (!remaining.All(available.Contains))
            throw new InvalidDataException("A selected update disappeared or changed revision after reboot.");
    }

    // Keep ownership of the serial queue slot across every restart and resumed
    // pass. Each intermediate result must strictly shrink the approved set.
    internal static async Task<ScanResult> Run(InstallChoice choice, ScanResult pass,
        Func<ScanResult, Task<ScanResult>> restart, Func<PatchId[], Task<ScanResult>> install,
        Action<string> report, CancellationToken ct, bool alwaysRestart = false, bool verifyPrevious = false)
    {
        var requested = choice.Ids;
        bool local = choice.Row.Host.Local;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!choice.PendingOnly)
            {
                RequirePass(pass, requested, choice.Route, local);
                // Never skip verification of an already dispatched reboot.
                if (!verifyPrevious && !NeedsRestart(pass, alwaysRestart))
                    return FinishWithoutRestart(pass, report);
            }
            var remaining = choice.PendingOnly ? null : pass.Remaining;
            report(choice.PendingOnly ? "Requesting pending reboot only" : remaining == null ?
                "Installed. Requesting final restart" : $"Requesting intermediate restart. {remaining.Length} selected update(s) left");
            var scan = await restart(pass);
            verifyPrevious = false;
            if (local)
            {
                if (!scan.RestartScheduled || scan.Error != null || scan.Warning != null)
                    throw new InvalidOperationException(scan.Error ?? scan.Warning ?? "Local restart not scheduled.");
                return scan;
            }
            RequireRescan(scan, choice.Route, remaining);
            if (remaining == null) return scan;
            ct.ThrowIfCancellationRequested();
            requested = remaining;
            report($"Restart verified. Resuming {requested.Length} selected update(s): " +
                string.Join(", ", requested.Select(p => $"{p.Id:D}/{p.Revision}")));
            pass = await install(requested);
            if (pass.OnlyManual) return pass;
        }
    }
}
