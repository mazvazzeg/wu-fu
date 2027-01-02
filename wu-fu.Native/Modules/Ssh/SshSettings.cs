using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace WuFu.Native;

internal sealed record SshSettings(int Port = 22, string Elevation = "none", string? ElevationCredential = null,
    string? KeyPassphrase = null, string? FirewallControllerIp = null)
{
    internal static SshSettings Parse(Dictionary<string, string> fields)
    {
        if (!int.TryParse(fields.GetValueOrDefault("port", "22"), NumberStyles.None, CultureInfo.InvariantCulture,
                out var port) || port is < 1 or > 65535)
            throw new ArgumentException("SSH port must be 1..65535.");
        string? Reference(string key) => !fields.TryGetValue(key, out string? name) ? null :
            Options.IsCredential(name) ? name : throw new ArgumentException($"Invalid SSH credential reference in {key}.");
        var mode = fields.GetValueOrDefault("elevation", "none").ToLowerInvariant();
        var elevation = Reference("elevation_credential");
        if (mode is not ("none" or "sudo" or "su")) throw new ArgumentException("Use elevation=none, sudo or su.");
        if (mode == "none" && elevation != null) throw new ArgumentException("Set sudo or su before assigning an elevation credential.");
        var source = fields.GetValueOrDefault("firewall_controller_ip");
        if (source != null && !LinuxService.ValidAddress(source)) throw new ArgumentException("Use a single controller IPv4 address.");
        return new(port, mode, elevation, Reference("key_passphrase_credential"), source);
    }

    internal void Save(InventorySection section)
    {
        section.Fields.RemoveAll(f => f.Key is "port" or "elevation" or "elevation_credential" or "key_passphrase_credential" or "firewall_controller_ip");
        section.Fields.Add(("port", Port.ToString(CultureInfo.InvariantCulture)));
        section.Fields.Add(("elevation", Elevation));
        if (ElevationCredential != null) section.Fields.Add(("elevation_credential", ElevationCredential));
        if (FirewallControllerIp != null) section.Fields.Add(("firewall_controller_ip", FirewallControllerIp));
        if (KeyPassphrase != null) section.Fields.Add(("key_passphrase_credential", KeyPassphrase));
    }

    internal string Endpoint(Target host) => $"{host.Address.ToLowerInvariant()}:{Port}";
    internal string Details(Target host) =>
        $"SSH {Endpoint(host)} | Login: {host.Credential ?? (host.LinuxEnrolled ? "(optional)" : "(assign with F4, C)")} | Elevation: {Elevation}" +
        (ElevationCredential == null ? "" : $" ({ElevationCredential})") +
        (KeyPassphrase == null ? "" : $" | Key passphrase: {KeyPassphrase}") +
        (host.Linux == null ? "" : " | " + host.Linux.Details) +
        (host.ReportedAgent == null ? "" : " | Linux RDA " + host.ReportedAgent) +
        (host.OfferedKey == null ? "" : " | Server key: " + host.OfferedKey);
}

// Persist references and the approved public host key, never a secret.
internal sealed record SshBinding(SshSettings Settings, string? Login, SshPin? Key, string? Agent = null)
{
    internal static SshBinding? Capture(Target host)
    {
        if (host.Ssh is not { } settings) return null;
        var key = host.RequiredKey ?? host.OfferedKey ?? SshPinStore.Default.Read(settings.Endpoint(host));
        var pair = LinuxPairing.Find(host);
        if (pair == null && (key == null || string.IsNullOrEmpty(host.Credential)))
            throw new InvalidDataException($"Assess {host.Name} and verify the SSH key and login before queueing.");
        return new(settings, host.Credential, key, pair?.Binding);
    }

    internal Target Bind(Target host) => host with { Ssh = Settings, Credential = Login, RequiredKey = Key,
        RequiredLinuxAgent = Agent, LinuxBindingSet = true };
}

internal sealed record SshPin(string Algorithm, string Fingerprint)
{
    public override string ToString() => Algorithm + " " + Fingerprint;
}

// The endpoint, not a mutable display name, owns the trust record.
internal sealed class SshPinStore(string directory)
{
    internal static readonly SshPinStore Default = new(Path.Combine(Identity.Root, "ssh"));
    internal string FileFor(string endpoint) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint))) + ".pin");

    internal SshPin? Read(string endpoint)
    {
        string[] fields;
        try { fields = File.ReadAllLines(FileFor(endpoint)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if (fields.Length != 3 || fields[0] != endpoint || !Valid(new(fields[1], fields[2])))
            throw new InvalidDataException("Invalid stored SSH fingerprint. Check the SSH pin store.");
        return new(fields[1], fields[2]);
    }

    internal static bool Valid(SshPin pin) => pin.Algorithm != null && pin.Fingerprint != null &&
        !(pin.Algorithm.Length is 0 or > 128 ||
            !pin.Algorithm.All(c => char.IsAsciiLetterOrDigit(c) || "-_.@+".Contains(c)) ||
            pin.Fingerprint.Length != 50 || !pin.Fingerprint.StartsWith("SHA256:", StringComparison.Ordinal) ||
            !pin.Fingerprint[7..].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/'));

    internal void Trust(string endpoint, SshPin pin)
    {
        Directory.CreateDirectory(directory);
        using var file = new FileStream(FileFor(endpoint), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(file);
        writer.WriteLine(endpoint);
        writer.WriteLine(pin.Algorithm);
        writer.WriteLine(pin.Fingerprint);
    }

    internal void Forget(string endpoint, SshPin expected)
    {
        if (Read(endpoint) != expected) throw new IOException("SSH fingerprint changed. Review it again.");
        File.Delete(FileFor(endpoint));
    }
}
