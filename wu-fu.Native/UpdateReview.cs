namespace WuFu.Native;

internal sealed class UpdateReview(Row initial)
{
    private Row row = initial;
    private ScanResult result => row.Result!;
    private int index;
    private readonly ListViewport viewport = new();
    private readonly HashSet<int> marked = [];
    private string? notice;
    public bool Closed { get; private set; }
    internal Patch? PendingRelease { get; private set; }
    internal string HostLabel => row.Host.Label;
    internal Target Host => row.Host;
    internal bool ShowingInfo { get; private set; }
    internal bool HasUpdates => result.Updates.Length != 0;
    internal bool CanQueue => HasUpdates && (!result.RebootRequired || Host.Ssh != null) && (!row.Failed || row.OnlyReoffers) &&
        (marked.Count > 0 || !HighlightHeld && !result.Updates[index].PackageHeld);
    internal bool HasMarks => marked.Count != 0;
    internal bool HighlightHeld => result.Updates.Length > 0 && result.Updates[index].Reoffered;
    internal bool CanForce => result.Updates.Length > 0 && Selection().Any(ForceCandidate) && !Selection().Any(p => p.Interactive);
    internal InstallPlan RebootPlan() => InstallPlan.Reboot(row);
    private IEnumerable<Patch> Selection() => marked.Count == 0 ? [result.Updates[index]] :
        result.Updates.Where((_, i) => marked.Contains(i));
    private static bool ForceCandidate(Patch patch) => !patch.Reoffered && !patch.Interactive &&
        (patch.MayPrompt || patch.NeedsEula);
    internal void Notify(string message) => notice = message;
    internal InstallPlan? SelectionForQueue(bool restart = false, bool highlighted = false) =>
        result.Updates.Length == 0 || !highlighted && marked.Count == 0 ? null :
        InstallPlan.Single(row, Selection().ToArray(), restart);

    internal Row? ConfirmRelease(bool confirmed, HoldStore holds, Func<Row, bool> log)
    {
        var patch = PendingRelease;
        PendingRelease = null;
        if (!confirmed || patch?.Identity is not { } id) return null;
        try { holds.Release(row.Host, id); }
        catch (Exception ex)
        {
            notice = "Release failed. " + Dashboard.Clean(ex.Message);
            return null;
        }
        var offers = result.Updates.Select(p => p.Identity == id ? p with { Reoffered = false } : p).ToArray();
        int remaining = offers.Count(p => p.Reoffered);
        string? warning = result.Warning;
        var prior = InstallHistory.HoldWarning(result.ReofferedCount);
        if (warning?.StartsWith(prior, StringComparison.Ordinal) == true)
            warning = warning[prior.Length..].Trim() is { Length: > 0 } other ? other : null;
        if (remaining > 0 && warning == null) warning = InstallHistory.HoldWarning(remaining);
        var scan = result with { Updates = offers, Warning = warning };
        row = row with { Result = scan, Completed = row.Completed?.Where(p => p != id).ToArray(),
            Failed = warning != null || scan.Error != null || row.LimitReached,
            State = Dashboard.ScanSummary(scan) + (warning == null ? "" : " | " + warning) };
        notice = log(row with { State = $"HOLD RELEASED | {patch.Kb} | {id.Id:D}/{id.Revision} | {patch.Title}" })
            ? "Hold released. No installation started." : "Hold released. Unable to write the log.";
        return row;
    }

