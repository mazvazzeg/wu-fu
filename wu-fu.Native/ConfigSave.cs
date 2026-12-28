using System.Text;
using System.Text.RegularExpressions;

namespace WuFu.Native;

internal sealed partial class Options
{
    private byte[]? loadedConfig;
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
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public bool DrawSave(ref int scroll)
    {
        int width = Math.Max(1, Console.WindowWidth - 1), height = Console.WindowHeight - 1;
        var lines = new List<string> { " SAVE GLOBAL SETTINGS", " " + SavePath, "" };
        lines.AddRange(GlobalValues().Select(pair => $" {pair.Key,-25} {pair.Value}"));
        lines.Add("");
        lines.Add(" Inventory and host credential references stay unchanged.");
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
        if (height > 0) Prompt.Band(0, " !  CONFIRM   |   SAVE GLOBAL SETTINGS");
        if (height > 1) Prompt.Band(height - 1, fits ? " [Y] Save   Esc Cancel   Up/Down Scroll" : " Enlarge the window. Esc Back");
        return fits;
    }
}
