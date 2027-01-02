using System.Runtime.InteropServices;

namespace WuFu.Native;

// One fixed cell per function key. Read only the Shift modifier for the legend.
// Command dispatch always uses the modifiers on the actual console input event.
internal readonly record struct CommandBar(bool Help, bool Actions, bool Info, bool Manage, bool Job, bool Hold,
    bool Queue, bool Pause, bool Menu, bool Quit, QueueStatus Status = default, bool InQueue = false)
{
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    internal static bool ShiftDown => OperatingSystem.IsWindows() && GetAsyncKeyState(0x10) < 0;

    internal static CommandBar ForDashboard(ReviewSelection review, int selected, UpdateReview? updates, QueueStatus status,
        bool idle, bool installer, bool allowJob, Row[]? active = null, PlanQueue? hold = null)
    {
        var entry = review.Entries.ElementAtOrDefault(selected);
        var host = updates?.Host ?? (entry is { IsGroup: false } ? entry.Members[0] : null);
        Target[] scope = updates == null ? review.ScanTargets(entry) : [updates.Host];
        bool eligible = installer && !status.Saved && scope.Length > 0 && (updates?.CanQueue ?? true) &&
            scope.All(t => t.SkipReason == null) && WorkPool.IdleTargets(scope, active ?? []).Length == scope.Length;
        bool inHold = hold != null && scope.Any(hold.Contains);
        bool staged = hold != null && updates == null && scope.All(hold.Contains);
        return new(true, true, updates?.HasUpdates ?? (host != null),
            idle && host is { Local: false, SkipReason: null }, eligible && allowJob && !inHold, eligible && !staged,
            true, !status.Saved, true, true, status);
    }

    internal (string Label, bool Active)[] Keys(bool shift) => shift
        ? [("", false), ("", false), ("", false), ("", false), ("Job+R", Job), ("Hold+R", Hold),
            ("", false), ("", false), ("Save", Menu), ("", false)]
        : [("Help", Help), ("Actions", Actions), ("Info", Info), ("Manage", Manage),
            ("Job", Job), ("Hold", Hold), (InQueue ? "Back" : Status.Saved ? "Restore" : "Queue", Queue),
            (Status.Paused ? "Resume" : "Pause", Pause), ("Menu", Menu), ("Quit", Quit)];

    internal void Draw(bool shift = false)
    {
        int width = Console.WindowWidth - 1, y = Console.WindowHeight - 2;
        if (width < 1 || y < 0) return;
        Console.SetCursorPosition(0, y);
        var keys = Keys(shift);
        for (int i = 0; i < keys.Length; i++)
        {
            int cell = (i + 1) * width / 10 - i * width / 10;
            var (label, active) = keys[i];
            string number = (i + 1).ToString();
            if (label.Length == 0) number = i == 0 ? "Shift" : "";
            int n = Math.Min(number.Length, cell);
            Console.BackgroundColor = ConsoleColor.Black;
            Console.ForegroundColor = active || shift && i == 0 ? ConsoleColor.White : ConsoleColor.DarkGray;
            Console.Write(number[..n]);
            int room = cell - n;
            if (room == 0) continue;
            Console.BackgroundColor = active ? ConsoleColor.Cyan : ConsoleColor.Black;
            Console.ForegroundColor = active ? ConsoleColor.Black : ConsoleColor.DarkGray;
            if (label == "Actions" && room < 7) label = "Act";
            if (label == "Restore" && room < 7) label = "Load";
            if (room >= label.Length + 2) label = " " + label;
            Console.Write(label.PadRight(room)[..room]);
        }
        Console.ResetColor();
    }
}
