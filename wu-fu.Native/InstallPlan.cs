namespace WuFu.Native;

internal sealed record InstallChoice(Row Row, Patch[] Patches, bool Restart, bool NeedsScan = false,
    UpdateCycle? Cycle = null, PatchId[]? Completed = null, bool VerifyOnly = false, PatchId[]? Interactive = null)
{
    public bool PendingOnly => !NeedsScan && Restart && Patches.Length == 0;
    public UpdateRoute Route => Row.Result!.Info!.Route;
    public PatchId[] Ids => Patches.Select(p => p.Identity!).ToArray();
}

internal sealed class InstallPlan
{
    private readonly List<InstallChoice> choices = [];
    private readonly List<string> exclusions = [];
    internal List<(Target Host, string Reason, Patch[] Updates)> Skipped { get; } = [];
    internal Guid RunId { get; private init; } = Guid.NewGuid();
    private int scroll;
    public IReadOnlyList<InstallChoice> Choices => choices;
    public bool Restart { get; private set; }
    internal bool FromQueue { get; private init; }
    public int Excluded => exclusions.Count;
    public bool Closed { get; private set; }
    private bool tooSmall;

    public bool PendingOnly { get; }
    public SavedPlan? Saved { get; private init; }
    internal bool RestoredWaiting { get; private set; }
    internal bool Recovering => Saved != null && !RestoredWaiting;
    internal InstallPlan RestoreWaiting()
    {
        if (Saved?.WaitingJob != true) throw new InvalidDataException("This operation needs recovery first.");
        RestoredWaiting = true;
        return this;
    }
    public string? Sequence { get; private init; }
    internal PlanBinding? Binding { get; private init; }
    public bool OrderedRestarts { get; private init; }
    public bool AlwaysRestart { get; private set; }
    internal RestorePolicy Restore { get; private set; }
    internal bool AutoUninstallRda { get; private set; }
    private bool partialSelection;
    private bool forceOnce;
    private int PendingLicenses => forceOnce && choices.Count == 1 && !choices[0].Route.AcceptEula
        ? choices[0].Patches.Count(p => p.NeedsEula) : 0;
    internal static string RestartLabel(bool always) => always ? "Install + always reboot" : "Install + reboot if needed";

    internal InstallPlan WithPolicies(Options options)
    {
        if (Saved != null || PendingOnly) return this;
        Restore = choices.All(c => c.Row.Host.Ssh != null) ? RestorePolicy.Off : options.Restore;
        AutoUninstallRda = options.AutoUninstallRda && choices.Any(c => c.Row.Host.UsesKerberos);
        AlwaysRestart = Restart && options.AlwaysRestart;
        // Force applies only to these revisions, even if the user marked every offer.
        if (forceOnce) return this;
        // Freeze the confirmed installation policy alongside the original source and proxy.
        for (int i = 0; i < choices.Count; i++)
        {
            var c = choices[i];
            var route = c.NeedsScan ? options.Route :
                c.Route with { Linux = options.Route.Linux, AcceptEula = options.Route.AcceptEula, AbortInteractive = options.Route.AbortInteractive,
                    ForceInteractive = options.Route.ForceInteractive, Exact = Sequence != null || FromQueue };
            SetRoute(i, route);
        }
        if (!options.AutoRescan) return this;
        if (Sequence != null || FromQueue)
        {
            // Only automatic rows may expand, even when a manual row happened
            // to include every offer at the time the queue was prepared.
            for (int i = 0; i < choices.Count; i++)
                if (choices[i].NeedsScan) choices[i] = choices[i] with { Cycle = new(1, options.MaxPasses) };
            return this;
        }
        // Never expand a subset selected in package review, even through the draft editor.
        if (choices.Any(c => !c.NeedsScan && c.Patches.Length != c.Row.Result!.Updates.Count(p => !p.Reoffered)))
        {
            partialSelection = true;
            return this;
        }
        for (int i = 0; i < choices.Count; i++)
            choices[i] = choices[i] with { Cycle = new(1, options.MaxPasses) };
        return this;
    }

