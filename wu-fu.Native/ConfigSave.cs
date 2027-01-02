using System.Text;
using System.Text.RegularExpressions;

namespace WuFu.Native;

internal sealed partial class Options
{
    private byte[]? loadedConfig;
    private Dictionary<string, string>? savedValues;
    private string[] savedInventory = [];

    private string[] InventoryValues() => Sections.Where(s => s.Kind is "host" or "group")
        .SelectMany(s => s.Fields.OrderBy(f => f.Key).Select(f => $"{s.Kind}:{s.Name}:{f.Key}={f.Value}")).ToArray();

    internal void RememberConfiguration()
    {
        savedValues = GlobalValues();
        savedInventory = InventoryValues();
    }

    internal bool HasChanges => (savedValues != null && !GlobalValues().SequenceEqual(savedValues)) ||
        (EditedHosts.Count != 0 && !InventoryValues().SequenceEqual(savedInventory));

    internal static bool SaveShortcut(ConsoleKeyInfo key) =>
        key.Key == ConsoleKey.F9 && key.Modifiers == ConsoleModifiers.Shift;

    internal void DrawChangeMarker()
    {
        int x = Build.Banner.Length + 1;
        if (!HasChanges || x >= Console.WindowWidth - 1) return;
        Console.SetCursorPosition(x, 0);
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Write('*');
    }

