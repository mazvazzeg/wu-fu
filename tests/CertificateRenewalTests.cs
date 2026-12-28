using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using WuFu;
using WuFu.Native;
using WuFu.Rda;

internal static class CertificateRenewalTests
{
    internal static async Task Run(X509Certificate2 server, X509Certificate2 laptop, Action<bool, string> check)
    {
        var now = DateTime.UtcNow;
        check(CertificateRenewal.Due(now.AddDays(90), 90, now) && !CertificateRenewal.Due(now.AddDays(91), 90, now) &&
            !CertificateRenewal.Due(now, 90, now), "renew only valid certificates in the configured window");
        var temp = Directory.CreateTempSubdirectory("wu-fu-renew-");
        var root = temp.FullName;
        var moved = Directory.CreateDirectory(Path.Combine(root, "restored")).FullName;
        var marker = Path.Combine(root, "controller.sha256");
        var settings = Path.Combine(root, "agent.json");
        var laptopFile = Path.Combine(root, "laptop.json");
        var archive = Path.Combine(root, "both.wufubak");
        var pins = new AgentPinStore(root);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        using var first = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var ct = lifetime.Token;
        var listeners = new List<Task>();
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        using var old = Identity.CreateCertificate(DateTimeOffset.UtcNow.AddDays(-700));
        string previous = Protocol.Pin(old), agent = Protocol.Pin(server), mobile = Protocol.Pin(laptop);
        var keys = new AgentCertificates(StoreLocation.CurrentUser);
        AgentServer Start(X509Certificate2 cert, string owner, string path, string address, int port, CancellationToken token)
        {
            var listener = new AgentServer(cert, owner, (_, _) => throw new Exception("No WUA operations expected"),
                () => throw new Exception("No restart expected"), settingsPath: path, agentKeys: keys);
            listeners.Add(listener.Start(IPAddress.Parse(address), port, token));
            return listener;
        }
        void Remove(string pin)
        {
            using var key = Protocol.Find(StoreLocation.CurrentUser, pin);
            if (key == null) return;
            store.Remove(key);
            ControllerArchive.DeleteImportedKey(key);
        }
        var online = new Target("online", "127.0.0.1", false, []);
        var offline = new Target("laptop", "127.0.0.2", false, []);
        try
        {
            store.Add(old);
            File.WriteAllText(marker, previous);
            pins.Write(new(online.Name, agent));
            pins.Write(new(offline.Name, mobile));
            var port = Start(server, previous, settings, online.Address, 0, first.Token).Port;
            var config = new Settings(previous, agent, port, "192.0.2.10");
            File.WriteAllText(settings, JsonSerializer.Serialize(config));
            File.WriteAllText(laptopFile, JsonSerializer.Serialize(config with { Agent = mobile }));
            var options = new Options();
            options.Edit("certificate_lifetime_months", "36");
            options.Targets.AddRange([offline, online]);
            options.Edit("port", port.ToString());
            options.SetStateFile(Path.Combine(root, "plan.state"));
            var log = new List<string>();
            var notActivated = new AgentPin(online.Name, agent, mobile);
            pins.Write(notActivated);
            var stillOld = await CertificateRenewal.VerifySwitch(online, port, old, notActivated, ct);
            CertificateRenewal.Commit(pins, notActivated, stillOld);
            check(stillOld == agent && pins.Read(online.Name)?.Pending == null,
                "interrupted renewal before activation keeps the authenticated original agent");
            try
            {
                await CertificateRenewal.VerifySwitch(online, port, old, new(online.Name, mobile, previous), ct);
                throw new Exception("unexpected agent accepted");
            }
            catch (Remote.IdentityFailure) { check(true, "renewal rejects a third unpinned certificate"); }
            var status = await Remote.Request(online.Address, port, old, agent, "status", ct);
            check(status.CanRenew && status.PeerExpiryUtc == server.NotAfter.ToUniversalTime(), "expiry comes from authenticated RDA TLS certificate");
            options.Renewals.Observe(online, status);
            await options.Renewals.Flush(options, ct, log.Add, root);
            string active = File.ReadAllText(marker), renewed = pins.Known(online.Name)!;
            var pending = ControllerRotation.Pending(root);
            if (pending == null || renewed == agent) throw new Exception(string.Join(" | ", log));
            check(active != previous && pending is { Strict: false, Total: 2, Verified: 1 } && pending.Waiting("LAPTOP") &&
                !pending.Waiting("online") && pending.Next == active && pending.Previous == previous,
                "automatic gradual rotation leaves one offline laptop pending");
            check(JsonSerializer.Deserialize<Settings>(File.ReadAllText(settings)) == config with { Agent = renewed, Owner = active },
                "both certificates renewed with port and firewall address preserved");
            using var activeCert = Identity.Open(active);
            var fresh = await Remote.Request(online.Address, port, activeCert, renewed, "status", ct);
            check(fresh.PeerExpiryUtc is { } expiration && Math.Abs((expiration - now.AddMonths(36)).TotalMinutes) < 5 &&
                Math.Abs((activeCert.NotAfter.ToUniversalTime() - now.AddMonths(36)).TotalMinutes) < 5,
                "automatic renewal honors 36 months for both controller and RDA");
            check(log.FindIndex(s => s.Contains(ControllerRotation.BackupWarning)) is >= 0 and var warning &&
                warning < log.FindIndex(s => s.StartsWith("Started ")) && log.Any(s => s.Contains("verify a new backup")),
                "automatic rotation warns before changing keys and recommends a new backup");
            options.Renewals.Observe(online, fresh);
            await options.Renewals.Flush(options, ct, log.Add, root);
            check(pins.Known(online.Name) == renewed && File.ReadAllText(marker) == active, "healthy keys unchanged on repeat check");
            first.Cancel();
            await listeners[0];
            using var restarted = Protocol.Find(StoreLocation.CurrentUser, renewed)!;
            using (var secret = restarted.GetRSAPrivateKey())
                check(secret is System.Security.Cryptography.RSACng cng && cng.Key.ExportPolicy == System.Security.Cryptography.CngExportPolicies.None &&
                    cng.KeySize == 3072, "renewed RDA has a non-exportable RSA 3072 key");
            Start(restarted, active, settings, online.Address, port, ct);
            var staged = new AgentPin(online.Name, agent, renewed);
            pins.Write(staged);
            var verified = await CertificateRenewal.VerifySwitch(online, port, activeCert, staged, ct);
            CertificateRenewal.Commit(pins, staged, verified);
            check(pins.Read(online.Name) == new AgentPin(online.Name, renewed), "lost RDA acknowledgement recovers after service restart");
            using (var snapshot = ControllerArchive.Capture(activeCert, pins.List(), pending))
                snapshot.Write(archive, "portable test only");
            Remove(previous);
            Remove(active);
            using var backup = ControllerArchive.Read(archive, "portable test only");
            check(backup.Restore(moved) == 2 && ControllerRotation.Pending(moved)?.Progress == pending.Progress &&
                new AgentPinStore(moved).Known(online.Name) == renewed, "restore both controller keys, latest agent pin and pending progress");
            using var restored = Identity.Open(active);
            check((await Remote.Request(online.Address, port, restored, renewed, "status", ct)).CanRenew,
                "restored controller works with completed host while laptop is offline");
            using var laptopSession = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Start(laptop, previous, laptopFile, offline.Address, port, laptopSession.Token);
            await ControllerRotation.OnContact(moved, offline, port, ct);
            check(ControllerRotation.Pending(moved) == null && (await Remote.Request(offline.Address, port, restored, mobile, "status", ct)).CanRotate &&
                JsonSerializer.Deserialize<Settings>(File.ReadAllText(laptopFile))!.Owner == active,
                "next contact completes offline laptop handoff from restored rotation");
            laptopSession.Cancel();
            await listeners[^1];
            var rotated = await ControllerRotation.Run(moved, options, _ => Task.FromResult(true), log.Add, ct);
            check(rotated != active && ControllerRotation.Pending(moved) is { Verified: 1, Targets: [{ Host: "laptop" }] } &&
                JsonSerializer.Deserialize<Settings>(File.ReadAllText(settings))!.Owner == rotated,
                "manual gradual rotation skips an unreachable first agent and still switches the second");
            Start(laptop, active, laptopFile, offline.Address, port, ct);
            check(await ControllerRotation.Run(moved, options, _ => Task.FromResult(true), log.Add, ct) == rotated &&
                ControllerRotation.Pending(moved) == null, "manual retry finishes with the existing controller key");
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(listeners);
            if (File.Exists(settings))
            {
                string pin = JsonSerializer.Deserialize<Settings>(File.ReadAllText(settings))!.Agent;
                using var renewed = Protocol.Find(StoreLocation.CurrentUser, pin);
                if (renewed != null && pin != agent) keys.Retire(renewed);
            }
            if (File.Exists(marker)) Remove(File.ReadAllText(marker));
            string movedMarker = Path.Combine(moved, "controller.sha256");
            if (File.Exists(movedMarker)) Remove(File.ReadAllText(movedMarker));
            Remove(previous);
            temp.Delete(true);
        }
    }
}