    private void SetRoute(int index, UpdateRoute route)
    {
        var choice = choices[index];
        var scan = choice.Row.Result!;
        choices[index] = choice with { Row = choice.Row with { Result = scan with { Info = scan.Info! with { Route = route } } } };
    }

    internal void Advance(int index, InstallChoice next) => choices[index] = next;
    internal static InstallPlan EmptyDraft() => new(true);
    internal int Append(InstallChoice choice)
    {
        choices.Add(choice);
        return choices.Count - 1;
    }

    internal static InstallPlan Ordered(string name, Target[] hosts, UpdateRoute route, bool restart)
        => Ordered(NamedPlan.Create(name, hosts), hosts, route, restart);

    internal static InstallPlan Ordered(NamedPlan named, Target[] hosts, UpdateRoute route, bool restart, bool editing = false)
    {
        var targets = named.Resolve(hosts);
        var plan = new InstallPlan(restart) { Sequence = named.Name, Binding = named.Binding };
        var placeholder = new ScanResult([], false, Info: new(route, "Fresh scan", "-", "-", "-", false));
        for (int i = 0; i < targets.Length; i++)
        {
            var step = named.Hosts[i];
            bool permission = editing ? step.Restart ?? restart : restart;
            if (!editing && step.VerifyOnly) throw VerifyFirst(step.Name);
            if (step.Updates == null)
                plan.choices.Add(new(new(targets[i], Result: placeholder), [], permission, NeedsScan: true));
            else
            {
                var source = route with { Online = step.Source!.Online, Proxy = step.Source.Proxy, Exact = true };
                var scan = new ScanResult(step.Updates, false, Info: new(source, "Exact queue", "-", "-", "-", false));
                plan.choices.Add(new(new(targets[i], Result: scan, Done: true), step.Updates.ToArray(), permission,
                    VerifyOnly: step.VerifyOnly));
            }
        }
        return plan;
    }

    private static InvalidDataException VerifyFirst(string name) =>
        new($"Verify {name}. Resume recovery or remove the host after checking it.");

    internal static InstallPlan Jobs(InstallChoice[] steps, string? sequence = null, PlanBinding? binding = null)
    {
        if (steps.Length == 0) throw new InvalidDataException("No queued hosts.");
        if (steps.FirstOrDefault(c => c.VerifyOnly) is { } pending) throw VerifyFirst(pending.Row.Host.Name);
        var plan = new InstallPlan(steps.Any(s => s.Restart))
            { FromQueue = true, Sequence = sequence, Binding = binding };
        plan.choices.AddRange(steps);
        return plan;
    }

    internal static InstallPlan? QueueSelection(ReviewSelection review, UpdateReview? updates,
        UpdateRoute route, bool exact, bool restart, ReviewEntry? focus = null)
    {
        if (exact)
            return updates == null ? MarkedHosts(review, restart, focus: focus) : updates.SelectionForQueue(restart, highlighted: true);
        Target[] hosts = updates == null ? review.ScanTargets(focus) : [updates.Host];
        if (hosts.Length == 0) return null;
        return Ordered("Queue", hosts.OrderBy(t => t.Local).ToArray(), route, restart);
    }

    internal InstallPlan AsJob()
    {
        var job = Jobs(choices.ToArray());
        job.exclusions.AddRange(exclusions);
        job.Skipped.AddRange(Skipped);
        return job;
    }

    internal void SetRestart(int index, bool restart, bool always)
    {
        choices[index] = choices[index] with { Restart = restart };
        Restart = choices.Any(c => c.Restart);
        AlwaysRestart = Restart && always;
    }

