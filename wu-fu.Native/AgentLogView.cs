using System.Text;

namespace WuFu.Native;

internal static class AgentLogView
{
    private const string Upgrade = "Log viewing needs RDA build 105 or later. Use P to upgrade the agent.";

    private static async Task<byte[]> Fetch(Target host, int port, bool previous, CancellationToken ct)
    {
        if (host.Local || host.SkipReason != null) throw new InvalidOperationException("Select a paired remote host.");
        string action = previous ? AgentLog.Previous : AgentLog.Current;
        using var controller = Identity.Controller(false);
        // A log read never deploys, upgrades, rotates keys or falls back to SSH.
        if (host.Ssh != null)
        {
            var pair = LinuxPairing.Find(host) ?? throw new InvalidOperationException("Linux RDA pairing missing.");
            try
            {
                var reply = await new LinuxClient(host, port, pair.Agent, controller).Call(new(action), ct);
                return reply.Log ?? throw new InvalidDataException(Upgrade);
            }
            catch (InvalidOperationException ex) when (ex.Message == "Invalid Linux RDA request.")
            { throw new InvalidOperationException(Upgrade); }
        }
        string pin = Identity.Known(host.Name) ?? throw new InvalidOperationException("RDA pairing missing.");
        var response = await Remote.Request(host.Address, port, controller, pin, action, ct);
        if (response.Error != null && response.Error != "Unsupported action")
            throw new InvalidOperationException(response.Error);
        if (response.Protocol != 1 || response.Log == null) throw new InvalidDataException(Upgrade);
        return response.Log;
    }

    internal static string Decode(byte[] data)
    {
        if (data.Length > AgentLog.MaxSnapshot) throw new InvalidDataException("Agent log exceeds the snapshot limit.");
        var text = Encoding.UTF8.GetString(data).Replace("\r\n", "\n");
        return string.Create(text.Length, text, (output, source) =>
        {
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                output[i] = c != '\n' && (char.IsControl(c) || c is '\u2028' or '\u2029' ||
                    char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ? ' ' : c;
            }
        });
    }

    internal static List<(int Start, int Length, bool Error)> Layout(string text, int width)
    {
        var rows = new List<(int, int, bool)>();
        width = Math.Max(1, width);
        for (int start = 0; start < text.Length;)
        {
            int end = text.IndexOf('\n', start);
            if (end < 0) end = text.Length;
            var line = text.AsSpan(start, end - start);
            bool error = line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("NOT verified", StringComparison.Ordinal) || line.Contains("| E: ", StringComparison.Ordinal) ||
                line.Contains("| Err:", StringComparison.Ordinal) || line.Contains("| W: ", StringComparison.Ordinal) ||
                line.Contains("WARNING:", StringComparison.Ordinal);
            for (int i = start; i < end; i += width)
                rows.Add((i, Math.Min(width, end - i), error));
            start = end + 1;
        }
        return rows;
    }

    internal static async Task Show(Target host, int port, CancellationToken ct)
    {
        bool previous = false, reload = true;
        string text = "";
        string? failure = null;
        int top = 0, page = 1, width = 0;
        var rows = Layout("", 1);
        Console.Clear();
        try
        {
            while (true)
            {
                string title = $" RDA LOG   {host.Label}   |   {(previous ? "rda.log.1" : "rda.log")}   |   UTC";
                if (reload)
                {
                    ConsoleForm.Line(0, title + "   Reading...   Esc Cancel", ConsoleColor.White, true);
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    bool cancelled = false;
                    try
                    {
                        var pending = Fetch(host, port, previous, read.Token);
                        while (!pending.IsCompleted && !read.IsCancellationRequested)
                        {
                            if (Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Escape)
                            {
                                cancelled = true;
                                read.Cancel();
                                break;
                            }
                            await Task.WhenAny(pending, Task.Delay(50, read.Token));
                        }
                        text = Decode(await pending);
                        failure = null;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        failure = "Cannot read log. " + Dashboard.Clean(ex.Message);
                        text = "";
                    }
                    if (cancelled) return;
                    reload = false;
                    width = 0;
                }
                void Draw()
                {
                    int w = Math.Max(1, Console.WindowWidth - 1);
                    int h = Math.Max(1, Console.WindowHeight - 1);
                    bool tail = top + page >= rows.Count;
                    page = Math.Max(1, h - 4);
                    if (w != width)
                    {
                        int anchor = top < rows.Count ? rows[top].Start : 0;
                        rows = Layout(failure ?? text, w);
                        top = width == 0 ? rows.Count : Math.Max(0, rows.FindLastIndex(r => r.Start <= anchor));
                        width = w;
                    }
                    top = Math.Clamp(tail ? rows.Count : top, 0, Math.Max(0, rows.Count - page));
                    ConsoleForm.Line(0, title, ConsoleColor.White, true);
                    ConsoleForm.Line(1, Prompt.Rule(w), ConsoleColor.DarkCyan);
                    for (int i = 0; i < page; i++)
                    {
                        if (top + i >= rows.Count)
                            ConsoleForm.Line(2 + i, i == 0 ? " No entries in this log." : "");
                        else
                        {
                            var row = rows[top + i];
                            ConsoleForm.Line(2 + i, (failure ?? text).Substring(row.Start, row.Length),
                                failure != null || row.Error ? ConsoleColor.Yellow : ConsoleColor.Gray);
                        }
                    }
                    ConsoleForm.Line(h - 2, Prompt.Rule(w), ConsoleColor.DarkCyan);
                    ConsoleForm.Line(h - 1, $" Esc Back   F5 Refresh   Tab {(previous ? "Current" : "Previous")}   Arrows PgUp/PgDn Home/End   {Math.Min(top + page, rows.Count)}/{rows.Count}",
                        ConsoleColor.White, true);
                }
                var key = (await ConsoleForm.Read(Draw, ct)).Key;
                if (key == ConsoleKey.Escape) return;
                if (key == ConsoleKey.Tab) previous = !previous;
                reload = key is ConsoleKey.F5 or ConsoleKey.Tab;
                if (!reload) top = ListViewport.Scroll(key, top, rows.Count, page);
            }
        }
        finally { Console.Clear(); }
    }
}
