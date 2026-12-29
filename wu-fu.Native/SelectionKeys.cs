namespace WuFu.Native;

internal static class SelectionKeys
{
    internal static string Hint(int width, string enter, bool tree = false)
    {
        string tail = tree ? "/ Filter" : "Esc Back";
        string full = $" Arrows Move   Home/End   PgUp/PgDn   Space Mark   Enter {enter}   + All   - Clear   * Invert   {tail}";
        if (full.Length <= width) return full;
        string compact = $" Arrows Home/End PgUp/Dn Space Mark Enter {enter} +All -Clear *Invert  {tail}";
        return compact.Length <= width ? compact : $" Space Mark  Enter {enter}  {tail}";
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
