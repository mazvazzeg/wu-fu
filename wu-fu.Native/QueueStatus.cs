namespace WuFu.Native;

// JOB counts unfinished hosts, including the ones in the separate reboot lane.
// Worker use comes from the actual slots, since a reboot does not take one.
internal readonly record struct QueueStatus(int Workers, int Limit, int Jobs, int Held,
    int Waiting, int RebootWait, int Restarting, bool Paused, bool Saved = false)
{
    internal static QueueStatus Read(Row[] rows, int held, int limit, WorkPool pool, RecoveryState? pending = null)
    {
        if (pending?.Queue is { } data)
        {
            var hosts = pending.Plans.SelectMany(p => p.Hosts).Where(h => h.Phase != PlanPhase.Finished).ToArray();
            int reboot = hosts.Count(h => h.Phase == PlanPhase.Queued);
            int count = data.Tasks.Length + hosts.Length;
            return new(0, limit, count, data.Hold?.Hosts.Length ?? 0, count - reboot, reboot, 0, false, true);
        }
        int jobs = 0, waiting = 0, reboots = 0, active = 0;
        foreach (var row in rows)
        {
            if (row.Done || row.Removed) continue;
            jobs++;
            if (row.Restarting) active++;
            else if (row.Waiting && row.Result != null) reboots++;
            else if (row.Waiting) waiting++;
        }
        return new(jobs == 0 ? 0 : limit - pool.Free, limit, jobs, held, waiting, reboots, active, pool.Paused);
    }

    internal string State => Saved ? "SAVED" : Paused ? "PAUSED" : Jobs > 0 ? "RUNNING" : "IDLE";
    internal string DispatchKey => Paused ? "F8 Resume" : "F8 Pause";
    internal ConsoleColor Color => Paused || Saved ? ConsoleColor.Yellow : Jobs > 0 ? ConsoleColor.Green : ConsoleColor.Cyan;

    internal string Summary(int width)
    {
        var counts = $"Workers {Workers}/{Limit}   JOB {Jobs}   HOLD {Held}";
        string full = $" QUEUE   {State}   {counts}   Waiting for reboot {RebootWait}";
        if (Saved && full.Length + "   F7 Restore".Length <= width) return full + "   F7 Restore";
        if (full.Length <= width) return full;
        string compact = $" {State}  Workers {Workers}/{Limit}  JOB {Jobs}  HOLD {Held}  Reboot wait {RebootWait}";
        return compact.Length <= width ? compact : $"{State} W {Workers}/{Limit} JOB {Jobs} HOLD {Held} RB {RebootWait}";
    }
}
