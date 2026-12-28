namespace WuFu.Native;

internal static class HistoryView
{
    private static IEnumerable<string> Wrap(string line, int width)
    {
        line = Dashboard.Clean(line);
        while (line.Length > width)
        {
            int split = line.LastIndexOf(' ', width);
            if (split < width / 3 || split <= 0) split = width;
            yield return line[..split];
            line = line[split..].TrimStart();
        }
        yield return line;
    }

    internal static async Task Show(RunArchive archive, ReportMail mail, CancellationToken ct)
    {
        var runs = new List<RunReport>();
        int selected = 0, scroll = 0;
        bool detail = false, confirm = false, html = mail.Html;
        string? status = null;
        void Load()
        {
            Guid? current = runs.ElementAtOrDefault(selected)?.Id;
            runs.Clear();
            int unreadable = 0;
            try
            {
                foreach (var id in archive.List())
                {
                    try { runs.Add(archive.Read(id)); }
                    catch (Exception) { unreadable++; }
                }
                status = unreadable == 0 ? null : $"{unreadable} unreadable report(s) skipped.";
            }
            catch (Exception ex) { status = "Cannot read history. " + ex.Message; }
            runs.Sort((a, b) => b.Started.CompareTo(a.Started));
            selected = runs.FindIndex(r => r.Id == current);
            if (selected < 0) { detail = false; selected = 0; }
        }
        Load();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var size = (Console.WindowWidth, Console.WindowHeight);
            int w = Math.Max(1, size.Item1 - 1), h = Math.Max(1, size.Item2 - 1);
            int page = Math.Max(1, h - 5);
            void Line(int y, string value, ConsoleColor fg = ConsoleColor.Gray, ConsoleColor bg = ConsoleColor.Black)
            {
                if (y < 0 || y >= h) return;
                Console.SetCursorPosition(0, y);
                Console.ForegroundColor = fg;
                Console.BackgroundColor = bg;
                Console.Write(Dashboard.Clean(value).PadRight(w)[..w]);
                Console.ResetColor();
            }
            var run = runs.ElementAtOrDefault(selected);
            var lines = detail ? ReportText.Lines(run!).SelectMany(line => Wrap(line, w)).ToArray() : [];
            int last = detail ? Math.Max(0, lines.Length - page) : Math.Max(0, runs.Count - 1);
            int first = Math.Max(0, selected - page + 1);
            scroll = Math.Clamp(scroll, 0, detail ? last : 0);
            string format = html ? "HTML" : "text";
            Line(0, $" {Build.Banner}   HISTORY   |   {runs.Count} {(runs.Count == 1 ? "run" : "runs")}", ConsoleColor.White, ConsoleColor.DarkBlue);
            Line(1, detail ? $" {run!.Summary}   |   {scroll + 1}-{Math.Min(scroll + page, lines.Length)}/{lines.Length}" :
                " STARTED              RESULT                          OPERATION", ConsoleColor.Cyan);
            Line(2, Prompt.Rule(w), ConsoleColor.DarkCyan);
            for (int i = 0; i < page; i++)
            {
                int index = first + i;
                if (detail) Line(3 + i, lines.ElementAtOrDefault(scroll + i) ?? "");
                else if (index >= runs.Count) Line(3 + i, i == 0 ? " No update runs recorded yet." : "");
                else
                {
                    var r = runs[index];
                    Line(3 + i, $" {r.Started.LocalDateTime:yyyy-MM-dd HH:mm:ss}  {r.Summary,-30}  {r.Operation}",
                        r.Outcome switch { "Success" => ConsoleColor.Green, "Failed" => ConsoleColor.Red, _ => ConsoleColor.Yellow },
                        selected == index ? ConsoleColor.DarkBlue : ConsoleColor.Black);
                }
            }
            Line(h - 2, status == null ? Prompt.Rule(w) : " " + status, status == null ? ConsoleColor.DarkCyan : ConsoleColor.Yellow);
            Line(h - 1, detail ? $" Up/Down PgUp/PgDn   E Email ({format})   F Format   R Refresh   Esc Back" :
                " Up/Down PgUp/PgDn   Enter Report   R Refresh   Esc Back", ConsoleColor.White, ConsoleColor.DarkBlue);
            bool visible = confirm && Prompt.Box("EMAIL UPDATE REPORT?",
                $"{run!.Operation}   {run.Summary}\n{ReportText.Stamp(run.Started)}\nFrom  {mail.From}\nTo    {mail.To}\n" +
                $"{mail.Server}:{mail.Port}   {(mail.StartTls ? "STARTTLS" : "NO ENCRYPTION")}   {format}\n" +
                $"SMTP credential  {(mail.Credential == "" ? "anonymous" : mail.Credential)}\nIncludes host names, versions and update results.",
                "[Y] Send report    [Esc] Cancel", true);
            while (!Console.KeyAvailable && size == (Console.WindowWidth, Console.WindowHeight)) await Task.Delay(50, ct);
            if (size != (Console.WindowWidth, Console.WindowHeight)) continue;
            var input = Console.ReadKey(true);
            if ((input.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) != 0) continue;
            var key = input.Key;
            status = null;
            if (confirm)
            {
                if (key == ConsoleKey.Escape) confirm = false;
                else if (visible && key == ConsoleKey.Y)
                {
                    confirm = false;
                    try
                    {
                        if (mail.Credential.Length > 0) await CredentialPrompt.EnsureSmtpAsync(mail.Credential, ct);
                        Prompt.Band(h - 1, " Sending report to SMTP server...");
                        await mail.Send(run!, html, ct);
                        status = "Report accepted by SMTP server.";
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { status = "Email cancelled."; }
                    catch (Exception ex) { status = "Email failed. " + ex.GetBaseException().Message; }
                }
                continue;
            }
            if (key == ConsoleKey.Escape)
            {
                if (!detail) return;
                detail = false;
            }
            else if (key == ConsoleKey.R) Load();
            else if (!detail && key == ConsoleKey.Enter && run != null) detail = true;
            else if (detail && key == ConsoleKey.F) html = !html;
            else if (detail && key == ConsoleKey.E)
            {
                try { mail.Validate(); confirm = true; }
                catch (InvalidOperationException ex) { status = ex.Message; }
            }
            else
            {
                int current = detail ? scroll : selected;
                int next = Math.Clamp(key switch
                {
                    ConsoleKey.Home => 0, ConsoleKey.End => last,
                    ConsoleKey.PageUp => current - page, ConsoleKey.PageDown => current + page,
                    ConsoleKey.UpArrow => current - 1, ConsoleKey.DownArrow => current + 1, _ => current
                }, 0, last);
                if (detail) scroll = next;
                else selected = next;
            }
        }
    }
}
