using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace WuFu;

internal sealed record MachineRole(bool IsDc, string? Domain, string Description)
{
    internal static MachineRole? FromAccount(string domain, int flags)
    {
        const int serverTrust = 0x2000, partialSecrets = 0x04000000;
        if ((flags & partialSecrets) != 0) return new(true, domain, "Read-only Active Directory domain controller");
        return (flags & serverTrust) != 0 ? new(true, domain, "Active Directory domain controller") : null;
    }

    [JsonIgnore] public string Details => Domain == null ? Description : $"{Description} in {Domain}";

    [StructLayout(LayoutKind.Sequential)]
    private struct PrimaryDomainInfo
    {
        public int Role;
        public uint Flags;
        public IntPtr FlatName, DnsName, ForestName;
        public Guid DomainGuid;
    }

    [DllImport("Netapi32.dll", ExactSpelling = true)]
    private static extern int DsRoleGetPrimaryDomainInformation(IntPtr server, int level, out IntPtr info);
    [DllImport("Netapi32.dll", ExactSpelling = true)]
    private static extern void DsRoleFreeMemory(IntPtr info);

    // Query the machine's AD membership. The signed-in account may belong to another domain.
    internal static MachineRole Local()
    {
        const int primaryDomainInfoBasic = 1;
        int code = DsRoleGetPrimaryDomainInformation(IntPtr.Zero, primaryDomainInfoBasic, out var buffer);
        if (code != 0) throw new Win32Exception(code);
        try
        {
            var info = Marshal.PtrToStructure<PrimaryDomainInfo>(buffer);
            string? domain = info.Role is 0 or 2 ? null : Marshal.PtrToStringUni(info.DnsName);
            return new(info.Role is 4 or 5, domain, info.Role switch
            {
                0 => "Standalone workstation", 1 => "Domain workstation",
                2 => "Standalone server", 3 => "Domain member server",
                4 => "Active Directory domain controller", 5 => "Active Directory domain controller (PDC emulator)",
                _ => throw new InvalidDataException("Unknown Windows computer role.")
            });
        }
        finally { DsRoleFreeMemory(buffer); }
    }

}

internal sealed record DcHealth(bool Ready, string Directory, string Dns, string Replication,
    RepadminOutput? Output = null)
{
    [JsonIgnore] public string Details => $"AD: {Directory} | DNS: {Dns} | Replication: {Replication}";
    [JsonIgnore] public string Summary => $"AD {Short(Directory)} | DNS {Short(Dns)} | Repl {Short(Replication)}";
    private static string Short(string value) => value.StartsWith("OK", StringComparison.Ordinal) ? "OK" :
        value.StartsWith("N/A", StringComparison.Ordinal) ? "N/A" : "wait";
}
