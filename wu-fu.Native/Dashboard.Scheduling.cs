using System.Threading.Channels;

namespace WuFu.Native;

internal static partial class Dashboard
{
    internal static Task<int> RunOrdered(int count, Func<int, bool, Task<Row>> work, CancellationToken ct) =>
        RunSequential(count, async i =>
        {
            var row = await work(i, false);
            if (!row.Done && !row.Failed)
            {
                ct.ThrowIfCancellationRequested();
                row = await work(i, true);
            }
            return row.Done && (!row.Failed || row.ContinueQueue);
        }, ct);

    internal static async Task RunPhases(int count, WorkPool pool, Func<int, CancellationToken, ValueTask> work,
        Func<int, Task<bool>>? restart, CancellationToken ct, int local = -1, bool ordered = false,
        int[]? recovery = null, WorkPool.Ticket[]? tickets = null, Func<int, bool>? needsRestart = null,
        Func<int, bool>? hasPass = null)
    {
        // Register every ready host with the shared pool immediately. A second,
        // per-batch worker limit would let later submissions jump the queue.
        Task SubmitAll(ChannelWriter<int>? completed = null) =>
            Task.WhenAll(Enumerable.Range(0, count).Select(async i =>
            {
                if (hasPass?.Invoke(i) == true) await work(i, ct);
                else await pool.Run(async () =>
                {
                    await Task.Yield();
                    ct.ThrowIfCancellationRequested();
                    await work(i, ct);
                }, ct, tickets?[i]);
                // A withdrawn host also releases its position in ordered restart runs.
                // The needsRestart check skips its removed row.
                if (i != local) completed?.TryWrite(i);
            }));
        if (restart == null || recovery != null)
        {
            // Reconcile all interrupted operations before issuing new reboot requests.
            await SubmitAll();
            if (restart != null)
                await RunSequential(count, i => pool.Restart(() => restart(recovery![i]), ct), ct);
            return;
        }

        // One notification per host. A slow reboot never occupies an install worker.
        var ready = Channel.CreateUnbounded<int>(new() { SingleReader = true });
        async Task Install()
        {
            try { await SubmitAll(ready.Writer); }
            finally { ready.Writer.TryComplete(); }
        }

        async Task Reboot()
        {
            // Register every ready remote in the shared queue immediately,
            // including those from this run behind an active restart.
            var requests = new List<Task<bool>>();
            void Enqueue(int i)
            {
                if (needsRestart?.Invoke(i) == false) return;
                requests.Add(pool.Restart(async () =>
                {
                    await Task.Yield();
                    ct.ThrowIfCancellationRequested();
                    return await restart(i);
                }, ct, tickets?[i]));
            }
            var completed = ordered ? new bool[count] : null;
            int next = 0;
            try
            {
                await foreach (int i in ready.Reader.ReadAllAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (completed == null) { Enqueue(i); continue; }
                    // Reboot-only and edited selections start in confirmed order.
                    completed[i] = true;
                    while (next < count && (next == local || completed[next]))
                    {
                        if (next != local) Enqueue(next);
                        next++;
                    }
                }
            }
            finally { await Task.WhenAll(requests); }
        }

        // Never put this controller into the movable queue. A stopped pool
        // suppresses the local restart just as it suppresses pending remotes.
        await Task.WhenAll(Install(), Reboot());
        if (local >= 0 && needsRestart?.Invoke(local) != false) await pool.Restart(() => restart(local), ct);
    }

    internal static async Task<int> RunSequential(int count, Func<int, Task<bool>> run, CancellationToken ct)
    {
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!await run(i)) return i + 1;
        }
        return count;
    }
}
