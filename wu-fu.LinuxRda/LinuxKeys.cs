using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using WuFu.Native;

namespace WuFu.Linux;

internal sealed record LinuxIdentity(string Owner, int Port, byte[] Pfx, Version Version,
    string? PendingOwner = null, byte[]? PendingPfx = null, string? SourceFilter = null)
{
    internal static LinuxIdentity? Read(string directory)
    {
        string path = Path.Combine(directory, "identity.json");
        if (!File.Exists(path)) return null;
        var state = JsonSerializer.Deserialize<LinuxIdentity>(File.ReadAllBytes(path));
        if (state == null || !Protocol.IsPin(state.Owner) || state.Port is < 1 or > 65535 ||
            state.SourceFilter != null && !LinuxService.ValidAddress(state.SourceFilter) ||
            state.Version == null || state.Pfx == null || state.PendingOwner != null &&
            (!Protocol.IsPin(state.PendingOwner) || state.PendingOwner == state.Owner || state.PendingPfx != null))
            throw new InvalidDataException("Invalid Linux RDA identity.");
        return state;
    }

    internal bool Allows(System.Net.EndPoint? peer) => SourceFilter == null ||
        peer is System.Net.IPEndPoint ip && ip.Address.ToString() == SourceFilter;

    internal static void WritePrivate(string path, byte[] bytes)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temp, options)) { file.Write(bytes); file.Flush(true); }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal void Save(string directory) => WritePrivate(Path.Combine(directory, "identity.json"), JsonSerializer.SerializeToUtf8Bytes(this));

    internal static X509Certificate2 Load(byte[] pfx) =>
        X509CertificateLoader.LoadPkcs12(pfx, null, OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);

    internal static LinuxIdentity Enroll(string owner, int port, int months)
    {
        if (!Protocol.IsPin(owner) || port is < 1 or > 65535 || months is < 1 or > 120)
            throw new InvalidDataException("Invalid Linux enrollment.");
        return new(owner, port, Create(months), Build.AgentVersion);
    }

    internal static byte[] Create(int months)
    {
        using var rsa = RSA.Create(3072);
        var request = new CertificateRequest("CN=wu-fu Linux RDA", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(Protocol.Server) }, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMonths(months));
        return cert.Export(X509ContentType.Pfx);
    }
}

// Handshakes take a snapshot. Recheck it under the worker's transaction gate
// before dispatch so an old connection cannot submit work after a handoff.
internal sealed class LinuxKeys(string directory, LinuxIdentity initial) : IDisposable
{
    private readonly object gate = new();
    private LinuxIdentity identity = initial;
    private X509Certificate2 certificate = LinuxIdentity.Load(initial.Pfx);
    internal bool Allows(System.Net.EndPoint? peer) { lock (gate) return identity.Allows(peer); }
    internal (LinuxIdentity State, X509Certificate2 Certificate) Snapshot()
    {
        lock (gate) return (identity, new X509Certificate2(certificate));
    }

    internal void Authorize(LinuxIdentity snapshot, string client, string action)
    {
        lock (gate)
        {
            string? required = action == "activate-rotation" ? identity.PendingOwner : identity.Owner;
            if (!ReferenceEquals(snapshot, identity) || client != required)
                throw new InvalidOperationException("Controller not authorized for this operation.");
        }
    }

    internal string Change(LinuxRequest request)
    {
        lock (gate)
        {
            string pin = request.Pin!.ToUpperInvariant();
            string current = Protocol.Pin(certificate);
            LinuxIdentity next;
            switch (request.Action)
            {
                case "prepare-rotation" when pin != identity.Owner:
                    next = identity with { PendingOwner = pin, PendingPfx = null };
                    break;
                case "activate-rotation" when pin == identity.Owner && identity.PendingOwner != null:
                    pin = identity.PendingOwner;
                    next = identity with { Owner = pin, PendingOwner = null };
                    break;
                case "prepare-rda" when current == pin && identity.PendingOwner == null:
                    next = identity with { PendingPfx = LinuxIdentity.Create(request.Months) };
                    using (var proposal = LinuxIdentity.Load(next.PendingPfx)) pin = Protocol.Pin(proposal);
                    break;
                case "activate-rda" when identity.PendingPfx != null:
                    next = identity with { Pfx = identity.PendingPfx, PendingPfx = null };
                    var replacement = LinuxIdentity.Load(next.Pfx);
                    try
                    {
                        if (!Protocol.Matches(replacement, pin, Protocol.Server))
                            throw new InvalidDataException("Linux RDA renewal pin mismatch.");
                        next.Save(directory);
                    }
                    catch { replacement.Dispose(); throw; }
                    certificate.Dispose();
                    certificate = replacement;
                    identity = next;
                    return pin;
                default: throw new InvalidOperationException("Unexpected certificate transition.");
            }
            next.Save(directory);
            identity = next;
            return pin;
        }
    }

    public void Dispose() { lock (gate) certificate.Dispose(); }
}
