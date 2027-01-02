using System.Text.Json.Serialization;

namespace WuFu.Native;

// One framed request per mutually authenticated connection. No remote command text.
internal sealed record LinuxRequest(string Action, Guid Operation = default, PatchId[]? Updates = null,
    Guid Boot = default, bool Always = false, string? Pin = null, int Months = 0,
    ReleaseProof? Proof = null, int Length = 0, LinuxPolicy Policy = default, string[]? ApprovedRemovals = null)
{
    internal const int BatchLimit = 1024;
    internal bool CertificateAction => Action is "prepare-rda" or "activate-rda" or "prepare-rotation" or "activate-rotation";
    internal bool Valid => (!Policy.AptAllowRemovals || Action == "install") &&
        (ApprovedRemovals == null || Policy.AptAllowRemovals && ApprovedRemovals.Length > 0 && AptPreview.Valid(ApprovedRemovals)) &&
        (!Policy.PartialRepositories || Action is "scan" or "install" or "restart" or "preview") && ValidPayload;
    private bool ValidPayload => Action == "upgrade-rda"
        ? Operation == Guid.Empty && Updates == null && Boot == Guid.Empty && !Always && Pin == null && Months == 0 &&
          Length is > 0 and <= ReleaseProof.MaximumSize &&
          Proof is { Manifest.Length: > 0 and <= ReleaseProof.MaximumManifest, Signature.Length: 64 }
        : Proof == null && Length == 0 && (CertificateAction
        ? Operation == Guid.Empty && Updates == null && Boot == Guid.Empty && !Always && Protocol.IsPin(Pin) &&
          (Action == "prepare-rda" ? Months is >= 1 and <= 120 : Months == 0)
        : Pin == null && Months == 0 && Action switch
    {
        "hello" or "scan" or "apt-check" or "apt-configure" or "apt-repair-initrd" or AgentLog.Current or AgentLog.Previous =>
            Operation == Guid.Empty && Updates == null && Boot == Guid.Empty && !Always,
        "install" or "result" or "preview" => (Operation == Guid.Empty) == (Action == "preview") && Boot == Guid.Empty && !Always &&
            Updates is { Length: > 0 and <= BatchLimit } &&
            Updates.All(id => id is { Revision: 1 } && id.Id != Guid.Empty) &&
            Updates.Distinct().Count() == Updates.Length,
        "restart" => Boot != Guid.Empty && Updates == null && Operation == Guid.Empty,
        _ => false
    });
}

internal sealed record LinuxResult(string Provider, LinuxPackage[] Offers, bool Reboot, bool Known,
    PackageResult[]? Packages = null, string? Error = null, bool PartialRepositories = false, string[]? Removals = null,
    bool KeptUnknown = false, AptHealth? Health = null)
{
    internal static LinuxResult From(PackageScan scan) =>
        new(scan.Provider, scan.Offers, scan.RebootMarker, scan.RebootKnown, PartialRepositories: scan.PartialRepositories,
            KeptUnknown: scan.KeptUnknown, Health: scan.Health);
}

internal sealed record LinuxResponse(string Version, Guid Boot, LinuxAssessment? Inventory = null,
    LinuxResult? Result = null, string? Error = null, string? Progress = null, bool Busy = false,
    Guid Operation = default, bool Scheduled = false, bool Upgrading = false, string? Pin = null, byte[]? Log = null,
    string[]? RepositoryIssues = null, AptHealth? Health = null, bool AptSafety = false, bool InitrdRepair = false)
{
    [JsonIgnore] internal DateTime PeerExpiryUtc { get; init; }
}

internal sealed record LinuxReceipt(Guid Operation, PatchId[] Updates, Guid Boot, LinuxResult? Result = null,
    string? Error = null, string[]? RepositoryIssues = null);

[JsonSerializable(typeof(LinuxRequest))]
[JsonSerializable(typeof(LinuxResponse))]
[JsonSerializable(typeof(LinuxReceipt))]
internal partial class LinuxWire : JsonSerializerContext;
