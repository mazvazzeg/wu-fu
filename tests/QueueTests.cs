using WuFu;
using WuFu.Native;

internal static class QueueTests
{
    internal static async Task Run(Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        var options = await Options.LoadAsync(["--no-config", "--local"], ct);
        options.Edit("parallel", "2");
        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowStarted = Signal();
        var firstReboot = Signal();
        var lastInstall = Signal();
        var releaseSlow = Signal();
        var order = new List<int>();
        int rebooting = 0, done = 0;
        await Dashboard.RunPhases(6, new(options), async (i, token) =>
        {
            if (i == 0)
            {
                slowStarted.SetResult();
                await releaseSlow.Task.WaitAsync(token);
            }
            else if (i == 1) await slowStarted.Task.WaitAsync(token);
            else await firstReboot.Task.WaitAsync(token);
            Interlocked.Increment(ref done);
            if (i == 5) lastInstall.SetResult();
        }, async i =>
        {
            if (Interlocked.Increment(ref rebooting) != 1) throw new Exception("Concurrent reboot");
            order.Add(i);
            if (i == 1)
            {
                check(done == 1, "ready host reboots while another installation is still active");
                firstReboot.SetResult();
                await lastInstall.Task.WaitAsync(ct);
                releaseSlow.SetResult();
            }
            await Task.Yield();
            Interlocked.Decrement(ref rebooting);
            return true;
        }, ct, local: 2);
        check(done == 6 && order.Take(3).SequenceEqual([1, 3, 4]) && order.Last() == 2 &&
            order.Order().SequenceEqual(Enumerable.Range(0, 6)),
            "six hosts, two install slots, serial reboot queue in readiness order, controller last");

        order.Clear();
        var failed = Signal();
        done = 0;
        await Dashboard.RunPhases(4, new(options), async (i, token) =>
        {
            if (i != 1) await failed.Task.WaitAsync(token);
            Interlocked.Increment(ref done);
        }, i =>
        {
            order.Add(i);
            failed.TrySetResult();
            return Task.FromResult(false);
        }, ct);
        check(done == 4 && order.SequenceEqual([1]), "failed health check stops reboots and drains install workers");

        order.Clear();
        var second = Signal();
        await Dashboard.RunPhases(3, new(options), async (i, token) =>
        {
            if (i == 0) await second.Task.WaitAsync(token);
            else if (i == 2) second.SetResult();
        }, i => { order.Add(i); return Task.FromResult(true); }, ct, ordered: true);
        check(order.SequenceEqual([0, 1, 2]), "edited reboot queue respects confirmed order");

        order.Clear();
        done = 0;
        await Dashboard.RunPhases(3, new(options), (_, _) =>
        {
            Interlocked.Increment(ref done);
            return ValueTask.CompletedTask;
        }, i => { order.Add(i); return Task.FromResult(done == 3); }, ct, recovery: [1, 0, 2]);
        check(order.SequenceEqual([1, 0, 2]), "recovery reconciles receipts, verifies interrupted reboot first");
        await RestartPriority(options, check, ct);
    }

