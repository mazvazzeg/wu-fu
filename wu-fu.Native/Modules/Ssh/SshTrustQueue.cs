namespace WuFu.Native;

// One dashboard owns the queue. Workers only publish a request and await their
// own decision. Neither console I/O nor network I/O runs under the queue lock.
internal sealed class SshTrustQueue
{
    internal sealed class Request(string message, string[]? removals = null, bool allowed = true)
    {
        internal readonly TaskCompletionSource<bool> Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Message => message;
        internal string[]? Removals => removals;
        internal bool Allowed => allowed;
        internal int Page;
        internal int Pages => removals == null ? 1 : (removals.Length + 3) / 4;
    }

    internal readonly record struct Dialog(Request Item, int Index, int Total, int Page)
    {
        internal bool Draw()
        {
            if (Item.Removals is not { } names)
                return Prompt.Box($"SSH HOST KEY   {Index}/{Total}", Item.Message, "[Y] Trust and continue   [N/Esc] Skip", true);
            string text = Item.Message + $"\nAPT would remove {names.Length} package(s)\n\n" +
                string.Join("\n", names.Skip(4 * Page).Take(4)) +
                "\n\nServices may stop working." +
                (Item.Allowed ? "" : "\nRemovals are off. F approves this list for this pass only.");
            string keys = Page + 1 < Item.Pages ? "[PgDn] Next" : Item.Allowed ? "[Y] Remove and install" : "[F] Allow once and install";
            return Prompt.Box($"APT REMOVALS   {Page + 1}/{Item.Pages}", text,
                keys + (Page > 0 ? "  [PgUp] Back" : "") + "  [Esc] Cancel", true);
        }
    }

    private readonly List<Request> pending = [];
    private int answered;

    internal Dialog? Current
    {
        get
        {
            lock (pending)
                return pending.Count == 0 ? null : new(pending[0], answered + 1, answered + pending.Count, pending[0].Page);
        }
    }

    internal Task<bool> ConfirmAsync(string name, string endpoint, SshPin pin, CancellationToken ct) =>
        Ask(new($"{name}   {endpoint}\n{pin.Algorithm}\n{pin.Fingerprint}\n\nVerify the fingerprint independently before saving."), ct);

    internal Task<bool> ConfirmRemovals(string name, string[] names, bool allowed, CancellationToken ct) =>
        Ask(new(name, names, allowed), ct);

    private async Task<bool> Ask(Request request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (pending) pending.Add(request);
        try { return await request.Decision.Task.WaitAsync(ct).ConfigureAwait(false); }
        finally { lock (pending) pending.Remove(request); }
    }

    internal void Handle(Dialog shown, ConsoleKeyInfo input, bool visible)
    {
        if ((input.Modifiers & (ConsoleModifiers.Alt | ConsoleModifiers.Control)) != 0 ||
            input.Key is not (ConsoleKey.Y or ConsoleKey.F or ConsoleKey.N or ConsoleKey.Escape or ConsoleKey.PageUp or ConsoleKey.PageDown) ||
            !visible && input.Key is ConsoleKey.Y or ConsoleKey.F) return;

        lock (pending)
        {
            // A cancellation or a redraw must never redirect a key to another host.
            if (pending.Count == 0 || pending[0] != shown.Item || shown.Page != shown.Item.Page) return;
            if (input.Key is ConsoleKey.PageUp or ConsoleKey.PageDown)
            {
                if (visible) shown.Item.Page = Math.Clamp(shown.Page + (input.Key == ConsoleKey.PageDown ? 1 : -1), 0, shown.Item.Pages - 1);
                return;
            }
            bool approve = input.Key is ConsoleKey.Y or ConsoleKey.F;
            var approveKey = shown.Item.Removals != null && !shown.Item.Allowed ? ConsoleKey.F : ConsoleKey.Y;
            if (approve && (input.Key != approveKey || shown.Page + 1 < shown.Item.Pages)) return;
            pending.RemoveAt(0);
            answered++;
            shown.Item.Decision.TrySetResult(approve);
        }
    }
}
