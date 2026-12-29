using System.Net;
using System.Net.Sockets;

namespace WuFu.Native;

internal sealed partial class AdModule
{
    // Reject abbreviated, octal and integer IPv4 forms and URL/port syntax.
    private static bool IsRemoteIp(string value)
    {
        if (!IPAddress.TryParse(value, out var ip) || IPAddress.IsLoopback(ip)) return false;
        return ip.AddressFamily == AddressFamily.InterNetwork && ip.ToString() == value &&
            ip.GetAddressBytes()[0] is > 0 and < 224;
    }

    internal static Target ParseCustom(InventorySection section)
    {
        ValidateAddress(section.Name);
        string? address = null, credential = null, mode = null;
        foreach (var (key, value) in section.Fields)
        {
            switch (key)
            {
                case "address" when address == null: address = value; break;
                case "credential" when credential == null && Options.IsCredential(value): credential = value; break;
                case "management" when mode == null && value.ToLowerInvariant() is "agent" or "kerberos":
                    mode = value.ToLowerInvariant();
                    break;
                default: throw new ArgumentException($"Invalid or duplicate {key} in [host:{section.Name}]. Use address, management=agent|kerberos and credential.");
            }
        }
        if (address == null) throw new ArgumentException($"Missing address in [host:{section.Name}].");
        bool ip = IsRemoteIp(address);
        if (!ip && (address.Contains(':') || IPAddress.TryParse(address, out _)))
            throw new ArgumentException("Enter a remote IPv4 address or DNS name without a port.");
        if (!ip) ValidateAddress(address);
        else if (mode == "kerberos") throw new ArgumentException("IP addresses require management=agent.");
        return new(section.Name, address, false, [], credential) { Custom = true, AgentOnly = ip || mode == "agent" };
    }

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal Target AddCustom(Options options, string name, string address, bool agentOnly)
    {
        var section = new InventorySection("host", name);
        section.Fields.Add(("address", address));
        if (agentOnly) section.Fields.Add(("management", "agent"));
        var host = ParseCustom(section);
        if (options.Targets.Any(t => Names.Equals(t.Name, name) || Names.Equals(t.Address, host.Address) ||
            Names.Equals(t.Name, host.Address) || Names.Equals(t.Address, name)))
            throw new ArgumentException("Name or address already exists in this inventory.");
        options.Sections.Add(section);
        options.EditedHosts.Add(name);
        options.Targets.Add(host);
        staticTargets = [.. staticTargets, host];
        return host;
    }

    internal void EditCustom(Options options, Target host, bool delete, string? credential = null)
    {
        if (!host.Custom || !options.Targets.Contains(host)) throw new ArgumentException("Highlight a custom host.");
        if (credential != null && !Options.IsCredential(credential)) throw new ArgumentException("Invalid credential name.");
        var section = options.Sections.Single(s => s.Kind == "host" && Names.Equals(s.Name, host.Name));
        int index = Array.FindIndex(staticTargets, t => Names.Equals(t.Name, host.Name));
        int active = options.Targets.IndexOf(host);
        options.EditedHosts.Add(host.Name);
        if (!delete)
        {
            section.Fields.RemoveAll(f => f.Key == "credential");
            if (credential != null) section.Fields.Add(("credential", credential));
            staticTargets[index] = staticTargets[index] with { Credential = credential };
            var inherited = !host.AgentOnly && credential == null ? host.DirectorySource : null;
            options.Targets[active] = host with { Credential = credential ?? inherited?.Credential,
                CredentialDomain = inherited?.CredentialDomain };
            return;
        }

        options.Sections.Remove(section);
        options.RemovedMembers.Add(host.Name);
        foreach (var group in options.Sections.Where(s => s.Kind == "group"))
        {
            for (int i = group.Fields.Count - 1; i >= 0; i--)
            {
                string members = options.RemainingMembers(group.Fields[i].Value);
                if (members.Length == 0) group.Fields.RemoveAt(i);
                else group.Fields[i] = ("hosts", members);
            }
        }
        staticTargets = staticTargets.Where(t => !Names.Equals(t.Name, host.Name)).ToArray();
        if (host.DirectorySource != null) options.Targets[active] = host.DirectorySource;
        else options.Targets.RemoveAt(active);
        if (options.Targets.Count == 0)
        {
            var local = LocalTarget();
            options.Targets.Add(local);
            staticTargets = [local];
        }
    }

    private static Target LocalTarget() => new(Environment.MachineName, Environment.MachineName, true, [])
        { ReportedRole = MachineRole.Local(), ReportedWindows = WindowsBuild.Local() };
}
