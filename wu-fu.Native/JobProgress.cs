namespace WuFu.Native;

internal static class JobProgress
{
    private static string Percent(int value) => $"{value:00} %";

    // Keep the full package, phase and selection readings in the log.
    internal static (string Label, string Status) Describe(Row? row)
    {
        var (label, status) = DescribeJob(row);
        return row is { Done: false, Cycle: { } cycle } ? (label, $"{cycle.Label} | {status}") : (label, status);
    }

    private static (string Label, string Status) DescribeJob(Row? row)
    {
        if (row == null) return ("", "");
        string state = row.State;
        if (row.Done)
        {
            if (row.Waiting || row.Host.SkipReason != null || row.ReadyFor == Readiness.Skipped) return ("SKIP", state);
            if (row.Result?.ReofferedCount > 0) return ("HOLD", state);
            if (row.LimitReached) return ("LIMIT", state);
            return (row.Failed ? "FAIL" : "DONE", state);
        }
        if (row.Waiting || state == SshProvider.WaitingForTrust) return ("WAIT", state);
        var (progress, status) = Reading(state);
        if (row.Host.Ssh != null && !row.Restarting && row.WorkPercent is >= 0 and < 100)
            return (Percent(row.WorkPercent.Value), status);
        return progress == null ? ("RUN", state) : (Percent(row.WorkPercent ?? progress.Value), status);
    }

    internal static (int? Value, string Status) Reading(string state)
    {
        if (state.EndsWith('%') && (state.StartsWith("Install ", StringComparison.Ordinal) ||
                                   state.StartsWith("Download ", StringComparison.Ordinal)))
        {
            const string separator = " | overall ";
            int split = state.LastIndexOf(separator, StringComparison.Ordinal);
            int start = split + separator.Length;
            if (split < 0)
            {
                split = state.IndexOf(' ');
                if (!state.AsSpan(split).StartsWith(" overall ")) return (null, state);
                start = split + " overall ".Length;
            }
            var number = state.AsSpan(start, state.Length - start - 1);
            if (number.Length is >= 1 and <= 3 && !number.ContainsAnyExceptInRange('0', '9') &&
                int.TryParse(number, out int total) && total <= 100)
            {
                var phase = state.AsSpan(0, split).LastIndexOf(" | phase ".AsSpan(), StringComparison.Ordinal);
                if (phase >= 0) return (total, state[..phase]);
                // Older raw readings had independent scales and no range information.
                return ((state.StartsWith("Download ", StringComparison.Ordinal) ? 0 : 50) + total / 2, state[..split]);
            }
        }
        return (null, state);
    }

    internal static int Scale(int? previous, int total, int remaining, int value)
    {
        int scaled = total > 0 && remaining < total
            ? ((total - remaining) * 100 + remaining * value) / total : value;
        return Math.Max(previous ?? 0, scaled);
    }

    private static int Contribution(Row row)
    {
        if (row.Done) return 100;
        return Math.Min(99, row.WorkPercent ?? Reading(row.State).Value ?? 0);
    }

    internal static int Overall(Row[] rows)
    {
        return rows.Length == 0 ? 0 : rows.Sum(Contribution) / rows.Length;
    }

    // Each targeted host contributes one equal share, including work in flight.
    internal static (string Label, string Jobs) Group(ReviewSelection review, Target[] members,
        HashSet<string>? batch, int available = int.MaxValue)
    {
        int count = 0, finished = 0, waiting = 0, failures = 0, skipped = 0, limited = 0, held = 0;
        long work = 0;
        Row? last = null;
        foreach (var host in members)
        {
            if (batch != null && !batch.Contains(host.Name)) continue;
            if (review.Status(host) is not { } row) continue;
            last = row;
            count++;
            work += Contribution(row);
            if (row.Done) finished++;
            else if (row.Waiting) waiting++;
            if (row.Failed) failures++;
            if (row.Result?.ReofferedCount > 0) held++;
            else if (row.LimitReached) limited++;
            if (row.Done && (row.Waiting || host.SkipReason != null)) skipped++;
        }
        if (count == 0) return ("", "");
        int running = count - finished - waiting;
        string jobs = $"Done {finished}/{count}  Run {running}  Wait {waiting}  Issues {failures}";
        if (jobs.Length > available) jobs = $"{finished}/{count} Run{running} Wait{waiting} !{failures}";
        if (count == 1) return (Describe(last).Label, jobs);
        if (finished == count) return (skipped == count ? "SKIP" : failures > limited + held ? "FAIL" :
            held > 0 ? "HOLD" : limited > 0 ? "LIMIT" : "DONE", jobs);
        if (waiting == count) return ("WAIT", jobs);
        return (work == 0 ? "RUN" : Percent((int)(work / count)), jobs);
    }

}

