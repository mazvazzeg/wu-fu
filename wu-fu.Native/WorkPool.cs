namespace WuFu.Native;

// All batches in one busy period share the host budget and the reboot lane.
// The dashboard creates a fresh pool after returning to idle (options may change).
internal sealed class WorkPool(Options options)
{
    // One ticket per host dispatch. Moving a ticket changes who receives
    // the next free slot, never the host, revision list or run it belongs to.
    internal sealed class Ticket(long position)
    {
        internal long Position { get; set; } = position;
    }

    private readonly Slots hosts = new(options.Parallel);
    private readonly Slots restarts = new(1);
    private TaskCompletionSource? resumed;
    internal bool Paused => resumed != null;
    internal void SetPaused(bool pause)
    {
        if (pause == Paused) return;
        if (pause) resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        hosts.SetPaused(pause);
        restarts.SetPaused(pause);
        if (!pause) Interlocked.Exchange(ref resumed, null)?.TrySetResult();
    }

    internal Task WaitForResume(CancellationToken ct) =>
        Volatile.Read(ref resumed)?.Task.WaitAsync(ct) ?? Task.CompletedTask;

    internal void Withdraw(Ticket ticket, bool reboot) => (reboot ? restarts : hosts).Withdraw(ticket);
    private long position;
    private bool stopped;
    internal readonly RestartFailures Failures = new(options);
    internal int Free => hosts.Free;

    internal Ticket[] Tickets(int count) => Enumerable.Range(0, count)
        .Select(_ => new Ticket(Interlocked.Increment(ref position))).ToArray();

    internal bool TrySwap(Ticket first, Ticket second, bool reboot = false) =>
        (reboot ? restarts : hosts).TrySwap(first, second, reboot);

    internal Dictionary<Ticket, int> RestartOrder() => restarts.Order();

    internal void RestoreOrder(IEnumerable<(Ticket Ticket, string Name)> entries, string[] order, string[] rebootOrder)
    {
        if (!Paused) throw new InvalidOperationException("Pause before restoring priority.");
        var items = entries.ToArray();
        long rank = 0;
        var ranks = order.Select((name, i) => (name, i)).ToDictionary(x => x.name, x => x.i);
        foreach (var entry in items.OrderBy(e => ranks.GetValueOrDefault(e.Name, int.MaxValue)))
            entry.Ticket.Position = ++rank;
        hosts.SortWaiting(t => t.Position);
        var priorities = items.ToDictionary(e => e.Ticket, e => Array.IndexOf(rebootOrder, e.Name));
        restarts.SortWaiting(t => priorities[t] >= 0 ? priorities[t] : long.MaxValue);
    }

    internal ValueTask Run(Func<ValueTask> work, CancellationToken ct, Ticket? ticket = null) =>
        hosts.Run(work, ct, ticket);

    internal async Task<bool> Restart(Func<Task<bool>> work, CancellationToken ct, Ticket? ticket = null)
    {
        bool proceed = false;
        await restarts.Run(async () =>
        {
            if (stopped) return;
            // Keep the slot until the complete restart and health checks finish.
            // A thrown exception must also stop the remainder of the queue.
            stopped = true;
            proceed = await work();
            stopped = !proceed;
        }, ct, ticket);
        return proceed;
    }

    // A host can wait once for installation and again for a restart. Give
    // each wait its own signal, while retaining the host identity across both.
    private sealed class Slots(int capacity)
    {
        private sealed class Waiter(Ticket? ticket)
        {
            internal readonly Ticket? Ticket = ticket;
            internal readonly TaskCompletionSource<bool> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly LinkedList<Waiter> waiting = new();
        private int free = capacity;
        private bool paused;
        internal int Free { get { lock (waiting) return free; } }

        private void Dispatch()
        {
            while (!paused && free > 0 && waiting.First is { } next)
            {
                waiting.RemoveFirst();
                free--;
                next.Value.Ready.SetResult(true);
            }
        }

        internal void SetPaused(bool value)
        {
            lock (waiting)
            {
                paused = value;
                Dispatch();
            }
        }

        internal void Withdraw(Ticket ticket)
        {
            lock (waiting)
            {
                var item = waiting.FirstOrDefault(w => w.Ticket == ticket);
                if (item != null && waiting.Remove(item)) item.Ready.SetResult(false);
            }
        }

        internal void SortWaiting(Func<Ticket, long> priority)
        {
            lock (waiting)
            {
                var sorted = waiting.OrderBy(w => w.Ticket == null ? long.MaxValue : priority(w.Ticket)).ToArray();
                waiting.Clear();
                foreach (var item in sorted) waiting.AddLast(item);
            }
        }

        internal Dictionary<Ticket, int> Order()
        {
            lock (waiting)
            {
                var result = new Dictionary<Ticket, int>();
                foreach (var item in waiting)
                    if (item.Ticket != null) result.Add(item.Ticket, result.Count);
                return result;
            }
        }

        internal bool TrySwap(Ticket first, Ticket second, bool reboot)
        {
            lock (waiting)
            {
                // A slot may have opened since the screen was drawn.
                LinkedListNode<Waiter>? Find(Ticket ticket)
                {
                    for (var n = waiting.First; n != null; n = n.Next)
                        if (n.Value.Ticket == ticket) return n;
                    return null;
                }
                if (first == second || Find(first) is not { } a || Find(second) is not { } b) return false;
                (a.Value, b.Value) = (b.Value, a.Value);
                if (!reboot) (first.Position, second.Position) = (second.Position, first.Position);
                return true;
            }
        }

        internal async ValueTask Run(Func<ValueTask> work, CancellationToken ct, Ticket? ticket)
        {
            ct.ThrowIfCancellationRequested();
            Waiter? pending = null;
            lock (waiting)
            {
                if (!paused && free > 0) free--;
                else
                {
                    pending = new(ticket);
                    waiting.AddLast(pending);
                }
            }
            if (pending != null)
            {
                using var registration = ct.Register(() =>
                {
                    lock (waiting)
                        if (waiting.Remove(pending)) pending.Ready.TrySetCanceled(ct);
                });
                if (!await pending.Ready.Task) return;
            }
            try
            {
                ct.ThrowIfCancellationRequested();
                await work();
            }
            finally
            {
                lock (waiting)
                {
                    free++;
                    Dispatch();
                }
            }
        }
    }

    internal static Target[] IdleTargets(IEnumerable<Target> targets, IEnumerable<Row> rows)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool local = false;
        bool Reserve(Target t)
        {
            bool available = !names.Contains(t.Name) && !addresses.Contains(t.Address) && !(local && t.Local);
            names.Add(t.Name);
            addresses.Add(t.Address);
            local |= t.Local;
            return available;
        }
        foreach (var row in rows)
            if (!row.Done) Reserve(row.Host);
        return targets.Where(Reserve).ToArray();
    }
}
