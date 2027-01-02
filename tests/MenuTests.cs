using WuFu;
using WuFu.Native;

internal static class MenuTests
{
    internal static void Run(Options options, Action<bool, string> check)
    {
        FilterTests.Run(options, check);
        static ConsoleKeyInfo? Choose(CommanderMenu menu, int tabs, int down)
        {
            for (int i = 0; i < tabs; i++) menu.Input(new('\0', ConsoleKey.RightArrow, false, false, false));
            for (int i = 0; i < down; i++) menu.Input(new('\0', ConsoleKey.DownArrow, false, false, false));
            return menu.Input(new('\r', ConsoleKey.Enter, false, false, false));
        }
        check(Choose(new(options, MenuView.Tree), 0, 3)?.Key == ConsoleKey.U &&
            Choose(new(options, MenuView.Tree), 0, 5)?.Key == ConsoleKey.F3, "Hosts menu removal and F3 information");
        check(Choose(new(options, MenuView.Tree), 1, 1) is { Key: ConsoleKey.F5, Modifiers: 0 } &&
            Choose(new(options, MenuView.Updates), 0, 2) is { Key: ConsoleKey.F5, Modifiers: ConsoleModifiers.Shift },
            "Updates menu distinguishes F5 from Shift+F5");
        var plans = new CommanderMenu(options, MenuView.Tree);
        var rdaOptions = new Options();
        var rda = new CommanderMenu(rdaOptions, MenuView.Tree);
        foreach (var key in new[] { ConsoleKey.LeftArrow, ConsoleKey.End, ConsoleKey.UpArrow, ConsoleKey.UpArrow,
            ConsoleKey.UpArrow, ConsoleKey.RightArrow, ConsoleKey.End, ConsoleKey.Enter, ConsoleKey.Escape,
            ConsoleKey.RightArrow, ConsoleKey.DownArrow, ConsoleKey.Enter, ConsoleKey.LeftArrow, ConsoleKey.F9 })
            rda.Input(new('\0', key, false, false, false));
        check(rda.Closed && rdaOptions.DeployMissing && rdaOptions.NoUpgrade, "RDA submenu opens and restores parent selection");
        var credentials = new CommanderMenu(options, MenuView.Tree);
        foreach (var key in new[] { ConsoleKey.LeftArrow, ConsoleKey.End, ConsoleKey.UpArrow, ConsoleKey.Enter })
            credentials.Input(new('\0', key, false, false, false));
        check(credentials.OpenCredentials && credentials.Closed && !credentials.Save, "F9 Options opens credential manager");
        check(Choose(new(options, MenuView.Host), 0, 7)?.Key == ConsoleKey.Delete,
            "Manage host separates forgetting the local pin from uninstall");
        foreach (var view in new[] { MenuView.Tree, MenuView.Updates, MenuView.Host })
        {
            foreach (bool idle in new[] { true, false })
            {
                var mailOptions = new Options();
                var controller = new CommanderMenu(options, view, idle);
                if (view == MenuView.Updates) controller.Input(new('\0', ConsoleKey.LeftArrow, false, false, false));
                controller.Input(new('\0', ConsoleKey.LeftArrow, false, false, false));
                Choose(controller, 0, 4);
                check(controller.OpenController == idle && controller.Closed == idle,
                    $"Controller options from {view} respects busy state (idle={idle})");
                var menu = new CommanderMenu(mailOptions, view, idle);
                if (view == MenuView.Updates) menu.Input(new('\0', ConsoleKey.LeftArrow, false, false, false));
                foreach (var key in new[] { ConsoleKey.LeftArrow, ConsoleKey.End, ConsoleKey.UpArrow, ConsoleKey.UpArrow,
                    ConsoleKey.RightArrow, ConsoleKey.End, ConsoleKey.Enter, ConsoleKey.F9 })
                    menu.Input(new('\0', key, false, false, false));
                check(menu.Closed && mailOptions.Mail.Html == !idle && !menu.Save,
                    $"Email submenu from {view} respects busy state and F9 dismissal (idle={idle})");
            }
        }
        var create = new CommanderMenu(options, MenuView.Tree);
        var load = new CommanderMenu(options, MenuView.Updates);
        Choose(create, 2, 1);
        Choose(load, 1, 2);
        check(create.Plan == PlanCommand.Clear && load.Plan == PlanCommand.Load,
            "draft reset and plan loader in tree and update review");
        Choose(plans, 2, 3);
        var discard = new CommanderMenu(options, MenuView.Tree);
        Choose(discard, 2, 4);
        var active = new CommanderMenu(options, MenuView.Tree, false);
        Choose(active, 2, 4);
        check(plans.Plan == PlanCommand.Resume && discard.Plan == PlanCommand.Discard &&
            !active.Closed, "Plans menu blocks discard while a batch is active");
        var draftMenu = new CommanderMenu(options, MenuView.Tree, false);
        Choose(draftMenu, 2, 7);
        check(draftMenu.Plan == PlanCommand.HoldHosts, "active jobs allow adding to HOLD");
        var liveMenu = new CommanderMenu(options, MenuView.Updates, false);
        check(Choose(liveMenu, 1, 0)?.Key == ConsoleKey.F7 && liveMenu.Plan == PlanCommand.Queue &&
            PlanQueue.Shortcut(new('\0', ConsoleKey.F8, false, false, false)) == PlanCommand.Pause &&
            PlanQueue.Shortcut(new('\0', ConsoleKey.F7, false, false, false)) == PlanCommand.Queue,
            "F7 opens the queue and F8 pauses or resumes workers");
        check(PlanQueue.Shortcut(new('\0', ConsoleKey.F7, true, false, false)) == PlanCommand.None &&
            PlanQueue.Shortcut(new('\0', ConsoleKey.F8, false, false, true)) == PlanCommand.None &&
            PlanQueue.Shortcut(new('\0', ConsoleKey.F10, false, false, false)) == PlanCommand.None &&
            PlanQueue.Shortcut(new('\0', ConsoleKey.F11, false, false, false)) == PlanCommand.None &&
            PlanQueue.Shortcut(new('\0', ConsoleKey.F9, false, false, false)) == PlanCommand.None,
            "queue shortcuts ignore modifiers and leave F9, F10 and F11 alone");
        check(Choose(new(options, MenuView.Tree, false), 0, 1)?.Key == ConsoleKey.A &&
            Choose(new(options, MenuView.Tree, false), 1, 0)?.Key == ConsoleKey.S &&
            Choose(new(options, MenuView.Tree, false), 1, 1)?.Key == ConsoleKey.F5 &&
            Choose(new(options, MenuView.Tree, false), 0, 2)?.Key == ConsoleKey.P,
            "F9 accepts independent host jobs during active work");

        check(Options.SaveShortcut(new('\0', ConsoleKey.F9, true, false, false)) &&
            !Options.SaveShortcut(new('\0', ConsoleKey.F9, false, false, false)) &&
            !Options.SaveShortcut(new('\0', ConsoleKey.F9, true, true, false)), "only Shift+F9 shortcuts config save");
        check(new MenuOrigin(5, 6).Child(100, 30) == new MenuOrigin(9, 7) &&
            new MenuOrigin(30, 20).Child(40, 10) == new MenuOrigin(8, 7), "submenu offsets stay inside console");
        CredentialInfo[] accounts = [new("host", CredentialKind.Windows, "domain-user", 0),
            new("mail", CredentialKind.Smtp, "sender", 0), new("ssh", CredentialKind.SshPassword, "user", 0)];
        check(CredentialManager.Choices(accounts, CredentialKind.Windows) is [{ Name: "host" }] &&
            CredentialManager.Choices(accounts, CredentialKind.Smtp) is [{ Name: "mail" }] &&
            CredentialManager.Choices([], CredentialKind.Smtp).Length == 0, "picker separates SMTP and Windows accounts");
        var hosts = new[] { new Target("a.invalid", "a.invalid", false, []),
            new Target("b.invalid", "b.invalid", false, []), options.Targets.Single() };
        var review = new ReviewSelection(hosts);
        var info = new UpdateInfo(new(), "WU", "-", "-", "-", false);
        for (int i = 0; i < hosts.Length; i++)
        {
            Patch patch = new("Package", "KB", "-", false, new(Guid.NewGuid(), i));
            review.Update(new Row(hosts[i], Result: new([patch], false, Info: info), Done: true));
            review.Toggle(i);
        }
        var draft = InstallPlan.MarkedHosts(review, true);
        var available = new CommanderMenu(options, MenuView.Tree).Available();
        check(available.All(i => i.Key is not (ConsoleKey.H or ConsoleKey.Q or ConsoleKey.I or ConsoleKey.M)) &&
            available.Any(i => i.Key == ConsoleKey.F4) && available.Any(i => i.Key == ConsoleKey.B) &&
            available.Any(i => i.Key == ConsoleKey.F3), "F3/F4 replace H/M, B remains and retired installation keys are absent");
        var empty = new ReviewSelection(hosts);
        var parked = new PlanQueue(InstallPlan.EmptyDraft(), null);
        var library = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "plans.dat");
        CommanderMenu Open(ReviewSelection selection, UpdateReview? detail = null, Row[]? activeRows = null,
            bool paused = false, int focus = 0, bool deferred = false)
        {
            activeRows ??= [];
            var status = new QueueStatus(0, 4, activeRows.Length, parked.HostCount, 0, 0, 0, paused, deferred);
            var context = CommandContext.DashboardView(options, selection, focus, detail, parked, status, activeRows,
                deferred ? "Restore saved work first." : null, false, null, null, library);
            return new(options, detail == null ? MenuView.Tree : MenuView.Updates, activeRows.Length == 0, context);
        }
        bool Offers(CommanderMenu menu, ConsoleKey key, bool shift = false) =>
            menu.Available().Any(item => item.Key == key && item.Shift == shift);
        var blank = Open(empty);
        var pairedLinux = new Target("paired.invalid", "192.0.2.1", false, []) { Ssh = new(), LinuxEnrolled = true };
        var directLinux = new Target("direct.invalid", "192.0.2.2", false, []) { Ssh = new() };
        var logTree = new ReviewSelection([pairedLinux, directLinux]);
        var aptHost = directLinux with { Linux = new("Debian", "6.1", "x86_64", TimeSpan.Zero, "apt-get", "Root") };
        var aptTree = new ReviewSelection([aptHost]);
        check(Open(aptTree).Available().Single(i => i.AptHost != null).AptHost == aptHost &&
            Open(aptTree, new UpdateReview(new Row(aptHost, Result: new([], false)))).Available().Any(i => i.AptHost == aptHost) &&
            !Open(aptTree, activeRows: [Row.Queued(aptHost)]).Available().Any(i => i.AptHost != null) &&
            !Open(logTree).Available().Any(i => i.AptHost != null),
            "F2 offers a focused dpkg check from the idle APT tree and update review only");
        var linuxA = pairedLinux with { Credential = "ssh", Custom = true };
        var linuxB = directLinux with { Credential = "ssh", Custom = true };
        var linuxTree = new ReviewSelection([linuxA, linuxB]);
        check(!Offers(Open(linuxTree), ConsoleKey.U) && Offers(Open(linuxTree, focus: 1), ConsoleKey.U) &&
            !Offers(Open(linuxTree, focus: 1), ConsoleKey.X), "U falls back to one host, never an unmarked group or X");
        linuxTree.Toggle(0);
        var batch = Open(linuxTree).Available().Single(i => i.Key == ConsoleKey.U);
        check(batch.Label.Contains("2 hosts") && !batch.Label.Contains(linuxA.Name) &&
            Open(linuxTree, activeRows: [Row.Queued(linuxA)]).Available().Single(i => i.Key == ConsoleKey.U).Label.Contains(linuxB.Name),
            "U from a marked group targets the eligible hosts and excludes a busy host");
        check(!Offers(Open(linuxTree, deferred: true), ConsoleKey.U) &&
            !Offers(Open(linuxTree, activeRows: [Row.Queued(linuxA), Row.Queued(linuxB)]), ConsoleKey.U) &&
            Open(linuxTree, new UpdateReview(new Row(linuxA, Result: new([], false))), focus: 1)
                .Available().Single(i => i.Key == ConsoleKey.U).Label.Contains(linuxA.Name),
            "U respects deferred queues, busy hosts and the single host in package review");
        var selected = RdaRemoval.Candidates([linuxA, linuxB, linuxB with { Name = "alias" },
            hosts[0] with { AgentOnly = true }, hosts[2], directLinux with { Address = "192.0.2.3" }], parked, [], false, out var reason);
        check(reason == null && selected.SequenceEqual([linuxA, linuxB]) &&
            Dashboard.TaskLabel(Dashboard.TreeAction.Uninstall, null, 0) == "RDA Uninstall",
            "uninstall queues once per address, excluding local, agent-only Windows and missing SSH credentials");
        var liveLog = Open(logTree, activeRows: [new Row(pairedLinux)], focus: logTree.Entries.FindIndex(e => e.Members[0] == pairedLinux));
        check(liveLog.Available().Single(i => i.LogHost != null).LogHost == pairedLinux &&
            Open(logTree, new UpdateReview(new Row(pairedLinux, Result: new([], false)))).Available().Any(i => i.LogHost == pairedLinux) &&
            !Open(new ReviewSelection([directLinux])).Available().Any(i => i.LogHost != null),
            "F2 log follows the highlighted paired host in tree and review, including during work, and hides for direct SSH");
        check(Offers(blank, ConsoleKey.S) && Offers(blank, ConsoleKey.P) && !Offers(blank, ConsoleKey.I) &&
            Offers(blank, ConsoleKey.F5) && !Offers(blank, ConsoleKey.Spacebar) && Offers(blank, ConsoleKey.F7) &&
            !blank.Available().Any(i => i.Plan is PlanCommand.Load or PlanCommand.Clear or PlanCommand.Resume),
            "F2 offers actions on the cursor target without enabling absent plans");
        var noFocus = Open(empty, focus: -1);
        check(noFocus.Disabled(new("Assessment", ConsoleKey.A))?.Contains("Mark") == true &&
            Choose(noFocus, 0, 1) == null && !noFocus.Closed, "F9 explains disabled commands and blocks Enter without focus");
        var focusHost = empty.Entries[1];
        empty.Update(draft.Choices[1].Row);
        check(empty.ScanTargets(focusHost).Single() == hosts[1] && empty.DeploymentTargets(focusHost).Single() == hosts[1] &&
            InstallPlan.QueueSelection(empty, null, new(), false, true, focusHost)!.Choices.Single().Row.Host == hosts[1] &&
            InstallPlan.QueueSelection(empty, null, new(), true, false, focusHost)!.Choices.Single().Row.Host == hosts[1] &&
            empty.Count == 0, "cursor target scopes assessment, deployment and both queue modes without marking");
        empty.Toggle(0);
        check(empty.ScanTargets(focusHost).Single() == hosts[0], "visible marks override the cursor target");
        var freshMenu = Open(empty);
        check(blank.Available().Any(i => i.Selection == SelectionCommand.Save) &&
            freshMenu.Available().Single(i => i.Selection == SelectionCommand.Save).Label == "Save selection...",
            "F2 saves the cursor target or marked computers");
        var storage = new SelectionStore(SelectionStore.PathFor(library));
        try
        {
            storage.Save("Pilot", empty);
            check(Open(new ReviewSelection(hosts)).Available().Single(i => i.Selection == SelectionCommand.Load)
                    .Label == "Load selection..." &&
                Open(review, new UpdateReview(draft.Choices[0].Row)).Available().All(i => i.Selection == SelectionCommand.None),
                "F2 can load into an unmarked tree and keeps host selection actions out of update review");
            storage.Delete(storage.Read().Single());
            check(Open(empty).Available().All(i => i.Selection != SelectionCommand.Load),
                "deleting the last saved selection hides the load action");
        }
        finally
        {
            File.Delete(SelectionStore.PathFor(library));
            Directory.Delete(Path.GetDirectoryName(library)!);
        }
        check(freshMenu.Available().All(i => !i.Reports && i.Key is not (ConsoleKey.D1 or ConsoleKey.D2 or
            ConsoleKey.Add or ConsoleKey.Subtract or ConsoleKey.Multiply or ConsoleKey.Spacebar or
            ConsoleKey.F10 or ConsoleKey.F9) && !i.Plan.Exact()), "F2 omits selection, reports, settings, quit and unscanned revisions");
        check(Offers(freshMenu, ConsoleKey.S) && Offers(freshMenu, ConsoleKey.P) && !Offers(freshMenu, ConsoleKey.I) &&
            Offers(freshMenu, ConsoleKey.F5, true) && Offers(freshMenu, ConsoleKey.F6),
            "fresh scan jobs available before a successful scan");
        var busyMenu = Open(empty, activeRows: [Row.Queued(hosts[0])]);
        check(!Offers(busyMenu, ConsoleKey.S) && !Offers(busyMenu, ConsoleKey.F6) && !Offers(busyMenu, ConsoleKey.F4) &&
            !Offers(busyMenu, ConsoleKey.F9) && Offers(busyMenu, ConsoleKey.F8), "busy host filters F2 and locks options");
        var otherMenu = Open(empty, activeRows: [Row.Queued(hosts[1])], paused: true);
        check(Offers(otherMenu, ConsoleKey.S) && Offers(otherMenu, ConsoleKey.F5) &&
            otherMenu.Available().Any(i => i.Key == ConsoleKey.F8 && i.Label.Contains("Resume")),
            "independent work is available while another host waits and paused state says Resume");
        check(Offers(Open(empty, focus: 2), ConsoleKey.U) &&
            !Offers(Open(new ReviewSelection(hosts), focus: 2), ConsoleKey.U) && !Offers(Open(empty, focus: 2), ConsoleKey.F4) &&
            !Offers(new CommanderMenu(options, MenuView.Host, context: CommandContext.Host(hosts[0])), ConsoleKey.K),
            "U follows remote marks even on a local cursor, while local management remains blocked");
        var restoreMenu = Open(empty, deferred: true);
        check(!Offers(restoreMenu, ConsoleKey.F8) && !Offers(restoreMenu, ConsoleKey.F6) &&
            restoreMenu.Available().Any(i => i.Plan == PlanCommand.Queue && i.Label.Contains("Restore")),
            "deferred queue offers restore before dispatch");
        var doneRow = draft.Choices[0].Row;
        empty.Update(doneRow);
        foreach (var menu in new[] { Open(empty), Open(empty, new UpdateReview(doneRow)) })
        {
            var additions = menu.Available().Where(i => i.Plan.IsAddition()).ToArray();
            check(additions.Select(i => (i.Plan, i.Shift)).Distinct().Count() == 8 &&
                additions.Count(i => i.Hint != "") == 4, "F2 offers fresh and exact JOB/HOLD scopes with both reboot choices");
        }
        var exactGroup = InstallPlan.QueueSelection(review, null, options.Route, true, true)!.AsJob().WithPolicies(options);
        var freshGroup = InstallPlan.QueueSelection(review, null, options.Route, false, false)!.AsJob().WithPolicies(options);
        check(exactGroup.Choices.Count == 3 && exactGroup.Choices.All(c => c.Route.Exact && c.Restart && !c.NeedsScan) &&
            exactGroup.Choices.SelectMany(c => c.Ids).SequenceEqual(draft.Choices.SelectMany(c => c.Ids)) &&
            freshGroup.Choices.Count == 3 && freshGroup.Choices.All(c => c.NeedsScan && c.Patches.Length == 0),
            "tree can queue all exact revisions across hosts or schedule fresh scans");
        check(Offers(Open(empty), ConsoleKey.F3) && !Offers(Open(empty), ConsoleKey.B) &&
            !Offers(Open(empty, new UpdateReview(doneRow)), ConsoleKey.F), "normal scan enables install only");
        var needsBoot = doneRow with { Result = doneRow.Result! with { RebootRequired = true } };
        check(Offers(Open(empty, new UpdateReview(needsBoot)), ConsoleKey.B) &&
            !Open(empty, new UpdateReview(needsBoot)).Available().Any(i => i.Plan == PlanCommand.AddUpdates), "pending reboot disables install in review");
        var guarded = doneRow with { Result = doneRow.Result! with {
            Updates = [doneRow.Result.Updates[0] with { Reoffered = true }] } };
        var guardedMenu = Open(empty, new UpdateReview(guarded));
        check(Offers(guardedMenu, ConsoleKey.R) && Offers(guardedMenu, ConsoleKey.F3) &&
            !guardedMenu.Available().Any(i => i.Plan == PlanCommand.AddUpdates), "held revision offers release without scheduling an install");
        var manualRow = doneRow with { Result = doneRow.Result! with {
            Updates = [doneRow.Result.Updates[0] with { MayPrompt = true }] } };
        check(Offers(Open(empty, new UpdateReview(manualRow)), ConsoleKey.F, true),
            "F2 offers Shift+F for a MANUAL revision");
        parked.Append(InstallPlan.Ordered("Queue", [options.Targets.Single()], options.Route, false));
        var editor = new PlanQueue(null, null, () => [], jobs: [], pool: new(options));
        var emptyHold = new PlanQueue(InstallPlan.EmptyDraft(), null);
        check(editor.ActionsFor(emptyHold, emptyHold, [], options, empty, true).Any(a => a.Key == ConsoleKey.Insert) &&
            emptyHold.Candidates(options, [Row.Queued(hosts[2])]).Length == 0, "Insert offers idle hosts in the empty queue");
        emptyHold.AddToHold(hosts[2], options, []);
        check(emptyHold.Snapshot().Hosts is [{ Restart: false, Updates: null }] &&
            emptyHold.Candidates(options, []).Length == 0, "Insert adds once to HOLD without reboot or exact packages");
        var choices = editor.ActionsFor(parked, parked, [], options, empty, true);
        emptyHold.Toggle(ConsoleKey.Spacebar);
        var fallbackActions = editor.ActionsFor(emptyHold, emptyHold, [], options, empty, true);
        check(fallbackActions.Any(a => a.Plan == PlanCommand.StartMarkedHold && a.Label.Contains("highlighted")) &&
            fallbackActions.Any(a => a.Key == ConsoleKey.S && a.Label.Contains("highlighted")) &&
            emptyHold.SaveScope(options, empty, true).Hosts.Length == 1 && emptyHold.Included().Length == 0,
            "F7 saves or starts the cursor target without changing empty HOLD marks");
        check(choices.Any(i => i.Plan == PlanCommand.StartMarkedHold && i.Hint == "" && i.Label.Contains("marked")) &&
            choices.Any(i => i.Plan == PlanCommand.StartAllHold && i.Hint == "" && i.Label.Contains("all")) &&
            choices.Any(i => i.Key == ConsoleKey.F3) && choices.All(i => i.Key is not (ConsoleKey.G or ConsoleKey.I)),
            "F2 starts all or marked HOLD hosts without G or Shift+G shortcuts");
        check(choices.Any(i => i.Key == ConsoleKey.F2 && i.Hint == "[OFF]") &&
            choices.Any(i => i.Key == ConsoleKey.R) &&
            choices.All(i => i.Key is not (ConsoleKey.Add or ConsoleKey.Subtract or ConsoleKey.Insert or
                ConsoleKey.Spacebar or ConsoleKey.Multiply)) && !parked.RemoveCompleted,
            "opening F2 previews cleanup and available HOLD actions without changing settings");
        var liveActions = editor.ActionsFor(parked, parked, [Row.Queued(hosts[0])], options, empty, true);
        check(liveActions.All(i => i.Plan is not (PlanCommand.StartAllHold or PlanCommand.StartMarkedHold)) && liveActions.Any(i => i.Key == ConsoleKey.Tab),
            "F2 can promote one HOLD host during other work and hides idle-only commands");
        var add = new CommanderMenu(options, MenuView.Updates);
        var exact = new CommanderMenu(options, MenuView.Tree);
        check(Choose(add, 1, 5) is { Key: ConsoleKey.F5, Modifiers: 0 } && add.Plan == PlanCommand.AddUpdates &&
            Choose(exact, 2, 6) is { Key: ConsoleKey.F5, Modifiers: ConsoleModifiers.Shift } && exact.Plan == PlanCommand.AddHosts,
            "Plans offers F5 JOB and Shift+F5 JOB with reboot");
        check(Choose(new(options, MenuView.Tree, false), 2, 7) is { Key: ConsoleKey.F6, Modifiers: 0 } &&
            Choose(new(options, MenuView.Updates), 1, 8) is { Key: ConsoleKey.F6, Modifiers: ConsoleModifiers.Shift } &&
            Choose(new(options, MenuView.Tree, false), 2, 9)?.Key == ConsoleKey.F8,
            "F6 and Shift+F6 HOLD choices and pause are available alongside active jobs");
        var heldQueue = new PlanQueue(InstallPlan.EmptyDraft(), null);
        heldQueue.Append(InstallPlan.Ordered("Queue", [hosts[1]], options.Route, false));
        heldQueue.Prepend(draft.Choices[0]);
        check(heldQueue.Held.Select(c => c.Row.Host).SequenceEqual(hosts.Take(2)) &&
            heldQueue.Held[0].Restart && !heldQueue.Held[1].Restart,
            "JOB to HOLD inserts first and retains the exact selection and reboot permission");
        bool conversionBlocked = false;
        try { heldQueue.Append(InstallPlan.Ordered("Queue", [hosts[0]], options.Route, true)); }
        catch (InvalidDataException) { conversionBlocked = true; }
        check(conversionBlocked && heldQueue.Held[0].Ids.SequenceEqual(draft.Choices[0].Ids),
            "explicit HOLD revisions never turn into a host-only job");
        var releaseOne = heldQueue.Prepare(review, hosts, single: true);
        check(releaseOne.Plan.WithPolicies(options).Choices is [{ NeedsScan: false, Route.Exact: true, Restart: true }] &&
            releaseOne.Immediate && heldQueue.HostCount == 2, "Tab submits immediately and consumes HOLD only on success");
        heldQueue.Submitted(releaseOne);
        heldQueue.ToggleRestart();
        var promote = heldQueue.Prepare(review, hosts, all: true);
        check(!promote.Immediate && promote.Plan.Choices is [{ NeedsScan: true, Restart: true }] && promote.Plan.Restart,
            "R changes permission and Start promotes remaining automatic HOLD hosts");
        heldQueue.Submitted(promote);
        check(heldQueue.HostCount == 0, "confirmed JOB promotion removes the selected HOLD rows");
        var staged = new PlanQueue(InstallPlan.EmptyDraft(), null);
        var a = draft.Choices[0].Patches.Single();
        var b = a with { Title = "Second", Identity = new(Guid.NewGuid(), 2), NeedsEula = true };
        var row = new Row(hosts[0], Result: new([a, b], false, Info: info), Done: true);
        var selection = new ReviewSelection(hosts);
        selection.Update(row);
        selection.Toggle(0);
        var detail = new UpdateReview(row);
        check(InstallPlan.QueueSelection(review, detail, options.Route, false, true)!.Choices is [{ NeedsScan: true, Restart: true }] &&
            InstallPlan.QueueSelection(review, detail, options.Route, true, false)!.Choices.Single().Ids.SequenceEqual([a.Identity!]),
            "review can queue a fresh scan for just this host or pin just the highlighted update");
        check(Choose(new(options, MenuView.Updates), 0, 5) is { Key: ConsoleKey.F, Modifiers: 0 } &&
            Choose(new(options, MenuView.Updates, false), 0, 6) is { Key: ConsoleKey.F, Modifiers: ConsoleModifiers.Shift },
            "F9 Updates distinguishes force and force with restart during other work");
        var onceOptions = new Options();
        onceOptions.Edit("interactive_updates", ""); // abort
        onceOptions.Edit("auto_rescan", "");
        var onceReview = new UpdateReview(row);
        check(onceReview.Input(ConsoleKey.F, true) == null, "F ignores ordinary updates");
        onceReview.Input(ConsoleKey.Spacebar, true);
        check(onceReview.Input(ConsoleKey.F, true) == null, "an unmarked manual update cannot override ordinary marks");
        onceReview.Input(ConsoleKey.Home, true);
        onceReview.Input(ConsoleKey.Enter, true);
        onceReview.Input(ConsoleKey.DownArrow, true);
        var once = onceReview.Input(ConsoleKey.F, true, policy: onceOptions.Route)!.WithPolicies(onceOptions);
        check(!once.Restart && once.Choices.Single().Ids.SequenceEqual([b.Identity!]) &&
            once.Choices[0].Route is { ForceInteractive: true, AbortInteractive: false, AcceptEula: false } &&
            !once.Input(ConsoleKey.Y) && !once.Closed && !once.Input(ConsoleKey.L) && once.Choices[0].Route.AcceptEula &&
            !once.Input(ConsoleKey.Escape) && !once.Input(ConsoleKey.Y),
            "F overrides abort only for the highlighted revision, requires separate license permission and supports cancellation");
        var next = onceReview.SelectionForQueue(highlighted: true)!.WithPolicies(onceOptions);
        check(next.Choices.Single().Ids.SequenceEqual([b.Identity!]) && next.Choices[0].Route == onceOptions.Route &&
            onceOptions.Route is { AbortInteractive: true, ForceInteractive: false, AcceptEula: false } &&
            onceReview.SelectionForQueue() == null &&
            onceReview.Input(ConsoleKey.F, true)!.Choices.Single().Route.AcceptEula == false,
            "cancelled override leaves the normal selection, draft marks, license and global policy unchanged");
        var driver = a with { Title = "Driver", Identity = new(Guid.NewGuid(), 1), MayPrompt = true };
        var third = driver with { Title = "Third", Identity = new(Guid.NewGuid(), 3), NeedsEula = true };
        var multiple = new UpdateReview(row with { Result = row.Result! with { Updates = [driver, third, a] } });
        multiple.Input(ConsoleKey.Spacebar, true);
        multiple.Input(ConsoleKey.Spacebar, true);
        var selectedForce = multiple.Input(ConsoleKey.F, true, true, onceOptions.Route)!.WithPolicies(onceOptions);
        check(selectedForce.Restart && !selectedForce.AlwaysRestart && selectedForce.Choices.Single() is
            { Restart: true, Cycle: null, Route: { ForceInteractive: true, AbortInteractive: false } } &&
            selectedForce.Choices[0].Ids.SequenceEqual([driver.Identity!, third.Identity!]) &&
            !selectedForce.Input(ConsoleKey.Y) && !selectedForce.Input(ConsoleKey.L) &&
            selectedForce.Choices[0].Patches.All(p => p.Label(selectedForce.Choices[0].Route) == "FORCED") &&
            selectedForce.Input(ConsoleKey.Y), "Shift+F targets marked drivers only, checks later EULAs and defaults to restart if required");
        multiple.Input(ConsoleKey.Enter, true);
        var mixed = multiple.Input(ConsoleKey.F, true, policy: onceOptions.Route)!.WithPolicies(onceOptions);
        check(!mixed.Restart && mixed.Choices.Single().Cycle == null && mixed.Choices[0].Patches.SequenceEqual([driver, third, a]) &&
            !mixed.Input(ConsoleKey.L) && a.Label(mixed.Choices[0].Route) == "" && !mixed.Input(ConsoleKey.Escape) &&
            multiple.SelectionForQueue()!.Choices.Single().Patches.SequenceEqual([driver, third, a]) &&
            multiple.SelectionForQueue(highlighted: true)!.WithPolicies(onceOptions).Choices.Single().Route == onceOptions.Route,
            "mixed force selection preserves ordinary updates, global policy and marks after cancellation");
        onceOptions.Edit("restart_policy", "");
        var always = multiple.Input(ConsoleKey.F, true, true, onceOptions.Route)!.WithPolicies(onceOptions);
        check(always.AlwaysRestart && !always.Input(ConsoleKey.Y), "Shift+F respects always restart and cancellation resets consent");
        UpdateReview DriverReview(Patch patch, bool pending = false) => new(row with
        {
            Result = row.Result! with { Updates = [patch], RebootRequired = pending,
                Info = info with { Route = new UpdateRoute(Online: true, Proxy: "proxy.example:8080") } }
        });
        var forcedDriver = DriverReview(driver).Input(ConsoleKey.F, true, policy: onceOptions.Route)!.WithPolicies(onceOptions);
        check(DriverReview(driver).Input(ConsoleKey.F, true, true) is { Restart: true, Choices.Count: 1 },
            "Shift+F uses the highlighted driver without marks");
        check(forcedDriver.Choices.Single() is { Cycle: null, Restart: false,
            Route: { ForceInteractive: true, AcceptEula: false, Online: true, Proxy: "proxy.example:8080" } } &&
            forcedDriver.Input(ConsoleKey.Y), "F preserves scan source, never expands a one-update scan and never reboots");
        var both = DriverReview(driver with { NeedsEula = true }).Input(ConsoleKey.F, true)!.WithPolicies(onceOptions);
        check(!both.Input(ConsoleKey.L) && both.Input(ConsoleKey.Y) &&
            both.Choices.Single().Route is { ForceInteractive: true, AcceptEula: true } && !onceOptions.Route.AcceptEula,
            "one-off license and force approval reach only the requested driver");
        check(DriverReview(driver).Input(ConsoleKey.F, false) == null &&
            DriverReview(driver with { Reoffered = true }).Input(ConsoleKey.F, true) == null &&
            DriverReview(driver with { Interactive = true }).Input(ConsoleKey.F, true) == null &&
            DriverReview(driver, true).Input(ConsoleKey.F, true)!.Choices.Count == 0,
            "force respects availability, HOLD, known unsupported installers and pending restarts");
        check(detail.SelectionForQueue() == null && detail.SelectionForQueue(true, true)!.Choices.Single().Ids.Single() == a.Identity,
            "queue selection can fall back to the highlighted revision");
        detail.Input(ConsoleKey.Spacebar, true);
        staged.Append(detail.SelectionForQueue()!);
        staged.Append(detail.SelectionForQueue()!);
        check(staged.PackageCount == 1 && staged.Review(true).Choices.Single().Ids.Single() == a.Identity,
            "queue merges marked revisions without duplicates or the highlighted sibling");
        staged.Append(InstallPlan.MarkedHosts(selection, true));
        staged.ValidateScans(selection);
        staged.Navigate(ConsoleKey.DownArrow);
        check(staged.Move(1) && !staged.Move(1) &&
            staged.Review(false).Choices.Single().Ids.SequenceEqual([b.Identity!, a.Identity!]),
            "queue reorders updates within the host");
        var policy = new Options();
        policy.Edit("auto_rescan", "");
        policy.Edit("accept_eula", "");
        check(staged.Delete() && staged.Review(true).WithPolicies(policy).Choices.Single() is
            { Cycle: null, Route.AcceptEula: true, Patches: [{ Title: "Second" }] } &&
            row.Result!.Updates.Length == 2, "queue removal preserves original scan, disables expansion and freezes current consent");
        selection.Update(row with { Result = row.Result! with { } });
        bool staleScan = false;
        try { staged.ValidateScans(selection); } catch (InvalidDataException) { staleScan = true; }
        check(staleScan && staged.Delete() && staged.HostCount == 0, "fresh scan invalidates old draft and deleting last package removes host");
        staged.Append(InstallPlan.Single(draft.Choices[2].Row, draft.Choices[2].Patches, true));
        staged.Append(draft);
        staged.Navigate(ConsoleKey.LeftArrow);
        staged.Navigate(ConsoleKey.DownArrow);
        check(staged.Delete() && staged.Included().SequenceEqual([hosts[0], hosts[2]]),
            "tree additions keep controller last and folded host navigation skips its updates");
        var livePackages = new PlanQueue(draft, null, () => draft.Choices.Select(c => c.Row).ToArray());
        livePackages.Navigate(ConsoleKey.DownArrow);
        check(!livePackages.Move(1) && !livePackages.Delete() && livePackages.HostCount == 3, "live package rows are read only");
        var bulkDraft = new PlanQueue(draft, null);
        var plus = new ConsoleKeyInfo('+', ConsoleKey.Add, false, false, false);
        var minus = new ConsoleKeyInfo('-', ConsoleKey.Subtract, false, false, false);
        check(!bulkDraft.Toggle(ConsoleKey.Subtract) && bulkDraft.HandleOrderKey(minus) &&
            bulkDraft.Included().SequenceEqual([hosts[1], hosts[0], hosts[2]]) &&
            !bulkDraft.Toggle(ConsoleKey.Add) && bulkDraft.HandleOrderKey(plus) && bulkDraft.Included().SequenceEqual(hosts),
            "keypad minus moves down and plus moves up without changing draft membership");
        check(!bulkDraft.Toggle(ConsoleKey.Insert) && bulkDraft.Toggle(ConsoleKey.Spacebar) && bulkDraft.HandleOrderKey(plus) &&
            bulkDraft.Included().SequenceEqual([hosts[1], hosts[2]]) &&
            bulkDraft.Toggle(ConsoleKey.Multiply) && bulkDraft.Included().SequenceEqual([hosts[0]]) &&
            bulkDraft.HandleOrderKey(new('-', ConsoleKey.OemMinus, false, false, false)) &&
            bulkDraft.Toggle(ConsoleKey.Multiply) && bulkDraft.Included().SequenceEqual([hosts[1], hosts[2]]),
            "draft inclusion stays with the host across keypad and main keyboard moves");
        var star = new ConsoleKeyInfo('*', ConsoleKey.D8, true, false, false);
        check(SelectionKeys.Resolve(star) is { } invert && !bulkDraft.HandleOrderKey(star) &&
            bulkDraft.Toggle(invert) && bulkDraft.Included().SequenceEqual([hosts[0]]) &&
            bulkDraft.HandleOrderKey(new('+', ConsoleKey.OemPlus, true, false, false)) &&
            bulkDraft.Included().SequenceEqual([hosts[0]]) && !livePackages.Toggle(invert),
            "main * inverts only draft hosts and main + reorders without changing marks");
        check(SelectionKeys.Hint(79, "Open").Length <= 79 && SelectionKeys.Hint(96, "Toggle").Length < 96,
            "queue shortcuts fit compact and wide selection footers");
        var pausedView = new QueueStatus(2, 4, 5, 3, 1, 2, 0, true);
        var hint = SelectionKeys.Hint(79, "Toggle");
        var bar = CommandBar.ForDashboard(review, 0, null, pausedView, true, true, true);
        check(hint.Length <= 79 && !hint.Contains("F1") && hint.Contains("*Invert") &&
            bar.Keys(false)[7] == ("Resume", true) && bar.Keys(true)[4] == ("Job+R", true) &&
            bar.Keys(true)[8] == ("Save", true), "navigation and shifted command legends are separate");
        check(pausedView.Summary(79).Contains("Workers 2/4   JOB 5   HOLD 3   Waiting for reboot 2") &&
            new[] { 40, 60, 79, 119 }.All(w => pausedView.Summary(w).Length <= w),
            "queue summary fits narrow, standard and wide consoles");
        check(WorkflowHelp.Lines(HelpPage.Hosts, pausedView, false)[0].Contains("resumes JOB") &&
            WorkflowHelp.Lines(HelpPage.Updates, pausedView, false).Any(l => l.Contains("highlighted update")) &&
            WorkflowHelp.Lines(HelpPage.Queue, pausedView, true).Any(l => l.Contains("Always restart")),
            "F1 explains the active view, queue state and configured restart policy");
        var edit = new PlanQueue(draft, null);
        check(edit.Toggle(ConsoleKey.Spacebar) && edit.Toggle(ConsoleKey.Spacebar) && edit.Included().SequenceEqual([hosts[2]]) &&
            edit.Move(-1) == false && edit.Delete() && edit.Included().Length == 0 &&
            edit.Toggle(ConsoleKey.Spacebar) && edit.Included().SequenceEqual([hosts[1]]) &&
            edit.Review(false).Choices.Single().Ids.Single().Revision == 1,
            "draft Space advances, Delete clamps at end and preserves revision identity");
        check(edit.Delete() && edit.Delete() && !edit.Delete() && !edit.Toggle(ConsoleKey.Insert) &&
            !edit.Move(1) && draft.Choices.Count == 3 && review.Count == 3,
            "empty draft cannot dispatch or modify the original plan or tree marks");
        var queue = new PlanQueue(draft, null);
        check(queue.Move(1) && !queue.Move(1) &&
            queue.Review(true).Choices.Select(c => c.Ids.Single().Revision).SequenceEqual([1, 0, 2]) &&
            !queue.Review(false).Restart, "draft order preserves revisions and keeps the controller last");
        var folder = Directory.CreateTempSubdirectory("wu-fu-order-");
        try
        {
            var path = Path.Combine(folder.FullName, "queue.state");
            using (new PlanStore(path, draft, options.Port)) { }
            var saved = PlanStore.Read(path)!;
            bool invalid = false;
            try { PlanStore.Reorder(path, saved, [0, 2, 1]); }
            catch (InvalidDataException) { invalid = true; }
            PlanStore.Reorder(path, saved, [1, 0, 2]);
            var read = PlanStore.Read(path)!;
            check(invalid && read.Generation != saved.Generation && read.Hosts[0].Name == "b.invalid" &&
                read.Hosts[2].Local, "protected saved queue reorder rejects moving local host");
            bool stale = false;
            try { PlanStore.Reorder(path, saved, [0, 1, 2]); }
            catch (IOException) { stale = true; }
            check(stale, "stale queue edits cannot overwrite updated plan");
            var history = new RunArchive(folder.FullName);
            history.Begin(draft);
            var recovery = new PlanQueue(null, read, archive: history);
            check(recovery.HandleOrderKey(minus) && recovery.HandleOrderKey(plus) && !recovery.Toggle(ConsoleKey.Add),
                "recovery queue accepts keypad ordering only");
            check(recovery.Delete() && PlanStore.Read(path)!.Hosts.Length == 3 && !recovery.Toggle(ConsoleKey.Insert) &&
                !recovery.Toggle(ConsoleKey.Multiply),
                "recovery Delete is staged until save");
            recovery.Save(path);
            var remaining = PlanStore.Read(path)!;
            check(remaining.Hosts.Select(h => h.Name).SequenceEqual(["a.invalid", hosts[2].Name]) &&
                remaining.Hosts[0].Patches.Single().Identity == read.Hosts[1].Patches.Single().Identity &&
                history.Read(draft.RunId).Find(hosts[1]).Outcome == "Skipped",
                "saved queue deletion persists only the requested change and updates history");
            bool rejected = false;
            try { PlanStore.Reorder(path, remaining, [0]); }
            catch (InvalidDataException) { rejected = true; }
            check(rejected, "implicit removal during reorder is rejected");
            var clear = new PlanQueue(null, remaining, archive: history);
            clear.Delete();
            clear.Delete();
            clear.Save(path);
            check(PlanStore.Read(path) == null && history.Read(draft.RunId).Ended != null,
                "removing the final waiting hosts retires recovery and closes the report");
            using var running = new PlanStore(path, draft, options.Port);
            var pending = Row.Queued(hosts[0]);
            var busy = pending with { Waiting = false };
            bool raced = false;
            try { busy.RemoveWaiting(pending, running); }
            catch (InvalidOperationException) { raced = true; }
            check(raced && PlanStore.Read(path)!.Hosts.Length == 3, "a step that started during confirmation is protected");
            Row[] snapshot = [pending, Row.Queued(hosts[1]), Row.Queued(hosts[2])];
            var liveQueue = new PlanQueue(draft, null, () => snapshot,
                (i, expected) => snapshot[i] = snapshot[i].RemoveWaiting(expected, running));
            check(liveQueue.Delete(pending) && snapshot[0] is { Removed: true, Done: true, Failed: false } &&
                JobProgress.Describe(snapshot[0]).Label == "SKIP" && PlanStore.Read(path)!.Hosts.Length == 2,
                "live Delete retires a waiting host before the scheduler can claim it");
            foreach (var phase in new[] { PlanPhase.Installing, PlanPhase.Restarting, PlanPhase.Finished, PlanPhase.Failed })
            {
                running.Change(hosts[1].Name, h => h with { Phase = phase });
                bool refused = false;
                try { running.Remove(hosts[1].Name); }
                catch (InvalidOperationException) { refused = true; }
                check(refused && !new PlanQueue(null, PlanStore.Read(path)).Delete(), "protect queue phase " + phase);
            }
        }
        finally { folder.Delete(true); }
    }
}