// Shared by the tree and live queue. Group labels can span both version fields.
internal readonly struct HostColumns(int width)
{
    private bool Compact => width < 105;
    private int WindowsWidth => width < 58 ? 0 : 21;
    private int AgentWidth => width < 68 ? 0 : Compact ? 10 : 13;
    private int ProgressWidth => width < 88 ? 6 : 9;
    internal int NameWidth => Math.Clamp((width - WindowsWidth - AgentWidth - ProgressWidth) / 2 +
        (width < 88 ? -1 : 3), 12, 55);
    internal int StatusWidth => width - NameWidth - WindowsWidth - AgentWidth - ProgressWidth;

    private static string Field(string value, int size) => size == 0 ? "" :
        value.Length >= size ? value[..(size - 2)] + "~ " : value.PadRight(size);

    private string Tail(string progress, string status) =>
        Field(progress.PadLeft(ProgressWidth == 6 ? 5 : 6), ProgressWidth) + status;

    internal string Header(string title) => Field(title, NameWidth) +
        Field("OS / BUILD", WindowsWidth) +
        Field(Compact ? "AGENT" : "AGENT / SSH", AgentWidth) +
        Tail(ProgressWidth == 6 ? "PROG" : "PROGRESS", "STATUS");

    internal string Group(string label, string progress, string status) =>
        Field(label, NameWidth + WindowsWidth + AgentWidth) + Tail(progress, status);

    internal string Host(Target host, Row? row, string prefix, string suffix, string progress, string status)
    {
        string label = host.Label;
        if (prefix.Length + label.Length + suffix.Length >= NameWidth)
        {
            label = host.Name;
            if (host.GroupPath != null && prefix.Length + label.Length + suffix.Length >= NameWidth &&
                label.IndexOf('.') is > 0 and var dot)
                label = label[..dot];
        }
        int excess = prefix.Length + label.Length + suffix.Length + 1 - NameWidth;
        if (excess > 0) prefix = prefix[Math.Min(excess, prefix.Length - prefix.TrimStart().Length)..];
        if (status.Length > StatusWidth && row is { Done: true, Failed: false, Result: { RestartScheduled: false } result }
            && status == Dashboard.ScanSummary(result))
        {
            string reboot = result.RebootRequired ? "YES" : result.RestartVerified ? "OK" : "no";
            status = $"{result.Updates.Length} pending | reboot {reboot}";
            if (status.Length > StatusWidth) status = $"{result.Updates.Length} pend | boot {reboot}";
        }
        return Field(prefix + label + suffix, NameWidth) + Field(host.WindowsLabel(compact: true, release: true), WindowsWidth) +
            Field(host.AgentLabel(row?.Version), AgentWidth) + Tail(progress, status);
    }

    internal void Write(string line, bool? outdated)
    {
        int start = NameWidth + WindowsWidth;
        int end = start + AgentWidth;
        if (outdated == null || AgentWidth == 0 || line.Length < end ||
            (!outdated.Value && Console.ForegroundColor != ConsoleColor.Yellow))
        {
            Console.Write(line);
            return;
        }
        var color = Console.ForegroundColor;
        Console.Write(line[..start]);
        Console.ForegroundColor = outdated.Value ? ConsoleColor.Yellow : ConsoleColor.Gray;
        Console.Write(line[start..end]);
        Console.ForegroundColor = color;
        Console.Write(line[end..]);
    }
}
