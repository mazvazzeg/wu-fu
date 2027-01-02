namespace WuFu.Native;

// Evaluate the selection once when a menu opens. Both menus use the same
// reasons. The normal handlers still check their targets before dispatch.
internal sealed class CommandContext
{
    private readonly Dictionary<(ConsoleKey, bool), string> keys = [];
    private readonly Dictionary<PlanCommand, string> plans = [];
    private readonly HashSet<PlanCommand> noReboot = [];
    internal List<MenuItem> Selection { get; } = [];
    internal bool Paused { get; private init; }
    internal bool SavedQueue { get; private init; }
    internal string Scope { get; private init; } = "";
    internal string? FocusedHost { get; private init; }
    internal string? UninstallLabel { get; private set; }

    private void OfferLog(Target host)
    {
        if (host.Local || host.SkipReason != null) return;
        try
        {
            if (host.Ssh == null ? Identity.Known(host.Name) == null : !host.LinuxEnrolled) return;
            Selection.Add(new("View RDA log...   " + host.Name, 0, Shortcut: "", LogHost: host));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { /* Unreadable pairing. Do not offer a connection. */ }
    }

    internal string? Reason(MenuItem item) => item.Plan != PlanCommand.None
        ? plans.GetValueOrDefault(item.Plan) ?? (item.Shift && noReboot.Contains(item.Plan)
            ? "Finish other jobs before a controller reboot." : null)
        : keys.GetValueOrDefault((item.Key, item.Shift));

    internal static CommandContext Host(Target host)
    {
        var context = new CommandContext { Scope = host.Label };
        context.OfferLog(host);
        try
        {
            if (host.Local || Identity.Known(host.Name) == null)
            {
                context.keys[(ConsoleKey.Delete, false)] = "No saved RDA fingerprint for this host.";
                if (host.AgentOnly) context.keys[(ConsoleKey.P, false)] = "Enroll the agent first.";
            }
        }
        catch (Exception ex) { context.keys[(ConsoleKey.Delete, false)] = ex.Message; }
        if (host.CredentialTarget == null) context.keys[(ConsoleKey.K, false)] = "Set credential=NAME for this host first.";
        if (host.AgentOnly)
            foreach (var key in new[] { ConsoleKey.U, ConsoleKey.R, ConsoleKey.K })
                context.keys[(key, false)] = Remote.ManualService;
        return context;
    }

    internal static CommandContext DashboardView(Options options, ReviewSelection review, int selected,
        UpdateReview? updates, PlanQueue hold, QueueStatus status, Row[] rows, string? admission,
        bool recovering, SavedPlan? recovery, string? recoveryError, string libraryPath)
    {
        var focus = review.Entries.ElementAtOrDefault(selected);
        var host = updates?.Host ?? focus?.Members[0];
        bool group = updates == null && focus?.IsGroup != false;
        var context = new CommandContext {
            Paused = status.Paused, SavedQueue = status.Saved,
            Scope = updates?.HostLabel ?? (review.Count == 0 && !group ? $"Host   {host?.Label}" : $"Hosts   {review.Count} marked"),
            FocusedHost = updates == null && !group ? host?.Label : null
        };
        void Block(ConsoleKey key, string? reason, bool shift = false)
        {
            if (reason != null) context.keys.TryAdd((key, shift), reason);
        }
        void Plan(PlanCommand command, string? reason)
        {
            if (reason != null) context.plans.TryAdd(command, reason);
        }

        if (!group && host != null) context.OfferLog(host);
        if (!group && host is { Local: false, SkipReason: null, Ssh: not null } &&
            admission == null && !recovering && rows.All(r => r.Done) &&
            PackageProviders.Detect((review.Status(host)?.Host.Linux ?? host.Linux)?.Packages ?? "") is AptProvider)
            context.Selection.Add(new("Check / repair dpkg or initrd...   " + host.Name, 0, Shortcut: "", AptHost: host));
        if (updates == null)
        {
            foreach (var edit in new[] { ConsoleKey.Insert, ConsoleKey.Delete, ConsoleKey.C })
                Block(edit, focus == null ? "Clear the filter first." : CustomHostEditor.Blocked(options, rows.Length > 0, status.Saved || recovery != null ||
                    recoveryError != null, hold, focus, edit));
            if (focus != null && group) context.Selection.Add(new(focus.Collapsed ? "Expand group" : "Collapse group", ConsoleKey.Enter));
            else if (host != null && review.Status(host) is { Done: true, Result: not null })
                context.Selection.Add(new("Review updates", ConsoleKey.Enter));
            if (review.Count > 0 || !group)
                context.Selection.Add(new("Save selection...", 0, Shortcut: "", Selection: SelectionCommand.Save));
            if (File.Exists(SelectionStore.PathFor(libraryPath)))
                context.Selection.Add(new("Load selection...", 0, Shortcut: "", Selection: SelectionCommand.Load));
        }
        else
        {
            foreach (var edit in new[] { ConsoleKey.Insert, ConsoleKey.Delete, ConsoleKey.C })
                Block(edit, "Return to the host tree first.");
            if (!updates.HighlightHeld) Block(ConsoleKey.R, "Highlight a held revision to release it.");
        }
        if ((options.Module as IInventoryDiscovery)?.DiscoveryLabel == null)
            Block(ConsoleKey.D, "Discovery is unavailable for this inventory.");
        if (updates != null && !updates.HasUpdates) Block(ConsoleKey.F3, "No highlighted update.");
        if (group) Block(ConsoleKey.F3, "Highlight a computer to see its details.");
        if (group || host == null || host.Local || host.SkipReason != null)
            Block(ConsoleKey.F4, "Highlight one eligible remote computer.");
        var ready = review.Summary();
        if (ready.Deploy + ready.Upgrade == 0) Block(ConsoleKey.D1, "No assessed hosts need deployment or upgrade.");
        if (ready.Scan == 0) Block(ConsoleKey.D2, "No assessed hosts are ready to scan.");

        Target[] markedHosts = updates == null ? review.ScanTargets(focus) : [updates.Host];
        var removals = RdaRemoval.Candidates(markedHosts, hold, rows,
            status.Saved || recovering || recovery != null || recoveryError != null, out var removalReason);
        Block(ConsoleKey.U, admission ?? removalReason ?? (options.Module is IAgentRemoval ? null : "Uninstall unavailable."));
        context.UninstallLabel = removals.Length == 1 ? $"Uninstall RDA...   {removals[0].Label}" :
            $"Uninstall RDA...   {removals.Length} hosts";
        var idle = WorkPool.IdleTargets(markedHosts.Where(t => t.SkipReason == null), rows);
        string? scope = markedHosts.Length == 0 ? "Mark a host or group with Space first." :
            idle.Length == 0 ? "Choose an eligible host that is not busy or queued." : null;
        Block(ConsoleKey.A, admission ?? scope);
        Block(ConsoleKey.S, admission ?? scope);
        Block(ConsoleKey.P, admission ?? scope ?? (options.Module is not IAgentDeployment ? "Deployment unavailable." :
            !idle.Any(Remote.CanDeploy) ? "Select a domain host, paired RDA or assessed Linux host with root and systemd." : null));

        if (status.Saved)
        {
            foreach (var command in Enum.GetValues<PlanCommand>())
                if (command is not (PlanCommand.Queue or PlanCommand.Discard))
                    Plan(command, "Restore or discard the saved queue first.");
        }
        if (hold.HostCount == 0) Plan(PlanCommand.Clear, "HOLD is empty.");
        if (recovery == null)
        {
            Plan(PlanCommand.Resume, recoveryError ?? "No interrupted plan.");
            Plan(PlanCommand.Recovery, recoveryError ?? "No interrupted plan.");
            if (!status.Saved) Plan(PlanCommand.Discard, recoveryError ?? "No interrupted plan.");
        }
        else if (recovery.Hosts.Any(h => h.Phase == PlanPhase.Failed))
            Plan(PlanCommand.Resume, "Verify the failed installation before discarding recovery.");
        try
        {
            if (PlanLibrary.Read(libraryPath).Plans.Length == 0 && hold.HostCount == 0) Plan(PlanCommand.Load, "No named plans. Save marked HOLD hosts in F7.");
        }
        catch (Exception ex) { Plan(PlanCommand.Load, Dashboard.Clean(ex.Message)); }

        var selectedUpdates = updates?.SelectionForQueue(highlighted: true);
        var install = updates == null ? InstallPlan.MarkedHosts(review, false, focus: focus) : selectedUpdates;
        var reboot = updates?.RebootPlan() ?? InstallPlan.MarkedHosts(review, true, pendingOnly: true, focus: focus);
        string? unavailable = options.Module is not IUpdateInstaller ? "Installation unavailable." : scope;
        string? blocked = admission ?? unavailable ?? (recovering || recovery != null || recoveryError != null
            ? "Resolve interrupted work before starting another installation." : null);
        string? Eligibility(InstallPlan? plan, bool restart)
        {
            if (blocked != null) return blocked;
            if (plan == null || plan.Choices.Count == 0)
                return plan?.Skipped.FirstOrDefault().Reason ?? "Select an available update.";
            var targets = plan.Choices.Select(c => c.Row.Host).ToArray();
            if (WorkPool.IdleTargets(targets, rows).Length != targets.Length) return "A selected computer is already busy.";
            if (restart && rows.Length > 0 && targets.Any(t => t.Local)) return "Finish other jobs before a controller reboot.";
            return null;
        }
        Block(ConsoleKey.B, Eligibility(reboot, true));
        foreach (bool shift in new[] { false, true })
        {
            string? why = Eligibility(install, shift);
            Block(ConsoleKey.F, why ?? (updates?.CanForce == true ? null : "Select a MANUAL update and exclude INTERACTIVE updates."), shift);
        }
        foreach (bool exact in new[] { false, true })
        {
            var job = QueueCommands.Destination(false, exact);
            var parked = QueueCommands.Destination(true, exact);
            var targets = exact ? install?.Choices.Select(c => c.Row.Host).ToArray() ?? [] : markedHosts;
            string? why = unavailable ?? (targets.Length == 0 ? install?.Skipped.FirstOrDefault().Reason ?? "Select an eligible revision." :
                WorkPool.IdleTargets(targets, rows).Length != targets.Length || targets.Any(t => t.SkipReason != null)
                    ? "Select only idle, available computers." : null);
            Plan(job, blocked ?? why ?? (targets.Any(hold.Contains) ? "Use Tab in F7 to promote a HOLD host." : null));
            if (rows.Length > 0 && targets.Any(t => t.Local))
                context.noReboot.Add(job);
            Plan(parked, why);
            if (why != null) continue;
            try
            {
                var addition = exact ? install! : InstallPlan.Ordered("Queue", markedHosts.OrderBy(t => t.Local).ToArray(), options.Route, false);
                var additions = hold.CheckAppend(addition);
                if (additions.All(a => a.Index != null && a.Choice.NeedsScan))
                    Plan(parked, "Already in HOLD. Use R in F7 to change reboot permission.");
            }
            catch (Exception ex) { Plan(parked, Dashboard.Clean(ex.Message)); }
        }
        return context;
    }
}