    public InstallPlan? Input(ConsoleKey key, bool canInstall, bool shift = false, UpdateRoute? policy = null)
    {
        notice = null;
        if (PendingRelease != null) return null;
        if (key is ConsoleKey.F3 or ConsoleKey.I)
        {
            if (HasUpdates) ShowingInfo = !ShowingInfo;
            return null;
        }
        if (key == ConsoleKey.Escape && ShowingInfo) { ShowingInfo = false; return null; }
        if (key == ConsoleKey.Escape) { Closed = true; return null; }
        if (Host.Ssh != null && key == ConsoleKey.F)
        {
            notice = "Linux packages cannot be forced. Use F5 to queue selected versions.";
            return null;
        }
        if (key == ConsoleKey.B && canInstall) return InstallPlan.Reboot(row);
        if (result.Updates.Length == 0) return null;
        if (key == ConsoleKey.R)
        {
            if (!canInstall) notice = "Wait for the current operation to finish.";
            else if (!result.Updates[index].Reoffered) notice = "Highlight a held update to release it.";
            else PendingRelease = result.Updates[index];
            return null;
        }
        index = viewport.Move(key, index, result.Updates.Length);
        if (SelectionKeys.Apply(key, marked, Enumerable.Range(0, result.Updates.Length)
            .Where(i => !result.Updates[i].Reoffered && !result.Updates[i].PackageHeld)))
        {
            if (marked.Count == 0) notice = " No marks. Queue commands use the highlighted update unless held.";
            return null;
        }
        if (key is ConsoleKey.Spacebar or ConsoleKey.Enter)
        {
            if (result.Updates[index].PackageHeld)
            {
                notice = "Held by APT on this host. WU-FU will not override the hold.";
                return null;
            }
            if (result.Updates[index].Reoffered)
            {
                notice = "Held after successful installation. Press R to release this revision.";
                return null;
            }
            if (!marked.Add(index)) marked.Remove(index);
            if (key != ConsoleKey.Enter) index = Math.Min(index + 1, result.Updates.Length - 1);
        }
        else if (key == ConsoleKey.F)
        {
            if (result.Updates[index].Reoffered && marked.Count == 0) notice = "Held after install. Press R to release.";
            else if (!canInstall) notice = "Install unavailable while other operations are running.";
            else
            {
                var selected = Selection().ToArray();
                if (selected.Any(p => p.Interactive))
                    notice = "Silent install failed. Unmark INTERACTIVE updates or rescan to retry.";
                else if (!selected.Any(ForceCandidate))
                    notice = "Include a MANUAL update or use F5 for ordinary updates.";
                else return InstallPlan.ForceOnce(row, selected, shift, policy ?? result.Info?.Route ?? new());
            }
        }
        return null;
    }

