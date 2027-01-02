namespace WuFu.Native;

internal sealed record InventorySection(string Kind, string Name)
{
    public List<(string Key, string Value)> Fields { get; } = [];
}

// Built into the single-file controller. Configuration selects a registered module,
// never a DLL path or an executable command.
internal static class Modules
{
    internal static IUpdateModule Create(string name) => name.ToLowerInvariant() switch
    {
        "ad" => new AdModule(),
        _ => throw new ArgumentException($"Unknown module '{name}'. Available modules: ad.")
    };
}

internal enum Readiness { Deploy, Scan, Pair, Upgrade, Issue, Assessed, Skipped }
internal sealed record Assessment(Readiness ReadyFor, string Message, string? Version = null, DcAssessment? Check = null);
internal delegate Task<bool> ConfirmHostKey(string name, string endpoint, SshPin pin, CancellationToken ct);

internal interface IUpdateModule
{
    string DisplayName { get; }
    string Settings(Options options);
    string Describe(Target host);
    Task LoadInventoryAsync(Options options, IReadOnlyList<InventorySection> sections,
        string[] requested, bool local, CancellationToken ct);
    Task<Assessment> AssessAsync(Target host, Options options, Action<string, string?> report, CancellationToken ct,
        ConfirmHostKey? confirmKey = null);
    Task<ScanResult?> ScanAsync(Target host, Options options, Action<string, string?> report, CancellationToken ct,
        ConfirmHostKey? confirmKey = null);
    Task<Assessment?> ShowHostAsync(Target host, Options options, CancellationToken ct, bool remove = false,
        Action<Target, Assessment>? pairingChanged = null);
}

internal interface IInventoryDiscovery
{
    string? DiscoveryLabel { get; }
    Task<Target[]> DiscoverAsync(CancellationToken ct);
}

internal interface IAgentDeployment
{
    Task<Assessment> DeployAsync(Target host, Options options, Action<string, string?> report, CancellationToken ct);
}

internal interface IAgentRemoval
{
    Task<Assessment> UninstallAsync(Target host, Options options, Action<string, string?> report,
        Guid? unusedTicket, CancellationToken ct);
}

internal interface IUpdateInstaller
{
    Task<ScanResult> InstallAsync(Target host, Options options, UpdateRoute route, PatchId[] updates,
        bool restart, Action<string> progress, CancellationToken ct, Guid? operation = null, bool reconnect = false,
        RestorePolicy restore = RestorePolicy.Off);
    Task<ScanResult> RestartAsync(Target host, Options options, ScanResult installed, bool pendingOnly, bool alwaysRestart,
        UpdateCycle? cycle, InstallHistory history, Action<string> progress, CancellationToken ct, BootMarker? previous = null, Action<BootMarker>? record = null);
}
