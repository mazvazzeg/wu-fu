using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Text.Json;
using WuFu;
using WuFu.Rda;

if (args is ["--service"])
{
    ServiceBase.Run(new AgentService());
    return 0;
}
Console.WriteLine(Build.Banner);
if (args is ["--version"]) return 0;
if (args is ["--verify-release"])
{
    try { await ReleaseProof.VerifySelf(true); return 0; }
    catch (Exception e) { Console.Error.WriteLine(e.Message); return 2; }
}
if (args is ["--install", ..] or ["--show-pin" or "--upgrade" or "--uninstall"])
{
    try { await LocalInstall.Run(args); return 0; }
    catch (Exception e) { Console.Error.WriteLine(e.Message); return 2; }
}
Console.WriteLine(LocalInstall.Help);
return args is [] or ["--help"] or ["-h"] ? 0 : 2;

internal sealed class AgentService : ServiceBase
{
    private CancellationTokenSource? lifetime;
    private Task? listener;
    private X509Certificate2? certificate;
    public AgentService() => ServiceName = "wu-fu-rda";

    protected override void OnStart(string[] args)
    {
        ReleaseProof.VerifySelf(true).GetAwaiter().GetResult();
        var path = Path.Combine(AppContext.BaseDirectory, "agent.json");
        var config = JsonSerializer.Deserialize(File.ReadAllText(path), Wire.Default.Settings)
            ?? throw new InvalidDataException("Missing agent settings.");
        certificate = Protocol.Find(StoreLocation.LocalMachine, config.Agent);
        if (!Protocol.IsPin(config.Owner) || !Protocol.Matches(certificate, config.Agent, Protocol.Server))
            throw new InvalidDataException("Invalid controller pin or missing/expired RDA certificate.");
        lifetime = new();
        var server = new AgentServer(certificate!, config.Owner, WindowsUpdate.Run, WindowsRestart.Schedule,
            receipts: new ReceiptStore(Path.Combine(AppContext.BaseDirectory, "install.receipt")), settingsPath: path,
            agentKeys: new AgentCertificates(StoreLocation.LocalMachine), upgrades: AgentUpgrade.Installed(),
            log: new AgentLog(AppContext.BaseDirectory));
        listener = server.Start(System.Net.IPAddress.Any, config.Port, lifetime.Token);
        _ = listener.ContinueWith(_ => { ExitCode = 1; Stop(); }, TaskContinuationOptions.OnlyOnFaulted);
    }

    protected override void OnStop()
    {
        lifetime?.Cancel();
        try { listener?.Wait(TimeSpan.FromSeconds(5)); }
        catch (AggregateException) { ExitCode = 1; }
        certificate?.Dispose();
        lifetime?.Dispose();
    }
}