    public void Draw(UpdateRoute policy, QueueStatus queue)
    {
        int w = Math.Max(1, Console.WindowWidth - 1), h = Console.WindowHeight - 1, y = 0;
        void Line(string message, ConsoleColor color = ConsoleColor.Gray, bool highlight = false)
        {
            if (y >= h) return;
            Console.SetCursorPosition(0, y++);
            Console.BackgroundColor = highlight ? ConsoleColor.DarkBlue : ConsoleColor.Black;
            Console.ForegroundColor = color;
            string clean = Dashboard.Clean(message);
            Console.Write(clean.Length > w ? clean[..w] : clean.PadRight(w));
        }
        void Wrap(string message, ConsoleColor color)
        {
            while (message.Length > 0 && y < h - 4)
            {
                int width = Math.Min(w, message.Length);
                if (width < message.Length && message.LastIndexOf(' ', width) is > 0 and var split)
                    width = split;
                Line(message[..width], color);
                message = message[width..].TrimStart();
            }
        }

        if (result is PackageScan linux)
        {
            Line($" {Build.Banner}   {linux.Provider} UPDATES   {marked.Count}/{linux.Offers.Length} marked" +
                (!HasMarks && CanQueue ? "   Using highlight" : ""), ConsoleColor.Cyan, true);
            Line(queue.Summary(w), queue.Color);
            Wrap($" {Host.Label}   {Host.Linux?.ShortName}   {linux.Summary}", ConsoleColor.White);
            if (linux.Health?.Problem != null) Wrap(" " + linux.Health.Report, ConsoleColor.Red);
            if (linux.PartialRepositories) Wrap(" " + PackageScan.RepositoryWarning, ConsoleColor.Yellow);
            if (linux.KeptUnknown) Wrap(" " + PackageScan.KeptWarning, ConsoleColor.Yellow);
            if (Host.RepositoryIssues.Length > 0) Wrap(" " + Host.RepositoryIssues[0] +
                (Host.RepositoryIssues.Length > 1 ? " (more in host details)" : ""), ConsoleColor.Yellow);
            if (linux.CachedIndex) Wrap(" Cached indexes may be stale. Use sudo, su or root to refresh.", ConsoleColor.Yellow);
            Line(Prompt.Rule(w), ConsoleColor.DarkCyan);
            if (HasUpdates)
            {
                var selected = linux.Offers[index];
                string text = $" {index + 1}/{linux.Offers.Length}  " +
                    (selected.KeptReason == null && linux.KeptBack.Contains(result.Updates[index].Identity!) ?
                        "KEPT BACK (APT dependency conflict)  " : "") +
                    (ShowingInfo ? selected.Details : selected.Summary);
                int detailRows = Math.Min(ShowingInfo ? 5 : 2, (text.Length + w - 1) / w + 1);
                int slots = Math.Max(1, h - y - 5 - detailRows);
                int first = viewport.Show(index, linux.Offers.Length, slots);
                Line(PackageLine(w, null), ConsoleColor.Cyan);
                for (int i = first; i < Math.Min(linux.Offers.Length, first + slots); i++)
                {
                    var item = linux.Offers[i];
                    bool kept = linux.KeptBack.Contains(result.Updates[i].Identity!);
                    Line(PackageLine(w, item, marked.Contains(i), result.Updates[i].Reoffered, kept), kept || item.Held == true || result.Updates[i].Reoffered ? ConsoleColor.Yellow :
                        i == index ? ConsoleColor.White : ConsoleColor.Gray, i == index);
                }
                while (y < h - 4 - detailRows) Line("");
                Wrap(text, ConsoleColor.White);
            }
            else Line(linux.CachedIndex ? " No upgrades in cached indexes." : " No pending upgrades.", ConsoleColor.Green);
            while (y < h - 4) Line("");
            Line(Prompt.Rule(w), ConsoleColor.DarkCyan);
            Line(" " + (notice ?? (ShowingInfo ? "Package information   Esc closes details." :
                HighlightHeld ? "Reoffered after installation. R releases this revision." :
                HasUpdates ? "F5 Queue selection   F6 Hold   Shift allows restart   S Rescan" :
                linux.RebootRequired ? "B Restart pending   S Rescan" : "S Rescan   Esc Return to tree")), notice == null ? ConsoleColor.Cyan : ConsoleColor.Yellow);
            Line(HasUpdates ? SelectionKeys.Hint(w, "Toggle") : " Esc Return to tree", ConsoleColor.White);
            Line("");
            return;
        }

        string target = !HasMarks && result.Updates.Length > 0 && !result.Updates[index].Reoffered ? "   Using highlight" : "";
        Line($" {Build.Banner}   UPDATES   {marked.Count}/{result.Updates.Length} marked{target}", ConsoleColor.Cyan, true);
        Line(queue.Summary(w), queue.Color);
        Wrap($" {row.Host.Label}   {(row.Failed ? row.State : Dashboard.ScanSummary(result, policy))}", row.Failed ? ConsoleColor.Red : ConsoleColor.White);
        Wrap(" " + row.Host.VersionDetails(row.Version), ConsoleColor.Cyan);
        Wrap(" Role: " + row.Host.RoleName, ConsoleColor.Cyan);
        if (row.Host.Baseline is { } check)
        {
            var text = check.Details;
            if (text.Length > w * Math.Clamp(h - y - 10, 1, 4))
                text = $"Assessment: {check.Summary}. Esc then F3 for details.";
            Wrap(" " + text, check.Ready ? ConsoleColor.Green : ConsoleColor.Yellow);
        }
        if (row.Host.Health is { } health)
            Wrap(" After restart: " + health.Details, health.Ready ? ConsoleColor.Green : ConsoleColor.Yellow);
        if (result.Info is { } info)
        {
            Wrap(" " + info.SourceLine, ConsoleColor.Cyan);
            Wrap(" " + info.ProxyLine, ConsoleColor.Cyan);
            if (info.Scan is { } trace)
                Wrap(" " + trace.Summary, trace.LostOffers ? ConsoleColor.Yellow : ConsoleColor.Cyan);
        }
        Line(Prompt.Rule(w), ConsoleColor.DarkCyan);
        if (result.Updates.Length > 0)
        {
            var item = result.Updates[index];
            string title = item.Reoffered ? $" REOFFERED | {item.Identity?.Id:D}/{item.Identity?.Revision} | {item.Title}" :
                item.Interactive ? $" INTERACTIVE | Silent install unavailable. Review on the host. | {item.Title}" :
                item.ManualReason(policy) is { } reason ? $" MANUAL ({(policy.AbortInteractive ? "abort" : "skip")}) | {reason} | {item.Title}" :
                item.MayPrompt && policy.ForceInteractive ? $" FORCED | Try silent installation separately | {item.Title}" :
                $" {index + 1}/{result.Updates.Length}   {item.Title}";
            if (ShowingInfo) title = $" {item.Kb}   {item.Severity}   {(item.Cached ? "Cached" : "Not cached")}   " +
                $"ID {item.Identity?.Id:D} rev {item.Identity?.Revision}   {title}";
            int detailRows = Math.Min(ShowingInfo ? 5 : 2, (title.Length + w - 1) / w);
            int slots = Math.Max(1, h - y - 5 - detailRows);
            int first = viewport.Show(index, result.Updates.Length, slots);
            Line("     KB             SEVERITY   CACHE   TITLE", ConsoleColor.Cyan);
            for (int i = first; i < Math.Min(result.Updates.Length, first + slots); i++)
            {
                var patch = result.Updates[i];
                string label = patch.Label(policy);
                Line((patch.Reoffered ? " [!] " : marked.Contains(i) ? " [x] " : " [ ] ") +
                    (label == "" ? "" : label + "  ") + Dashboard.Detail(patch),
                    patch.Reoffered || label != "" ? ConsoleColor.Yellow : i == index ? ConsoleColor.White : ConsoleColor.Gray, i == index);
            }
            while (y < h - 4 - detailRows) Line("");
            Wrap(title, ConsoleColor.White);
        }
        else if (result.Info?.Scan is { LostOffers: true } prior)
            Wrap($" No current offers. Prior WUA cache had {prior.PriorCount}. {prior.PriorKbs}", ConsoleColor.Yellow);
        else if (!row.Failed) Line(" No pending updates.", ConsoleColor.Green);
        y = Math.Max(0, Math.Min(y, h - 4));
        while (y < h - 4) Line("");
        Line(Prompt.Rule(w), ConsoleColor.DarkCyan);
        string hint = HighlightHeld && !HasMarks ? "Held after install. R releases the highlighted revision." :
            result.RebootRequired ? "Reboot pending. B requests a restart." :
            CanForce ? "MANUAL selection. F tries a silent install. Shift+F allows reboot." :
            ShowingInfo ? "Update information   Esc closes details." :
            HasUpdates ? "Queue the marked updates, or the highlighted update when none are marked." : "No updates to select.";
        Line(" " + (notice ?? hint), notice == null ? ConsoleColor.Cyan : ConsoleColor.Yellow);
        Line(HasUpdates ? SelectionKeys.Hint(w, "Toggle") : " Esc Return to tree", ConsoleColor.White);
        Line("");
    }

