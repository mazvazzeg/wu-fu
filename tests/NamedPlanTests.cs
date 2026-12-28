using WuFu;
using WuFu.Native;

internal static class NamedPlanTests
{
    internal static async Task Run(Options options, Action<bool, string> check)
    {
        static bool Refused(Action action)
        {
            try { action(); return false; }
            catch (Exception e) when (e is IOException or InvalidDataException) { return true; }
        }

        Target[] hosts = new[] { "dc1", "web", "file", "dc2" }.Select(name =>
            new Target(name + ".invalid", name + ".invalid", false, [], "test-ref")).ToArray();
        options.Targets.AddRange(hosts);
        var folder = Directory.CreateTempSubdirectory("wu-fu-library-");
        try
        {
            string path = Path.Combine(folder.FullName, "plans.dat");
            string recovery = Path.Combine(folder.FullName, "plan.state");
            var first = NamedPlan.Create(" Patch Tuesday ", hosts);
            var second = NamedPlan.Create("Web only", [hosts[1]]);
            var one = PlanLibrary.Read(path).Change(path, first);
            one.Change(path, second);
            var library = PlanLibrary.Read(path);
            var loaded = library.Find("patch tuesday")!;
            var targets = loaded.Resolve(options.Targets.AsEnumerable().Reverse());
            check(library.Plans.Length == 2 && targets.SequenceEqual(hosts) && !File.Exists(recovery),
                "multiple named plans preserve order independently of inventory and recovery");
            check(Refused(() => one.Change(path, second)) &&
                Refused(() => loaded.Resolve(hosts.Take(3))) &&
                Refused(() => loaded.Resolve([hosts[0] with { Address = "other.invalid" }, .. hosts.Skip(1)])) &&
                Refused(() => loaded.Resolve([hosts[0] with { SkipReason = "disabled" }, .. hosts.Skip(1)])) &&
                Refused(() => NamedPlan.Create("Bad", [hosts[0], hosts[0]])) &&
                Refused(() => NamedPlan.Create("Bad", [options.Targets[0], hosts[0]])),
                "named plans reject stale edits, missing, changed, disabled, duplicate and misplaced local targets");
            var queue = new PlanQueue(targets, options.Route, loaded.Name);
            var held = new PlanQueue(InstallPlan.EmptyDraft(), null);
            held.Append(InstallPlan.Ordered("Queue", hosts, options.Route, false));
            held.ToggleRestart();
            var holdFile = Path.Combine(folder.FullName, "hold.dat");
            PlanLibrary.Read(holdFile).Change(holdFile, held.Snapshot() with { Name = "Recurring" });
            var recurring = PlanLibrary.Read(holdFile).Find("Recurring")!;
            var restored = new PlanQueue(recurring, options.Route, options.Targets);
            var jobs = restored.Prepare(new ReviewSelection(options.Targets), options.Targets, all: true).Plan.WithPolicies(options);
            check(!recurring.Prune && recurring.Hosts.All(h => h.Updates == null) && jobs.Sequence == recurring.Name &&
                jobs.Choices.All(c => c.NeedsScan) && jobs.Choices.Select(c => c.Restart).SequenceEqual([true, false, false, false]),
                "recurring HOLD save and load retains order and per-host reboot permission without freezing revisions");
            var editedState = Path.Combine(folder.FullName, "edited.state");
            using (var pending = new PlanStore(editedState, jobs, options.Port))
            {
                pending.SetRestart(hosts[2].Name, true, false);
                pending.SwapWaiting(hosts[1].Name, hosts[2].Name);
            }
            var afterEdit = PlanStore.Read(editedState)!.Review(options);
            check(afterEdit.Choices.Select(c => c.Row.Host).SequenceEqual([hosts[0], hosts[2], hosts[1], hosts[3]]) &&
                afterEdit.Choices.Select(c => c.Restart).SequenceEqual([true, true, false, false]),
                "recovery preserves edited wait order and reboot approval by host");
            var queuedScan = new Row(hosts[1], Result: new([new("New", "KB01", "-", false, new(Guid.NewGuid(), 1))],
                false, Info: new(options.Route, "WU", "-", "-", "-", false)), Done: true);
            check(jobs.SelectFresh(1, queuedScan) is { Restart: false } && jobs.SelectFresh(0, queuedScan with { Host = hosts[0] }) is { Restart: true },
                "a fresh scan does not broaden reboot permission to every host");
            var stalePlan = new PlanQueue(loaded, options.Route, hosts.Skip(1));
            check(Refused(() => stalePlan.Review(true)) && stalePlan.Delete() &&
                stalePlan.Review(true).Choices.Select(c => c.Row.Host).SequenceEqual(hosts.Skip(1)) &&
                Refused(() => loaded.Resolve(hosts.Skip(1))),
                "remove missing host from editor without weakening unattended inventory validation");
            var trimmed = new PlanQueue(targets, options.Route, loaded.Name);
            check(trimmed.Move(1) && trimmed.Delete() && trimmed.Review(true).Choices.Select(c => c.Row.Host)
                .SequenceEqual(hosts.Skip(1)) && PlanLibrary.Read(path).Find(loaded.Name)!.Hosts.Length == 4,
                "Delete follows the highlighted host after reordering without changing a named plan on disk");
            var run = queue.Review(true);
            using (var store = new PlanStore(recovery, run, options.Port))
            {
                check(store.Get(hosts[0].Name).Phase == PlanPhase.AwaitScan, "saved sequence waits for fresh scans");
                store.Change(hosts[0].Name, h => h with { Phase = PlanPhase.Finished });
            }
            var saved = PlanStore.Read(recovery)!;
            var resume = saved.Review(options);
            check(resume.Sequence == loaded.Name && resume.Restart && resume.Choices.Count == 3 &&
                resume.Choices[0].Row.Host == hosts[1] && resume.Choices.All(c => c.NeedsScan && !c.PendingOnly),
                "recovery retains serial order and only unfinished steps");
            options.Route = new(true);
            check(Refused(() => saved.Review(options)), "resume refuses changed source for fresh scans");
            options.Route = new();
            var info = new UpdateInfo(options.Route, "WU", "-", "-", "-", false);
            var row = new Row(hosts[0], Result: new([], false, Info: info), Done: true);
            check(run.SelectFresh(0, row) == null &&
                Refused(() => run.SelectFresh(0, row with { Result = row.Result! with { RebootRequired = true } })) &&
                Refused(() => run.SelectFresh(0, row with { Result = row.Result! with { Warning = "partial" } })),
                "named plan skips clean scans and blocks pending reboot or incomplete results");
            var patch = new Patch("Current", "KB", "-", false, new(Guid.NewGuid(), 3));
            var selected = run.SelectFresh(0, row with { Result = row.Result! with { Updates = [patch] } });
            check(selected!.Ids.Single() == patch.Identity && selected.Restart && !selected.NeedsScan &&
                queue.Review(false).Choices.All(c => c.NeedsScan && !c.Restart && c.Ids.Length == 0),
                "named plan freezes current revisions only for this run");
            var updated = library.Change(path, NamedPlan.Create("WEB ONLY", [hosts[2]]));
            updated.Change(path, updated.Find("Web only")!, delete: true);
            check(updated.Plans.Length == 2 && PlanLibrary.Read(path).Plans.Single().Name == first.Name &&
                PlanStore.Read(recovery)!.Generation == saved.Generation, "replace and delete named plans independently of recovery");

            var trace = new List<string>();
            int count = await Dashboard.RunOrdered(4, (i, reboot) =>
            {
                trace.Add($"{i}/{reboot}");
                return Task.FromResult(new Row(hosts[i], Done: reboot || i == 1, Failed: reboot && i == 2));
            }, default);
            check(count == 3 && trace.SequenceEqual(["0/False", "0/True", "1/False", "2/False", "2/True"]),
                "serial plan finishes reboot before next host, skips clean host, halts on failed verification");

            var mixed = new PlanQueue(InstallPlan.EmptyDraft(), null);
            mixed.Append(InstallPlan.Ordered("Queue", [hosts[0]], options.Route, true));
            mixed.Append(InstallPlan.Ordered("Queue", [hosts[0]], options.Route, true));
            var secondPatch = patch with { Identity = new(Guid.NewGuid(), 6), Title = "Second", NeedsEula = true };
            var thirdPatch = patch with { Identity = new(Guid.NewGuid(), 7), Title = "Removed" };
            var exactScan = new ScanResult([patch, secondPatch, thirdPatch], false,
                Info: info with { Route = new(true, "proxy.invalid:8080", AcceptEula: true) });
            var exact = InstallPlan.Single(new(hosts[1], Result: exactScan, Done: true), exactScan.Updates, true);
            mixed.Append(exact);
            check(mixed.HostCount == 2 && mixed.PackageCount == 3 &&
                Refused(() => mixed.Append(InstallPlan.Ordered("Queue", [hosts[1]], options.Route, true))) &&
                Refused(() => mixed.Append(InstallPlan.Single(row with { Result = exactScan }, [patch], true))),
                "one queue de-duplicates automatic hosts and refuses implicit mode changes");
            mixed.Navigate(ConsoleKey.DownArrow);
            check(mixed.Move(-1), "move exact host before automatic host");
            mixed.Navigate(ConsoleKey.DownArrow);
            check(mixed.Move(1), "move exact update within its host");
            mixed.Navigate(ConsoleKey.DownArrow);
            check(mixed.Delete(), "remove third update before saving");
            var prepared = mixed.Snapshot() with { Name = "Weekend" };
            var savedLibrary = PlanLibrary.Read(path).Change(path, prepared);
            var reopened = PlanLibrary.Read(path).Find("Weekend")!;
            check(PlanPicker.Lines(reopened, 79)[1].Contains("Updates 0/2+") &&
                PlanPicker.Lines(reopened, 79)[1].Contains("Never run"),
                "mixed draft shows exact packages plus unscanned hosts without inventing a total");
            var editor = new PlanQueue(reopened, options.Route, options.Targets);
            editor.ValidateScans(new ReviewSelection(options.Targets));
            options.Edit("auto_rescan", "");
            var preparedRun = editor.Review(true).WithPolicies(options);
            check(reopened.Kind == "Mixed" && reopened.Hosts[0].Name == hosts[1].Name &&
                preparedRun.Choices[0] is { NeedsScan: false, Cycle: null, Route: { Exact: true, Online: true,
                    Proxy: "proxy.invalid:8080", AcceptEula: false } } &&
                preparedRun.Choices[0].Ids.SequenceEqual([secondPatch.Identity!, patch.Identity!]) &&
                preparedRun.Choices[1] is { NeedsScan: true, Cycle.Number: 1, Patches.Length: 0 } &&
                preparedRun.Choices[0].Patches[0].NeedsEula && preparedRun.Choices[1].Row.Host == hosts[0],
                "mixed queue reload preserves exact order, current consent, saved source and automatic-only expansion");
            var checkpoint = SavedPlan.Capture(preparedRun, options.Port);
            check(checkpoint.Hosts[0] is { Phase: PlanPhase.Ready, Cycle: null, Route.Exact: true } &&
                checkpoint.Hosts[1] is { Phase: PlanPhase.AwaitScan, Cycle.Number: 1 },
                "recovery freezes exact and automatic steps separately");
            check(Refused(() => (reopened with { Hosts = [reopened.Hosts[0] with { Updates = [] }] }).Validate()) &&
                Refused(() => (reopened with { Hosts = [reopened.Hosts[0] with { Updates = null }] }).Validate()) &&
                Refused(() => (reopened with { Hosts = [reopened.Hosts[0] with { Updates = [patch, patch] }] }).Validate()),
                "damaged or duplicate manual selections never become automatic");
            editor.Navigate(ConsoleKey.DownArrow);
            check(editor.Delete() && editor.Snapshot().Hosts[0].Updates!.Single().Identity == patch.Identity &&
                PlanLibrary.Read(path).Find("Weekend")!.Hosts[0].Updates!.Length == 2,
                "loaded queue stays editable without altering the saved copy until save");
            var single = new PlanQueue(InstallPlan.Single(new(options.Targets[0], Result: exactScan, Done: true),
                [secondPatch, patch], true), null).Snapshot() with { Name = "Once" };
            savedLibrary.Change(path, single);
            var once = InstallPlan.Ordered(single, options.Targets.ToArray(), options.Route, false).WithPolicies(options);
            options.SetStateFile(recovery);
            check(Refused(() => PlanLibrary.Begin(path, once, options)) && PlanLibrary.Read(path).Find("Once") != null,
                "blocked recovery creation leaves the saved selection available");
            options.SetStateFile(Path.Combine(folder.FullName, "manual.state"));
            using (var running = PlanLibrary.Begin(path, once, options))
            {
                var ids = once.Choices.Single().Ids;
                var target = options.Targets[0];
                var partial = new ScanResult([], false, Info: new(once.Choices.Single().Route, "WU", "-", "-", "-", false),
                    Error: "Partial failure", Packages: [new(ids[0], true), new(ids[1], false, "Install failed")]);
                check(PlanLibrary.Read(path).Find("Once")!.Hosts.Single().Updates!.Length == 2,
                    "starting a manual plan keeps the protected copy intact");
                running.Progress!.Record(target, ids, partial);
                running.Journal!.Change(target.Name, h => PlanProgress.AfterFailure(h, partial));
                check(PlanLibrary.Read(path).Find("Once")!.Hosts.Single().Updates!.Single().Identity == patch.Identity,
                    "partial failure persists only uninstalled revisions");
            }
            var interrupted = PlanStore.Read(options.StateFile!)!.Review(options);
            using (var resumed = PlanLibrary.Begin(path, interrupted, options))
            {
                var totals = PlanLibrary.Read(path).Find("Once")!.Stats!;
                check(totals.Installed == 1 && totals.Total == 2 && totals.Completed == 0 &&
                    totals.Result == "Incomplete", "resume preserves original scope and confirmed progress");
                var step = interrupted.Choices.Single();
                var pass = new ScanResult([], true, Info: new(step.Route, "WU", "-", "-", "-", false),
                    Installed: true, Packages: [new(patch.Identity!, true)]);
                resumed.Progress!.Record(step.Row.Host, step.Ids, pass);
                resumed.Progress.Finish(step.Row.Host, pass with { Error = "Health check failed" });
                var pending = PlanLibrary.Read(path).Find("Once")!;
                check(pending.Hosts.Single() is { VerifyOnly: true, Updates.Length: 0 } &&
                    Refused(() => InstallPlan.Ordered(pending, options.Targets.ToArray(), options.Route, true)) &&
                    Refused(() => new PlanQueue(pending, options.Route, options.Targets).Review(true)),
                    "failed restart leaves verification marker and cannot reissue installed updates");
                resumed.Progress.Finish(step.Row.Host, pass with { RebootRequired = false, RestartVerified = true });
            }
            options.SetStateFile("off");
            check(PlanLibrary.Read(path).Find("Once") == null && PlanLibrary.Read(path).Find("Weekend") != null &&
                interrupted.Choices.Single().Ids.SequenceEqual([patch.Identity!]) &&
                interrupted.Choices.Single().Route.Exact && Refused(() => PlanLibrary.Begin(path, once, options)),
                "recovery skips successful revisions, completion removes only the finished plan and prevents stale replay");
            using (var mixedRun = PlanLibrary.Begin(path, preparedRun, options))
            {
                var manual = preparedRun.Choices[0];
                var ids = manual.Ids;
                mixedRun.Progress!.Record(manual.Row.Host, ids, new([], false, Installed: true,
                    Packages: [new(ids[0], true), new(ids[1], false, "interaction", Skipped: true)]));
                mixedRun.Progress.Finish(manual.Row.Host, new([], false, Installed: true));
                var auto = preparedRun.Choices[1].Row.Host;
                mixedRun.Progress.Finish(auto, new([], false, Error: "not verified"));
                check(PlanLibrary.Read(path).Find("Weekend")!.Hosts.Length == 2, "skipped updates and failed host retained");
                mixedRun.Progress.Finish(auto, new([], false));
                var rest = PlanLibrary.Read(path).Find("Weekend")!;
                check(rest.Hosts.Single().Updates!.Single().Identity == ids[1] && rest.Prune,
                    "mixed plan drops completed automatic host while preserving skipped update");
                var replacement = editor.Snapshot() with { Name = "Weekend" };
                PlanLibrary.Read(path).Change(path, replacement);
                mixedRun.Progress.Record(manual.Row.Host, ids, new([], false, Packages: [new(ids[1], true)]));
                check(PlanLibrary.Read(path).Find("Weekend")!.Id == replacement.Id &&
                    PlanLibrary.Read(path).Find("Weekend")!.Hosts.Length == 2, "receipt cannot modify a replacement plan");
            }
            var repeat = new PlanQueue(first, options.Route, options.Targets);
            check(!repeat.RemoveCompleted, "automatic saved plans default to retaining hosts");
            repeat.ToggleCleanup();
            var repeating = repeat.Snapshot() with { Name = "Retire" };
            PlanLibrary.Read(path).Change(path, repeating);
            using (var autoRun = PlanLibrary.Begin(path, InstallPlan.Ordered(repeating, hosts, options.Route, false), options))
                autoRun.Progress!.Finish(hosts[0], new([], false));
            check(PlanLibrary.Read(path).Find("Retire")!.Hosts.Length == 3, "automatic plans can opt into removing finished hosts");
            await ScheduledExact(folder.FullName, patch, secondPatch, check);
        }
        finally { folder.Delete(true); }
    }

