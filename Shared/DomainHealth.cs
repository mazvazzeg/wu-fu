using Microsoft.Win32;
using System.ComponentModel;
using System.DirectoryServices.Protocols;
using System.Runtime.InteropServices;

namespace WuFu;

// Runs on the DC, either in the local controller or in the authenticated agent.
internal static class DomainHealth
{
    internal static DcHealth Check() => Check(null);

    internal static DcHealth Check(PostBootSync? sync)
    {
        bool syncedBeforeProbe = sync?.Completed == true;
        string directory = "Not checked", dns = "Not checked", replication = "Not checked";
        var role = MachineRole.Local();
        if (!role.IsDc || string.IsNullOrEmpty(role.Domain))
            return new(false, "Windows does not report a domain controller", dns, replication);
        var host = $"{Environment.MachineName}.{role.Domain}";
        bool adReady = false, dnsReady = false, replicationReady = false;
        string? domain = null, config = null;
        string[] partitions = [];
        bool readOnly = false;
        int? replicationOptions = null;
        using var ldap = new LdapConnection(new LdapDirectoryIdentifier(host, 389, true, false), null, AuthType.Kerberos)
            { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            ldap.SessionOptions.ProtocolVersion = 3;
            ldap.SessionOptions.Signing = true;
            ldap.SessionOptions.Sealing = true;
            ldap.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
            ldap.Bind();
            var root = Search(ldap, null, SearchScope.Base, "(objectClass=*)", "dnsHostName", "defaultNamingContext",
                "configurationNamingContext", "isSynchronized", "namingContexts", "dsServiceName")[0];
            if (!host.Equals(Value(root, "dnsHostName"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("LDAP answered from a different host");
            domain = Value(root, "defaultNamingContext");
            config = Value(root, "configurationNamingContext");
            partitions = root.Attributes["namingContexts"].GetValues(typeof(string)).Cast<string>().ToArray();
            var settings = Search(ldap, Value(root, "dsServiceName"), SearchScope.Base, "(objectClass=*)",
                "msDS-isRODC", "options")[0];
            readOnly = settings.Attributes.Contains("msDS-isRODC") &&
                Value(settings, "msDS-isRODC").Equals("TRUE", StringComparison.OrdinalIgnoreCase);
            replicationOptions = int.Parse(Value(settings, "options"));
            if (!Value(root, "isSynchronized").Equals("TRUE", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("RootDSE is not synchronized");
            foreach (var name in new[] { "SYSVOL", "NETLOGON" })
            {
                int code = NetShareGetInfo(null, name, 0, out var buffer);
                if (code != 0) throw new InvalidDataException($"{name} unavailable ({code})");
                NetApiBufferFree(buffer);
            }
            adReady = true;
            directory = "OK (LDAP synchronized, SYSVOL, NETLOGON)";
        }
        catch (Exception ex) { directory = "Waiting. " + Protocol.Error(ex); }

        try
        {
            using var dnsService = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\DNS");
            string prefix = "_ldap._tcp.";
            if (readOnly)
            {
                CheckCode(DsGetSiteNameW(null, out var site));
                try { prefix += Marshal.PtrToStringUni(site) + "._sites."; }
                finally { NetApiBufferFree(site); }
            }
            string record = prefix + "dc._msdcs." + role.Domain + ".";
            DnsProbe.Verify(record, host, false);
            if (dnsService != null) DnsProbe.Verify(record, host, true);
            dnsReady = true;
            dns = "OK (LDAP SRV and host address" + (dnsService == null ? ", configured DNS)" : ", configured and local DNS)");
        }
        catch (Exception ex) { dns = "Waiting. " + Protocol.Error(ex); }

        // A missing share or unsynchronized RootDSE must not mask independent replication errors.
        if (replicationOptions is int options)
        {
            try
            {
                const int inboundDisabled = 2, outboundDisabled = 4;
                if ((options & (inboundDisabled | outboundDisabled)) != 0)
                    throw new InvalidDataException("Inbound or outbound replication disabled");
                var controllers = Search(ldap, domain, SearchScope.Subtree,
                    "(&(objectCategory=computer)(|(userAccountControl:1.2.840.113556.1.4.803:=8192)(userAccountControl:1.2.840.113556.1.4.803:=67108864)))",
                    "dNSHostName");
                if (!controllers.Cast<SearchResultEntry>().Any(c => host.Equals(Value(c, "dNSHostName"), StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Cannot confirm local DC in the directory");
                var links = Neighbors(host, partitions);
                bool onlyServer = controllers.Count == 1 && links.Count == 0 &&
                    Search(ldap, "CN=Sites," + config, SearchScope.Subtree, "(objectClass=nTDSDSA)", "distinguishedName").Count == 1;
                (replicationReady, replication) = Evaluate(links, domain!, controllers.Count, onlyServer,
                    DateTime.UtcNow.AddMilliseconds(-Environment.TickCount64), DateTime.UtcNow);
                if (sync != null)
                    (replicationReady, replication) = sync.Observe(host, adReady, dnsReady, links.Count > 0,
                        syncedBeforeProbe, (replicationReady, replication));
            }
            catch (Exception ex) { replication = "Waiting. " + Protocol.Error(ex); }
        }
        return new(adReady && dnsReady && replicationReady, directory, dns, replication,
            syncedBeforeProbe ? sync?.Output : null);
    }

    private static SearchResultEntryCollection Search(LdapConnection ldap, string? dn, SearchScope scope, string filter,
        params string[] attributes) =>
        ((SearchResponse)ldap.SendRequest(new SearchRequest(dn, filter, scope, attributes))).Entries;

    private static string Value(SearchResultEntry entry, string name) =>
        entry.Attributes[name] is { Count: > 0 } a ? (string)a.GetValues(typeof(string))[0]
            : throw new InvalidDataException($"Missing {name}");

    internal sealed record Link(string Partition, string Source, uint Result, uint Failures, DateTime Success);
    internal static (bool Ready, string Text) Evaluate(IReadOnlyList<Link> links, string domain, int controllers,
        bool onlyServer, DateTime boot, DateTime now)
    {
        if (controllers < 1) return (false, "DC inventory unavailable");
        if (links.Count == 0)
            return controllers == 1 && onlyServer ? (true, "N/A (single DC confirmed)") : (false, "No inbound partners found");
        foreach (var link in links)
        {
            if (link.Result != 0 || link.Failures != 0)
                return (false, $"{link.Source} {link.Partition} error {link.Result}, failures {link.Failures}");
            if (link.Success < now.AddHours(-24) || link.Success > now.AddMinutes(1))
                return (false, $"Invalid or stale last success from {link.Source} for {link.Partition}");
        }
        var relevant = controllers > 1 ? links.Where(l => domain.Equals(l.Partition, StringComparison.OrdinalIgnoreCase)) : links;
        if (!relevant.Any(l => l.Success >= boot))
            return (false, "Waiting for a successful inbound replication cycle since boot");
        return (true, $"OK ({links.Count} inbound links, successful sync since boot)");
    }

    // DS_REPL_NEIGHBORW from ntdsapi.h. The returned array follows two DWORDs.
    [StructLayout(LayoutKind.Sequential)]
    private struct Neighbor
    {
        public IntPtr Partition, Dsa, Address, Transport;
        public uint Flags, Reserved;
        public Guid PartitionId, DsaId, Invocation, TransportId;
        public long LastChange, Filter, Success, Attempt;
        public uint Result, Failures;
    }

    private static List<Link> Neighbors(string host, string[] partitions)
    {
        if (partitions.Length == 0) throw new InvalidDataException("No directory partitions");
        CheckCode(DsBindW(host, null, out var ds));
        var links = new List<Link>();
        try
        {
            foreach (var partition in partitions)
            {
                const int neighbors = 0;
                CheckCode(DsReplicaGetInfoW(ds, neighbors, partition, IntPtr.Zero, out var info));
                try
                {
                    int count = Marshal.ReadInt32(info);
                    for (int i = 0; i < count; i++)
                    {
                        var n = Marshal.PtrToStructure<Neighbor>(info + 8 + i * Marshal.SizeOf<Neighbor>());
                        links.Add(new(partition, Marshal.PtrToStringUni(n.Address) ?? n.DsaId.ToString(),
                            n.Result, n.Failures, DateTime.FromFileTimeUtc(n.Success)));
                    }
                }
                finally { DsReplicaFreeInfo(neighbors, info); }
            }
        }
        finally { DsUnBindW(ref ds); }
        return links;
    }

    private static void CheckCode(int code)
    {
        if (code != 0) throw new Win32Exception(code);
    }
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int NetShareGetInfo(string? server, string share, int level, out IntPtr info);
    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern int NetApiBufferFree(IntPtr buffer);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DsGetSiteNameW(string? server, out IntPtr site);
    [DllImport("ntdsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DsBindW(string controller, string? domain, out IntPtr ds);
    [DllImport("ntdsapi.dll", ExactSpelling = true)]
    private static extern int DsUnBindW(ref IntPtr ds);
    [DllImport("ntdsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DsReplicaGetInfoW(IntPtr ds, int type, string partition, IntPtr source, out IntPtr info);
    [DllImport("ntdsapi.dll", ExactSpelling = true)]
    private static extern void DsReplicaFreeInfo(int type, IntPtr info);
}
