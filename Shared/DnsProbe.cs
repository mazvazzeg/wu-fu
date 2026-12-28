using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace WuFu;

internal static class DnsProbe
{
    // DNS_QUERY_REQUEST / DNS_QUERY_RESULT version 1 from windns.h.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Request
    {
        public uint Version;
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        public ushort Type;
        public ulong Options;
        public IntPtr Servers;
        public uint Interface;
        public IntPtr Callback, Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Result
    {
        public uint Version;
        public int Status;
        public ulong Options;
        public IntPtr Records, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Record
    {
        public IntPtr Next, Name;
        public ushort Type, Size;
        public uint Flags, Ttl, Reserved;
    }

    [DllImport("dnsapi.dll")]
    private static extern int DnsQueryEx(ref Request request, ref Result result, IntPtr cancel);
    [DllImport("dnsapi.dll")]
    private static extern void DnsFree(IntPtr records, int freeType);

    internal static void Verify(string service, string host, bool local)
    {
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).ToHashSet();
        IntPtr servers = IntPtr.Zero;
        try
        {
            if (local)
            {
                // One DNS_ADDR_ARRAY entry with a sockaddr_in for 127.0.0.1:53.
                byte[] server = new byte[32 + 64];
                server[0] = server[4] = 1; // MaxCount, AddrCount
                server[12] = server[32] = 2; // AF_INET
                server[35] = 53;
                IPAddress.Loopback.GetAddressBytes().CopyTo(server, 36);
                servers = Marshal.AllocHGlobal(server.Length);
                Marshal.Copy(server, 0, servers, server.Length);
            }

            string source = local ? "local DNS" : "configured DNS";
            if (!Query(service, 33, servers, data =>
                Marshal.ReadInt16(data, IntPtr.Size + 4) == 389 &&
                host.Equals(Marshal.PtrToStringUni(Marshal.ReadIntPtr(data))?.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"{source} missing {host}:389 in {service}");
            bool Matches(IntPtr data, int length)
            {
                var ip = new byte[length];
                Marshal.Copy(data, ip, 0, length);
                return addresses.Contains(new IPAddress(ip));
            }
            if (!Query(host + ".", 1, servers, data => Matches(data, 4)) &&
                !Query(host + ".", 28, servers, data => Matches(data, 16)))
                throw new InvalidDataException($"{source} has no matching A/AAAA for {host}");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidDataException($"{(local ? "Local" : "Configured")} DNS error {ex.NativeErrorCode}: {ex.Message}", ex);
        }
        finally { if (servers != IntPtr.Zero) Marshal.FreeHGlobal(servers); }
    }

    private static bool Query(string name, ushort type, IntPtr servers, Func<IntPtr, bool> matches)
    {
        const ulong wireOnly = 0x100, fqdn = 0x1000;
        var request = new Request { Version = 1, Name = name, Type = type, Options = wireOnly | fqdn, Servers = servers };
        var result = new Result { Version = 1 };
        int code = DnsQueryEx(ref request, ref result, IntPtr.Zero);
        try
        {
            if (code == 0) code = result.Status;
            if (code is 9003 or 9501) return false;
            if (code != 0) throw new Win32Exception(code);
            for (var ptr = result.Records; ptr != IntPtr.Zero;)
            {
                var record = Marshal.PtrToStructure<Record>(ptr);
                if (record.Type == type && (record.Flags & 3) == 1 &&
                    matches(ptr + Marshal.SizeOf<Record>())) return true;
                ptr = record.Next;
            }
            return false;
        }
        finally { if (result.Records != IntPtr.Zero) DnsFree(result.Records, 1); }
    }
}
