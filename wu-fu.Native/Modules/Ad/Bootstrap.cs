using System.Net.Sockets;

namespace WuFu.Native;

internal static class Bootstrap
{
    // All script text is embedded. Hostnames, paths and pins are data, never script fragments.
    private static readonly Lazy<string> Script = new(() => Encode("UNINSTALL"));
    private static readonly Lazy<string> Removal = new(() => Encode("INSTALL"));
    private static string Encode(string omit)
    {
        using var reader = new StreamReader(typeof(Bootstrap).Assembly.GetManifestResourceStream("Bootstrap.ps1")!);
        return AgentSetup.Encode(reader.ReadToEnd(), omit);
    }

    public static async Task<string> Run(Target host, Options options, string action, string? owner,
        string? agent, CancellationToken ct)
    {
        if (host.AgentOnly) throw new InvalidOperationException(Remote.ManualService);
        var start = AgentSetup.PowerShell(action == "Uninstall" ? Removal.Value : Script.Value);
        start.Environment["WF_HOST"] = host.Address;
        start.Environment["WF_CREDREF"] = host.Credential ?? "";
        start.Environment["WF_ACTION"] = action;
        start.Environment["WF_PORT"] = options.Port.ToString();
        start.Environment["WF_MONTHS"] = options.LifetimeMonths.ToString();
        start.Environment["WF_OWNER"] = owner ?? "";
        start.Environment["WF_PREVIOUS"] = options.PreviousOwner ?? "";
        start.Environment["WF_AGENT"] = agent ?? "";
        start.Environment["WF_VERSION"] = Build.FileVersion;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        if (action is not ("Inspect" or "Pair" or "Assess" or "Uninstall"))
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
