using System.Text.Json;
using System.Text.Json.Serialization;

namespace WuFu.Native;

// SSH and RDA trust belong to an endpoint, independent of inventory aliases.
internal sealed record LinuxPairing(SshPin? HostKey, string Agent, string? Pending = null, string? Original = null)
{
    [JsonIgnore] internal string Binding => Original ?? Agent;
    internal static string Key(Target host) => host.Ssh?.Endpoint(host) ?? host.Name;
    internal static string Address(string endpoint) => endpoint.Split(':')[0];
    internal static bool ValidEndpoint(string endpoint) => endpoint.Split(':') is [var address, var port] &&
        AdModule.IsName(address) && address.ToLowerInvariant() == address &&
        int.TryParse(port, out int number) && number is > 0 and <= 65535 && port == number.ToString();

    internal void Validate()
    {
        if (!Protocol.IsPin(Agent) || !Protocol.IsPin(Binding) || HostKey != null && !SshPinStore.Valid(HostKey) ||
            Pending != null && (!Protocol.IsPin(Pending) || Pending == Agent))
            throw new InvalidDataException("Invalid Linux RDA pairing.");
    }

    internal sealed record Entry(string Endpoint, LinuxPairing Pair);
    internal static SshPinStore Pins(string root) => new(Path.Combine(root, "ssh"));
    internal static string PathFor(string root, string endpoint) => Path.ChangeExtension(Pins(root).FileFor(endpoint), ".linux");

    internal static Entry[] List(string root)
    {
        string directory = Path.Combine(root, "ssh");
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*.linux").Select(file =>
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            string endpoint = doc.RootElement.GetProperty("Endpoint").GetString() ?? "";
            if (!ValidEndpoint(endpoint) || !file.Equals(PathFor(root, endpoint), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid Linux pairing endpoint.");
            return new Entry(endpoint, Read(root, endpoint) ?? throw new InvalidDataException("Missing Linux pairing."));
        }).ToArray();
    }

    internal static LinuxPairing? Read(string root, string endpoint)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(PathFor(root, endpoint)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        using var doc = JsonDocument.Parse(bytes);
        var pair = doc.RootElement.Deserialize<LinuxPairing>() ?? throw new InvalidDataException("Invalid Linux pairing.");
        pair.Validate();
        if (!doc.RootElement.TryGetProperty("Endpoint", out var value) || value.GetString() != endpoint ||
            pair.HostKey != null && Pins(root).Read(endpoint) != pair.HostKey)
            throw new InvalidDataException("Linux RDA endpoint or SSH key changed. Verify this host.");
        return pair;
    }

    internal void Save(string root, string endpoint, bool overwrite = true)
    {
        Validate();
        if (!ValidEndpoint(endpoint)) throw new InvalidDataException("Invalid SSH endpoint.");
        Directory.CreateDirectory(Path.Combine(root, "ssh"));
        Identity.Save(PathFor(root, endpoint), JsonSerializer.Serialize(new { Endpoint = endpoint, HostKey, Agent, Pending, Original }), overwrite);
    }

    internal static LinuxPairing? Stored(Target host) => Read(Identity.Root, Key(host));

    internal void Forget(Target host)
    {
        Identity.WithProfile(Identity.Root, () =>
        {
            if (Stored(host) != this) throw new InvalidOperationException("Linux pairing changed. Review it again.");
            ControllerRotation.Forget(Identity.Root, Key(host));
            File.Delete(PathFor(Identity.Root, Key(host)));
        }, rotating: false);
        host.ReportedAgent = null;
        host.Linux = null;
        host.LinuxEnrolled = false;
        host.LinuxRdaPort = 0;
    }

    internal static LinuxPairing? Find(Target host)
    {
        var pair = Stored(host);
        if (host.LinuxBindingSet && host.RequiredLinuxAgent != pair?.Binding || host.LinuxEnrolled && pair == null)
            throw new InvalidOperationException("Linux RDA pairing changed. Review the saved job.");
        if (pair == null) return null;
        if (host.RequiredKey != null && host.RequiredKey != SshPinStore.Default.Read(Key(host)))
            throw new InvalidDataException("SSH host key changed. Verify this host.");
        host.LinuxEnrolled = true;
        return pair;
    }

    internal void Remember(Target host, string owner)
    {
        Identity.WithProfile(Identity.Root, () =>
        {
            string endpoint = Key(host);
            var current = Stored(host);
            var journal = ControllerRotation.Pending(Identity.Root);
            if (journal is { Strict: true } || journal?.Waiting(endpoint) == true || Identity.ControllerPin != owner ||
                HostKey != SshPinStore.Default.Read(endpoint) || current != null && current != this)
                throw new InvalidDataException("Controller or agent identity changed. Verify the pairing.");
            if (current == null) Save(Identity.Root, endpoint, overwrite: false);
        });
    }
}
