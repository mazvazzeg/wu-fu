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
        var ssh = new Dictionary<string, string>();
        foreach (var (key, value) in section.Fields)
        {
            switch (key)
            {
                case "address" when address == null: address = value; break;
                case "credential" when credential == null && Options.IsCredential(value): credential = value; break;
                case "management" when mode == null && value.ToLowerInvariant() is "agent" or "kerberos" or "ssh":
                    mode = value.ToLowerInvariant();
                    break;
                case "port" or "elevation" or "elevation_credential" or "key_passphrase_credential" or "firewall_controller_ip" when ssh.TryAdd(key, value): break;
                default: throw new ArgumentException($"Invalid or duplicate {key} in [host:{section.Name}]. Use management=agent|kerberos|ssh.");
            }
        }
        if (address == null) throw new ArgumentException($"Missing address in [host:{section.Name}].");
        bool ip = IsRemoteIp(address);
        if (!ip && (address.Contains(':') || IPAddress.TryParse(address, out _)))
            throw new ArgumentException("Enter a remote IPv4 address or DNS name without a port.");
        if (!ip) ValidateAddress(address);
        else if (mode == "kerberos") throw new ArgumentException("IP addresses require management=agent or ssh.");
        if (mode == "ssh")
        {
            var linux = new Target(section.Name, address, false, [], credential) { Custom = true, Ssh = SshSettings.Parse(ssh) };
            linux.LinuxEnrolled = File.Exists(LinuxPairing.PathFor(Identity.Root, LinuxPairing.Key(linux)));
            return linux;
        }
        if (ssh.Count != 0) throw new ArgumentException($"SSH options require management=ssh in [host:{section.Name}].");
        return new(section.Name, address, false, [], credential) { Custom = true, AgentOnly = ip || mode == "agent" };
    }

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal Target AddCustom(Options options, string name, string address, bool agentOnly, SshSettings? ssh = null, string? login = null)
    {
        var section = new InventorySection("host", name);
        section.Fields.Add(("address", address));
        if (ssh != null)
        {
            section.Fields.Add(("management", "ssh"));
            if (login != null) section.Fields.Add(("credential", login));
            ssh.Save(section);
        }
        else if (agentOnly) section.Fields.Add(("management", "agent"));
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

    internal void EditCustom(Options options, Target host, bool delete, string? credential = null, SshSettings? ssh = null)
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
            ssh ??= host.Ssh;
            ssh?.Save(section);
            staticTargets[index] = staticTargets[index] with { Credential = credential, Ssh = ssh, Linux = null, OfferedKey = null };
            var inherited = host.UsesKerberos && credential == null ? host.DirectorySource : null;
            options.Targets[active] = host with { Credential = credential ?? inherited?.Credential,
                Ssh = ssh, Linux = null, OfferedKey = null, LinuxRdaPort = 0, LinuxEnrolled = ssh != null &&
                    File.Exists(LinuxPairing.PathFor(Identity.Root, ssh.Endpoint(host))), ReportedAgent = null,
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
