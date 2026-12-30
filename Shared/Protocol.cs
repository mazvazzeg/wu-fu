using System.Buffers.Binary;
using System.Net.Security;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace WuFu;

internal static class Build
{
    private static readonly Assembly Assembly = typeof(Build).Assembly;
    public static string Banner => "wu-fu-" + Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    public static string FileVersion => Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version;
    public static readonly Version AgentVersion = Version.Parse(FileVersion);
}

internal static class CertificateLifetime
{
    internal const int Default = 24;
    internal const int Maximum = 120;

    internal static void Validate(int months, int renewalDays = 0)
    {
        if (months is < 1 or > Maximum)
            throw new ArgumentException($"Certificate lifetime must be 1 to {Maximum} months.");
        // Use the shortest possible calendar interval to prevent immediate renewal.
        int shortest = Enumerable.Range(1, 12).Min(m =>
        {
            var start = new DateTime(2001, m, 1);
            return (start.AddMonths(months) - start).Days;
        });
        if (renewalDays >= shortest)
            throw new ArgumentException($"For {months} months, set renewal to at most {shortest - 1} days in RDA settings.");
    }
}

internal sealed record Request(string Action, UpdateRoute? Route = null, PatchId? Update = null,
    PatchId[]? Updates = null, bool Restart = false, Guid? Ticket = null, Guid? Operation = null,
    RestorePolicy Restore = RestorePolicy.Off, string? RotationPin = null, int? LifetimeMonths = null)
{
    internal const int BatchLimit = 1024;
    internal static bool ValidId(PatchId? id) => id is { Revision: >= 0 } && id.Id != Guid.Empty;
    [JsonIgnore] public bool Installing => Action is "install" or "install-batch" or "install-stream";
    [JsonIgnore] public bool ValidOperation => Ticket == null && RotationPin == null && LifetimeMonths == null &&
        (Restore == RestorePolicy.Off || Action == "install-stream" && Enum.IsDefined(Restore)) &&
        (Operation == null || Action == "install-stream" && Operation != Guid.Empty) && Action switch
    {
        "scan" => Route == null && Update == null && Updates == null && !Restart,
        "search" => Route is { Valid: true } && Update == null && Updates == null && !Restart,
        "install" => Route is { Valid: true } && ValidId(Update) && Updates == null && !Restart,
        "install-batch" or "install-stream" => Route is { Valid: true } && Update == null &&
            Updates is { Length: > 0 and <= BatchLimit } && Updates.All(ValidId) &&
            Updates.DistinctBy(id => id.Id).Count() == Updates.Length,
        _ => false
    };
}
internal sealed record BootMarker(string Time, Guid Agent);
internal sealed record Reply(string Version, int Protocol = 1, ScanResult? Result = null, string? Error = null,
    BootMarker? Boot = null, string? Progress = null, bool Scheduled = false,
    MachineRole? Role = null, DcHealth? Health = null, bool Busy = false, string? WindowsVersion = null,
    string? WindowsRelease = null, bool CanRotate = false, string? RotationPin = null, bool CanRenew = false,
    bool CanUpgrade = false, bool Upgrading = false)
{
    [JsonIgnore] internal DateTime? PeerExpiryUtc { get; init; }
}
internal sealed record Settings(string Owner, string Agent, int Port, string Address, bool PrivateFirewall = false);

[JsonSerializable(typeof(ReleaseProof))]
[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Reply))]
[JsonSerializable(typeof(Settings))]
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
internal partial class Wire : JsonSerializerContext;

internal static class Protocol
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

    public static string Error(Exception e)
    {
        e = e.GetBaseException();
        int hr = e is System.ComponentModel.Win32Exception { NativeErrorCode: WindowsRestart.ShutdownInProgress }
            ? unchecked((int)0x8007045B) : e.HResult;
        var code = $"(0x{hr:X8})";
        return e.Message.EndsWith(code, StringComparison.OrdinalIgnoreCase) ? e.Message : $"{e.Message} {code}";
    }
}
