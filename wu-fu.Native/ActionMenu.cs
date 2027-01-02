namespace WuFu.Native;

internal enum SelectionCommand { None, Save, Load }

internal sealed record MenuItem(string Label, ConsoleKey Key, bool Shift = false, PlanCommand Plan = PlanCommand.None,
    string? Shortcut = null, bool Reports = false, SelectionCommand Selection = SelectionCommand.None,
    Target? LogHost = null, Target? AptHost = null)
{
    internal ConsoleKeyInfo Input => new('\0', Key, Shift, false, false);
    internal string Hint => Shortcut ?? (Key switch
    {
        ConsoleKey.Insert => "Ins", ConsoleKey.D1 => "1", ConsoleKey.D2 => "2", ConsoleKey.Escape => "Esc",
        ConsoleKey.Spacebar => "Space", ConsoleKey.Add => "+", ConsoleKey.Subtract => "-",
        ConsoleKey.Multiply => "*", ConsoleKey.Delete => "Del", ConsoleKey.F3 => "F3 / I",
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

internal readonly record struct MenuOrigin(int X, int Y)
{
    internal MenuOrigin Child(int right, int bottom) =>
        new(Math.Min(X + 4, Math.Max(0, right - 32)), Math.Min(Y + 1, Math.Max(0, bottom - 3)));
}

internal static class ActionMenu
{
    internal static async Task<MenuItem?> PickAsync(string title, IReadOnlyList<MenuItem> items, Action background,
        CancellationToken ct, Func<MenuItem, Func<MenuOrigin>, Task<bool>>? child = null)
    {
        string heading = "ACTIONS   " + title;
        int row = 0;
        var viewport = new ListViewport();
        while (true)
        {
            if (await PickRowAsync(heading, items, background, ct, row, viewport: viewport) is not { } choice)
                return null;
            row = choice.Index;
            if (child == null || await child(items[row], () => Draw(heading, items, row, viewport, muted: true)))
                return items[row];
            background();
        }
    }

    internal static MenuOrigin Draw(string title, IReadOnlyList<MenuItem> items, int selected, ListViewport viewport,
        bool editable = false, MenuOrigin? parent = null, bool insert = false, bool muted = false)
    {
        int right = Console.WindowWidth - 1, bottom = Console.WindowHeight - 1;
        int width = Math.Min(62, right - 2), count = Math.Min(items.Count, bottom - 4);
        var origin = parent?.Child(right, bottom) ?? new((right - width) / 2, (bottom - count - 2) / 2);
        int y = origin.Y;
        width = Math.Min(width, right - origin.X);
        count = Math.Min(count, bottom - y - 2);
        if (width < 32 || count < 1) { Prompt.Band(0, " Enlarge window. Esc Back"); return origin; }
        int start = viewport.Show(selected, items.Count, count);
        void Write(string line, ConsoleColor bg, ConsoleColor fg)
        {
            Console.SetCursorPosition(origin.X, y++);
            Console.BackgroundColor = bg;
            Console.ForegroundColor = fg;
            Console.Write(Dashboard.Clean(line).PadRight(width)[..width]);
        }
        string counter = $"{selected + 1}/{items.Count} ";
        var band = muted ? ConsoleColor.DarkGray : ConsoleColor.DarkBlue;
        Write((" " + title).PadRight(width)[..(width - counter.Length)] + counter, band, ConsoleColor.White);
        for (int i = start; i < start + count; i++)
            Write("│ " + items[i].Format(width - 4) + " │",
                i == selected ? muted ? ConsoleColor.DarkCyan : ConsoleColor.Yellow : ConsoleColor.Cyan, ConsoleColor.Black);
        string footer = editable
            ? (insert ? " Ins Save" : "") + (width < 51 ? " Enter F2 Del Esc" : " Enter Load  F2 Rename  Del Delete  Esc Back")
            : insert ? width < 47 ? " Ins/F2 Add  Enter Use  Esc Back" : " Ins/F2 Add   Enter Select   Esc Back"
            : width < 48 ? " Up/Down  Enter Select  Esc Back" : " Up/Down   PgUp/PgDn   Enter Select   Esc Back";
        Write(footer, band, ConsoleColor.White);
        Console.ResetColor();
        return origin;
    }

    internal static async Task<(int Index, ConsoleKey Key)?> PickRowAsync(string title, IReadOnlyList<MenuItem> items,
        Action background, CancellationToken ct, int selected = 0, bool editable = false,
        Func<MenuOrigin>? parent = null, bool insert = false, ListViewport? viewport = null)
    {
        if (items.Count == 0) return null;
        viewport ??= new ListViewport();
        try
        {
            var origin = parent?.Invoke();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var size = (Console.WindowWidth, Console.WindowHeight);
                bool fits = size.WindowWidth >= 35 && size.WindowHeight >= 6;
                Draw(title, items, selected, viewport, editable, origin, insert);
                while (!Console.KeyAvailable && size == (Console.WindowWidth, Console.WindowHeight))
                    await Task.Delay(45, ct);
                if (size != (Console.WindowWidth, Console.WindowHeight)) { background(); origin = parent?.Invoke(); continue; }
                var key = Console.ReadKey(true).Key;
                if (key == ConsoleKey.Escape || key == ConsoleKey.F2 && !editable && !insert) return null;
                if (!fits) continue;
                switch (key)
                {
                    case ConsoleKey.Insert when insert:
                    case ConsoleKey.F2 when insert && !editable: return (selected, ConsoleKey.Insert);
                    case ConsoleKey.F2 when editable:
                    case ConsoleKey.Delete when editable:
                    case ConsoleKey.Enter: return (selected, key);
                    case ConsoleKey.UpArrow: selected = (selected + items.Count - 1) % items.Count; break;
                    case ConsoleKey.DownArrow: selected = (selected + 1) % items.Count; break;
                    default: selected = viewport.Move(key, selected, items.Count); break;
                }
            }
        }
        finally { Console.ResetColor(); }
    }
}
