using System.Buffers.Binary;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace WuFu;

internal static class Build
{
    private static readonly Assembly Assembly = typeof(Build).Assembly;
    public static string Banner => "wu-fu-" + Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    public static string FileVersion => Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version;
    public static readonly Version AgentVersion = Version.Parse(FileVersion);
}

internal sealed record BootMarker(string Time, Guid Agent);
internal readonly record struct LinuxPolicy(bool AptAllowRemovals = false, bool PartialRepositories = false);
internal sealed record PatchId(Guid Id, int Revision);
internal sealed record PackageResult(PatchId Identity, bool Installed, string? Error = null, bool Skipped = false,
    bool Interactive = false);
internal static partial class Protocol
{
    public const SslProtocols Tls = SslProtocols.Tls12 | SslProtocols.Tls13;
    public const string Server = "1.3.6.1.5.5.7.3.1";
    public const string Client = "1.3.6.1.5.5.7.3.2";
    public static string Pin(X509Certificate certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);
    public static bool IsPin(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    // Explicit, role-specific pins established out of band replace CA trust.
    public static bool Matches(X509Certificate? cert, string pin, string purpose) =>
        cert is X509Certificate2 c && Pin(c).Equals(pin, StringComparison.OrdinalIgnoreCase)
        && DateTime.Now >= c.NotBefore && DateTime.Now < c.NotAfter
        && c.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .Any(ext => ext.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == purpose));

    public static X509Certificate2? Find(StoreLocation location, string pin)
    {
        using var store = new X509Store(StoreName.My, location);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        return store.Certificates.FirstOrDefault(c => c.HasPrivateKey && Pin(c) == pin);
    }

    public static async Task Send<T>(Stream stream, T value, JsonTypeInfo<T> type, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, type);
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        await stream.WriteAsync(length, ct);
        await stream.WriteAsync(bytes, ct);
    }

    public static async Task<T> Read<T>(Stream stream, JsonTypeInfo<T> type, int limit, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > limit) throw new InvalidDataException("Invalid RDA message length.");
        byte[] bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, ct);
        return JsonSerializer.Deserialize(bytes, type) ?? throw new InvalidDataException("Empty RDA message.");
    }

}
