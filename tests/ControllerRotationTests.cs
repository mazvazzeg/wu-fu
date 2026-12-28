using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using WuFu;
using WuFu.Native;
using WuFu.Rda;

internal static class ControllerRotationTests
{
    internal static async Task Run(X509Certificate2 first, X509Certificate2 second,
        X509Certificate2 outsider, Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wu-fu-rotate-");
        string root = temp.FullName, marker = Path.Combine(root, "controller.sha256");
        string journal = ControllerRotation.PathFor(root);
        var pins = new AgentPinStore(root);
        using var original = Identity.CreateStored();
        string old = Protocol.Pin(original), a = Protocol.Pin(first), b = Protocol.Pin(second);
        string? next = null;
        string configA = Path.Combine(root, "a.json"), configB = Path.Combine(root, "b.json");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = lifetime.Token;
        using var initial = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var beforeRestart = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var listeners = new List<Task>();
        const string ipA = "127.0.0.1", ipB = "127.0.0.2";
        int calls = 0;
        AgentServer Start(X509Certificate2 cert, string owner, string ip, string file, int port, CancellationToken token)
        {
            var server = new AgentServer(cert, owner, (_, _) =>
            {
                calls++;
                throw new Exception("Unexpected Windows Update operation");
            }, () => throw new Exception("Unexpected restart"), settingsPath: file);
            listeners.Add(server.Start(IPAddress.Parse(ip), port, token));
            return server;
        }
        void RemoveTestIdentity(string id)
        {
            using var cert = Protocol.Find(StoreLocation.CurrentUser, id);
            if (cert == null) return;
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Remove(cert);
            ControllerArchive.DeleteImportedKey(cert);
        }
        try
        {
            var options = new Options();
            options.Edit("certificate_rotation", "");
            options.Edit("certificate_lifetime_months", "6");
            options.SetStateFile(Path.Combine(root, "plan.state"));
            options.Targets.Add(new("one", ipA, false, []));
            options.Targets.Add(new("two", ipB, false, []));
            var port = Start(first, old, ipA, configA, 0, initial.Token).Port;
            Start(second, old, ipB, configB, port, ct);
            options.Edit("port", port.ToString());
            var settingsA = new Settings(old, a, port, "192.0.2.10");
            var settingsB = settingsA with { Agent = b };
            File.WriteAllText(marker, old);
            File.WriteAllText(configA, JsonSerializer.Serialize(settingsA));
            File.WriteAllText(configB, JsonSerializer.Serialize(settingsB));
            File.WriteAllText(pins.PathFor("one"), a);
            File.WriteAllText(pins.PathFor("two"), b);
            Settings Read(string path) => JsonSerializer.Deserialize<Settings>(File.ReadAllText(path))!;
            Task<Reply> Ask(X509Certificate2 client, string action, string? pin = null) =>
                Remote.Request(ipA, port, client, a, action, ct, rotationPin: pin);
            async Task Denied(X509Certificate2 client, string action, string message)
            {
                try { await Ask(client, action); throw new Exception("Unexpected access"); }
                catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException)
                { check(calls == 0, message); }
            }

            Task<string?> Rotate(bool yes = true) => ControllerRotation.Run(root, options,
                prompt =>
                {
                    if (!prompt.Contains(ControllerRotation.BackupWarning) || !prompt.Contains(ControllerRotation.BackupReminder))
                        throw new Exception("Missing pre-rotation backup warning");
                    return Task.FromResult(yes && prompt.Contains("2"));
                }, _ => { }, ct);
            check(await Rotate(false) == null && !File.Exists(journal), "rotation cancellation leaves the identity alone");
            check((await Ask(original, "prepare-rotation", "bad")).Error != null &&
                (await Ask(original, "activate-rotation", old)).Error != null &&
                !new Request("scan", RotationPin: old).ValidOperation, "rotation requests reject invalid pins and mixed operations");
            await Denied(outsider, "status", "foreign controller rejected before nomination");
            string proposed = Protocol.Pin(outsider);
            check((await Ask(original, "prepare-rotation", proposed)).RotationPin == proposed &&
                Read(configA) == settingsA, "nomination does not change the stored owner");
            await Denied(outsider, "scan", "nominee cannot issue update requests");
            check((await Ask(outsider, "activate-rotation", proposed)).Error != null &&
                (await Ask(original, "status")).CanRotate, "activation requires the exact original pin");
            initial.Cancel();
            await listeners[0];
            Start(first, old, ipA, configA, port, beforeRestart.Token);
            await Denied(outsider, "status", "service restart discards uncommitted nominee");

            File.WriteAllText(pins.PathFor("two"), a);
            try { await Rotate(); throw new Exception("Wrong RDA accepted"); }
            catch (IOException)
            {
                check(!File.Exists(journal) && Read(configA) == settingsA && Read(configB) == settingsB,
                    "preflight failure leaves every RDA untouched");
            }
            File.WriteAllText(pins.PathFor("two"), b);
            using (File.OpenRead(configB))
            {
                try { await Rotate(); throw new Exception("Expected interrupted rotation"); }
                catch (IOException) { }
            }
            var saved = ControllerRotation.Read(journal);
            next = saved.Next;
            check(saved.Verified == 1 && File.ReadAllText(marker) == old &&
                Read(configA) == settingsA with { Owner = next } && Read(configB) == settingsB,
                "partial commit is durable and a failed settings replacement retains the previous owner");
            await Denied(original, "status", "retired key rejected immediately on the rotated RDA");
            using var replacement = Identity.Open(next);
            check(Math.Abs((replacement.NotAfter.ToUniversalTime() - DateTime.UtcNow.AddMonths(6)).TotalMinutes) < 5,
                "manual controller rotation uses shorter lifetime");
            check((await Ask(replacement, "status")).CanRotate, "replacement authenticates without restarting the service");
            beforeRestart.Cancel();
            await listeners[2];
            Start(first, Read(configA).Owner, ipA, configA, port, ct);
            check((await Ask(replacement, "status")).CanRotate, "replacement still authenticates after service restart");
            await Denied(original, "status", "service restart does not restore access for the retired key");
            // Simulate the controller losing the last acknowledgement before its journal write.
            var lost = UserProtection.Transform(JsonSerializer.SerializeToUtf8Bytes(saved with
                { Verified = 0, Targets = ControllerRotation.Resolve(pins.List(), options) }), true);
            File.WriteAllText(journal, Convert.ToBase64String(lost));
            check(await Rotate() == next && !File.Exists(journal) && File.ReadAllText(marker) == next &&
                Read(configA) == settingsA with { Owner = next } && Read(configB) == settingsB with { Owner = next },
                "rotation resumes with the same key and reconciles a lost acknowledgement");
            using var archive = ControllerArchive.Capture(replacement, pins.List());
            check(archive.Count == 2 && archive.Fingerprint == next && pins.Known("one") == a &&
                pins.Known("two") == b && calls == 0, "rotation preserves RDA pins and produces an exportable controller");
            await RotationUpgradeTests.Run(first, old, replacement, check);
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(listeners);
            next ??= File.Exists(journal) ? ControllerRotation.Read(journal).Next : null;
            if (next != null) RemoveTestIdentity(next);
            RemoveTestIdentity(old);
            temp.Delete(true);
        }
    }
}
