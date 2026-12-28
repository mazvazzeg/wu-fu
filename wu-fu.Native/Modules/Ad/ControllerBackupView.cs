using static WuFu.Native.ConsoleForm;

namespace WuFu.Native;

internal static class ControllerBackupView
{
    internal const string Backup = "--backup-controller",
        Verify = "--verify-controller-backup", Restore = "--restore-controller";

    private static async Task<bool> ReadSecret(string label, char[] buffer, CancellationToken ct)
    {
        int length = 0;
        bool overflow = false;
        Console.Clear();
        Console.CursorVisible = true;
        try
        {
            while (true)
            {
                var input = await Read(() =>
                {
                    Line(0, " WU-FU   |   Controller backup", ConsoleColor.Cyan);
                    Line(1, " " + label, ConsoleColor.White);
                    Line(2, " Enter Continue   Ctrl+U Clear   Esc Cancel");
                    Line(3, overflow ? " Too long. Press Ctrl+U to clear." : " " + new string('*', length), ConsoleColor.Yellow);
                    Console.SetCursorPosition(Math.Min(length + 1, Math.Max(0, Console.WindowWidth - 2)), 3);
                }, ct);
                if (input.Key == ConsoleKey.Escape) return false;
                if (input.Key == ConsoleKey.U && input.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    Array.Clear(buffer);
                    length = 0;
                    overflow = false;
                }
                else if (overflow) continue;
                else if (input.Key == ConsoleKey.Backspace && length > 0) buffer[--length] = '\0';
                else if (input.Key == ConsoleKey.Enter && length > 0) return true;
                else if (!char.IsControl(input.KeyChar))
                {
                    if (length == buffer.Length) overflow = true;
                    else buffer[length++] = input.KeyChar;
                }
            }
        }
        finally { Console.CursorVisible = false; }
    }

    internal static async Task<bool> Confirm(string title, string message, CancellationToken ct, bool reviewOnly = false)
    {
        bool fits = false;
        Console.Clear();
        while (true)
        {
            var key = await Read(() => fits = Prompt.Box(title, message,
                reviewOnly ? "[Enter] Back" : "[Y] Confirm    [Esc] Cancel", !reviewOnly), ct);
            if (key.Key == ConsoleKey.Escape) return false;
            if (fits && key.Key == (reviewOnly ? ConsoleKey.Enter : ConsoleKey.Y)) return true;
        }
    }

    private static string Summary(ControllerArchive backup) =>
        "Full controller identity" +
        $"   |   {backup.Count} agents\nCreated {backup.Created.LocalDateTime:g}   Expires {backup.Expires:d}\n" +
        $"Controller SHA-256\n{backup.Fingerprint}" +
        (backup.Rotation is { } journal ? $"\nTwo certificates. {journal.Progress}" : "");

    internal static async Task<string?> Run(string action, string? path, CancellationToken ct)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            throw new InvalidOperationException("Controller backups require an interactive console for the passphrase.");
        if (Console.WindowHeight < 8 || Console.WindowWidth < 45)
            throw new InvalidOperationException("Enlarge the console to use controller backup.");
        bool tui = path == null, cursor = Console.CursorVisible;
        char[] secret = new char[256], repeat = new char[256];
        try
        {
            bool writing = action == Backup;
            if (path == null)
            {
                string title = action switch { Backup => "Back up controller",
                    Restore => "Restore controller", _ => "Verify backup" };
                path = await Field(title, "Path to a .wufubak file", writing
                    ? "Use a new file in a protected folder. Store the passphrase separately."
                    : "Open a trusted backup. Check the original fingerprint before restoring.",
                    "", 1024, ct, "controller");
                if (path == null) return null;
            }
            if (!await ReadSecret(writing ? "New backup passphrase (12-256 characters)" : "Backup passphrase", secret, ct))
                return null;
            if (writing)
            {
                if (!await ReadSecret("Repeat the new passphrase", repeat, ct)) return null;
                if (!secret.AsSpan().SequenceEqual(repeat)) throw new ArgumentException("Passphrases do not match.");
                using var snapshot = Identity.Backup();
                snapshot.Write(path, secret.AsSpan().TrimEnd('\0'));
                return snapshot.Rotation is { } rotation ? $"Saved both controller keys. {rotation.Progress}" :
                    $"Saved full controller backup with {snapshot.Count} pairings.";
            }

            using var backup = ControllerArchive.Read(path, secret.AsSpan().TrimEnd('\0'));
            string summary = Summary(backup);
            if (action == Verify)
            {
                if (!tui) return "Verified. " + summary;
                await Confirm("VERIFIED BACKUP", summary, ct, reviewOnly: true);
                return "Verified controller and pairings.";
            }
            if (action != Restore) throw new ArgumentException("Unknown controller backup operation.");
            if (!await Confirm("RESTORE CONTROLLER", summary +
                "\n\nCheck this fingerprint against the old controller.\nRestore into the current Windows profile?", ct)) return null;
            ct.ThrowIfCancellationRequested();
            int added = Identity.Restore(backup);
            return $"Restored {added} missing pairings. {backup.Count} saved. Assess before use.";
        }
        finally
        {
            Array.Clear(secret);
            Array.Clear(repeat);
            Console.Clear();
            Console.CursorVisible = cursor;
        }
    }
}
