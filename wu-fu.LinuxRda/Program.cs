using System.Net;
using System.Net.Sockets;
using WuFu;
using WuFu.Linux;
using WuFu.Native;

if (args is ["--version"]) { Console.WriteLine(Build.Banner); return 0; }
if (args is [] or ["--help"]) { Console.WriteLine(LinuxSetup.Help); return 0; }
if (!OperatingSystem.IsLinux()) return 1;
const string state = LinuxSetup.State;
try
{
    if (args is ["--verify-release"])
    {
        LinuxSetup.Verify();
        Console.WriteLine("Verified " + Build.Banner);
        return 0;
    }
    // SSH bootstrap holds both deployment and transaction locks across setup.
    if (args is ["--enroll", ..])
    {
        var failure = LinuxEnrollmentFailure.Privilege;
        try
        {
            LinuxSetup.RequireRoot();
            if (args.Length is not (4 or 5) || !Protocol.IsPin(args[1]) ||
                !int.TryParse(args[2], out int port) || port is < 1 or > 65535 ||
                !int.TryParse(args[3], out int months) || months is < 1 or > 120 ||
                args.Length == 5 && !LinuxService.ValidAddress(args[4]))
                return (int)LinuxEnrollmentFailure.Arguments;
            if (File.Exists(Path.Combine(state, "identity.json"))) return (int)LinuxEnrollmentFailure.Existing;
            failure = LinuxEnrollmentFailure.Certificate;
            var enrolled = LinuxIdentity.Enroll(args[1], port, months);
            using var cert = LinuxIdentity.Load(enrolled.Pfx);
            if (args.Length == 5)
            {
                failure = LinuxEnrollmentFailure.FirewallRule;
                enrolled = LinuxSetup.ConfigureFirewall(enrolled, args[4]);
            }
            failure = LinuxEnrollmentFailure.IdentityFile;
            enrolled.Save(state);
            Console.WriteLine(Protocol.Pin(cert) + (enrolled.SourceFilter == null ? "" : " SOURCE-FILTER"));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return (int)(ex is FirewallDetectionException ? LinuxEnrollmentFailure.FirewallDetection : failure);
        }
    }
    LinuxSetup.RequireRoot();
    if (args is ["--apply-upgrade"])
    {
        if (Environment.ProcessPath != LinuxUpgrade.Stage + "/" + ReleaseProof.LinuxX64)
            throw new InvalidOperationException("Unexpected Linux upgrade location.");
        try { LinuxSetup.Run(args); }
        finally { LinuxUpgrade.Clean(LinuxUpgrade.Stage); }
        return 0;
    }
    if (args is not ["--serve"])
    {
        LinuxSetup.Run(args);
        return 0;
    }
    var identity = LinuxIdentity.Read(state) ?? throw new InvalidOperationException("Missing Linux RDA identity.");
    using var keys = new LinuxKeys(state, identity);
    using var listener = new TcpListener(IPAddress.Any, identity.Port);
    listener.Start(16);
    Console.WriteLine($"{Build.Banner} listening on port {identity.Port}");
    var server = new LinuxServer(keys, new LinuxWorker(state, new LinuxPackages(), LinuxUpgrade.Installed()));
    // Type=notify makes systemctl restart wait until the new identity and TCP
    // listener are ready. LinuxSetup rolls back a failed start.
    if (Environment.GetEnvironmentVariable("NOTIFY_SOCKET") is { Length: > 0 } address)
    {
        using var notify = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        if (address[0] == '@') address = "\0" + address[1..];
        notify.SendTo("READY=1"u8, new UnixDomainSocketEndPoint(address));
    }
    await server.Listen(listener, default);
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(args is ["--serve"] ? LinuxWorker.Error(ex) : ex.Message);
    return 1;
}
