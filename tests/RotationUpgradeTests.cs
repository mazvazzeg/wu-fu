using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using WuFu;
using WuFu.Native;
using WuFu.Rda;

internal static class RotationUpgradeTests
{
    // A pre-rotation build recognizes only its existing controller and status.
    // Replace the listener instead of installing a Windows service in this test.
    internal static async Task Run(X509Certificate2 agent, string previous, X509Certificate2 next, Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wu-fu-upgrade-");
        string root = temp.FullName, path = Path.Combine(root, "agent.json");
        string pin = Protocol.Pin(agent), current = Protocol.Pin(next);
        var host = new Target("dc", "127.0.0.1", false, []);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = lifetime.Token;
        using var old = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var options = new Options();
        options.Edit("port", port.ToString());
        var settings = new Settings(previous, pin, port, "192.0.2.10");
        var pins = new AgentPinStore(root);
        var journal = new ControllerRotation.Journal(previous, current, port, [new(host.Name, host.Address, pin)], false);
        var status = new Reply("0.1.0.66", Role: new(true, "example.test", "DC"));
        int attempts = 0;
        Task upgraded = Task.CompletedTask;
        var legacy = Listen();
        try
        {
            Identity.Save(Path.Combine(root, "controller.sha256"), current);
            pins.Write(new(host.Name, pin));
            File.WriteAllText(path, JsonSerializer.Serialize(settings));
            ControllerRotation.Save(ControllerRotation.PathFor(root), journal);
            try
            {
                await ControllerRotation.OnContact(root, host, port, ct);
                throw new Exception("Assessment unexpectedly rotated an old agent.");
            }
            catch (ControllerRotation.UpgradeRequired ex)
            {
                var result = Remote.RotationAssessment(host, ex);
                check(result is { ReadyFor: Readiness.Upgrade, Version: "0.1.0.66", Check.Ready: false } &&
                    host.IsDc && attempts == 0 && Pending(), "pending .66 DC assessment requests upgrade without changing trust");
            }
            options.Edit("auto_upgrade", "");
            await Reject("disabled", "disabled auto-upgrade leaves rotation pending");
            options.Edit("auto_upgrade", "");
            status = status with { Busy = true };
            await Reject("busy", "busy legacy RDA blocks rotation and upgrade");
            status = status with { Busy = false, Protocol = 2 };
            await Reject("protocol", "unknown protocol blocks rotation and upgrade");
            status = status with { Protocol = 1 };
            check(attempts == 0, "preflight failures never invoke the upgrade");
            await Reject("identity changed", "changed upgrade pin cannot complete rotation");
            await Reject("expected version", "old build after upgrade cannot complete rotation");
            await ControllerRotation.OnContact(root, host, port, ct, Upgrade);
            check(attempts == 3 && ControllerRotation.Pending(root) == null && pins.Known(host.Name) == pin &&
                JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) == settings with { Owner = current } &&
                (await Remote.Request(host.Address, port, next, pin, "status", ct)).Version == Build.FileVersion,
                "pending .66 agent upgrades under previous owner, then accepts current controller with original pin");
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(legacy, upgraded);
            temp.Delete(true);
        }

        bool Pending() => ControllerRotation.Pending(root)?.Waiting(host.Name) == true &&
            JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) == settings && pins.Known(host.Name) == pin;

        async Task Reject(string reason, string label)
        {
            try { await ControllerRotation.OnContact(root, host, port, ct, Upgrade); }
            catch (Exception ex) when (ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
            { check(Pending(), label); return; }
            throw new Exception("Unexpected upgrade success");
        }

        Task<Reply> Upgrade(Reply reply, X509Certificate2 owner, string expected) =>
            Remote.UpgradeAgent(host, options, reply, owner, expected, Apply, (_, _) => { }, ct);

        async Task<string> Apply(string owner, string expected)
        {
            if (owner != previous || expected != pin) throw new Exception("Upgrade used the wrong pairing.");
            attempts++;
            if (attempts == 1) return current;
            if (attempts == 2) return pin;
            old.Cancel();
            await legacy;
            listener.Stop();
            var service = new AgentServer(agent, owner, (_, _) => throw new Exception("Unexpected update"),
                () => throw new Exception("Unexpected restart"), settingsPath: path);
            upgraded = service.Start(IPAddress.Loopback, port, ct);
            return expected;
        }

        async Task Listen()
        {
            var token = old.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(token);
                    using var tls = new SslStream(client.GetStream(), false,
                        (_, peer, _, _) => Protocol.Matches(peer, previous, Protocol.Client));
                    try
                    {
                        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = agent, ClientCertificateRequired = true,
                            EnabledSslProtocols = Protocol.Tls, AllowTlsResume = false
                        }, token);
                        var request = await Protocol.Read(tls, Wire.Default.Request, 4096, token);
                        if (!tls.IsMutuallyAuthenticated || request != new Request("status"))
                            throw new Exception("Unexpected management operation before upgrade.");
                        await Protocol.Send(tls, status, Wire.Default.Reply, token);
                    }
                    catch (Exception ex) when (ex is AuthenticationException or IOException or SocketException) { }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }
}
