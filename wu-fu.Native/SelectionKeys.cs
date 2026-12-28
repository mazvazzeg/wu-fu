namespace WuFu.Native;

internal static class SelectionKeys
{
    internal static string QueueHint(QueueStatus queue) => queue.Saved ? "F7 Restore" : $"F7 Queue  {queue.DispatchKey}";
    internal static string Hint(int width, string enter, QueueStatus queue = default)
    {
        string keys = "F1 Help  " + QueueHint(queue);
        string full = $" Arrows Home/End  Space/Ins Mark  Enter {enter}  + All  - Clear  * Invert  {keys}";
        if (full.Length <= width) return full;
        string compact = $" Space/Ins Mark Enter {enter} +All -Clear *Invert  {keys}";
        return compact.Length <= width ? compact : $" {keys}  Space Mark  Enter {enter}";
    }

    // Use the typed symbol so shifted keys and different keyboard layouts
    // work without turning an unshifted digit or '=' into a selection command.
    internal static ConsoleKey? Resolve(ConsoleKeyInfo input)
    {
        var modifiers = input.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt);
        if (modifiers is ConsoleModifiers.Control or ConsoleModifiers.Alt) return null;
        return input.KeyChar switch
        {
            '+' => ConsoleKey.Add,
            '-' => ConsoleKey.Subtract,
            '*' => ConsoleKey.Multiply,
            // AltGr can arrive as Ctrl+Alt. Only accept the three symbols above.
            _ => modifiers == 0 ? input.Key : null
        };
    }

    internal static bool Apply<T>(ConsoleKey key, HashSet<T> marks, IEnumerable<T> items)
    {
        switch (key)
        {
            case ConsoleKey.Add:
            case ConsoleKey.Subtract:
                marks.Clear();
                if (key == ConsoleKey.Add) marks.UnionWith(items);
                return true;
            case ConsoleKey.Multiply:
                marks.SymmetricExceptWith(items);
                return true;
            default:
                return false;
        }
    }
}