    internal static string PackageLine(int width, LinuxPackage? item, bool marked = false, bool reoffered = false, bool kept = false)
    {
        static string Fit(string field, int n) => field.Length < n ? field.PadRight(n) : field[..(n - 2)] + "~ ";
        int name = Math.Clamp(width / 4, 14, 38);
        int version = Math.Clamp((width - name - 25) / 2, 10, 36);
        string prefix = item == null ? "     " : marked ? " [x] " : " [ ] ";
        return prefix + Fit((reoffered ? "HOLD " : item?.Held == true ? "HELD " : kept ? "KEPT " : "") + (item?.Name ?? "PACKAGE"), name) +
            Fit(item?.Architecture ?? "ARCH", 9) + Fit(item?.Installed ?? "INSTALLED", version) +
            Fit(item?.Candidate ?? "CANDIDATE", version) + (item?.Repository ?? "REPOSITORY");
    }
}

internal static class UpdateLog
{
    internal static string Entry(Row row, InstallChoice? requested)
    {
        string operation = row.InstallOperation is Guid id ? $" | op={id:D}" : "";
        if (row.Host.Ssh != null)
        {
            int port = row.Host.LinuxRdaPort;
            bool paired = port != 0 || row.Host.LinuxEnrolled || row.Host.RequiredLinuxAgent != null;
            string transport = paired ? "Linux RDA (mTLS)" : "SSH";
            string endpoint = paired
                ? row.Host.Address + (port == 0 ? "" : $":{port}") +
                    (row.Host.ReportedAgent is { } version ? $" | RDA {version}" : "")
                : row.Host.Ssh.Endpoint(row.Host);
            if (row.Done && row.Host.Linux is { } linux) endpoint += $" | {linux.Details}";
            string partial = row.Result is PackageScan { PartialRepositories: true } ? " | " + PackageScan.RepositoryWarning : "";
            return Dashboard.Clean($"{DateTimeOffset.Now:O} | {row.Host.Name} | {transport} | {row.State} | {endpoint}{operation}{partial}");
        }
        string action = row.Check != null ? "assessment" : requested == null ? (row.Result == null ? "inventory" : "scan") :
            requested.NeedsScan ? "plan-scan" : requested.PendingOnly ? "reboot-only" : (requested.Restart ? "install+restart" : "install") +
            (row.Done || row.Result != null ? " " + string.Join(",", requested.Ids.Select(id => $"{id.Id:D}/{id.Revision}")) : "");
        if (requested?.Cycle is { } cycle) action += " | " + cycle.Label;
        var info = row.Result?.Info;
        string details = info == null ? "" : $" | {info.SourceLine} | {info.ProxyLine}";
        if (row.Done && row.Host.WindowsLabel(release: true) is { } windows && windows != "-")
            details += $" | Windows {windows}";
        if (info?.Scan is { } trace)
        {
            string offered = string.Join(", ", row.Result!.Updates.Select(p =>
                string.IsNullOrEmpty(p.Kb) ? p.Identity?.Id.ToString() : p.Kb));
            details += $" | {trace.Summary} | Prior KBs: {trace.PriorKbs} | Fresh KBs: {offered}";
        }
        if (row.Result?.Packages is { } receipts)
            foreach (var p in receipts.Where(p => p.Skipped))
                details += $" | Skipped {(p.Interactive ? "(INTERACTIVE) " : "")}{p.Identity.Id:D}/{p.Identity.Revision} | {p.Error}";
        if (row.Check is { } check) details += $" | {check.Summary} | {check.Details}";
        string role = row.Host.IsDc ? $" | AD DC | {row.Host.RoleName}" : "";
        return Dashboard.Clean($"{DateTimeOffset.Now:O} | {row.Host.Label} | {row.Version} | {action} | {row.State}{role}{details}{operation}");
    }

