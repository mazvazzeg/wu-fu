namespace WuFu.Native;

internal sealed record Row(Target Host, string State = "Queued", string Version = "-", ScanResult? Result = null,
    bool Done = false, bool Failed = false, Readiness? ReadyFor = null, DcAssessment? Check = null, bool Waiting = false,
    bool Restarting = false, bool LimitReached = false, UpdateCycle? Cycle = null, PatchId[]? Completed = null,
    bool ContinueQueue = false, bool Removed = false, int? WorkPercent = null, bool CleanupWarning = false)
{
    internal Guid? InstallOperation { get; init; }
    internal bool OnlyReoffers => !LimitReached && Result is { Error: null, ReofferedCount: > 0 } scan &&
        (scan.Warning == null || scan.Warning == InstallHistory.HoldWarning(scan.ReofferedCount));
    internal bool BlocksRestarts(PlanStore journal) =>
        Failed && !ContinueQueue && journal.Get(Host.Name).Phase != PlanPhase.Finished;
    internal static Row Queued(Target host) => new(host, Waiting: true);
    internal bool CanRemove => Waiting && !Done && !Restarting;

    internal Row RemoveWaiting(Row expected, PlanStore? journal, QueueChange? edit = null)
    {
        if (!ReferenceEquals(this, expected) || !CanRemove)
            throw new InvalidOperationException("The step changed or started. Nothing removed.");
        if (Result == null && journal?.Get(Host.Name).Phase == PlanPhase.Queued)
            throw new InvalidOperationException("Wait for the saved restart step to be reconciled.");
        journal?.Remove(Host.Name, edit);
        return this with { Removed = true, Done = true,
            State = Result == null ? "Removed from queue. No work started." :
                "Removed from queue. Verify pending reboot and remaining updates.", Result = null };
    }

    internal static Row FromAssessment(Target host, Assessment outcome) =>
        new(host, Dashboard.Clean(outcome.Message), outcome.Version ?? "-", Done: true,
            Failed: outcome.ReadyFor == Readiness.Issue, ReadyFor: outcome.ReadyFor, Check: outcome.Check);
}