    internal static InstallPlan Queue(string name, Target[] targets, InstallChoice[] steps, bool restart, PlanBinding? binding)
    {
        if (steps.FirstOrDefault(c => c.VerifyOnly) is { } pending) throw VerifyFirst(pending.Row.Host.Name);
        var plan = new InstallPlan(restart) { Sequence = NamedPlan.Create(name, targets).Name, Binding = binding };
        for (int i = 0; i < steps.Length; i++)
            plan.choices.Add(steps[i] with { Row = steps[i].Row with { Host = targets[i] }, Restart = restart });
        return plan;
    }

    // Freeze the exact revisions for an automatic step before dispatch.
    internal InstallChoice? SelectFresh(int index, Row row)
    {
        var step = choices[index];
        if (!step.NeedsScan || row.Host != step.Row.Host || row.Result?.Info?.Route != step.Route)
            throw new InvalidDataException("Fresh scan target or update route changed.");
        var scan = row.Result!;
        if (!row.Failed && row.Done && scan is { Error: null, Warning: null, RebootRequired: false,
            RestartScheduled: false, Updates.Length: 0 }) return null;
        var selection = Single(row, scan.Updates, step.Restart);
        if (selection.Choices.Count == 0)
            throw new InvalidDataException(scan.Error ?? scan.Warning ?? selection.exclusions.Single());
        return choices[index] = selection.Choices.Single() with { Cycle = step.Cycle };
    }

    internal static InstallPlan Resume(SavedPlan plan, List<InstallChoice> remaining)
    {
        var result = new InstallPlan(plan.Restart, plan.PendingOnly)
            { Saved = plan, Sequence = plan.Sequence, Binding = plan.Binding, AlwaysRestart = plan.AlwaysRestart,
                RunId = plan.RunId ?? Guid.NewGuid(), Restore = plan.Restore, OrderedRestarts = plan.OrderedRestarts,
                AutoUninstallRda = plan.AutoUninstallRda && !plan.PendingOnly };
        result.choices.AddRange(remaining);
        return result;
    }
    private InstallPlan(bool restart, bool pendingOnly = false)
    {
        PendingOnly = pendingOnly;
        Restart = restart || pendingOnly;
    }

    private void Add(Target host, Row? row, Patch[]? selected = null)
    {
        string? reason = host.SkipReason;
        var result = row?.Result;
        var patches = selected ?? result?.Updates ?? [];
        if (PendingOnly)
        {
            patches = [];
            if (reason == null && (row is not { Done: true } ||
                result is not { Info.Route.Valid: true, RebootRequired: true, RestartScheduled: false }))
                reason = "No pending reboot reported. Scan first";
        }
        else if (reason == null)
        {
            patches = patches.Where(p => !p.Reoffered && !p.PackageHeld).ToArray();
            if (row is not { Done: true } || result is not { Info.Route.Valid: true, Error: null } ||
                (row.Failed || result.Warning != null) && !row.OnlyReoffers)
                reason = "Successful scan required";
            else if (result.RebootRequired && host.Ssh == null || result.RestartScheduled) reason = "Restart and rescan first (B for reboot only)";
            else if (patches.Length == 0 && result.Updates.Any(p => p.PackageHeld)) reason = "Packages held by APT";
            else if (patches.Length == 0 && result.ReofferedCount > 0) reason = "Updates held. R in update review to release";
            else if (patches.Length == 0) reason = "No pending updates";
            else if (patches.Length > Request.BatchLimit) reason = "Select a smaller batch in review";
            else if (!patches.All(p => Request.ValidId(p.Identity)) ||
                     patches.DistinctBy(p => p.Identity!.Id).Count() != patches.Length)
                reason = "Invalid update identities. Rescan";
        }
        if (reason == null && host.Ssh != null)
        {
            try { row = row! with { Host = SshBinding.Capture(host)!.Bind(host) }; }
            catch (InvalidDataException ex) { reason = ex.Message; }
        }
        if (reason != null)
        {
            exclusions.Add($" Skip {host.Label} - {reason}");
            Skipped.Add((host, reason, PendingOnly ? [] : selected ?? result?.Updates ?? []));
        }
        else choices.Add(new(row!, patches.ToArray(), Restart, Completed: row!.Completed));
    }

