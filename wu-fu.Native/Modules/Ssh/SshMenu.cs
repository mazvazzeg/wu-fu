using System.Net;
using System.Net.Sockets;

namespace WuFu.Native;

internal static class SshMenu
{
    internal static async Task<string?> PickLogin(string name, string? login, Action background, CancellationToken ct,
        Func<MenuOrigin>? parent = null)
    {
        MenuItem[] types = [new("SSH password...", 0, Shortcut: ""), new("SSH private key...", 0, Shortcut: "")];
        int current = login != null && WindowsCredential.Find(login)?.Kind == CredentialKind.SshPrivateKey ? 1 : 0;
        var type = await ActionMenu.PickRowAsync("SSH LOGIN   " + name, types, background, ct, current, parent: parent);
        if (type == null) return null;
        return await CredentialManager.PickAsync(type.Value.Index == 0 ? CredentialKind.SshPassword : CredentialKind.SshPrivateKey,
            login, "SSH LOGIN   " + name, background, ct, parent);
    }

    // Let Windows select the interface for this destination (including VPNs).
    // Connecting a UDP socket selects a route without sending a datagram.
    internal static async Task<string?> FirewallSource(string destination, CancellationToken ct,
        Func<IPAddress, string?>? choose = null)
    {
        static string? LocalAddress(IPAddress remote)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(remote, 54322);
            return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString();
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var targets = await Dns.GetHostAddressesAsync(destination, AddressFamily.InterNetwork, limit.Token);
            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if ((choose ?? LocalAddress)(target) is { } source && LinuxService.ValidAddress(source)) return source;
                }
                catch (SocketException) { }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (SocketException) { }
        catch (ArgumentException) { }
        return null;
    }

    internal static async Task<SshSettings?> Configure(string name, SshSettings settings, string? login, Action draw,
        CancellationToken ct, string? newHostAddress = null)
    {
        string? text = await ConsoleForm.Field("SSH   " + name, "Port", "SSH port (1..65535)",
            settings.Port.ToString(), 5, ct, "hosts");
        if (text == null) return null;
        if (!int.TryParse(text, out int port) || port is < 1 or > 65535) throw new ArgumentException("SSH port must be 1..65535.");
        async Task<string?> Password(string label, string? current) =>
            await CredentialManager.PickAsync(CredentialKind.SshPassword, current, label, draw, ct);
        string? phrase = null;
        if (login != null && WindowsCredential.Find(login)?.Kind == CredentialKind.SshPrivateKey)
        {
            phrase = await Password("KEY PASSPHRASE   (clear for unencrypted key)", settings.KeyPassphrase);
            if (phrase == null) return null;
        }
        MenuItem[] modes = [new("None - assess as login user", 0, Shortcut: ""),
            new("sudo (check root access)", 0, Shortcut: ""), new("su - (root login shell)", 0, Shortcut: "")];
        string[] names = ["none", "sudo", "su"];
        var mode = await ActionMenu.PickRowAsync("ELEVATION   " + name, modes, draw, ct, Array.IndexOf(names, settings.Elevation));
        if (mode == null) return null;
        string elevation = names[mode.Value.Index];
        string? credential = null;
        if (elevation != "none")
        {
            credential = await Password(elevation == "sudo" ? "SUDO   (clear for passwordless / login password)" :
                "SU   (root password required)", settings.ElevationCredential);
            if (credential == null) return null;
            if (elevation == "su" && credential == "") throw new ArgumentException("Assign an SSH password for su.");
        }
        var source = settings.FirewallControllerIp;
        if (source == null && newHostAddress != null) source = await FirewallSource(newHostAddress, ct);
        string? address = await ConsoleForm.Field("LINUX RDA   " + name, "Firewall source IPv4",
            "Check the controller address (especially with NAT). Clear to skip firewall setup.", source ?? "", 15, ct, "hosts");
        if (address == null) return null;
        if (address != "" && !LinuxService.ValidAddress(address)) throw new ArgumentException("Enter a single controller IPv4 address.");
        return new(port, elevation, credential == "" ? null : credential, phrase == "" ? null : phrase, address == "" ? null : address);
    }

    internal static string? RemovalBlocked(Target host, PlanQueue hold, bool saved) =>
        saved ? "Resolve the saved queue or recovery before uninstalling." :
        hold.Contains(host) ? "Remove this host from HOLD before uninstalling." :
        host.Credential == null ? "Assign an SSH login with F4, C and configure root access with F4, E to uninstall." : null;

    internal static async Task<ConsoleKey> Manage(Target host, Action draw, CancellationToken ct, Options options)
    {
        var ssh = host.Ssh!;
        var endpoint = ssh.Endpoint(host);
        var pins = SshPinStore.Default;
        var known = pins.Read(endpoint);
        var offered = host.OfferedKey;
        bool mismatch = known != null && offered != null && known != offered;
        bool visible = false;
        async Task<ConsoleKey> Ask(string title, string message, string keys, bool danger)
        {
            var key = await ConsoleForm.Read(() =>
            {
                draw();
                visible = Prompt.Box(title, message, keys, danger);
            }, ct);
            return visible ? key.Key : ConsoleKey.Escape;
        }
        string summary = $"{host.Name}   {endpoint}\nLogin: {host.Credential ?? "(none)"}   Elevation: {ssh.Elevation}\n";
        string trust = known == null ? "No trusted key. Assess first to retrieve it." : $"Trusted: {known}";
        var pairing = LinuxPairing.Stored(host);
        if (pairing != null) trust += "\nLinux RDA: " + pairing.Agent;
        if (offered != null && offered != known) trust = (mismatch ? trust + "\n" : "") + $"Presented: {offered}";
        string keys = "A Assess   C Login   E Settings   " +
            (pairing != null ? "Del Forget RDA   " : known != null ? "Del Forget   " : offered != null ? "T Trust   " : "") + "Esc Back";
        if (pairing == null) keys = "R Register RDA   " + keys;
        var choice = await Ask(mismatch ? "SSH HOST KEY CHANGED - BLOCKED" : "MANAGE SSH HOST", summary + trust, keys, mismatch);
        if (choice == ConsoleKey.R && pairing == null)
        {
            string? pin = await ConsoleForm.Field("REGISTER LINUX RDA   " + host.Name, "RDA SHA-256",
                "Paste the fingerprint from --show-pin on the Linux host", "", 64, ct, "hosts");
            if (pin == null) return ConsoleKey.Escape;
            if (await Ask("REGISTER LINUX RDA?", $"{host.Address}:{options.Port}\n{pin}\nVerify this pin independently before saving.",
                "Y Register and assess   Esc Cancel", true) != ConsoleKey.Y) return ConsoleKey.Escape;
            await LinuxCertificates.Register(host, options.Port, pin, ct);
            return ConsoleKey.A;
        }
        if (choice == ConsoleKey.Delete && pairing != null)
        {
            if (await Ask("FORGET LINUX RDA?", $"{endpoint}\n{pairing.Agent}\nThis returns to SSH management. The remote service stays installed.",
                "Y Forget RDA   Esc Cancel", true) != ConsoleKey.Y) return ConsoleKey.Escape;
            Remote.CheckPairingRemoval([host.Name], options);
            pairing.Forget(host);
            return ConsoleKey.Delete;
        }
        if (choice == ConsoleKey.T && known == null && offered != null)
        {
            if (await Ask("TRUST SSH HOST KEY?", $"{endpoint}\n{offered}\nVerify this fingerprint independently before saving.",
                "Y Trust and assess   Esc Cancel", true) == ConsoleKey.Y)
            {
                pins.Trust(endpoint, offered);
                return ConsoleKey.A;
            }
        }
        if (choice == ConsoleKey.Delete && known != null &&
            await Ask("FORGET SSH HOST KEY?", $"{endpoint}\n{known}\nFuture connections will need fresh verification.",
                "Y Forget   Esc Cancel", true) == ConsoleKey.Y)
        {
            pins.Forget(endpoint, known);
            host.Linux = null;
            host.OfferedKey = null;
            return ConsoleKey.Delete;
        }
        return choice is ConsoleKey.A or ConsoleKey.C or ConsoleKey.E ? choice : ConsoleKey.Escape;
    }
}