    private static readonly string LogDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wu-fu", "logs");
    private static readonly object LogLock = new();

    public static bool Write(Row row, InstallChoice? requested) => Append(LogDirectory, row, requested);

    internal static bool Rotation(string message) => AppendText(LogDirectory,
        $"{DateTimeOffset.Now:O} | controller rotation | {Dashboard.Clean(message)}" + Environment.NewLine);

    internal static bool Replication(Target host, RepadminOutput output, string? directory = null)
    {
        string prefix = Dashboard.Clean($"{DateTimeOffset.Now:O} | {host.Label} | repadmin | ");
        var text = new System.Text.StringBuilder(prefix).AppendLine(Dashboard.Clean(output.Status));
        void Lines(string stream, string value)
        {
            using var reader = new StringReader(value);
            while (reader.ReadLine() is { } line)
                if (line.Length != 0) text.Append(prefix).Append(stream).Append(" | ").AppendLine(Dashboard.Clean(line));
        }
        Lines("stdout", output.Stdout);
        Lines("stderr", output.Stderr);
        return AppendText(directory ?? LogDirectory, text.ToString(), host.Name);
    }

    internal static bool Append(string directory, Row row, InstallChoice? requested) =>
        AppendText(directory, Entry(row, requested) + Environment.NewLine, row.Host.Name);

    private static string HostFile(string name)
    {
        string key = name.ToLowerInvariant();
        if (key.Length is > 0 and <= 100 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            return key;
        return "~" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
    }

    private static bool AppendText(string directory, string text, string? host = null)
    {
        string day = DateTime.Now.ToString("yyyyMMdd");
        lock (LogLock)
        {
            bool written = AppendFile(directory, $"updates-{day}.log", text);
            if (host != null)
                written &= AppendFile(Path.Combine(directory, "hosts"), $"updates-{HostFile(host)}-{day}.log", text);
            return written;
        }
    }

    private static bool AppendFile(string directory, string file, string text)
    {
        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, file), text);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