    internal async Task<string> ConfirmSaveAsync(CancellationToken ct)
    {
        int offset = 0;
        bool visible = false;
        while (true)
        {
            var input = await ConsoleForm.Read(() => visible = DrawSave(ref offset), ct);
            if (input.Key == ConsoleKey.Escape) return "Save cancelled.";
            if (input.Key == ConsoleKey.Y && visible && input.Modifiers == 0)
            {
                try { SaveSettings(); return "Saved " + SavePath; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                { return "Save failed. " + Dashboard.Clean(ex.Message); }
            }
            offset = ListViewport.Scroll(input.Key, offset, int.MaxValue, Math.Max(1, Console.WindowHeight - 3));
        }
    }

    internal async Task<bool> ConfirmExitAsync(CancellationToken ct)
    {
        if (!HasChanges) return true;
        bool visible = false;
        var input = await ConsoleForm.Read(() => visible = Prompt.Box("UNSAVED SETTINGS",
            "Configuration changes have not been saved. Quit WU-FU?",
            "[S] Review and save   [D] Discard   [Esc] Back", true), ct);
        if (!visible || input.Modifiers != 0) return false;
        if (input.Key == ConsoleKey.D) return true;
        if (input.Key != ConsoleKey.S) return false;
        var result = await ConfirmSaveAsync(ct);
        if (!HasChanges) return true;
        if (result.StartsWith("Save failed", StringComparison.Ordinal))
            await ConsoleForm.Read(() => Prompt.Box("CANNOT QUIT AND SAVE", result, "Any key to return", true), ct);
        return false;
    }
    internal HashSet<string> EditedHosts { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> RemovedMembers { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal string RemainingMembers(string value) => string.Join(",", value.Split(',', StringSplitOptions.TrimEntries)
        .Where(name => !RemovedMembers.Contains(name)));

    // Rewrite only edited host definitions. Keep comments, AD scopes, unrelated
    // inventory and the original line endings, including on repeated saves.
    private void MergeHosts(List<string> lines, string newline)
    {
        if (EditedHosts.Count == 0) return;
        var pending = Sections.Where(s => s.Kind == "host" && EditedHosts.Contains(s.Name))
            .ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        string Definition(InventorySection section) => $"[host:{section.Name}]" + newline +
            string.Concat(section.Fields.Select(f => $"{f.Key}={f.Value}" + newline));
        bool edited = false, group = false;
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var heading = line[1..^1].Split(':', 2, StringSplitOptions.TrimEntries);
                edited = heading.Length == 2 && heading[0].Equals("host", StringComparison.OrdinalIgnoreCase)
                    && EditedHosts.Contains(heading[1]);
                group = heading[0].Equals("group", StringComparison.OrdinalIgnoreCase);
                if (edited) lines[i] = pending.Remove(heading[1], out var section) ? Definition(section) : "";
                continue;
            }
            if (edited) { lines[i] = ""; continue; }
            if (!group || RemovedMembers.Count == 0) continue;
            int split = line.IndexOf('=');
            if (split > 0 && line[..split].Trim().Equals("hosts", StringComparison.OrdinalIgnoreCase))
            {
                string list = line[(split + 1)..].Trim();
                if (!list.Split(',', StringSplitOptions.TrimEntries).Any(RemovedMembers.Contains)) continue;
                string members = RemainingMembers(list);
                lines[i] = members.Length == 0 ? "" : "hosts=" + members + newline;
            }
        }
        foreach (var section in pending.Values) lines.Add(newline + Definition(section));
    }
    public string SavePath => ConfigPath ?? Path.Combine(AppContext.BaseDirectory, "wu-fu.conf");

    internal Dictionary<string, string> GlobalValues() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["module"] = moduleId ?? "ad",
        ["default_action"] = DefaultAction,
        ["state_file"] = StateSetting,
        ["restart_timeout_minutes"] = Retry.RestartMinutes.ToString(),
        ["health_timeout_minutes"] = Retry.HealthMinutes.ToString(),
        ["force_replication"] = ForceReplication ? "yes" : "no",
        ["restart_policy"] = AlwaysRestart ? "always" : "required",
        ["restart_failure_action"] = ContinueOnRestartFailure ? "continue" : "abort",
        ["restart_failure_threshold"] = RestartFailureThreshold.ToString(),
        ["auto_rescan"] = AutoRescan ? "yes" : "no",
        ["apt_allow_removals"] = Route.Linux.AptAllowRemovals ? "yes" : "no",
        ["allow_partial_repositories"] = Route.Linux.PartialRepositories ? "yes" : "no",
        ["auto_uninstall_rda"] = AutoUninstallRda ? "yes" : "no",
        ["accept_eula"] = Route.AcceptEula ? "yes" : "no",
        ["interactive_updates"] = Route.InteractiveAction,
        ["max_passes"] = MaxPasses.ToString(),
        ["retry_interval_seconds"] = Retry.IntervalSeconds.ToString(),
        ["source"] = Route.Online ? "online" : "default",
        ["proxy"] = Route.Proxy ?? "system",
        ["parallel"] = Parallel.ToString(),
        ["port"] = Port.ToString(),
        ["auto_upgrade"] = NoUpgrade ? "no" : "yes",
        ["certificate_rotation"] = StrictRotation ? "strict" : "gradual",
        ["certificate_lifetime_months"] = LifetimeMonths.ToString(),
        ["certificate_renewal_days"] = RenewalDays.ToString(),
        ["deploy_missing"] = DeployMissing ? "yes" : "no",
        ["smtp_server"] = Mail.Server,
        ["restore_point"] = Restore switch { RestorePolicy.Required => "required", RestorePolicy.BestEffort => "best_effort", _ => "off" },
        ["auto_email_report"] = AutoReport ? "yes" : "no",
        ["smtp_port"] = Mail.Port.ToString(),
        ["smtp_tls"] = Mail.StartTls ? "yes" : "no",
        ["smtp_credential"] = Mail.Credential,
        ["smtp_from"] = Mail.From,
        ["smtp_to"] = Mail.To,
        ["smtp_format"] = Mail.Html ? "html" : "text"
    };

