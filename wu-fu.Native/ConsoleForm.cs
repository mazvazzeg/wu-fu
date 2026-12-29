namespace WuFu.Native;

internal static class ConsoleForm
{
    internal static void Line(int y, string value, ConsoleColor color = ConsoleColor.Gray, bool active = false)
    {
        int w = Math.Max(1, Console.WindowWidth - 1);
        if (y < 0 || y >= Console.WindowHeight - 1) return;
        Console.SetCursorPosition(0, y);
        Console.ForegroundColor = color;
        Console.BackgroundColor = active ? ConsoleColor.DarkBlue : ConsoleColor.Black;
        Console.Write(Dashboard.Clean(value).PadRight(w)[..w]);
        Console.ResetColor();
    }

    internal static async Task<string?> Field(string title, string label, string hint, string value, int max, CancellationToken ct,
        string section = "credentials", bool allowEmpty = false)
    {
        Console.CursorVisible = true;
        bool replace = true;
        (int, int) size = default;
        int top = 0;
        bool overflow = false;
        try
        {
            void Draw()
            {
                int w = Math.Max(1, Console.WindowWidth - 2);
                if (size != (Console.WindowWidth, Console.WindowHeight))
                {
                    size = (Console.WindowWidth, Console.WindowHeight);
                    Console.Clear();
                    Console.ForegroundColor = ConsoleColor.Cyan;
                    Console.WriteLine($" WU-FU {section}   |   {title}");
                    Console.ResetColor();
                    Console.WriteLine($" {label}\n {hint}\n Enter Accept   Ctrl+U Clear   Esc Cancel\n");
                    top = Console.CursorTop;
                }
                string text = overflow ? $"Too long. Ctrl+U to clear (maximum {max})." : Dashboard.Clean(value);
                text = text[Math.Max(0, text.Length - w)..];
                Console.SetCursorPosition(0, top);
                Console.Write(" " + text.PadRight(w));
                Console.SetCursorPosition(text.Length + 1, top);
            }
            while (true)
            {
                var key = await Read(Draw, ct);
                if (key.Key == ConsoleKey.Escape) return null;
                if (key.Key == ConsoleKey.U && key.Modifiers.HasFlag(ConsoleModifiers.Control))
                { value = ""; overflow = false; continue; }
                if (overflow) continue;
                if (key.Key == ConsoleKey.Enter && (allowEmpty || value.Trim().Length != 0)) return value.Trim();
                else if (key.Key == ConsoleKey.Backspace) value = value.Length > 0 ? value[..^1] : "";
                else if (!char.IsControl(key.KeyChar))
                {
                    if (replace) value = "";
                    if (value.Length >= max) { overflow = true; continue; }
                    value += key.KeyChar;
                }
                replace = false;
            }
        }
        finally { Console.CursorVisible = false; }
    }

    internal static async Task Information(string title, string text, Action background, CancellationToken ct)
    {
        ConsoleKey close;
        do
        {
            close = (await Read(() =>
            {
                background();
                Prompt.Box(title, text, "F3 / I / Esc Back");
            }, ct)).Key;
        } while (close is not (ConsoleKey.Escape or ConsoleKey.F3 or ConsoleKey.I or ConsoleKey.Enter));
    }

    internal static async Task<ConsoleKeyInfo> Read(Action draw, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var size = (Console.WindowWidth, Console.WindowHeight);
            draw();
            while (!Console.KeyAvailable && size == (Console.WindowWidth, Console.WindowHeight)) await Task.Delay(40, ct);
            if (size == (Console.WindowWidth, Console.WindowHeight)) return Console.ReadKey(true);
        }
    }
}
