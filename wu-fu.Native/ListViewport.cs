namespace WuFu.Native;

// Keep the window still until the highlight crosses an edge. Paging moves
// the window and the highlight together, including on a partial last page.
internal sealed class ListViewport
{
    private int first;
    private int capacity = 1;

    internal int Show(int index, int count, int rows)
    {
        capacity = Math.Max(1, rows);
        first = Math.Clamp(first, 0, Math.Max(0, count - capacity));
        if (index < first) first = Math.Max(0, index);
        else if (index >= first + capacity) first = index - capacity + 1;
        return first;
    }

    internal static int Scroll(ConsoleKey key, int top, int count, int rows) =>
        Math.Clamp(key switch
        {
            ConsoleKey.Home => 0, ConsoleKey.End => count,
            ConsoleKey.UpArrow => top - 1, ConsoleKey.DownArrow => top + 1,
            ConsoleKey.PageUp => top - rows, ConsoleKey.PageDown => top + rows,
            _ => top
        }, 0, Math.Max(0, count - rows));

    internal int Move(ConsoleKey key, int index, int count)
    {
        if (count == 0) return 0;
        if (key is ConsoleKey.PageUp or ConsoleKey.PageDown)
        {
            int row = index - Show(index, count, capacity);
            first = Scroll(key, first, count, capacity);
            return first + row;
        }
        return key switch
        {
            ConsoleKey.Home => 0, ConsoleKey.End => count - 1,
            ConsoleKey.UpArrow => Math.Max(0, index - 1),
            ConsoleKey.DownArrow => Math.Min(count - 1, index + 1),
            _ => index
        };
    }
}
