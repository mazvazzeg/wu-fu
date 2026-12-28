namespace WuFu.Native;

internal sealed record MenuItem(string Label, ConsoleKey Key, bool Shift = false, PlanCommand Plan = PlanCommand.None,
    string? Shortcut = null, bool Reports = false)
{
    internal ConsoleKeyInfo Input => new('\0', Key, Shift, false, false);
    internal string Hint => Shortcut ?? (Key switch
    {
        ConsoleKey.D1 => "1", ConsoleKey.D2 => "2", ConsoleKey.Escape => "Esc",
        ConsoleKey.Spacebar => "Space", ConsoleKey.Add => "+", ConsoleKey.Subtract => "-",
        ConsoleKey.Multiply => "*", ConsoleKey.Delete => "Del", ConsoleKey.I when !Shift => "i",
        ConsoleKey.F when !Shift => "f", _ => (Shift ? "Shift+" : "") + Key
    });

    internal string Format(int width)
    {
        string hint = Hint;
        int room = Math.Max(1, width - hint.Length);
        string text = Label.Length >= room ? Label[..Math.Max(0, room - 2)] + "…" : Label;
        return text.PadRight(room) + hint;
    }
}

internal static class ActionMenu
{
    internal static async Task<MenuItem?> PickAsync(string title, IReadOnlyList<MenuItem> items, Action background,
        CancellationToken ct)
    {
        if (items.Count == 0) return null;
        int selected = 0;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var size = (Console.WindowWidth, Console.WindowHeight);
                int width = Math.Min(62, size.WindowWidth - 3);
                int count = Math.Min(items.Count, size.WindowHeight - 5);
                bool fits = width >= 32 && count >= 2;
                if (!fits) Prompt.Band(0, " Enlarge window. Esc Back");
                else
                {
                    int x = (size.WindowWidth - width) / 2, y = (size.WindowHeight - count - 2) / 2;
                    int start = Math.Clamp(selected - count / 2, 0, items.Count - count);
                    void Write(string line, ConsoleColor bg, ConsoleColor fg)
                    {
                        Console.SetCursorPosition(x, y++);
                        Console.BackgroundColor = bg;
                        Console.ForegroundColor = fg;
                        Console.Write(Dashboard.Clean(line).PadRight(width)[..width]);
                    }
                    string counter = $"{selected + 1}/{items.Count} ";
                    Write((" ACTIONS   " + title).PadRight(width)[..(width - counter.Length)] + counter,
                        ConsoleColor.DarkBlue, ConsoleColor.White);
                    for (int i = start; i < start + count; i++)
                        Write("│ " + items[i].Format(width - 4) + " │",
                            i == selected ? ConsoleColor.Yellow : ConsoleColor.Cyan, ConsoleColor.Black);
                    Write(width < 45 ? " Up/Down   Enter Run   Esc Back" : " Up/Down   PgUp/PgDn   Enter Run   Esc Back",
                        ConsoleColor.DarkBlue, ConsoleColor.White);
                }
                Console.ResetColor();
                while (!Console.KeyAvailable && size == (Console.WindowWidth, Console.WindowHeight))
                    await Task.Delay(45, ct);
                if (size != (Console.WindowWidth, Console.WindowHeight)) { background(); continue; }
                var key = Console.ReadKey(true).Key;
                if (key is ConsoleKey.Escape or ConsoleKey.F2) return null;
                if (!fits) continue;
                switch (key)
                {
                    case ConsoleKey.Enter: return items[selected];
                    case ConsoleKey.UpArrow: selected = (selected + items.Count - 1) % items.Count; break;
                    case ConsoleKey.DownArrow: selected = (selected + 1) % items.Count; break;
                    case ConsoleKey.PageUp: selected = Math.Max(0, selected - count); break;
                    case ConsoleKey.PageDown: selected = Math.Min(items.Count - 1, selected + count); break;
                    case ConsoleKey.Home: selected = 0; break;
                    case ConsoleKey.End: selected = items.Count - 1; break;
                }
            }
        }
        finally { Console.ResetColor(); }
    }
}
