using static WuFu.Native.ConsoleForm;

namespace WuFu.Native;

internal static class CredentialManager
{
    internal static async Task ShowAsync(CancellationToken ct, Options? options = null, string? config = null)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            throw new InvalidOperationException("Use --credentials in an interactive console.");
        bool cursor = Console.CursorVisible;
        Console.CursorVisible = false;
        int index = 0;
        string? status = null;
        CredentialInfo[] entries = [];
        var usage = new CredentialUsage.Index(options, config);
        bool refresh = true;
        string? select = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (refresh)
                {
                    refresh = false;
                    try { entries = WindowsCredential.List(); }
                    catch (Exception ex) { entries = []; status = ex.Message; }
                    if (select != null)
                    {
                        index = Array.FindIndex(entries, e => e.Name.Equals(select, StringComparison.OrdinalIgnoreCase));
                        select = null;
                    }
                    index = Math.Clamp(index, 0, Math.Max(0, entries.Length - 1));
                }
                var item = entries.ElementAtOrDefault(index);
                int page = 1;
                void Draw()
                {
                    int w = Math.Max(1, Console.WindowWidth - 1), h = Math.Max(1, Console.WindowHeight - 1);
                    page = Math.Max(1, h - 10);
                    int start = Math.Max(0, index - page + 1);
                    Line(0, $" {Build.Banner}   CREDENTIALS   |   {entries.Length} saved", ConsoleColor.White, true);
                    Line(1, $" Windows vault   {Environment.UserDomainName}\\{Environment.UserName}", ConsoleColor.Cyan);
                    int width = Math.Clamp(w / 3, 14, 38);
                    Line(2, " NAME".PadRight(width + 2) + "TYPE              USERNAME", ConsoleColor.Cyan);
                    Line(3, Prompt.Rule(w), ConsoleColor.DarkCyan);
                    for (int i = 0; i < page; i++)
                    {
                        var e = entries.ElementAtOrDefault(start + i);
                        if (e == null) Line(i + 4, i == 0 ? " No saved WU-FU credentials. Press Insert to add one." : "");
                        else Line(i + 4, $" {e.Name.PadRight(width)[..width]} {e.TypeLabel,-17} {e.User}",
                            ConsoleColor.White, start + i == index);
                    }
                    var used = item == null ? null : usage.For(item.Name);
                    Line(h - 6, Prompt.Rule(w), ConsoleColor.DarkCyan);
                    Line(h - 5, item == null ? "" : $" credential={item.Name}   {item.TypeLabel}", ConsoleColor.Cyan);
                    Line(h - 4, used == null ? "" : used.Referenced ? $" In use   {used.Summary}" :
                        usage.Warning != null ? " Usage unknown" : " No references found in this configuration.", ConsoleColor.Cyan);
                    Line(h - 3, used == null ? "" : usage.Warning != null ? " " + usage.Warning :
                        " " + string.Join("   ", used.Domains.Concat(used.Hosts.Values).Take(4)), ConsoleColor.Yellow);
                    Line(h - 2, status ?? " Only WU-FU entries are shown. Passwords and private keys stay hidden.", ConsoleColor.Yellow);
                    Line(h - 1, " Ins Add  Enter Edit  Del Delete  U Usage  R Refresh  Esc Back", ConsoleColor.White, true);
                }