    private static async Task RestartPriority(Options options, Action<bool, string> check, CancellationToken ct)
    {
        Target[] hosts = [new("one.invalid", "one.invalid", false, []),
            new("two.invalid", "two.invalid", false, []), new("three.invalid", "three.invalid", false, []),
            options.Targets.Single()];
        var review = new ReviewSelection(hosts);
        var scan = new ScanResult([], true, Info: new(new(), "WU", "-", "-", "-", false));
        for (int i = 0; i < hosts.Length; i++)
        {
            review.Update(new(hosts[i], Result: scan, Done: true));
            review.Toggle(i);
        }
        var plan = InstallPlan.MarkedHosts(review, true, pendingOnly: true);
        var pool = new WorkPool(options);
        var tickets = pool.Tickets(hosts.Length);
        var jobs = hosts.Select((_, i) => new LiveJob("Reboot", plan, i, tickets[i])).ToArray();
        var rows = hosts.Select(t => Row.Queued(t) with { Result = scan }).ToArray();
        var health = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new List<int>();
        var run = Dashboard.RunPhases(hosts.Length, pool, (_, _) => ValueTask.CompletedTask, async i =>
        {
            completed.Add(i);
            if (i == 0)
            {
                rows[0] = rows[0] with { Waiting = false, Restarting = true };
                started.SetResult();
                await health.Task.WaitAsync(ct);
            }
            return true;
        }, ct, local: 3, ordered: true, tickets: tickets);
        await started.Task.WaitAsync(ct);
        while (pool.RestartOrder().Count < 2) await Task.Delay(1, ct);
        PlanQueue Open() => new(null, null, () => rows, jobs: jobs, pool: pool);
        var queue = Open();
        check(!queue.Move(1) && pool.Free == options.Parallel, "active reboot stays fixed and leaves install slots available");
        queue.Navigate(ConsoleKey.End);
        check(!queue.Move(-1) && !pool.RestartOrder().ContainsKey(tickets[3]), "controller cannot enter the remote reboot queue");
        queue.Navigate(ConsoleKey.UpArrow);
        bool First(int i) => pool.RestartOrder()[tickets[i]] == 0;
        check(First(1) && queue.HandleOrderKey(new('+', ConsoleKey.Add, false, false, false)) && First(2) &&
            queue.HandleOrderKey(new('-', ConsoleKey.Subtract, false, false, false)) && First(1),
            "keypad plus and minus change actual reboot priority and follow the selected host");
        check(queue.HandleOrderKey(new('+', ConsoleKey.OemPlus, true, false, false)) && First(2),
            "main keyboard Shift+= promotes a queued reboot");
        var reopened = Open();
        reopened.Navigate(ConsoleKey.DownArrow);
        check(reopened.HandleOrderKey(new('-', ConsoleKey.OemMinus, false, false, false)) && First(1) &&
            reopened.Move(-1) && First(2) && !reopened.Move(-1),
            "live reopen follows reboot order and main keyboard minus demotes the promoted host");
        check(completed.SequenceEqual([0]), "reordering cannot bypass outstanding health checks");
        health.SetResult();
        await run;
        check(completed.SequenceEqual([0, 2, 1, 3]) && !queue.Move(1),
            "promoted server restarts next, controller last, stale waiting rows cannot reorder completed work");

        var failed = new WorkPool(options);
        var attempts = new List<int>();
        await Dashboard.RunPhases(hosts.Length, failed, (_, _) => ValueTask.CompletedTask,
            i => { attempts.Add(i); return Task.FromResult(false); }, ct, local: 3, ordered: true);
        check(attempts.SequenceEqual([0]), "a failed health check blocks both remaining servers and the controller");

        // Independent submissions can become ready in a different order than
        // their host rows. A waiting scan must not be pulled into the swap.
        var shared = new WorkPool(options);
        var ids = shared.Tickets(3);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = shared.Restart(async () => { await resume.Task.WaitAsync(ct); return true; }, ct);
        var sequence = new List<int>();
        Task<bool> Submit(int i) => shared.Restart(() =>
        {
            sequence.Add(i);
            return Task.FromResult(true);
        }, ct, ids[i]);
        var earlier = Submit(2);
        var later = Submit(0);
        Row[] mixed = [Row.Queued(hosts[0]) with { Result = scan }, Row.Queued(hosts[1]),
            Row.Queued(hosts[2]) with { Result = scan }];
        LiveJob[] mixedJobs = [new("Reboot", InstallPlan.Reboot(mixed[0] with { Done = true }), 0, ids[0]),
            new("Scan", null, 0, ids[1]), new("Reboot", InstallPlan.Reboot(mixed[2] with { Done = true }), 0, ids[2])];
        var mixedQueue = new PlanQueue(null, null, () => mixed, liveRuns: 3, jobs: mixedJobs, pool: shared);
        mixedQueue.Navigate(ConsoleKey.End);
        check(mixedQueue.Move(-1) && shared.RestartOrder()[ids[0]] == 0,
            "live queue shows readiness order and prioritizes across runs without moving a waiting scan");
        resume.SetResult();
        await Task.WhenAll(active, earlier, later);
        check(sequence.SequenceEqual([0, 2]), "independently submitted reboots use the selected priority");
    }
}
