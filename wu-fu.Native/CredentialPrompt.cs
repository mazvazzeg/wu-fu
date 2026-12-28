using System.Security;
using System.Text;

namespace WuFu.Native;

internal static class CredentialPrompt
{
    internal static Task EnsureAsync(string reference, CancellationToken ct) => Ensure(reference, CredentialKind.Windows, ct);
    internal static Task EnsureSmtpAsync(string reference, CancellationToken ct) => Ensure(reference, CredentialKind.Smtp, ct);

    private static async Task Ensure(string reference, CredentialKind kind, CancellationToken ct)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected) return;
        if (WindowsCredential.Exists(reference, kind)) return;
        if (!await PasswordAsync(reference, kind, null, ct, missing: true))
            throw new OperationCanceledException("Credential entry cancelled.");
    }

    internal static Task<bool> EditAsync(string target, CancellationToken ct)
    {
        if (WindowsCredential.Metadata(target, 1, "", 0) is not { Kind: CredentialKind.Windows or CredentialKind.Smtp } item)
            throw new ArgumentException("Invalid WU-FU credential reference.");
        var existing = WindowsCredential.Find(item.Name);
        if (existing != null && existing.Kind != item.Kind)
            throw new InvalidOperationException($"This name belongs to a {existing.TypeLabel} entry. Choose a different name.");
        return PasswordAsync(item.Name, item.Kind, existing, ct);
    }

    internal static async Task<bool> PasswordAsync(string name, CredentialKind kind, CredentialInfo? existing,
        CancellationToken ct, bool missing = false, bool prefill = false)
    {
        string target = WindowsCredential.TargetName(name, kind);
        bool cursor = Console.CursorVisible;
        using var entry = new CredentialEntry(prefill ? existing?.User : null);
        try
        {
            Console.ResetColor();
            Console.Clear();
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($" {Build.Banner}   |   Windows Credential Manager");
            Console.ResetColor();
            Console.WriteLine(missing ? $" Missing credential   {target}" : $" Credential   {target}");
            Console.WriteLine(kind switch
            {
                CredentialKind.Windows => @" Windows account   DOMAIN\user or user@domain. Esc cancels.",
                CredentialKind.Smtp => " SMTP login   Enter the exact username or email address. Esc cancels.",
                CredentialKind.SshPassword => " Enter the SSH username and password. Esc cancels.",
                _ => throw new ArgumentException("Expected a password credential.")
            });
            Console.WriteLine();
            int top = Console.CursorTop;
            Console.CursorVisible = true;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int width = Math.Max(1, Console.WindowWidth - 1);
                int y = Math.Min(top, Math.Max(0, Console.BufferHeight - 2));
                int end = 0;
                void Field(int row, string label, string value, bool active)
                {
                    int available = Math.Max(0, width - label.Length);
                    var text = label + value[Math.Max(0, value.Length - available)..];
                    if (text.Length > width) text = text[..width];
                    Console.SetCursorPosition(0, y + row);
                    Console.ForegroundColor = active ? ConsoleColor.White : ConsoleColor.DarkGray;
                    Console.Write(text.PadRight(width));
                    if (active) end = text.Length;
                }
                const string overflow = "Too long. Ctrl+U to clear or Esc to cancel.";
                Field(0, " Username   ", entry.Overflow && !entry.Secret ? overflow : Dashboard.Clean(entry.User), !entry.Secret);
                Field(1, " Password   ", entry.Overflow && entry.Secret ? overflow : entry.Mask, entry.Secret);
                Console.SetCursorPosition(end, y + (entry.Secret ? 1 : 0));
                while (!Console.KeyAvailable) await Task.Delay(35, ct);
                var input = Console.ReadKey(true);
                if (input.Key == ConsoleKey.Escape) return false;
                if (!entry.Accept(input)) continue;
                WindowsCredential.Write(name, kind, entry.User.Trim(), entry.Password, existing);
                return true;
            }
        }
        finally
        {
            Console.CursorVisible = cursor;
            Console.ResetColor();
            Console.Clear();
        }
    }
}

internal sealed class CredentialEntry(string? initial = null) : IDisposable
{
    private readonly StringBuilder user = new(initial ?? "");
    private bool replace = initial != null;
    public string User => user.ToString();
    public SecureString Password { get; } = new();
    public bool Secret { get; private set; }
    internal bool Overflow { get; private set; }
    public string Mask => new('*', Password.Length);

    public bool Accept(ConsoleKeyInfo input)
    {
        if (input.Key == ConsoleKey.U && input.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            if (Secret) Password.Clear();
            else user.Clear();
            Overflow = false;
            return false;
        }
        if (Overflow) return false;
        if (replace && (input.Key == ConsoleKey.Enter || input.Key == ConsoleKey.Backspace || !char.IsControl(input.KeyChar)))
        {
            if (!char.IsControl(input.KeyChar)) user.Clear();
            replace = false;
        }
        if (input.Key == ConsoleKey.Enter)
        {
            if (Secret) return Password.Length > 0;
            if (!string.IsNullOrWhiteSpace(User)) Secret = true;
        }
        else if (input.Key == ConsoleKey.Backspace)
        {
            if (Secret && Password.Length > 0) Password.RemoveAt(Password.Length - 1);
            else if (Secret) Secret = false;
            else if (user.Length > 0) user.Length--;
        }
        else if (!char.IsControl(input.KeyChar))
        {
            if (Secret)
            {
                if (Password.Length >= 1280) Overflow = true;
                else Password.AppendChar(input.KeyChar);
            }
            else
            {
                if (user.Length >= 513) Overflow = true;
                else user.Append(input.KeyChar);
            }
        }
        return false;
    }

    public void Dispose() => Password.Dispose();
}