                var input = await Read(Draw, ct);
                if ((input.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) != 0) continue;
                status = null;
                if (input.Key == ConsoleKey.Escape) return;
                if (input.Key == ConsoleKey.R)
                {
                    usage = new(options, config);
                    select = item?.Name;
                    refresh = true;
                    continue;
                }
                if (Console.WindowWidth < 45 || Console.WindowHeight < 12)
                { status = "Enlarge window to edit credentials."; continue; }
                try
                {
                    if (input.Key == ConsoleKey.Insert)
                    {
                        var kind = await ChooseKind(Draw, ct);
                        if (kind == null) continue;
                        if (await CreateAsync(kind.Value, ct) is { } name)
                        {
                            select = name;
                            status = $" Saved {name}.";
                            refresh = true;
                        }
                    }
                    else if (item != null && input.Key is ConsoleKey.Delete or ConsoleKey.U)
                    {
                        bool delete = input.Key == ConsoleKey.Delete;
                        usage = new(options, config);
                        if (!await ReviewUsage(usage, item, delete, ct)) continue;
                        var latest = new CredentialUsage.Index(options, config);
                        if (!latest.Details(item.Name).SequenceEqual(usage.Details(item.Name)))
                        {
                            usage = latest;
                            status = " Usage changed. Review again before deleting.";
                            continue;
                        }
                        WindowsCredential.Delete(item);
                        status = $" Deleted {item.Name}.";
                        refresh = true;
                    }
                    else if (item != null && input.Key == ConsoleKey.Enter)
                    {
                        bool visible = false;
                        var confirm = await Read(() =>
                        {
                            Draw();
                            visible = Prompt.Box("REPLACE CREDENTIAL?",
                                $"{item.Name}   {item.TypeLabel}\n{item.User}\nThis affects every reference to this entry. Configuration files stay unchanged.",
                                "[Y] Edit   [Esc] Cancel", true);
                        }, ct);
                        if (!visible || confirm.Key != ConsoleKey.Y ||
                            (confirm.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) != 0) continue;
                        if (await Edit(item.Name, item.Kind, item, ct)) status = $" Saved {item.Name}.";
                        refresh = true;
                    }
                    else index = Math.Clamp(input.Key switch
                    {
                        ConsoleKey.Home => 0, ConsoleKey.End => entries.Length - 1,
                        ConsoleKey.DownArrow => index + 1, ConsoleKey.UpArrow => index - 1,
                        ConsoleKey.PageDown => index + page, ConsoleKey.PageUp => index - page, _ => index
                    }, 0, Math.Max(0, entries.Length - 1));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    status = " " + ex.Message;
                    refresh = true;
                }
            }
        }
        finally
        {
            Console.ResetColor();
            Console.CursorVisible = cursor;
            Console.Clear();
        }
    }

    private static async Task<string?> CreateAsync(CredentialKind kind, CancellationToken ct)
    {
        string? name = await Field(CredentialInfo.Label(kind), "Credential name",
            "1-64 letters, numbers, dots, underscores or hyphens. Start with a letter or number.", "", 64, ct);
        if (name == null) return null;
        if (!Options.IsCredential(name)) throw new ArgumentException("Invalid credential name.");
        if (WindowsCredential.Find(name) != null)
            throw new InvalidOperationException("Name already exists. Use Credential manager to edit it.");
        return await Edit(name, kind, null, ct) ? name : null;
    }

    internal static CredentialInfo[] Choices(IEnumerable<CredentialInfo> entries, CredentialKind kind) =>
        entries.Where(c => c.Kind == kind).ToArray();

    // null cancels, an empty name explicitly clears the reference.
    internal static async Task<string?> PickAsync(CredentialKind kind, string? current, string title,
        Action background, CancellationToken ct, Func<MenuOrigin>? parent = null)
    {
        while (true)
        {
            background();
            var entries = Choices(WindowsCredential.List(), kind);
            var items = entries.Select(c => new MenuItem(c.Name + "   " + c.User, 0, Shortcut: "")).ToList();
            items.Add(new("Add " + CredentialInfo.Label(kind) + "...", ConsoleKey.Insert));
            items.Add(new(kind == CredentialKind.Smtp ? "Clear credential (anonymous)" : "Clear explicit credential", 0, Shortcut: ""));
            int index = Array.FindIndex(entries, c => c.Name.Equals(current, StringComparison.OrdinalIgnoreCase));
            var pick = await ActionMenu.PickRowAsync(title, items, background, ct, Math.Max(0, index), parent: parent, insert: true);
            if (pick == null) return null;
            var (row, key) = pick.Value;
            if (key == ConsoleKey.Enter && row != entries.Length)
                return row < entries.Length ? entries[row].Name : "";
            try
            {
                current = await CreateAsync(kind, ct) ?? entries.ElementAtOrDefault(row)?.Name;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await Read(() => Prompt.Box("CREDENTIAL NOT SAVED", Dashboard.Clean(ex.Message), "Any key to return", true), ct);
            }
        }
    }

    private static async Task<bool> Edit(string name, CredentialKind kind, CredentialInfo? item, CancellationToken ct)
    {
        if (kind != CredentialKind.SshPrivateKey)
            return await CredentialPrompt.PasswordAsync(name, kind, item, ct, prefill: true);
        string? user = await Field(name, "SSH username", "Enter continues. Esc cancels.", item?.User ?? "", 513, ct);
        if (user == null) return false;
        string? input = await Field(name, "SSH private key file   |   OpenSSH or PEM   |   2560 bytes max",
            "Enter the full local file path. Do not paste key material. The original file stays in place.", "", 1024, ct);
        if (input == null) return false;
        WindowsCredential.ImportPrivateKey(name, user, input, item);
        return true;
    }

    internal static async Task<bool> ReviewUsage(CredentialUsage.Index index, CredentialInfo item, bool delete, CancellationToken ct)
    {
        int scroll = 0, page = 1, last = 0;
        bool fits = false;
        string[] details = index.Details(item.Name).ToArray();
        int wrappedWidth = 0;
        string[] lines = [];
        while (true)
        {
            var input = await Read(() =>
            {
                int w = Math.Max(1, Console.WindowWidth - 1), h = Math.Max(1, Console.WindowHeight - 1);
                var name = $" credential={item.Name}";
                fits = w >= Math.Max(44, name.Length) && h >= 10;
                if (wrappedWidth != w)
                {
                    wrappedWidth = w;
                    lines = details.SelectMany(line => line.Length == 0 ? [""] :
                        line.Chunk(w).Select(chunk => new string(chunk))).ToArray();
                }
                page = Math.Max(1, h - 6);
                last = Math.Max(0, lines.Length - page);
                scroll = Math.Clamp(scroll, 0, last);
                Prompt.Band(0, " !  " + index.Heading(item.Name, delete), delete);
                Line(1, name, ConsoleColor.Cyan);
                Line(2, $" {item.TypeLabel}   {item.User}");
                Line(3, Prompt.Rule(w), ConsoleColor.DarkCyan);
                for (int i = 0; i < page; i++) Line(4 + i, lines.ElementAtOrDefault(scroll + i) ?? "");
                Line(h - 2, delete ? " References stay. Sign-in may fail." :
                    $" {scroll + 1}-{Math.Min(scroll + page, lines.Length)} of {lines.Length}", ConsoleColor.Yellow);
                Prompt.Band(h - 1, !fits ? " Enlarge window. Esc Back" : delete ?
                    " Y Delete   Esc Cancel   Up/Down PgUp/PgDn" : " Esc Back   Up/Down PgUp/PgDn Home/End", delete);
            }, ct);
            if (input.Key == ConsoleKey.Escape || input.Key == ConsoleKey.N || (!delete && input.Key == ConsoleKey.Enter))
                return false;
            if (delete && fits && input.Key == ConsoleKey.Y &&
                (input.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) == 0) return true;
            scroll = input.Key switch
            {
                ConsoleKey.Home => 0, ConsoleKey.End => last,
                ConsoleKey.DownArrow => scroll + 1, ConsoleKey.UpArrow => scroll - 1,
                ConsoleKey.PageDown => scroll + page, ConsoleKey.PageUp => scroll - page, _ => scroll
            };
        }
    }

    private static async Task<CredentialKind?> ChooseKind(Action draw, CancellationToken ct)
    {
        bool visible = false;
        var key = await Read(() =>
        {
            draw();
            visible = Prompt.Box("NEW CREDENTIAL", "1  Windows password\n2  SMTP password\n3  SSH password\n4  SSH private key",
                "[1-4] Choose type   [Esc] Cancel");
        }, ct);
        return !visible ? null : key.KeyChar switch
        {
            '1' => CredentialKind.Windows, '2' => CredentialKind.Smtp,
            '3' => CredentialKind.SshPassword, '4' => CredentialKind.SshPrivateKey, _ => null
        };
    }
}
