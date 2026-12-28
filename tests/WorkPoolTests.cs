using WuFu;
using WuFu.Native;

internal static class WorkPoolTests
{
    internal static async Task Run(Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var options = await Options.LoadAsync(["--no-config", "--local"], ct);
        options.Edit("parallel", "2");
        var pool = new WorkPool(options);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = pool.Run(() => new(first.Task.WaitAsync(ct)), ct).AsTask();
        var b = pool.Run(() => new(second.Task.WaitAsync(ct)), ct).AsTask();
        bool started = false;
        var c = pool.Run(() => { started = true; return ValueTask.CompletedTask; }, ct).AsTask();
        check(pool.Free == 0 && !started && !a.IsCompleted && !b.IsCompleted, "independent tasks share the parallel budget");
        Target Host(int n) => new($"node{n}.invalid", $"node{n}.invalid", false, []);
        var pass = new ScanResult([], true);
        Row[] liveRows = [new(Host(1)), new(Host(2)), Row.Queued(Host(3)),
            new(Host(4), Waiting: true, Result: pass), new(Host(5), Waiting: true, Result: pass),
            new(Host(6), Done: true, Result: pass), new(Host(7), Removed: true, Done: true, Waiting: true)];
        var status = QueueStatus.Read(liveRows, 3, 2, pool);
        check(status is { State: "RUNNING", Workers: 2, Jobs: 5, Held: 3, Waiting: 1, RebootWait: 2, Restarting: 0 },
            "queue totals include active and waiting hosts once, excluding completed and removed rows");
        pool.SetPaused(true);
        status = QueueStatus.Read(liveRows, 3, 2, pool);
        check(status.State == "PAUSED" && status.Workers == 2 && status.DispatchKey == "F8 Resume",
            "paused dashboard keeps occupied slots visible until they finish");
        pool.SetPaused(false);
        first.SetResult();
        await Task.WhenAll(a, c);
        check(started && pool.Free == 1 && !b.IsCompleted, "a freed slot admits new work before the other task finishes");
        var restart = pool.Restart(async () => { await second.Task.WaitAsync(ct); return false; }, ct);
        bool rebooted = false;
        var queued = pool.Restart(() => Task.FromResult(rebooted = true), ct);
        check(!queued.IsCompleted && !rebooted && pool.Free == 1, "one reboot lane across runs without consuming a host slot");
        second.SetResult();
        await b;
        check(!await restart && !await queued && !rebooted && pool.Free == 2, "restart abort stops waiting runs as well");
        var restartingView = QueueStatus.Read([new(Host(8), Restarting: true, Result: pass)], 0, 2, pool);
        check(restartingView is { Restarting: 1, RebootWait: 0, Jobs: 1, Workers: 0, State: "RUNNING" },
            "current reboot excluded from waiting and worker counts");
        var parked = QueueStatus.Read([new(Host(1), Done: true)], 3, 2, pool);
        check(parked is { State: "IDLE", Jobs: 0, Workers: 0, Held: 3 },
            "HOLD alone keeps the dashboard idle after all jobs finish");
        var toRestore = new RecoveryState([], QueueState.Empty(options.Port) with {
            Tasks = [new(Dashboard.TreeAction.Scan, "host.invalid", "host.invalid", false)] });
        check(QueueStatus.Read([], 0, 2, pool, toRestore) is { State: "SAVED", Jobs: 1, Workers: 0 },
            "deferred queue shows saved work without claiming it is running");

        Target red = new("red.invalid", "red.invalid", false, []);
        Target green = new("green.invalid", "green.invalid", false, []);
        Target blue = new("blue.invalid", "blue.invalid", false, []);
        var saturated = new WorkPool(options);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var original = Dashboard.RunPhases(3, saturated, async (i, token) =>
        {
            if (i == 0) await release.Task.WaitAsync(token);
            else if (i == 1) await releaseSecond.Task.WaitAsync(token);
            else order.Add("prior");
        }, null, ct);
        var waiting = Row.Queued(blue) with { State = "Scan queued" };
        var later = Dashboard.RunPhases(1, saturated, (_, _) =>
        {
            order.Add("later");
            waiting = new(blue, "Scan complete", Done: true);
            return ValueTask.CompletedTask;
        }, null, ct);
        check(saturated.Free == 0 && !later.IsCompleted && JobProgress.Describe(waiting) == ("WAIT", "Scan queued"),
            "a new selection joins a full pool and remains waiting");
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            bool ran = false;
            var cancelled = Dashboard.RunPhases(1, saturated, (_, _) =>
            {
                ran = true;
                return ValueTask.CompletedTask;
            }, null, cancel.Token);
            cancel.Cancel();
            try { await cancelled; } catch (OperationCanceledException) { }
            check(cancelled.IsCanceled && !ran && saturated.Free == 0, "cancelling queued work does not run it or release another host's slot");
        }
        release.SetResult();
        await later.WaitAsync(ct);
        check(order.SequenceEqual(["prior", "later"]) && !original.IsCompleted && waiting.Done,
            "older queued hosts run first and the next selection starts automatically before the first batch ends");
        releaseSecond.SetResult();
        await original;
        check(saturated.Free == 2, "all slots return after the backlog drains");
        await Priority(options, red, green, blue, ct, check);
        var paused = new WorkPool(options);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeInstall = paused.Run(() => new(finish.Task.WaitAsync(ct)), ct).AsTask();
        var activeRestart = paused.Restart(async () => { await finish.Task.WaitAsync(ct); return true; }, ct);
        paused.SetPaused(true);
        var tickets = paused.Tickets(3);
        var ranAfterPause = new List<int>();
        var waitingJobs = tickets.Select((ticket, i) => paused.Run(() =>
        {
            lock (ranAfterPause) ranAfterPause.Add(i);
            return ValueTask.CompletedTask;
        }, ct, ticket).AsTask()).ToArray();
        var nextRestart = paused.Restart(() => Task.FromResult(true), ct);
        var nextPass = paused.WaitForResume(ct);
        finish.SetResult();
        await Task.WhenAll(activeInstall, activeRestart);
        check(paused.Paused && paused.Free == options.Parallel && ranAfterPause.Count == 0 &&
            !nextRestart.IsCompleted && !nextPass.IsCompleted, "F8 lets active work drain and blocks both lanes and follow-up passes");
        check(paused.TrySwap(tickets[0], tickets[2]), "paused JOB rows can change priority");
        paused.Withdraw(tickets[1], false);
        await waitingJobs[1].WaitAsync(ct);
        check(ranAfterPause.Count == 0 && !paused.TrySwap(tickets[0], tickets[1]),
            "moving WAIT to HOLD withdraws the worker ticket without running it");
        paused.SetPaused(false);
        await Task.WhenAll(waitingJobs.Append(nextRestart).Append(nextPass)).WaitAsync(ct);
        check(!paused.Paused && paused.Free == options.Parallel && ranAfterPause.Order().SequenceEqual([0, 2]) &&
            nextRestart.Result, "resume drains only remaining JOB items and the serial restart lane");
        paused.SetPaused(true);
        var orderedTickets = paused.Tickets(3);
        var restarted = new List<int>();
        var orderedRun = Dashboard.RunPhases(3, paused, (i, _) =>
            i == 0 ? throw new Exception("Withdrawn host ran") : ValueTask.CompletedTask,
            i => { restarted.Add(i); return Task.FromResult(true); }, ct,
            ordered: true, tickets: orderedTickets, needsRestart: i => i != 0);
        paused.Withdraw(orderedTickets[0], false);
        paused.SetPaused(false);
        await orderedRun.WaitAsync(ct);
        check(restarted.SequenceEqual([1, 2]), "withdrawing a paused first host releases ordered restart peers");
        var alias = red with { Name = "alias.invalid", Address = red.Address.ToUpperInvariant() };
        check(WorkPool.IdleTargets([red, alias, green], [Row.Queued(red), new(green, Done: true)]).SequenceEqual([green]) &&
            WorkPool.IdleTargets([red, alias], [new(red, Restarting: true)]).Length == 0,
            "busy, queued, rebooting and aliased hosts are excluded, finished hosts are reusable");
        var folder = Directory.CreateTempSubdirectory("wu-fu-overlap-");
        try
        {
            string path = Path.Combine(folder.FullName, "active.state");
            InstallPlan Plan(Target t)
            {
                var patch = new Patch("Test", "KB123", "-", false, new(Guid.NewGuid(), 1));
                var row = new Row(t, Result: new([patch], false, Info: new(new(), "WU", "-", "-", "-", false)), Done: true);
                return InstallPlan.Single(row, [patch], true);
            }
            var one = Plan(red);
            var two = Plan(green);
            Row[] live = [Row.Queued(blue), Row.Queued(red)];
            var queue = new PlanQueue(null, null, () => live,
                (i, expected) => live[i] = live[i].RemoveWaiting(expected, null),
                liveRuns: 2, jobs: [new("Scan", null, 0), new("Install", one, 0)]);
            check(queue.HostCount == 2 && queue.PackageCount == 1 && queue.Delete(live[0]) &&
                live[0].Removed && queue.HostCount == 1 && queue.PackageCount == 1,
                "mixed live queue can remove a waiting scan without altering the pending install");
            using (var active = new PlanStore(path, one, options.Port))
            using (var pending = new PlanStore(path, two, options.Port, active))
                check(PlanStore.ReadAll(path).Single(p => p.RunId == two.RunId).Hosts[0].Phase == PlanPhase.Ready,
                    "a confirmed queued install is recoverable before dispatch");
            PlanStore.Discard(path, PlanStore.Read(path)!);
            PlanStore.Discard(path, PlanStore.Read(path)!);
            using (var left = new PlanStore(path, one, options.Port))
            using (var right = new PlanStore(path, two, options.Port, left))
            {
                bool refused = false;
                try { using var other = new PlanStore(path, Plan(alias), options.Port, right); }
                catch (IOException) { refused = true; }
                check(refused && PlanStore.ReadAll(path).Length == 2, "overlap cannot duplicate a host in the recovery file");
                await Task.WhenAll(Task.Run(() => left.Change(red.Name, h => h with { Phase = PlanPhase.Installing, Operation = Guid.NewGuid() })),
                    Task.Run(() => right.Change(green.Name, h => h with { Phase = PlanPhase.Restarting, Before = new("boot", Guid.NewGuid()) })));
                check(PlanStore.ReadAll(path).Select(p => p.RunId).SequenceEqual([two.RunId, one.RunId]),
                    "overlapping checkpoints retain both run IDs and prioritize restart reconciliation");
            }
            PlanStore.Discard(path, PlanStore.Read(path)!);
            var next = PlanStore.Read(path)!;
            check(next.RunId == one.RunId && next.Hosts.Single().Operation != null, "discard retires only the reviewed run");
            PlanStore.Discard(path, next);
            var local = options.Targets.Single();
            var localPlan = Plan(local);
            using (var left = new PlanStore(path, localPlan, options.Port))
            using (var right = new PlanStore(path, two, options.Port, left))
                right.Change(green.Name, h => h with { Phase = PlanPhase.Installing, Operation = Guid.NewGuid() });
            var resume = PlanStore.Read(path)!.Review(options);
            using (var recovered = new PlanStore(path, resume, options.Port))
                recovered.Change(local.Name, h => h with { Phase = PlanPhase.Finished });
            check(PlanStore.Read(path) is { Hosts: [{ Operation: not null }] } remaining && remaining.RunId == two.RunId,
                "resuming and finishing the first interrupted run preserves the next operation for reconciliation");
            PlanStore.Discard(path, PlanStore.Read(path)!);
            using var primary = new PlanStore(path, one, options.Port);
            using var sibling = new PlanStore(path, two, options.Port, primary);
            primary.Change(red.Name, h => h with { Phase = PlanPhase.Finished });
            primary.Dispose();
            bool locked = false;
            try { PlanStore.Discard(path, PlanStore.Read(path)!); }
            catch (IOException) { locked = true; }
            check(locked && PlanStore.Read(path)!.RunId == two.RunId, "last running batch retains the recovery lease");
            sibling.Change(green.Name, h => h with { Phase = PlanPhase.Finished });
            check(!File.Exists(path), "last completed task retires shared recovery");
        }
        finally { folder.Delete(true); }
    }

    private static async Task Priority(Options options, Target red, Target green, Target blue,
        CancellationToken ct, Action<bool, string> check)
    {
        var pool = new WorkPool(options);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var occupied = pool.Run(() => new(release.Task.WaitAsync(ct)), ct).AsTask();
        var occupied2 = pool.Run(() => new(hold.Task.WaitAsync(ct)), ct).AsTask();
        var promoted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatched = new List<string>();
        var earlier = pool.Tickets(2);
        var later = pool.Tickets(1);
        var first = Dashboard.RunPhases(2, pool, (i, _) =>
        {
            dispatched.Add(i == 0 ? red.Name : green.Name);
            return ValueTask.CompletedTask;
        }, null, ct, tickets: earlier);
        var second = Dashboard.RunPhases(1, pool, async (_, token) =>
        {
            dispatched.Add(blue.Name);
            promoted.SetResult();
            await finish.Task.WaitAsync(token);
        }, null, ct, tickets: later);
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var extra = pool.Tickets(1)[0];
            var pending = pool.Run(() => throw new Exception("Cancelled task started"), cancel.Token, extra).AsTask();
            bool moved = pool.TrySwap(extra, later[0]);
            cancel.Cancel();
            try { await pending; } catch (OperationCanceledException) { }
            check(moved && pending.IsCanceled && !pool.TrySwap(extra, earlier[0]) && pool.Free == 0,
                "cancellation after promotion removes only the moved task without freeing an occupied slot");
        }
        LiveJob[] jobs = [new("Scan", null, 0, earlier[0]), new("Scan", null, 1, earlier[1]),
            new("Assessment", null, 0, later[0])];
        Row[] rows = [Row.Queued(red), Row.Queued(green), Row.Queued(blue)];
        var serial = new LiveJob("Install", InstallPlan.Ordered("Serial", [red], new(), true), 0, earlier[0]);
        check(serial.MovableTicket(rows[0]) == null &&
            jobs[1].MovableTicket(rows[1] with { Result = new([], true) }) == null &&
            jobs[2].MovableTicket(rows[2] with { Done = true }) == null,
            "worker priority ignores serial dependencies, rows with results and completed work");
        PlanQueue Open() => new(null, null, () => rows, jobs: jobs, liveRuns: 2, pool: pool);
        var live = Open();
        var up = new ConsoleKeyInfo('+', ConsoleKey.Add, false, false, false);
        var down = new ConsoleKeyInfo('-', ConsoleKey.Subtract, false, false, false);
        live.Navigate(ConsoleKey.End);
        check(live.HandleOrderKey(up) && later[0].Position < earlier[1].Position &&
            live.HandleOrderKey(down) && later[0].Position > earlier[1].Position,
            "keypad plus and minus reprioritize the same waiting host across runs");
        live.HandleOrderKey(up);
        live.HandleOrderKey(up);
        check(later[0].Position < earlier[0].Position && !live.Move(-1),
            "repeated promotion follows the cursor to the front of the live queue");
        var reopened = Open();
        check(reopened.Move(1) && later[0].Position > earlier[0].Position && reopened.Move(-1),
            "reopening the live queue retains the scheduler order");
        release.SetResult();
        await promoted.Task.WaitAsync(ct);
        check(dispatched.SequenceEqual([blue.Name]) && !first.IsCompleted && pool.Free == 0,
            "the promoted host actually takes the next free slot without preempting active work");
        check(!reopened.Move(1), "a stale WAIT row cannot reorder work after the slot was assigned");
        rows[2] = new(blue, "Running");
        check(!reopened.Move(1), "active hosts stay fixed");
        finish.SetResult();
        await Task.WhenAll(first, second, occupied);
        hold.SetResult();
        await occupied2;
        check(dispatched.SequenceEqual([blue.Name, red.Name, green.Name]) && pool.Free == 2,
            "every queued host runs once and unaffected hosts preserve relative order");
    }
}
