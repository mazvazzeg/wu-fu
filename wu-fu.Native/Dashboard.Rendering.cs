namespace WuFu.Native;

internal static partial class Dashboard
{
    internal static string Clean(string text) => new(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
    internal static string Detail(Patch item) =>
        $"{item.Kb,-14} {item.Severity,-10} {(item.Cached ? "Cached" : "Missing"),-7} " +
        (item.Reoffered ? "REOFFERED | " : "") + item.Title;

    private static string Settings(Options o) =>
        $"{o.Module.DisplayName}  Parallel {o.Parallel}  {o.Module.Settings(o)}  Start {o.DefaultAction}";

    private static string Source(Options o) => Clean(o.ConfigPath ?? "Built-in defaults");

    private static string Membership(Target host)
    {
        var labels = host.Groups.AsEnumerable();
        if (host.GroupPath != null) labels = labels.Append(string.Join(" / ", host.GroupPath));
        return Clean(string.Join(", ", labels.DefaultIfEmpty("Command line")));
    }

    internal static string HostDetails(Target host, Row? row)
    {
        string state = row?.State ?? host.SkipReason ?? "Not assessed";
        if (row?.Cycle is { } cycle) state = cycle.Label + " | " + state;
        string role = host.Health is { } health && state.Contains(Clean(health.Details))
            ? host.RoleName + (host.Baseline is { } check ? " | " + check.Details : "") : host.RoleDetails;
        string scan = row?.Result?.Info is { Scan: { } trace } info
            ? $" | {trace.Summary} | {info.SourceLine}" +
              (trace.PriorKbs.Length == 0 ? "" : $" | Prior cache: {trace.PriorKbs}") : "";
        return $"{host.VersionDetails(row?.Version)} | {role} | {state}" + scan;
    }

    private static string[] DetailLines(Target host, Row? row, int width) =>
        HostDetails(host, row).Split(" | ").SelectMany(part => part.Chunk(width).Select(chunk => new string(chunk))).ToArray();

    private static string TargetLine(Target host) =>
        $" {host.Label,-30} {(host.Local ? "Local" : "Remote"),-9} " +
        (host.IsDc ? "AD DC  " : "") + (host.Local ? "Local" : Membership(host)) +
        (host.SkipReason == null ? "" : $"  [Skipped: {host.SkipReason}]");

    internal static string ScanSummary(ScanResult result, UpdateRoute? policy = null) =>
        result is { RestartScheduled: true, Remaining: { } remaining }
            ? $"Restart scheduled. Sign back in within 24h to resume {remaining.Length} update(s)." :
        (result.RestartVerified ? "Restarted. " : result.RestartScheduled ? "Restart scheduled. " :
            result.OnlyManual ? "Skipped. " : result.Installed ? "Installed. " : "") +
        $"{result.Updates.Length} pending | reboot {(result.RebootRequired ? "YES" : "no")}" +
        (result.Updates.Count(p => p.Interactive) is > 0 and var interactive ? $" | INTERACTIVE {interactive}" : "") +
        (result.Updates.Count(p => !p.Interactive && p.ManualReason(policy ?? result.Info?.Route ?? new()) != null) is > 0 and var count
            ? $" | MANUAL {count}" : "");

    internal static (string Text, ConsoleColor Color) HostStatus(Target host, Row? row, UpdateRoute? policy = null)
    {
        if (host.SkipReason != null) return ($"Skip: {host.SkipReason}", ConsoleColor.DarkYellow);
        if (row == null) return ("Not assessed", ConsoleColor.Gray);
        if (!row.Done && host.Health is { } health && row.State.StartsWith("AD DC "))
            return (health.Summary, health.Ready ? ConsoleColor.Green : ConsoleColor.Yellow);
        if (!row.Done) return (JobProgress.Describe(row).Status, ConsoleColor.Yellow);
        if (row.Check is { } check)
        {
            string label = row.ReadyFor switch
            {
                Readiness.Deploy => "Deploy", Readiness.Upgrade => "Upgrade", Readiness.Pair => "Pair",
                Readiness.Scan => "Ready", _ => "Issue"
            };
            var color = row.Failed || check.Health is { Ready: false } ? ConsoleColor.Red :
                !check.Ready || row.ReadyFor != Readiness.Scan ? ConsoleColor.Yellow : ConsoleColor.Green;
            return ($"{label} | {check.Summary}", color);
        }
        if (row.Result is { ReofferedCount: > 0 } flagged)
            return (flagged.RebootRequired ? $"{flagged.ReofferedCount} held | reboot YES" :
                $"{flagged.ReofferedCount} reoffered | {flagged.Updates.Length} left", ConsoleColor.Yellow);
        if (row.LimitReached && row.Result is { } capped)
            return ($"{row.Cycle?.Label} | {capped.Updates.Length} pending", ConsoleColor.Yellow);
        if (row.Cycle != null && row.Result?.RestartScheduled == true) return (row.State, ConsoleColor.Yellow);
        if (row.Failed && row.Result?.Installed == true && row.Result.Warning != null)
            return ("Installed. " + row.Result.Warning, ConsoleColor.Red);
        if (row.Failed && row.Result is { RebootRequired: true, RestartScheduled: false })
            return ("Reboot pending (B) | " + row.State, ConsoleColor.Yellow);
        if (row.Result is { Error: null } result)
        {
            string alert = result.Info?.Scan is { LostOffers: true } trace ? $" | {trace.PriorCount} in prior cache" : "";
            if (host.Baseline is { Ready: false } && !result.RestartVerified) alert += " | Check DC";
            string summary = ScanSummary(result, policy);
            if (row.CleanupWarning) alert += " | RDA uninstall failed";
            else if (row.ReadyFor == Readiness.Deploy) summary += " | RDA removed";
            return (summary + (row.Failed ? " (partial)" : "") + alert,
                row.Failed || result.RebootRequired || alert != "" || summary.Contains("MANUAL") || summary.Contains("INTERACTIVE")
                    ? ConsoleColor.Yellow : ConsoleColor.Green);
        }
        if (row.Failed) return ("Failed: " + row.State.Replace("Skipped: ", ""), ConsoleColor.Red);
        return row.ReadyFor switch
        {
            Readiness.Scan => ("Ready to scan", ConsoleColor.Green),
            Readiness.Deploy => ("Ready to deploy", ConsoleColor.Cyan),
            Readiness.Pair => ("Pair required", ConsoleColor.Yellow),
            Readiness.Upgrade => ("Upgrade required", ConsoleColor.Yellow),
            _ => (row.State, ConsoleColor.Gray)
        };
    }

    private static string Header(TreeAction action, InstallPlan? installation, QueueStatus queue)
    {
        string title = queue.Paused && queue.Workers == 0 && queue.Restarting == 0 ? "UPDATES" : action switch
        {
            TreeAction.Assess => "DEPLOYMENT ASSESSMENT",
            TreeAction.Deploy => "AGENT DEPLOYMENT",
            TreeAction.Install when installation?.PendingOnly == true => "RESTARTING",
            TreeAction.Install when installation?.Restart == true => "INSTALL + RESTART",
            TreeAction.Install => "INSTALLING UPDATES",
            TreeAction.Scan => "SCANNING",
            TreeAction.Mixed => "CONCURRENT TASKS",
            _ => "UPDATES"
        };
        return $" {Build.Banner}   {title}   |   ";
    }

    private static void Draw(Row[] rows, int selected, ListViewport tree, bool detail, int scroll,
        Options options, ReviewSelection review, TreeAction action, string? notice, QueueStatus queue,
        bool busy = false, bool confirming = false, InstallPlan? installation = null)
    {
        int w = Console.WindowWidth - 1, h = Console.WindowHeight - 1, y = 0;
        if (w < 1 || h < 1) return;
        var columns = new HostColumns(w);
        void Line(string text, ConsoleColor color = ConsoleColor.Gray, bool highlight = false, bool? outdated = null)
        {
            if (y >= h) return;
            Console.SetCursorPosition(0, y++);
            Console.BackgroundColor = highlight ? ConsoleColor.DarkBlue : ConsoleColor.Black;
            Console.ForegroundColor = color;
            columns.Write(text.Length > w ? text[..w] : text.PadRight(w), outdated);
        }
        bool running = action != TreeAction.Idle;
        Line(Header(action, installation, queue) + DateTime.Now.ToString("HH:mm:ss"), ConsoleColor.Cyan, true);
        Line(queue.Summary(w), queue.Color);
        var sequence = installation?.Sequence;
        var total = review.Summary();
        int finished = rows.Count(r => r.Done);
        string progress = running ? $"Done {finished}/{rows.Length}" :
            review.HasResults ? $"Done {total.Done}/{review.Total}" : "Hosts";
        string scope = $"{review.Count} marked of {review.Total}";
        if (sequence != null)
        {
            progress = $"Serial plan {finished}/{rows.Length}";
            scope = sequence;
        }
        string estimate = action is TreeAction.Install or TreeAction.Mixed && installation?.PendingOnly != true
            ? $"{JobProgress.Overall(rows),2}% | " : "";
        string backlog = queue.Waiting == 0 || queue.Saved ? "" : $"  WAIT {queue.Waiting}";
        string reboot = queue.Restarting == 0 ? "" : $"  Rebooting {queue.Restarting}";
        string summaryLine = $" {estimate}{progress}{backlog}{reboot} | {scope}";
        string source = $" | Source: {options.Route.Source}";
        Line(summaryLine + (summaryLine.Length + source.Length <= w || installation?.Restart != true ? source : ""), ConsoleColor.Yellow);
        if (review.HasResults)
            Line($" Ready to deploy {total.Deploy}  Ready to scan {total.Scan}  Pair {total.Pair}  Upgrade {total.Upgrade}  Issues {total.Issues}", ConsoleColor.Cyan);
        else Line($" Config  {Source(options)}");
        var settings = Settings(options);
        string proxy = $" Proxy: {options.Route.Proxy ?? "system"}  ";
        if (settings.Length + proxy.Length > w)
            settings = $"Parallel {options.Parallel}  {options.Module.Settings(options)}  Start {options.DefaultAction}";
        if (sequence != null)
            settings = rows.FirstOrDefault(r => !r.Done) is { } active ? $"{active.Host.Label}  {active.State}" : "Finishing plan";
        Line(proxy + settings, ConsoleColor.White);
        var batch = running ? rows.Select(r => r.Host.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        Line(columns.Header("     GROUP / HOST"), ConsoleColor.Cyan);
        Line(Prompt.Rule(w), ConsoleColor.DarkCyan);
        var focus = review.Entries[selected];
        var focusedHost = focus.Members[0];
        var focusedRow = review.Status(focusedHost);
        int extra = detail && !focus.IsGroup ? Math.Clamp(h / 4, 1, 7) : 0;
        int capacity = Math.Max(1, h - 11 - extra);
        int first = tree.Show(selected, review.Entries.Count, capacity);
        for (int i = first; i < Math.Min(review.Entries.Count, first + capacity); i++)
        {
            var entry = review.Entries[i];
            int count = review.MarkedIn(entry);
            string mark = count == 0 ? "[ ]" : count == entry.Members.Length ? "[x]" : "[-]";
            string indent = new(' ', Math.Min(entry.Depth * (w < 88 ? 1 : 2), columns.NameWidth / 3));
            string text;
            ConsoleColor color;
            bool? outdated = null;
            if (entry.IsGroup)
            {
                var summary = review.Summary(entry.Members);
                string prefix = $" {indent}{(entry.Collapsed ? ">" : "v")} {mark} ";
                string label = $"{Clean(entry.Label)} ({count}/{entry.Members.Length})";
                string stats = review.HasResults
                    ? $"{summary.Done}/{entry.Members.Length}  Deploy {summary.Deploy}  Scan {summary.Scan}  Issues {summary.Issues}" : "";
                var updates = review.UpdateSummary(entry.Members);
                if (updates.Scanned > 0)
                    stats = $"{updates.Scanned}/{entry.Members.Length}  Pending {updates.Pending}  Reboot {updates.Reboots}  Issues {summary.Issues}";
                if (stats.Length > columns.StatusWidth)
                    stats = updates.Scanned > 0
                        ? $"{updates.Scanned}/{entry.Members.Length} Pend{updates.Pending} Boot{updates.Reboots} !{summary.Issues}"
                        : $"{summary.Done}/{entry.Members.Length} Dep{summary.Deploy} Scan{summary.Scan} !{summary.Issues}";
                var group = JobProgress.Group(review, entry.Members, batch, columns.StatusWidth);
                if (action == TreeAction.Install && group.Jobs.Length != 0) stats = group.Jobs;
                text = columns.Group(prefix + label, group.Label, stats);
                color = ConsoleColor.Cyan;
            }
            else
            {
                var host = entry.Members[0];
                var row = review.Status(host);
                var status = HostStatus(host, row, options.Route);
                if (status.Text.Length > columns.StatusWidth && status.Text.Contains("INTERACTIVE") &&
                    row?.Result is { Error: null } pending)
                    status.Text = $"{pending.Updates.Length} pend INTERACTIVE {pending.Updates.Count(p => p.Interactive)} {(pending.RebootRequired ? "Boot!" : "Boot-")}";
                else if (status.Text.Length > columns.StatusWidth && status.Text.Contains("MANUAL") &&
                    row?.Result is { Error: null } scan)
                {
                    int manualCount = scan.Updates.Count(p => p.ManualReason(options.Route) != null);
                    status.Text = $"{scan.Updates.Length} pend MANUAL {manualCount} {(scan.RebootRequired ? "Boot!" : "Boot-")}";
                }
                outdated = host.Outdated(row?.Version);
                text = columns.Host(host, row, $" {indent}  {mark} {(host.IsDc ? "AD DC " : "")}", "",
                    JobProgress.Describe(row).Label, status.Text);
                color = status.Color;
            }
            Line(text, i == selected ? ConsoleColor.White : color, i == selected, outdated);
        }
        while (y < h - 4 - extra) Line("");
        if (extra != 0)
        {
            var lines = DetailLines(focusedHost, focusedRow, Math.Max(1, w - 2));
            int start = Math.Min(scroll, Math.Max(0, lines.Length - extra));
            for (int i = start; i < start + extra; i++)
                Line(i < lines.Length ? " " + lines[i] : "",
                    focusedRow?.Failed == true ? ConsoleColor.Red : ConsoleColor.White);
        }
        Line(Prompt.Rule(w), ConsoleColor.DarkCyan);
        var context = focus.IsGroup ? $"Group   {Clean(focus.Label)}" :
            $"Host   {focusedHost.Label}{(focusedHost.IsDc ? "   AD DC" : "")}";
        var hint = queue.Saved ? "F7 Restore saved queue" :
            queue.Paused ? "F8 resumes JOB. HOLD stays parked." :
            queue.Jobs == 0 && queue.Held > 0 ? "F7 then G to start all HOLD entries" :
            review.Count == 0 ? "Space marks a host or group" : "A Assess   S Scan   F5 Fresh scan + install";
        Line(" " + (notice ?? (detail ? "Host details   Tree actions still use marked hosts.   Esc Close" : context + "   |   " + hint)),
            notice != null ? ConsoleColor.Yellow : ConsoleColor.Cyan);
        Line(detail ? " Cursors Scroll   Home/End First/last line    Esc Close details   F1 Help" :
            SelectionKeys.Hint(w, "Open", queue), ConsoleColor.White);
        Line(confirming ? " Confirm deployment" : busy ? " Esc Cancel" :
            w < 124 ? " F2 Actions  F9 Menu  A Assess  P Deploy  S Scan  i Install  F5 JOB  F6 HOLD" :
            $" F2 Actions   F9 Menu   A Assess   P Deploy   S Scan   i Install   F5 JOB   F6 HOLD   Shift+I/F5/F6 {(options.AlwaysRestart ? "always reboot" : "reboot if needed")}   Q Quit", ConsoleColor.White, true);
    }
}