    public static InstallPlan MarkedHosts(ReviewSelection review, bool restart, bool pendingOnly = false, ReviewEntry? focus = null)
    {
        var plan = new InstallPlan(restart, pendingOnly);
        foreach (var target in review.ScanTargets(focus).OrderBy(t => plan.Restart && t.Local))
            plan.Add(target, review.Status(target));
        return plan;
    }

    internal InstallPlan Draft(IEnumerable<int> order, bool restart)
    {
        if (Saved != null || PendingOnly) throw new InvalidOperationException("Only a new install plan can be edited.");
        var plan = new InstallPlan(restart) { OrderedRestarts = true };
        plan.exclusions.AddRange(exclusions);
        plan.Skipped.AddRange(Skipped);
        foreach (int i in order.Distinct())
        {
            var choice = choices[i];
            plan.Add(choice.Row.Host, choice.Row, choice.Patches);
        }
        return plan;
    }

    public static InstallPlan Reboot(Row row)
    {
        var plan = new InstallPlan(true, true);
        plan.Add(row.Host, row);
        return plan;
    }

    public static InstallPlan Single(Row row, Patch[] patches, bool restart)
    {
        var plan = new InstallPlan(restart);
        plan.Add(row.Host, row, patches);
        return plan;
    }

    internal static InstallPlan ForceOnce(Row row, Patch[] patches, bool restart, UpdateRoute policy)
    {
        var plan = Single(row, patches, restart);
        plan.forceOnce = true;
        if (plan.choices.Count == 1)
        {
            var route = plan.choices[0].Route.WithInteractiveAction("force");
            plan.SetRoute(0, route with { AcceptEula = policy.AcceptEula });
        }
        return plan;
    }

    public bool Input(ConsoleKey key)
    {
        if (key == ConsoleKey.Escape) Closed = true;
        if (Closed) return false;
        if (PendingLicenses > 0)
        {
            if (key == ConsoleKey.L && !tooSmall)
                SetRoute(0, choices[0].Route with { AcceptEula = true });
            if (key is ConsoleKey.L or ConsoleKey.Y) return false;
        }
        if (key == ConsoleKey.Y && choices.Count > 0 && !tooSmall)
        {
            Closed = true;
            return true;
        }
        scroll = Math.Max(0, scroll + (key switch
        {
            ConsoleKey.UpArrow => -1, ConsoleKey.DownArrow => 1,
            ConsoleKey.PageUp => -8, ConsoleKey.PageDown => 8, _ => 0
        }));
        return false;
    }

