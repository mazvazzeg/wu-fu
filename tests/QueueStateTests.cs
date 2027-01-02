using System.Text;
using WuFu;
using WuFu.Native;

internal static class QueueStateTests
{
    internal static async Task Run(Action<bool, string> check)
    {
        var options = await Options.LoadAsync(["--no-config", "--local"], default);
        var local = options.Targets.Single();
        Target Remote(string name) => new(name + ".invalid", name + ".invalid", false, []);
        var a = Remote("red");
        var b = Remote("green");
        var c = Remote("blue");
        options.Targets.AddRange([a, b, c]);
        var route = options.Route;
        var first = new Patch("Queue secret title", "KB111", "-", false, new(Guid.NewGuid(), 2));
        var second = first with { Identity = new(Guid.NewGuid(), 7) };
        var scan = new ScanResult([first, second], false, Info: new(route, "WU", "-", "-", "-", false));
        var exact = InstallPlan.Single(new Row(local, Result: scan, Done: true), [second, first], true);
        var third = first with { Identity = new(Guid.NewGuid(), 3) };
        InstallChoice Step(Target host) => new(new(host, Result: scan with { Updates = [first, second, third] }, Done: true),
            [first, second, third], host == a);
        var grouped = InstallPlan.Jobs([Step(a), Step(b)]).WithPolicies(options);
        var snapshot = new[] { Row.Queued(a), Row.Queued(b) };
        var editor = new PlanQueue(null, null, () => snapshot,
            jobs: [new("Install", grouped, 0), new("Install", grouped, 1)], pool: new(options));
        var parkedUpdates = new PlanQueue(InstallPlan.EmptyDraft(), null);
        var review = new ReviewSelection(options.Targets);
        void ChangeJob(int i, Row expected, WaitingEdit edit) => grouped.Advance(i, edit.RemainingJob!);
        editor.MarkUpdate(0, 2, snapshot);
        editor.MarkUpdate(0, 0, snapshot);
        editor.MarkUpdate(1, 0, snapshot);
        editor.MarkUpdate(1, 1, snapshot);
        editor.MarkUpdate(1, 1, snapshot);
        check(editor.MarkedCount == 3 && editor.ActionsFor(editor, parkedUpdates, snapshot, options, review, true)
            .Any(m => m.Key == ConsoleKey.Tab && m.Label.Contains("3 marked")), "F2 counts marks by host and revision without applying them");
        bool started = false;
        try { editor.EditMarked(parkedUpdates, [snapshot[0], snapshot[1] with { Waiting = false }], true,
            options, review, true, ChangeJob); } catch (InvalidOperationException) { started = true; }
        check(started && grouped.Choices.All(step => step.Patches.Length == 3), "claiming a marked host blocks the batch before any edits");
        editor.EditMarked(parkedUpdates, snapshot, true, options, review, true, ChangeJob);
        check(parkedUpdates.Held.Select(step => step.Row.Host).SequenceEqual([a,b]) &&
            parkedUpdates.Held[0].Patches.SequenceEqual([first, third]) && grouped.Choices[0].Patches.SequenceEqual([second]) &&
            grouped.Choices[1].Patches.SequenceEqual([second, third]), "bulk park preserves host and update order across jobs");
        var reload = PlanQueue.RestoreHold(parkedUpdates.CaptureHold(), options);
        reload.MarkUpdate(0, 1, []);
        reload.MarkUpdate(1, 0, []);
        var promoted = editor.EditMarked(reload, [], true, options, review, true, ChangeJob)!;
        var leftover = reload.CaptureHold(promoted.Positions, remainders: promoted.Remainders);
        reload.Submitted(promoted);
        check(promoted.Immediate && promoted.Plan.Choices is [{ Restart: true }, { Restart: false }] &&
            promoted.Plan.Choices.SelectMany(c => c.Patches).SequenceEqual([third, first]) &&
            leftover!.Contains(a) && !leftover.Contains(b) && reload.Held.Single().Patches.SequenceEqual([first]),
            "bulk promotion retains per-host reboot permission and the unselected packages in recovery");
        var deleting = PlanQueue.RestoreHold(parkedUpdates.CaptureHold(), options);
        deleting.MarkUpdate(0, 0, []);
        deleting.MarkUpdate(1, 0, []);
        bool savedMarks = false;
        editor.EditMarked(deleting, [], false, options, review, true, ChangeJob, () => savedMarks = true);
        check(savedMarks && deleting.Held.Single().Patches.SequenceEqual([third]), "bulk Delete removes only marked revisions and empty hosts");
        var localFirst = new PlanQueue(InstallPlan.EmptyDraft(), null);
        localFirst.Prepend(Step(a));
        localFirst.Prepend(Step(local));
        localFirst.MarkUpdate(0, 0, []);
        localFirst.MarkUpdate(1, 1, []);
        var ordered = editor.EditMarked(localFirst, [], true, options, review, true, ChangeJob)!;
        check(ordered.Plan.Choices.Select(c => c.Row.Host).SequenceEqual([a, local]) &&
            ordered.Plan.Choices.SelectMany(c => c.Patches).SequenceEqual([first, second]),
            "bulk promotion keeps the controller last and preserves each host's marked revision");
        options.Edit("auto_uninstall_rda", "");
        var cleanup = InstallPlan.Jobs([Step(a)]).WithPolicies(options);
        var captured = SavedPlan.Capture(cleanup, options.Port);
        options.Edit("auto_uninstall_rda", "");
        check(InstallPlan.Resume(captured, cleanup.Choices.ToList()).AutoUninstallRda && !options.AutoUninstallRda,
            "recovery keeps the confirmed RDA cleanup setting");
        InstallChoice Auto(Target t, bool restart) => InstallPlan.Ordered("Queue", [t], route, restart).Choices.Single();
        var draft = new PlanQueue(InstallPlan.EmptyDraft(), null);
        draft.Append(exact);
        draft.Prepend(Auto(a, false));
        draft.Toggle(ConsoleKey.Spacebar);
        draft.ToggleCleanup();
        var folder = Directory.CreateTempSubdirectory("wu-fu-queue-");
        var path = Path.Combine(folder.FullName, "queue.state");
        try
        {
            QueueState initial = QueueState.Empty(options.Port);
            var splitPath = Path.Combine(folder.FullName, "split.state");
            var pendingUpdates = new PlanQueue(InstallPlan.EmptyDraft(), null);
            pendingUpdates.Prepend(exact.Choices.Single());
            pendingUpdates.Navigate(ConsoleKey.DownArrow);
            var move = pendingUpdates.Prepare(new ReviewSelection(options.Targets), options.Targets, single: true);
            var job = move.Plan.WithPolicies(options);
            var one = job.Choices.Single();
            check(move.Immediate && one.Restart && one.Route.Exact && one.Ids.SequenceEqual([second.Identity!]) &&
                move.Remainders!.Values.Single().Ids.SequenceEqual([first.Identity!]) && pendingUpdates.PackageCount == 2,
                "Tab on HOLD revision submits one exact update and leaves the original intact until commit");
            var split = QueueChange.Create(initial, initial.Add([local.Name]) with {
                Hold = pendingUpdates.CaptureHold(move.Positions, remainders: move.Remainders)
            });
            using (var store = new PlanStore(splitPath, job, options.Port, edit: split))
            {
                pendingUpdates.Submitted(move);
                var reopened = PlanStore.ReadState(splitPath);
                var held = PlanQueue.RestoreHold(reopened.Queue!.Hold, options).Held.Single();
                check(held.Ids.SequenceEqual(pendingUpdates.Held.Single().Ids) && held.Restart && held.Ids.Single() == first.Identity &&
                    reopened.Plans.Single().Hosts.Single().Patches.Single().Identity == second.Identity,
                    "JOB and HOLD for the same host reopen with disjoint packages and reboot permissions");
                var merged = PlanQueue.Combine(one, held);
                var promoteRest = QueueChange.Create(split.Next, split.Next with { Hold = null });
                store.SetWaitingPatches(local.Name, merged.Patches, promoteRest);
                var combined = PlanStore.ReadState(splitPath);
                check(combined.Queue!.Hold == null && combined.Plans.Single().Hosts.Single().Patches.SequenceEqual(merged.Patches) &&
                    merged.Ids.SequenceEqual([second.Identity!, first.Identity!]), "promoting remaining revision appends to existing waiting job");
                foreach (var invalid in new[] { one, held with { Restart = false }, Auto(local, true) })
                {
                    bool blocked = false;
                    try { PlanQueue.Combine(one, invalid); } catch (InvalidOperationException) { blocked = true; }
                    check(blocked, "package transfer rejects duplicate, reboot mismatch or automatic job");
                }
                var (park, rest) = PlanQueue.Split(merged, 0);
                var emptyHold = new PlanQueue(InstallPlan.EmptyDraft(), null);
                var parkEdit = QueueChange.Create(promoteRest.Next, promoteRest.Next with { Hold = emptyHold.CaptureHold(prepend: park) });
                store.SetWaitingPatches(local.Name, rest!.Patches, parkEdit);
                var parked = PlanStore.ReadState(splitPath);
                check(parked.Plans.Single().Hosts.Single().Patches.Single().Identity == first.Identity &&
                    parked.Queue!.Hold!.Hosts.Single().Updates!.Single().Identity == second.Identity &&
                    PlanQueue.Split(rest, 0).Remaining == null, "parking a JOB revision persists the remaining job without widening it");
                store.Change(local.Name, h => h with { Phase = PlanPhase.Installing, Operation = Guid.NewGuid() });
                bool locked = false;
                try { store.SetWaitingPatches(local.Name, merged.Patches); } catch (InvalidOperationException) { locked = true; }
                check(locked && store.Get(local.Name).Patches.Length == 1, "an update already claimed by a worker cannot be changed");
            }
            var hold = QueueChange.Create(initial, initial with { Hold = draft.CaptureHold() });
            PlanStore.EditQueue(path, hold);
            var read = PlanStore.ReadState(path);
            check(PlanStore.Read(path) == null && !Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(first.Title),
                "HOLD alone is protected and is not an interrupted install");
            var loaded = PlanQueue.RestoreHold(read.Queue!.Hold, options);
            check(loaded.Held is [{ NeedsScan: true, Restart: false }, { NeedsScan: false, Restart: true }] &&
                loaded.Held[1].Ids.SequenceEqual(exact.Choices[0].Ids) && loaded.Included().SequenceEqual([local]) &&
                !loaded.RemoveCompleted, "HOLD order, exact revisions, marks, mode, permissions and cleanup survive reopening");
            var stale = false;
            try { PlanStore.EditQueue(path, hold); } catch (IOException) { stale = true; }
            check(stale, "stale queue writer cannot overwrite a newer edit");
            var auto = InstallPlan.Jobs([Auto(a, false), Auto(b, true)]).WithPolicies(options);
            var promote = QueueChange.Create(hold.Next, hold.Next.Add([a.Name, b.Name]) with { Hold = draft.CaptureHold([1]) });
            var other = InstallPlan.Jobs([Auto(c, false)]).WithPolicies(options);
            var add = QueueChange.Create(promote.Next, promote.Next.Add([c.Name]));
            using (var left = new PlanStore(path, auto, options.Port, edit: promote))
            using (var right = new PlanStore(path, other, options.Port, left, add))
            {
                var priority = QueueChange.Create(add.Next, add.Next with { Order = [b.Name, c.Name, a.Name] });
                PlanStore.EditQueue(path, priority, right);
                left.SetRestart(a.Name, true, false);
                read = PlanStore.ReadState(path);
                check(read.Plans.All(p => p.WaitingJob) && read.Queue!.Hold!.Hosts.Single().Local &&
                    read.Plans[0].Hosts.Select(h => h.Name).SequenceEqual([b.Name, a.Name]) &&
                    read.Plans[0].Hosts.All(h => h.Restart == true), "atomic promotion and priority survive concurrent journal edits");
            }
            var resumed = read.Plans.Select(p => p.Review(options).RestoreWaiting()).ToArray();
            using (var left = new PlanStore(path, resumed[0], options.Port))
            using (var right = new PlanStore(path, resumed[1], options.Port, left))
            {
                var demote = QueueChange.Create(read.Queue!, read.Queue!.Remove(a.Name) with { Hold = draft.CaptureHold() });
                left.Remove(a.Name, demote);
                right.Change(c.Name, h => h with { Phase = PlanPhase.Finished });
                var waiting = PlanStore.ReadState(path);
                check(waiting.Plans.Single().Hosts.Single().Name == b.Name && waiting.Queue!.Hold!.Hosts.Length == 2,
                    "restored JOB can move back to HOLD without duplicating finished work");
                left.Change(b.Name, h => h with { Phase = PlanPhase.Installing, Operation = Guid.NewGuid() });
            }
            var interrupted = PlanStore.ReadState(path);
            check(!interrupted.Plans.Single().WaitingJob && interrupted.Queue!.Hold!.Hosts.Length == 2,
                "in-flight install requires receipt review and keeps unrelated HOLD entries");
            bool refused = false;
            try { PlanStore.DiscardQueue(path, interrupted); } catch (IOException) { refused = true; }
            check(refused, "queue discard cannot erase an in-flight operation");
            PlanStore.Discard(path, interrupted.Plans.Single());
            check(PlanStore.ReadState(path).Queue!.Hold!.Hosts.Length == 2, "discarding interrupted run preserves HOLD");
            PlanStore.DiscardQueue(path, PlanStore.ReadState(path));
            check(!File.Exists(path), "confirmed discard retires the saved queue");

            var enqueue = QueueChange.Create(initial, initial.Add([local.Name]));
            using (var journal = new PlanStore(path, exact, options.Port, edit: enqueue))
                journal.Change(local.Name, h => h with { Phase = PlanPhase.Queued, QueuedAt = DateTimeOffset.UtcNow,
                    Operation = Guid.NewGuid(), Pass = scan with { Installed = true, RebootRequired = true } });
            var queued = PlanStore.Read(path)!.Review(options).RestoreWaiting();
            check(queued.Restart && queued.RunId == exact.RunId && queued.Choices[0].Ids.SequenceEqual(exact.Choices[0].Ids)
                && queued.Saved!.Hosts.Single().Pass?.Installed == true, "saved pass survives when awaiting first reboot");
            using (var journal = new PlanStore(path, queued, options.Port))
                journal.Change(local.Name, h => h with { Phase = PlanPhase.Restarting, Before = new("boot", Guid.NewGuid()) });
            check(!PlanStore.Read(path)!.WaitingJob, "issued reboot goes to verification, never to paused dispatch");
            PlanStore.Discard(path, PlanStore.Read(path)!);
            var task = new PendingTask(Dashboard.TreeAction.Scan, a.Name, a.Address, false);
            var assess = QueueChange.Create(initial, initial.Add([a.Name]) with { Tasks = [task] });
            PlanStore.EditQueue(path, assess);
            var savedTask = PlanStore.ReadState(path).Queue!.Tasks.Single();
            check(savedTask.Resolve(options) == a, "auxiliary work survives exit before dispatch");
            refused = false;
            try { (savedTask with { Address = b.Address }).Resolve(options); } catch (InvalidDataException) { refused = true; }
            check(refused, "auxiliary work rejects changed inventory");
            PlanStore.EditQueue(path, QueueChange.Create(assess.Next, assess.Next.Remove(a.Name)));
            check(!File.Exists(path), "claiming last scan retires the queue before dispatch");

            var removal = new PendingTask(Dashboard.TreeAction.Uninstall, a.Name, a.Address, false,
                Removal: new RdaRemoval(new string('F', 64), new string('A', 64), null));
            var queuedRemoval = QueueChange.Create(initial, initial.Add([a.Name]) with { Tasks = [removal] });
            PlanStore.EditQueue(path, queuedRemoval);
            var waitingRemoval = PlanStore.ReadState(path).Queue!.Tasks.Single();
            check(waitingRemoval == removal, "saved uninstall retains its confirmed controller and agent identities");
            foreach (var invalid in new[] { waitingRemoval with { Removal = null }, waitingRemoval with { Local = true },
                waitingRemoval with { Address = b.Address }, waitingRemoval with { SshLogin = "different" },
                waitingRemoval with { Action = Dashboard.TreeAction.Scan } })
            {
                refused = false;
                try { invalid.Resolve(options); } catch (InvalidDataException) { refused = true; }
                check(refused, "reject changed or incomplete saved uninstall");
            }
            PlanStore.EditQueue(path, QueueChange.Create(queuedRemoval.Next, queuedRemoval.Next.Remove(a.Name)));
            check(!File.Exists(path), "claimed uninstall cannot be dispatched a second time");

            var pool = new WorkPool(options);
            pool.SetPaused(true);
            var tickets = pool.Tickets(3);
            var order = new List<int>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var pending = Enumerable.Range(0, 3).Select(i => Dashboard.RunPhases(1, pool,
                (_, _) => ValueTask.CompletedTask, _ => { order.Add(i); return Task.FromResult(true); },
                timeout.Token, tickets: [tickets[i]], hasPass: _ => true)).ToArray();
            pool.RestoreOrder(tickets.Select((t, i) => (t, i.ToString())), ["1", "2", "0"], ["2", "0", "1"]);
            check(order.Count == 0 && tickets.Select(t => t.Position).SequenceEqual([3L, 1L, 2L]),
                "cross-run priorities restored before dispatch");
            pool.SetPaused(false);
            await Task.WhenAll(pending);
            check(order.SequenceEqual([2, 0, 1]), "paused restart receipts resume once in saved reboot priority");
        }
        finally { Directory.Delete(folder.FullName, true); }
    }
}
