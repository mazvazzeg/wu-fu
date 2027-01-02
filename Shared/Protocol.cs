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
internal sealed record Reply(string Version, int Protocol = 1, ScanResult? Result = null, string? Error = null,
    BootMarker? Boot = null, string? Progress = null, bool Scheduled = false,
    MachineRole? Role = null, DcHealth? Health = null, bool Busy = false, string? WindowsVersion = null,
    string? WindowsRelease = null, bool CanRotate = false, string? RotationPin = null, bool CanRenew = false,
    bool CanUpgrade = false, bool Upgrading = false, bool UnifiedManifest = false, byte[]? Log = null)
{
    [JsonIgnore] internal DateTime? PeerExpiryUtc { get; init; }
}
// PrivateFirewall preserves the profile on pre-0.2.1 installations when settings are rewritten.
internal sealed record Settings(string Owner, string Agent, int Port, string Address, bool PrivateFirewall = false,
    string? FirewallProfile = null);

[JsonSerializable(typeof(ReleaseProof))]
[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Reply))]
[JsonSerializable(typeof(Settings))]
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
internal partial class Wire : JsonSerializerContext;

internal static partial class Protocol
{
    public static string Error(Exception e)
    {
        e = e.GetBaseException();
        int hr = e is System.ComponentModel.Win32Exception { NativeErrorCode: WindowsRestart.ShutdownInProgress }
            ? unchecked((int)0x8007045B) : e.HResult;
        var code = $"(0x{hr:X8})";
        return e.Message.EndsWith(code, StringComparison.OrdinalIgnoreCase) ? e.Message : $"{e.Message} {code}";
    }
}