    public void Draw(Options options)
    {
        int w = Math.Max(1, Console.WindowWidth - 1), h = Console.WindowHeight - 1, y = 0;
        void Line(string message, ConsoleColor color = ConsoleColor.Gray, bool highlight = false)
        {
            if (y >= h) return;
            Console.SetCursorPosition(0, y++);
            Console.BackgroundColor = highlight ? ConsoleColor.DarkBlue : ConsoleColor.Black;
            Console.ForegroundColor = color;
            string clean = Dashboard.Clean(message);
            Console.Write(clean.Length > w ? clean[..w] : clean.PadRight(w));
        }
        bool localResume = Restart && !PendingOnly && choices.Any(c => c.Restart && c.Row.Host.Local &&
            (c.NeedsScan || c.Patches.Length > 1 || c.Cycle != null || Binding?.RemoveCompleted == true));
        var cycle = choices.FirstOrDefault(c => c.Cycle != null)?.Cycle;
        bool showCleanup = Binding != null;
        tooSmall = w < 46 || h < (localResume ? 12 : 9) + (PendingOnly ? 0 : 1) + (Sequence == null ? 0 : 1) +
            (cycle != null || partialSelection ? 1 : 0) + (Restart ? 1 : 0) + (Restore == RestorePolicy.Off ? 0 : 1) +
            (showCleanup ? 1 : 0) + (AutoUninstallRda ? 1 : 0);
        if (tooSmall)
        {
            Line(" Enlarge window to confirm. Esc Back", ConsoleColor.Yellow, true);
            while (y < h) Line("");
            return;
        }
        string title = forceOnce ? Restart ? "FORCE INSTALL AND RESTART" : "FORCE INSTALL" :
            PendingOnly ? "REBOOT ONLY" : Restart ? "INSTALL AND RESTART" : "INSTALL UPDATES";
        Prompt.Band(y++, (Saved != null ? " !  RESUME PLAN   |   " : " !  CONFIRM   |   ") + title, Restart);
        if (Sequence != null)
        {
            Line($" {Sequence}   |   Hosts {choices.Count}", ConsoleColor.White);
            int fresh = choices.Count(c => c.NeedsScan);
            Line($" Serial | Scan all: {fresh}   Exact: {choices.Count - fresh}", ConsoleColor.Yellow);
            if (showCleanup) Line(Binding!.RemoveCompleted ? " Remove completed work from saved plan." :
                " Keep saved plan unchanged.", ConsoleColor.Yellow);
        }
        else if (FromQueue)
            Line($" Hosts {choices.Count}   Auto hosts {choices.Count(c => c.NeedsScan)}   Exact updates {choices.Sum(c => c.Patches.Length)}   Reboot allowed {choices.Count(c => c.Restart)}", ConsoleColor.White);
        else Line($" Hosts {choices.Count}   Updates {choices.Sum(c => c.Patches.Length)}   Skipped {Excluded}", ConsoleColor.White);
        if (!PendingOnly && choices.Any(c => c.Row.Host.Ssh != null))
            Line(" Linux: selected versions plus required dependencies. Services may restart.", ConsoleColor.Yellow);
        if (!PendingOnly && choices.Any(c => c.Row.Host.Ssh != null && c.Route.Linux.AptAllowRemovals))
            Line(" WARNING: APT may remove conflicting packages and services.", ConsoleColor.Yellow);
        if (!PendingOnly && choices.FirstOrDefault(c => c.Row.Host.Ssh == null)?.Route is { } policy)
            Line($" Accept EULAs {(policy.AcceptEula ? "YES" : "no")}   Manual updates: {policy.InteractiveAction}", ConsoleColor.Yellow);
        if (AutoUninstallRda)
            Line(" Uninstall paired RDA after successful jobs on Kerberos-managed hosts.", ConsoleColor.Yellow);
        if (Restore != RestorePolicy.Off)
            Line(Restore == RestorePolicy.Required ? " Require new restore point. Servers blocked." :
                " Try restore point. Continue if unavailable.", ConsoleColor.Yellow);
        if (cycle?.Limit == 1)
            Line(" One install pass. Report new offers only.", ConsoleColor.Yellow);
        else if (cycle != null)
            Line(Sequence != null || FromQueue ? $" Auto hosts only: up to {cycle.Limit} passes." :
                $" Install ALL new offers. Max {cycle.Limit} passes/host.", ConsoleColor.Yellow);
        else if (partialSelection)
            Line(" Selected updates only. No new offers.", ConsoleColor.Yellow);
        if (Restart)
        {
            Line(PendingOnly ? " Pending reboots only. No updates installed."
                : AlwaysRestart ? " Always restart after successful install."
                : " Restart only when required by the host.", ConsoleColor.Yellow);
            Line(Sequence == null && !PendingOnly && Saved == null && !OrderedRestarts
                ? " Reboot as ready, one at a time. 60s delay."
                : " One host at a time. 60s restart countdown.", ConsoleColor.Yellow);
            Line(options.ContinueOnRestartFailure ? " Continue even after restart failures."
                : $" Abort at {options.RestartFailureThreshold} failed restart{(options.RestartFailureThreshold == 1 ? "" : "s")}.",
                options.ContinueOnRestartFailure || options.RestartFailureThreshold > 1 ? ConsoleColor.Red : ConsoleColor.Yellow);
            Line(choices.Any(c => c.Restart && c.Row.Host.Local) ? " THIS PC MAY RESTART LAST. Save your work."
                : PendingOnly ? " Verify health and rescan after each reboot." : " May reboot repeatedly to finish selection.", ConsoleColor.Yellow);
            if (localResume)
            {
                Line(" Local continuation creates a one-time", ConsoleColor.Yellow);
                Line(" elevated task. Sign back in as this admin", ConsoleColor.Yellow);
                Line(" within 24h to resume local updates.", ConsoleColor.Yellow);
            }
        }
        else Line(forceOnce ? " Selection only. No automatic restart." :
            " Install and rescan. No restart requested.", ConsoleColor.Cyan);
        var lines = new List<(string Text, ConsoleColor Color)>();
        void AddLine(string text, ConsoleColor color)
        {
            for (int i = 0; i < text.Length; i += w)
                lines.Add((text[i..Math.Min(text.Length, i + w)], color));
        }
        foreach (var reason in exclusions) AddLine(reason, ConsoleColor.Yellow);
        foreach (var choice in choices)
        {
            string packages = choice.NeedsScan ? "Automatic: fresh scan, all pending" :
                (Sequence == null ? "" : "Exact: ") + $"{choice.Patches.Length} update(s)";
            AddLine($" {choice.Row.Host.Label}{(choice.Row.Host.IsDc ? "  AD DC" : "")}   {packages}" +
                (FromQueue || Saved != null ? (choice.Restart ? "   Reboot allowed" : "   No reboot") : "") +
                (choice.Cycle == null ? "" : $"   {choice.Cycle.Label}") +
                (Saved == null ? "" : $"   Saved stage: {choice.Row.State}"), ConsoleColor.White);
            if (choice.Row.Host.Baseline is { Ready: false } check)
                AddLine($"   Warning: {check.Summary} at assessment. Review before proceeding.", ConsoleColor.Yellow);
            AddLine(choice.Row.Host.Ssh != null ? "   SSH | Host repositories | APT holds respected" :
                $"   Source: {choice.Route.Source}   Proxy: {choice.Route.Proxy ?? "system"}", ConsoleColor.Cyan);
            foreach (var p in choice.Patches)
            {
                var label = p.Label(choice.Route);
                AddLine($"   {(label == "" ? "" : label + "  ")}{p.Kb}  {p.Title}", label == "" ? ConsoleColor.Gray : ConsoleColor.Yellow);
                if (choice.Row.Host.Ssh == null) AddLine($"   {p.Identity!.Id:D}  rev {p.Identity.Revision}", ConsoleColor.DarkGray);
            }
        }
        int capacity = h - y - 2;
        scroll = Math.Min(scroll, Math.Max(0, lines.Count - capacity));
        foreach (var line in lines.Skip(scroll).Take(capacity)) Line(line.Text, line.Color);
        while (y < h - 2) Line("");
        Line($" Up/Down Scroll   {Math.Min(lines.Count, scroll + capacity)}/{lines.Count}");
        Prompt.Band(y, choices.Count == 0 ? " No eligible hosts. Esc Back" :
            PendingLicenses is > 0 and var count ? $" [L] Accept licenses ({count})   [Esc] Cancel" :
            forceOnce && Restart ? " [Y] Force + restart   [Esc] Cancel" :
            forceOnce ? " [Y] Force install once   [Esc] Cancel" :
            Saved != null ? " [Y] Resume saved plan   [Esc] Keep for later" :
            PendingOnly ? " [Y] Reboot only   [Esc] Cancel" :
            Restart ? $" [Y] {RestartLabel(AlwaysRestart)}   [Esc] Cancel" : " [Y] Install   [Esc] Cancel");
    }
}
