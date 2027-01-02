using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using WuFu;
using WuFu.Native;
using WuFu.Rda;

internal static class SignedUpgradeTests
{
    // Optional integration check. Run from a test output folder containing
    // this build's signed RDA and sidecars. No service is installed or stopped.
    internal static async Task Package(X509Certificate2 server, X509Certificate2 owner, Action<bool, string> check)
    {
        await Package(server, owner, check, unified: false);
        await Package(server, owner, check, unified: true);
    }

    private static async Task Package(X509Certificate2 server, X509Certificate2 owner, Action<bool, string> check, bool unified)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = lifetime.Token;
        string pin = Protocol.Pin(server), clientPin = Protocol.Pin(owner);
        var host = new Target("pilot", "127.0.0.1", false, []) { AgentOnly = true };
        var current = Build.AgentVersion;
        var old = new Version(current.Major, current.Minor, current.Build, current.Revision - 1);
        var previous = new Reply(old.ToString(), CanUpgrade: true, UnifiedManifest: unified);
        var temp = Directory.CreateTempSubdirectory("wu-fu-package-");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var options = new Options();
        options.Edit("port", port.ToString());
        string? staged = null;
        var receiver = new AgentUpgrade(old, ReleaseProof.TrustedKeys, temp.FullName, (stage, _, _, _) =>
        {
            staged = stage;
            return Task.CompletedTask;
        });
        var service = Listen();
        try
        {
            var upgraded = await Remote.UpgradeAgent(host, options, previous, owner, pin,
                (_, _) => throw new Exception("Unexpected Kerberos fallback"),
                (line, _) => Console.WriteLine(line), ct);
            check(upgraded.Version == Build.FileVersion && staged != null,
                $"signed RDA {old} -> {upgraded.Version} over mutual TLS with pinned reconnect");
            var proof = ReleaseProof.Read(staged!).Verify();
            check((proof.LinuxHash != null) == unified, unified ?
                "capable RDA received the unified manifest" : "older RDA received only the Windows manifest");
            string stagedAgent = Path.Combine(staged!, "wu-fu-rda.exe");
            await proof.CheckFile(stagedAgent, true, ct);
            check(proof.Version == current, "staged portable RDA and both sidecars verified");
            using var selfCheck = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                stagedAgent, "--verify-release") { UseShellExecute = false })
                ?? throw new Exception("Could not start the staged RDA verification.");
            await selfCheck.WaitForExitAsync(ct);
            check(selfCheck.ExitCode == 0, "upgraded RDA accepts its installed manifest at startup");
        }
        finally
        {
            lifetime.Cancel();
            try { await service; }
            finally { temp.Delete(true); }
        }

        async Task Listen()
        {
            using (var socket = await listener.AcceptTcpClientAsync(ct))
            using (var tls = new SslStream(socket.GetStream(), false,
                (_, peer, _, _) => Protocol.Matches(peer, clientPin, Protocol.Client)))
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = server, ClientCertificateRequired = true,
                    EnabledSslProtocols = Protocol.Tls, AllowTlsResume = false
                }, ct);
                var command = await Protocol.Read(tls, Wire.Default.Request, 4096, ct);
                if (!tls.IsMutuallyAuthenticated || command != new Request("upgrade-rda"))
                    throw new Exception("Unexpected command");
                await receiver.Receive(tls, clientPin, pin, ct);
                await Protocol.Send(tls, previous with { Upgrading = true }, Wire.Default.Reply, ct);
            }
            listener.Stop();
            // Simulate the maintenance gap. The first status attempt should retry.
            await Task.Delay(1500, ct);
            var upgraded = new AgentServer(server, clientPin, (_, _) => throw new Exception("Unexpected scan"),
                () => throw new Exception("Unexpected reboot"), () => new(false, "", "Test"));
            await upgraded.Start(IPAddress.Loopback, port, ct);
        }
    }

    internal static async Task Run(X509Certificate2 server, X509Certificate2 owner, Action<bool, string> check)
    {
        using var a = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var b = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string[] keys = [Convert.ToBase64String(a.ExportSubjectPublicKeyInfo()), Convert.ToBase64String(b.ExportSubjectPublicKeyInfo())];
        byte[] image = await File.ReadAllBytesAsync(Environment.ProcessPath!);
        var digest = Convert.ToHexString(SHA256.HashData(image));
        string Content(string version) => $"# WU-FU {version} win-x64 {image.Length}\n{new string('A', 64)}  wu-fu.exe\n{digest}  wu-fu-rda.exe\n";
        ReleaseProof Sign(ECDsa key, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            return new(bytes, key.SignData(bytes, HashAlgorithmName.SHA256));
        }
        var first = Sign(a, Content(Build.FileVersion));
        var second = Sign(b, Content(Build.FileVersion));
        check(first.Verify(keys) == second.Verify(keys), "both release keys verify the same role-specific hashes");
        void Reject(Action operation, string description)
        {
            try { operation(); throw new Exception("Unexpected acceptance: " + description); }
            catch (InvalidDataException) { check(true, description); }
        }
        Reject(() => first.Verify(), "test signer is not an embedded release signer");
        Reject(() => first.Verify([keys[1]]), "retired signer rejected");
        Reject(() => (first with { Signature = second.Signature }).Verify([keys[0]]), "unknown signature rejected");
        Reject(() => (first with { Manifest = [.. first.Manifest, 10] }).Verify(keys), "modified manifest rejected");
        Reject(() => Sign(a, Content(Build.FileVersion) + "other.exe\n").Verify(keys), "unexpected signed entries rejected");
        Reject(() => Sign(a, Content(Build.FileVersion).Replace("wu-fu.exe", "wu-fu-rda.exe")).Verify(keys), "duplicate RDA rejected");
        Reject(() => Sign(a, Content(Build.FileVersion).Replace(image.Length.ToString(), "200000000")).Verify(keys), "oversized signed payload rejected");

        string prefix = Content(Build.FileVersion);
        string linux = $"{digest}  wu-fu-rda-linux-x64\n";
        string trailer = $"# Windows-upgrade-signature {Convert.ToBase64String(first.Signature)}\n";
        string full = prefix + linux + trailer;
        var unified = Sign(a, full);
        var parsed = unified.Verify(keys);
        await LinuxRdaTests.RejectUpgrades(owner, keys, first, unified, image, check);
        check(parsed.LinuxHash == digest && parsed.WindowsProof!.Manifest.SequenceEqual(first.Manifest) &&
            parsed.WindowsProof.Signature.SequenceEqual(first.Signature) && parsed.WindowsProof.Verify(keys) == first.Verify(keys),
            "unified release retains a byte-exact signed upgrade for old RDAs");
        check(Sign(a, prefix + linux + linux.Replace("x64", "arm64") + trailer).Verify(keys).LinuxHash == digest,
            "additional platform hashes preserve Linux x64 binding");
        Reject(() => Sign(a, prefix + linux + linux + trailer).Verify(keys), "duplicate Linux hash rejected");
        Reject(() => Sign(a, full.Replace("linux-x64", "linux-arm64")).Verify(keys), "missing Linux x64 hash rejected");
        Reject(() => Sign(a, prefix + linux + linux.Replace("linux-x64", "../payload") + trailer).Verify(keys),
            "platform manifest never accepts paths");
        Reject(() => Sign(a, prefix + linux).Verify(keys), "missing compatibility signature rejected");
        Reject(() => Sign(a, full.Replace(new string('A', 64), new string('B', 64))).Verify(keys),
            "Windows compatibility signature must match this exact build");
        Reject(() => (unified with { Manifest = Encoding.ASCII.GetBytes(full.Replace(linux, new string('F', 64) +
            "  wu-fu-rda-linux-x64\n")) }).Verify(keys), "Linux hash covered by the release signature");
        using (var stream = new MemoryStream(image))
        {
            check(await LinuxDeployment.VerifyPayload(stream, parsed, default) == digest && stream.Position == 0,
                "Linux upload checks the signed hash and rewinds the verified stream");
            Reject(() => LinuxDeployment.VerifyPayload(stream, first.Verify(keys), default).GetAwaiter().GetResult(),
                "legacy proof cannot authorize Linux deployment");
            Reject(() => LinuxDeployment.VerifyPayload(stream, parsed with { LinuxHash = new string('0', 64) }, default)
                .GetAwaiter().GetResult(), "wrong Linux hash blocks transfer");
        }

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var temp = Directory.CreateTempSubdirectory("wu-fu-verify-");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string pin = Protocol.Pin(server);
        int starts = 0;
        var upgrades = new AgentUpgrade(new Version(0, 1, 0, 1), keys, temp.FullName, (stage, manifest, client, self) =>
        {
            if (client != Protocol.Pin(owner) || self != pin || manifest != ReleaseProof.Read(stage).Verify(keys) ||
                !File.ReadAllBytes(Path.Combine(stage, "wu-fu-rda.exe")).SequenceEqual(image))
                throw new Exception("Unexpected handoff");
            Interlocked.Increment(ref starts);
            return done.Task;
        });
        var agent = new AgentServer(server, Protocol.Pin(owner), (_, _) => throw new Exception("Unexpected WUA"),
            () => throw new Exception("Unexpected restart"), () => new(false, "", "Test"), upgrades: upgrades);
        var listen = agent.Start(IPAddress.Loopback, 0, stop.Token);
        Task<Reply> Status() => Remote.Request("127.0.0.1", agent.Port, owner, pin, "status", stop.Token);
        async Task<Reply> Submit(ReleaseProof package, byte[] payload)
        {
            using var stream = new MemoryStream(payload);
            return await Remote.Request("127.0.0.1", agent.Port, owner, pin, "upgrade-rda", stop.Token,
                package: package, binary: stream);
        }

        try
        {
            check(await Status() is { CanUpgrade: true, UnifiedManifest: true }, "paired agent advertises unified signed upgrades");
            using (var truncated = new MemoryStream())
            {
                await Protocol.Send(truncated, first, Wire.Default.ReleaseProof, stop.Token);
                truncated.Position = 0;
                try
                {
                    await upgrades.Receive(truncated, Protocol.Pin(owner), pin, stop.Token);
                    throw new Exception("Incomplete transfer accepted");
                }
                catch (EndOfStreamException)
                {
                    check(starts == 0 && !temp.EnumerateFileSystemInfos().Any(), "interrupted transfer cleans the stage");
                }
            }
            var invalid = await Remote.Request("127.0.0.1", agent.Port, owner, pin, "upgrade-rda",
                stop.Token, restart: true);
            check(invalid.Error == "Unsupported action", "upgrade action rejects extra parameters");
            foreach (bool agentOnly in new[] { true, false })
            {
                var pc = new Target("pilot", "127.0.0.1", false, []) { AgentOnly = agentOnly };
                var prior = new Reply("0.2.0.0");
                try
                {
                    await Remote.UpgradeAgent(pc, new Options(), prior, owner, pin,
                        (_, _) => throw new Exception("Unwanted Kerberos fallback"),
                        (_, _) => { }, stop.Token);
                    throw new Exception("Missing upgrade capability accepted");
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("upgrade", StringComparison.OrdinalIgnoreCase))
                {
                    check(true, $"no Kerberos fallback on a 0.2+ host without a signed upgrade capability (agent only {agentOnly})");
                }
            }
            check((await Submit(first with { Signature = new byte[64] }, image)).Error?.Contains("signature") == true,
                "RDA independently rejects bad signature before transfer");
            foreach (var version in new[] { "0.1.0.1", "0.1.0.0" })
                check((await Submit(Sign(a, Content(version)), image)).Error?.Contains("strictly newer") == true,
                    "RDA rejects replay or downgrade " + version);
            byte[] damaged = (byte[])image.Clone();
            damaged[^1] ^= 1;
            check((await Submit(first, damaged)).Error?.Contains("Checksum") == true, "modified binary rejected over pinned TLS");
            check((await Submit(Sign(a, Content("5.0.0.1")), image)).Error?.Contains("version") == true,
                "signed header cannot relabel a binary");
            check(starts == 0 && !temp.EnumerateFileSystemInfos().Any(), "invalid transfers leave no stage or service change");
            check((await Submit(second, image)).Upgrading && starts == 1, "standby signer accepted over pinned TLS");
            check(await Status() is { Busy: true, Upgrading: true }, "upgrade handoff reserves the worker");
            check((await Submit(first, image)).Error != null && starts == 1, "second upgrade refused while restarting");
            check((await Remote.Request("127.0.0.1", agent.Port, owner, pin, "scan", stop.Token)).Error?.Contains("upgrade") == true,
                "updates cannot race an agent upgrade");
        }
        finally
        {
            done.TrySetResult();
            stop.Cancel();
            await listen;
            temp.Delete(true);
        }
    }
}
