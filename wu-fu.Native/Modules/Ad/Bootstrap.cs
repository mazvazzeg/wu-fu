using System.Diagnostics;
using System.Net.Sockets;

namespace WuFu.Native;

internal static class Bootstrap
{
    // All script text is embedded. Hostnames, paths and pins are data, never script fragments.
    private static readonly Lazy<string> Script = new(() => Encode("UNINSTALL"));
    private static readonly Lazy<string> Removal = new(() => Encode("INSTALL"));
    private static readonly Lazy<string> VaultReader = new(() => AgentSetup.ReadResource("VaultReader.cs.txt"));
    private static string Encode(string omit) => AgentSetup.Encode(AgentSetup.ReadResource("Bootstrap.ps1"), omit);

    // Check the published single-file controller without starting PowerShell or contacting a host.
    internal static void VerifyResources()
    {
        _ = Script.Value;
        _ = Removal.Value;
        _ = VaultReader.Value;
    }

    internal static ProcessStartInfo Prepare(string action, string? credential)
    {
        var start = AgentSetup.PowerShell(action == "Uninstall" ? Removal.Value : Script.Value);
        start.Environment["WF_ACTION"] = action;
        start.Environment["WF_CREDREF"] = credential ?? "";
        if (string.IsNullOrEmpty(credential)) start.Environment.Remove("WF_VAULT_SOURCE");
        else start.Environment["WF_VAULT_SOURCE"] = VaultReader.Value;
        return start;
    }

    internal static bool RequiresPackage(string action) => action switch
    {
        "Deploy" or "Upgrade" or "Repair" or "Reset" => true,
        "Inspect" or "Pair" or "Assess" or "Uninstall" => false,
        _ => throw new ArgumentException("Unknown RDA administration action.", nameof(action))
    };

    public static async Task<string> Run(Target host, Options options, string action, string? owner,
        string? agent, CancellationToken ct)
    {
        if (host.Ssh != null) throw new InvalidOperationException(SshProvider.NoAgent);
        if (host.AgentOnly) throw new InvalidOperationException(Remote.ManualService);
        var start = Prepare(action, host.Credential);
        start.Environment["WF_HOST"] = host.Address;
        start.Environment["WF_PORT"] = options.Port.ToString();
        start.Environment["WF_MONTHS"] = options.LifetimeMonths.ToString();
        start.Environment["WF_OWNER"] = owner ?? "";
        start.Environment["WF_PREVIOUS"] = options.PreviousOwner ?? "";
        start.Environment["WF_AGENT"] = agent ?? "";
        start.Environment["WF_VERSION"] = Build.FileVersion;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        if (RequiresPackage(action))
        {
            var (path, hash) = await VerifyPackage(ct);
            start.Environment["WF_EXE"] = path;
            start.Environment["WF_HASH"] = hash;
            using var route = new TcpClient(AddressFamily.InterNetwork);
            try { await route.ConnectAsync(host.Address, 5985, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new TimeoutException("Timed out connecting to WinRM."); }
            start.Environment["WF_ADDRESS"] = ((System.Net.IPEndPoint)route.Client.LocalEndPoint!).Address.ToString();
        }
        return await AgentSetup.Run(start, timeout.Token, ct);
    }

    internal static Task<(string Path, string Hash)> VerifyPackage(CancellationToken ct) => AgentSetup.VerifyPackage(ct);
}