    private static async Task ScheduledExact(string directory, Patch first, Patch second, Action<bool, string> check)
    {
        // The fake offers a new revision after this pass. Exact mode must ignore it.
        first = first with { Identity = first.Identity! with { Revision = 1 } };
        second = second with { Identity = second.Identity! with { Revision = 2 } };
        var fake = new TreeTests.PreviewModule();
        var options = await Options.LoadAsync(["--no-config", "--local", "--run-plan", "Exact", "--no-state"], default, _ => fake);
        options.Edit("auto_uninstall_rda", "");
        options.Edit("auto_rescan", "");
        var route = new UpdateRoute();
        var scan = new ScanResult([first, second], false, Info: new(route, "WU", "-", "-", "-", false));
        var selection = InstallPlan.Single(new(options.Targets.Single(), Result: scan, Done: true), [second, first], false);
        var editor = new PlanQueue(selection, null);
        var named = editor.Snapshot() with { Name = "Exact" };
        var path = Path.Combine(directory, "scheduled.dat");
        PlanLibrary.Read(path).Change(path, named);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var archive = new RunArchive(Path.Combine(directory, "scheduled"));
        var code = await Dashboard.Run(options, stop, (_, _) => true, holds: new(Path.Combine(directory, "holds.dat")),
            archive: archive, libraryPath: path);
        var host = archive.Read(archive.List().Single()).Hosts.Single();
        check(code == 0 && fake.Settings(options).EndsWith("Scans 0") && fake.RestoreRequests.Count == 1 &&
            host.Packages.Select(p => p.Id).SequenceEqual([second.Identity!, first.Identity!]) &&
            PlanLibrary.Read(path).Find("Exact") == null,
            "scheduled manual run dispatches stored revisions once in order without discovery scan or extra passes");
        editor.ToggleCleanup();
        var retained = editor.Snapshot() with { Name = "Exact" };
        PlanLibrary.Read(path).Change(path, retained);
        async Task<int> Run() => await Dashboard.Run(options, stop, (_, _) => true, holds: new(Path.Combine(directory, "holds.dat")),
            archive: archive, libraryPath: path);
        check(await Run() == 0 && PlanLibrary.Read(path).Find("Exact") is { Prune: false } kept &&
            kept.Hosts.Single().Updates!.Length == 2, "keep-all policy preserves complete manual selection on success");
        check(PlanLibrary.Read(path).Find("Exact")!.Stats is { Installed: 2, Total: 2, Completed: 1,
            Started: not null, Result: "Success" }, "keep-all plans expose previous results without pruning");
        PlanLibrary.Read(path).Change(path, named);
        fake.SimulateInstall = (ids, source) => new([], false, Info: new(source, "WU", "-", "-", "-", false),
            Error: "Partial failure", Packages: [new(ids[0], true), new(ids[1], false, "failed")]);
        check(await Run() == 1 && PlanLibrary.Read(path).Find("Exact")!.Hosts.Single().Updates!.Single().Identity == first.Identity,
            "scheduled partial failure without recovery persists the remaining exact revision");
        fake.SimulateInstall = (ids, source) => new([], false, Info: new(source, "WU", "-", "-", "-", false),
            Installed: true, Packages: [new(ids.Single(), true)]);
        check(await Run() == 0 && PlanLibrary.Read(path).Find("Exact") == null,
            "scheduled retry dispatches only remaining package and retires plan after success");

        var config = Path.Combine(directory, "multi.conf");
        check(fake.RemovedAgents.Count == 0, "automatic cleanup never removes a local agent");
        File.WriteAllText(config, "[group:queue]\nhosts=one.invalid,two.invalid,three.invalid\n");
        options = await Options.LoadAsync(["--config", config, "--run-plan", "Exact", "--no-state"], default, _ => fake);
        options.Edit("auto_uninstall_rda", "");
        var queue = new PlanQueue(InstallPlan.EmptyDraft(), null);
        var updates = Enumerable.Range(1, 4).Select(n => first with { Identity = new(Guid.NewGuid(), n) }).ToArray();
        foreach (var name in new[] { "one.invalid", "two.invalid", "three.invalid" })
        {
            var target = options.Targets.Single(t => t.Name == name);
            Patch[] scope = target.Name switch
            {
                "one.invalid" => [updates[0]], "two.invalid" => [updates[1], updates[2]], _ => [updates[3]]
            };
            queue.Append(InstallPlan.Single(new(target, Result: scan with { Updates = scope }, Done: true), scope, false));
        }
        PlanLibrary.Read(path).Change(path, queue.Snapshot() with { Name = "Exact" });
        var sent = new List<int>();
        fake.SimulateInstall = (ids, source) =>
        {
            sent.AddRange(ids.Select(id => id.Revision));
            bool fail = ids.Length == 2;
            return new([], false, Info: new(source, "WU", "-", "-", "-", false), Installed: !fail,
                Error: fail ? "Partial failure" : null, Packages: ids.Select((id, i) => new PackageResult(id, i == 0,
                    i == 0 ? null : "failed")).ToArray());
        };
        check(await Run() == 1 && sent.SequenceEqual([1, 2, 3]) &&
            PlanLibrary.Read(path).Find("Exact")!.Hosts.SelectMany(h => h.Updates!).Select(p => p.Identity!.Revision)
                .SequenceEqual([3, 4]), "middle host failure leaves failed and untouched revisions in original host order");
        var partial = PlanLibrary.Read(path).Find("Exact")!;
        check(fake.RemovedAgents.SequenceEqual(["one.invalid"]), "only the successful job removes its paired RDA");
        var lines = PlanPicker.Lines(partial, 79);
        check(partial.Stats is { Completed: 1, Hosts.Length: 3, Installed: 2, Total: 4, Result: "Warning" } &&
            lines[1].Contains("Hosts 1/3") && lines[1].Contains("Updates 2/4") && lines[1].Contains("Warning") &&
            lines[1].Contains(partial.Stats.Started!.Value.LocalDateTime.ToString("yyyy-MM-dd HH:mm")) &&
            PlanPicker.Lines(partial, 40).All(s => s.Length <= 40),
            "saved plans list reports original totals, local last-run time and result after partial completion");
        var legacy = partial with { Stats = null };
        check(legacy.WithHistory(archive).Stats is { Completed: 1, Hosts.Length: 3, Installed: 2, Total: 4, Result: "Warning" }
            && legacy.WithHistory(new RunArchive(Path.Combine(directory, "absent"))).Stats == null,
            "older plans can show progress from a matching history record and tolerate missing history");
        var reordered = partial with { Id = Guid.NewGuid(), Stats = null, LastRun = null, Hosts = partial.Hosts.Reverse().ToArray() };
        check(reordered.PreserveProgress(partial).Stats == partial.Stats &&
            (reordered with { Hosts = [reordered.Hosts[0]] }).PreserveProgress(partial).Stats == null,
            "reordering a saved queue keeps progress while changing the scope starts fresh");
        sent.Clear();
        check(await Run() == 0 && sent.SequenceEqual([3, 4]) && PlanLibrary.Read(path).Find("Exact") == null,
            "reloaded plan skips completed hosts and packages and finishes remaining hosts in order");
        check(fake.RemovedAgents.SequenceEqual(["one.invalid", "two.invalid", "three.invalid"]),
            "successful retry removes only the agents of hosts that finished");
        var single = queue.Snapshot() with { Name = "Exact", Hosts = [queue.Snapshot().Hosts[0]], RemoveCompleted = false };
        PlanLibrary.Read(path).Change(path, single);
        fake.SimulateInstall = (ids, source) => new([], true, Info: new(source, "WU", "-", "-", "-", false),
            Installed: true, Packages: [new(ids.Single(), true)]);
        check(await Run() == 1 && fake.RemovedAgents.Count == 3, "pending reboot keeps RDA for follow-up");
        fake.SimulateInstall = (ids, source) => new([], false, Info: new(source, "WU", "-", "-", "-", false),
            Installed: true, Packages: [new(ids.Single(), true)]);
        fake.FailRemoval = true;
        check(await Run() == 1 && archive.List().Select(archive.Read).Any(report =>
            report.Hosts.Any(h => h.Outcome == "Warning" && h.Detail.Contains("Simulated cleanup failure") &&
                h.Packages.Single().Outcome == "Installed")), "cleanup failure warns without losing the installation receipt");
        options.Edit("auto_uninstall_rda", "");
        check(await Run() == 0 && fake.RemovedAgents.Count == 3, "disabled cleanup leaves remote agents installed");
    }
}
