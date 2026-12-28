using System.ComponentModel;
using System.DirectoryServices.Protocols;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace WuFu.Native;

internal sealed class DomainScope
{
    public string Name { get; }
    public string Root { get; }
    public string BaseDn => dn ?? Root;
    public string? Credential { get; private set; }
    private string? dn;

    public DomainScope(string name)
    {
        if (!AdModule.IsName(name) || !name.Contains('.') || IPAddress.TryParse(name, out _))
            throw new ArgumentException("Expected a DNS domain such as [domain:example.test].");
        Name = name;
        Root = string.Join(",", name.Split('.').Select(label => $"DC={label}"));
    }

    public void Set(string key, string value)
    {
        if (key == "dn")
        {
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1].Trim();
            // The search base is an LDAP DN, never a filter, URL or server name.
            var suffix = string.Join(@",\s*", Root.Split(',').Select(Regex.Escape));
            if (dn != null || value.Contains('"') || value.Any(char.IsControl) ||
                !Regex.IsMatch(value, @"(?:\A|(?<!\\),\s*)" + suffix + @"\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new ArgumentException($"Expected one search dn within {Root} for [domain:{Name}].");
            dn = value;
        }
        else if (key == "credential" && Credential == null && Options.IsCredential(value))
            Credential = value;
        else throw new ArgumentException($"Invalid or duplicate field '{key}' in [domain:{Name}]. Use dn and credential=NAME.");
    }
}

internal sealed record DomainComputer(Guid Id, string Name, string? Dns, bool Disabled, string? DistinguishedName = null,
    int AccountFlags = 0, string? OperatingSystem = null, string? OperatingSystemVersion = null)
{
    internal Version? WindowsVersion
    {
        get
        {
            if (OperatingSystem != null && !OperatingSystem.Contains("Windows", StringComparison.OrdinalIgnoreCase))
                return null;
            if (OperatingSystemVersion is not { Length: > 0 and <= 48 } value) return null;
            // AD commonly stores the version as "10.0 (17763)".
            string normalized = Regex.Replace(value.Trim(), @"^([0-9]+\.[0-9]+)\s*\(([0-9]+)\)$", "$1.$2");
            return Version.TryParse(normalized, out var version) && version.Build > 0 ? version : null;
        }
    }

    internal string? Unavailable(string domain)
    {
        if (Disabled) return "Disabled computer account";
        if (Dns == null) return "Missing dNSHostName";
        if (!AdModule.IsName(Dns) || !Dns.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
            return "Invalid or out-of-domain dNSHostName";
        if (Dns.Split('.')[0].Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            return "Controller computer (use --local)";
        return null;
    }
}

internal static class ActiveDirectory
{
    internal static string? JoinedDomain() => MachineRole.Local().Domain;

    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DsGetDcNameW(string? computer, string domain, IntPtr guid, string? site,
        uint flags, out IntPtr info);
    [DllImport("Netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    private static string Controller(string domain)
    {
        const uint requireDirectory = 0x10, dnsDomain = 0x20000, returnDns = 0x40000000;
        int code = DsGetDcNameW(null, domain, IntPtr.Zero, null, requireDirectory | dnsDomain | returnDns, out var info);
        if (code != 0) throw new Win32Exception(code);
        try
        {
            // DomainControllerName is the first field of DOMAIN_CONTROLLER_INFO.
            return Marshal.PtrToStringUni(Marshal.ReadIntPtr(info))!.TrimStart('\\');
        }
        finally { NetApiBufferFree(info); }
    }

    internal static IEnumerable<DomainComputer> Read(DomainScope domain)
    {
        string server = domain.Name;
        try
        {
            NetworkCredential? account = domain.Credential == null ? null : WindowsCredential.Read(domain.Credential);
            server = Controller(domain.Name);
            using var ldap = new LdapConnection(new LdapDirectoryIdentifier(server, 389, true, false), account, AuthType.Kerberos)
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            ldap.SessionOptions.ProtocolVersion = 3;
            ldap.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
            ldap.SessionOptions.Signing = true;
            ldap.SessionOptions.Sealing = true;
            ldap.Bind();
            var root = (SearchResponse)ldap.SendRequest(new SearchRequest(null, "(objectClass=*)",
                SearchScope.Base, "defaultNamingContext"));
            if (root.Entries.Count != 1 || !domain.Root.Equals(Value(root.Entries[0], "defaultNamingContext"),
                StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The DC returned a different domain naming context.");

            var search = new SearchRequest(domain.BaseDn, "(objectCategory=computer)", SearchScope.Subtree,
                "objectGUID", "name", "dNSHostName", "userAccountControl", "operatingSystem", "operatingSystemVersion");
            var page = new PageResultRequestControl(500) { IsCritical = true };
            search.Controls.Add(page);
            var results = new List<DomainComputer>();
            do
            {
                var response = (SearchResponse)ldap.SendRequest(search);
                foreach (SearchResultEntry entry in response.Entries)
                {
                    var dns = Value(entry, "dNSHostName");
                    var guid = new Guid((byte[])entry.Attributes["objectGUID"][0]);
                    if (!int.TryParse(Value(entry, "userAccountControl"), out int flags))
                        throw new InvalidDataException("Cannot read computer account status. Check AD read permissions.");
                    results.Add(new(guid, Value(entry, "name") ?? guid.ToString(),
                        string.IsNullOrWhiteSpace(dns) ? null : dns, (flags & 2) != 0, entry.DistinguishedName, flags,
                        Value(entry, "operatingSystem"), Value(entry, "operatingSystemVersion")));
                }
                page.Cookie = response.Controls.OfType<PageResultResponseControl>().Single().Cookie;
            } while (page.Cookie.Length != 0);
            return results;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"AD inventory failed for {domain.Name} ({domain.BaseDn}) via {server}. {ex.Message}", ex);
        }
    }

    private static string? Value(SearchResultEntry entry, string attribute) =>
        entry.Attributes[attribute] is { Count: > 0 } values ? (string)values.GetValues(typeof(string))[0] : null;
}
