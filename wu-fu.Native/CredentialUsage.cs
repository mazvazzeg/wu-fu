namespace WuFu.Native;

// Only reference names and inventory metadata are needed. Never bind to AD or
// prompt for a credential while the operator is trying to repair the vault.
internal sealed class CredentialUsage
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    internal SortedSet<string> Domains { get; } = new(Names);
    internal SortedDictionary<string, string> Hosts { get; } = new(Names);
    internal bool DefaultAd { get; private set; }
    internal bool Smtp { get; private set; }
    internal bool Referenced => DefaultAd || Smtp || Domains.Count > 0 || Hosts.Count > 0;
    internal string Summary => string.Join("  ", new[]
    {
        DefaultAd ? "AD default" : null,
        Domains.Count > 0 ? $"Domains {Domains.Count}" : null,
        Hosts.Count > 0 ? $"Hosts {Hosts.Count}" : null,
        Smtp ? "SMTP" : null
    }.OfType<string>());

    internal IEnumerable<string> Lines()
    {
        if (DefaultAd) yield return "Default AD credential [global]";
        if (Smtp) yield return "SMTP reporting [global]";
        foreach (var domain in Domains) yield return $"Domain  {domain}";
        foreach (var host in Hosts.Values) yield return $"Host    {host}";
    }

    internal sealed class Index
    {
        private readonly Dictionary<string, CredentialUsage> entries = new(Names);
        internal string Path { get; }
        internal string? Warning { get; }
        internal bool Offline { get; }

        internal Index(Options? active, string? config = null)
        {
            Offline = active == null;
            Path = config ?? active?.SavePath ?? new Options().SavePath;
            if (active != null) AddSettings(active);
            try
            {
                // Include hosts outside the current filter, but an unsaved edit or
                // deletion replaces the whole on-disk host definition immediately.
                AddSettings(Options.ReadConfiguration(Path), active?.EditedHosts);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                or FormatException or OverflowException or NotSupportedException)
            {
                Warning = e is FileNotFoundException ? "Config file missing. Usage may be incomplete."
                    : "Cannot read config. Usage may be incomplete.";
            }
            if (active == null) return;
            foreach (var target in active.Targets)
            {
                if (target.Local || target.Credential == null) continue;
                var usage = For(target.Credential);
                string label = target.Label;
                if (target.CredentialDomain is { } domain)
                {
                    usage.Domains.Add(domain);
                    label += $"  (via {domain})";
                }
                if (target.SkipReason != null) label += "  [excluded]";
                usage.Hosts[target.Name] = label;
            }
        }

        internal CredentialUsage For(string name)
        {
            if (!entries.TryGetValue(name, out var usage)) entries.Add(name, usage = new());
            return usage;
        }

        private void AddSettings(Options options, ISet<string>? replacedHosts = null)
        {
            if (options.DirectoryCredential != null) For(options.DirectoryCredential).DefaultAd = true;
            if (options.Mail.Credential.Length > 0) For(options.Mail.Credential).Smtp = true;
            foreach (var section in options.Sections)
            {
                if (section.Kind is not ("domain" or "host")) continue;
                if (section.Kind == "host" && replacedHosts?.Contains(section.Name) == true) continue;
                var references = section.Fields.Where(f => f.Key is "credential" or "key_passphrase_credential" or "elevation_credential").Select(f => f.Value);
                if (section.Kind == "domain")
                {
                    foreach (var name in references.DefaultIfEmpty(options.DirectoryCredential))
                        if (name != null) For(name).Domains.Add(section.Name);
                }
                else
                {
                    string? address = section.Fields.FirstOrDefault(f => f.Key == "address").Value;
                    string label = address == null || Names.Equals(address, section.Name)
                        ? section.Name : $"{section.Name} ({address})";
                    foreach (var name in references) For(name).Hosts[section.Name] = label;
                }
            }
        }

        internal string Heading(string name, bool delete) => !delete ? "CREDENTIAL USAGE" :
            For(name).Referenced ? "IN USE - DELETE CREDENTIAL?" :
            Warning != null ? "USAGE UNKNOWN - DELETE CREDENTIAL?" : "DELETE CREDENTIAL?";

        internal IEnumerable<string> Details(string name)
        {
            var usage = For(name);
            if (Warning != null) yield return Warning;
            if (usage.Referenced) yield return usage.Summary;
            else if (Warning == null) yield return "No references found in this configuration.";
            yield return Offline ? "Config only. AD hosts were not queried." : "Current inventory and configuration";
            yield return Path;
            yield return "";
            foreach (var line in usage.Lines()) yield return line;
        }
    }
}