    internal string MergeSettings(string original)
    {
        var settings = GlobalValues();
        string newline = original.Contains("\r\n") ? "\r\n" : original.Contains('\n') ? "\n" : Environment.NewLine;
        var lines = Regex.Split(original, @"(?<=\n)").ToList();
        bool global = false;
        int insertion = -1;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i].Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                global = line[1..^1].Trim().Equals("global", StringComparison.OrdinalIgnoreCase);
                if (global && insertion < 0) insertion = i + 1;
                continue;
            }
            if (!global || line.Length == 0 || line[0] is '#' or ';') continue;
            int separator = lines[i].IndexOf('=');
            if (separator < 0) continue;
            string key = lines[i][..separator].Trim();
            if (!settings.TryGetValue(key, out string? value)) continue;
            found.Add(key);
            var prior = lines[i][(separator + 1)..];
            int leading = prior.Length - prior.TrimStart(' ', '\t').Length;
            lines[i] = lines[i][..(separator + 1 + leading)] + value + prior[Math.Max(leading, prior.TrimEnd().Length)..];
        }
        var missing = settings.Where(p => !found.Contains(p.Key)).Select(p => p.Key + "=" + p.Value + newline);
        if (insertion < 0) lines.Insert(0, "[global]" + newline + string.Concat(missing) + newline);
        else
        {
            if (!lines[insertion - 1].EndsWith('\n')) lines[insertion - 1] += newline;
            lines.InsertRange(insertion, missing);
        }
        MergeHosts(lines, newline);
        return string.Concat(lines);
    }

    public void SaveSettings() => SaveSettings(SavePath);

    internal void SaveSettings(string path)
    {
        string original = "";
        Encoding encoding = new UTF8Encoding(false);
        if (loadedConfig != null)
        {
            using var reader = new StreamReader(new MemoryStream(loadedConfig), new UTF8Encoding(false, true), true);
            original = reader.ReadToEnd();
            encoding = reader.CurrentEncoding;
        }
        var updated = MergeSettings(original);
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(updated)];
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            if (loadedConfig == null)
            {
                if (File.Exists(path)) throw new IOException("Config already exists. Load it before saving.");
                File.Move(temp, path);
            }
            else
            {
                if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(loadedConfig))
                    throw new IOException("Config changed on disk. Reload before saving.");
                File.Replace(temp, path, null);
            }
            loadedConfig = bytes;
            ConfigPath = path;
            EditedHosts.Clear();
            RemovedMembers.Clear();
            RememberConfiguration();
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public bool DrawSave(ref int scroll)
    {
        int width = Math.Max(1, Console.WindowWidth - 1), height = Console.WindowHeight - 1;
        var lines = new List<string> { " SAVE SETTINGS AND CUSTOM HOSTS", " " + SavePath, "" };
        foreach (var name in EditedHosts)
        {
            var host = Targets.FirstOrDefault(t => t.Custom && t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            lines.Add(host == null ? $" Remove [host:{name}] and group references" :
                $" {host.Label}  {Module.Describe(host)}  credential={host.Credential ?? "(none)"}");
        }
        lines.AddRange(GlobalValues().Select(pair => $" {pair.Key,-25} {pair.Value}"));
        lines.Add("");
        lines.Add(" Only credential names are saved. Passwords stay in Credential Manager.");
        lines.Add(" Marks, scan results and temporary host filters are not saved.");
        var content = lines.SelectMany(line => line.Length == 0 ? [""] :
            line.Chunk(width).Select(part => new string(part))).ToArray();
        int page = Math.Max(1, height - 2);
        scroll = Math.Clamp(scroll, 0, Math.Max(0, content.Length - page));
        bool fits = height >= 6 && width >= 32;
        for (int i = 0; i < height; i++)
        {
            Console.SetCursorPosition(0, i);
            Console.BackgroundColor = i == 0 || i == height - 1 ? ConsoleColor.DarkBlue : ConsoleColor.Black;
            Console.ForegroundColor = i <= 1 ? ConsoleColor.Cyan : ConsoleColor.White;
            var text = i == height - 1 ? (fits ? " Y Save   Esc Cancel" : " Enlarge the window. Esc Back") :
                i + scroll < content.Length ? Dashboard.Clean(content[i + scroll]) : "";
            Console.Write(text.PadRight(width)[..width]);
        }
        if (height > 0) Prompt.Band(0, " !  CONFIRM   |   SAVE SETTINGS AND CUSTOM HOSTS");
        if (height > 1) Prompt.Band(height - 1, fits ? " [Y] Save   Esc Cancel   Up/Down Scroll" : " Enlarge the window. Esc Back");
        return fits;
    }
}
