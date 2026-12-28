namespace WuFu.Native;

internal static class Prompt
{
    internal static string Rule(int width) => new('─', Math.Max(0, width));

    internal static void Band(int row, string text, bool danger = false)
    {
        int width = Math.Max(1, Console.WindowWidth - 1);
        Console.SetCursorPosition(0, row);
        Console.BackgroundColor = danger ? ConsoleColor.DarkRed : ConsoleColor.Yellow;
        Console.ForegroundColor = danger ? ConsoleColor.White : ConsoleColor.Black;
        Console.Write(Dashboard.Clean(text).PadRight(width)[..width]);
        Console.ResetColor();
    }

    // Keep the action and available keys visible even when the underlying
    // inventory or activity log is taller than the window.
    internal static bool Box(string title, string message, string keys, bool danger = false)
    {
        int width = Math.Min(82, Console.WindowWidth - 3);
        int height = Console.WindowHeight - 1;
        if (width < 42 || height < 7)
        {
            Band(0, " Enlarge window. Esc Back", true);
            return false;
        }
        var lines = new List<string>();
        int limit = width - 6;
        foreach (var raw in message.Split('\n'))
        {
            string line = Dashboard.Clean(raw);
            while (line.Length > limit)
            {
                int split = line.LastIndexOfAny([' ', '\\', '/'], limit - 1) + 1;
                if (split < limit / 3) split = limit;
                lines.Add(line[..split]);
                line = line[split..];
            }
            lines.Add(line);
        }
        int rows = lines.Count + 5;
        if (rows > height || keys.Length > width - 4)
        {
            Band(0, " Enlarge window to confirm. Esc Back", true);
            return false;
        }
        int x = (Console.WindowWidth - width) / 2, y = (height - rows) / 2;
        void Write(string text, ConsoleColor bg, ConsoleColor fg)
        {
            Console.SetCursorPosition(x, y++);
            Console.BackgroundColor = bg;
            Console.ForegroundColor = fg;
            Console.Write(text.PadRight(width)[..width]);
        }
        var accent = danger ? ConsoleColor.DarkRed : ConsoleColor.Yellow;
        var ink = danger ? ConsoleColor.White : ConsoleColor.Black;
        Write("  !  " + title, accent, ink);
        Write("", ConsoleColor.DarkBlue, ConsoleColor.White);
        foreach (var line in lines) Write("   " + line, ConsoleColor.DarkBlue, ConsoleColor.White);
        Write("", ConsoleColor.DarkBlue, ConsoleColor.White);
        Write("  " + keys, accent, ink);
        Write(Rule(width), ConsoleColor.Black, ConsoleColor.DarkGray);
        Console.ResetColor();
        return true;
    }
}
