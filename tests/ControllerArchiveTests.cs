using System.Net;
using System.Security.Cryptography.X509Certificates;
using WuFu;
using WuFu.Native;
using WuFu.Rda;

internal static class ControllerArchiveTests
{
    internal static async Task Run(X509Certificate2 agent, Action<bool, string> check)
    {
        const string password = "test only - portable backup";
        var root = Directory.CreateTempSubdirectory("wu-fu-archive-");
        string path = Path.Combine(root.FullName, "backup.wufubak");
        string controller = Path.Combine(root.FullName, "controller.sha256");
        string owner = "";
        var pins = new AgentPinStore(root.FullName);
        AgentPin[] entries = [new("example1.invalid", Protocol.Pin(agent)), new("outside", new string('A', 64))];
        void Reject(Action run, string message)
        {
            try { run(); }
            catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or InvalidDataException)
            { check(true, message); return; }
            throw new Exception("Unexpected success: " + message);
        }

        try
        {
            string endpoint = "linux.example.test:2222";
            var sshKey = new SshPin("ssh-ed25519", "SHA256:" + new string('A', 43));
            var linux = new LinuxPairing(sshKey, new string('B', 64), new string('A', 64));
            var manual = new LinuxPairing(null, new string('C', 64));
            using (var source = Identity.CreateCertificate())
            {
                using var sourceStore = new X509Store(StoreName.My, StoreLocation.CurrentUser);
                sourceStore.Open(OpenFlags.ReadWrite);
                try
                {
                    owner = Protocol.Pin(source);
                    sourceStore.Add(source);
                    using var fromStore = Protocol.Find(StoreLocation.CurrentUser, owner)
                        ?? throw new Exception("Test controller missing from Windows store");
                    Reject(() => ControllerArchive.Capture(source, [entries[0], new("EXAMPLE1.invalid", entries[0].Fingerprint)]).Dispose(),
                        "duplicate host rejected");
                    Reject(() => ControllerArchive.Capture(source, [new("../test", entries[0].Fingerprint)]).Dispose(), "unsafe host rejected");
                    Reject(() => ControllerArchive.Capture(source, [new("host", null)]).Dispose(), "unreadable pins prevent incomplete backups");
                    Reject(() => ControllerArchive.Capture(fromStore, entries, linux: [new("../test:22", linux)]).Dispose(),
                        "invalid Linux endpoint rejected");
                    using var snapshot = ControllerArchive.Capture(fromStore, entries, linux: [new(endpoint, linux), new("web:22", manual)]);
                    Reject(() => snapshot.Write(path, "short"), "short backup passphrase rejected");
                    Reject(() => snapshot.Write(Path.Combine(root.FullName, "wu-fu.conf"), password), "configuration cannot serve as backup");
                    snapshot.Write(path, password);
                    Reject(() => snapshot.Write(path, password), "existing backup never overwritten");
                }
                finally
                {
                    sourceStore.Remove(source);
                    ControllerArchive.DeleteImportedKey(source);
                }
            }

            var bytes = File.ReadAllBytes(path);
            check(!System.Text.Encoding.UTF8.GetString(bytes).Contains(entries[0].Host), "pairing inventory is encrypted");
            Reject(() => ControllerArchive.Read(path, "wrong passphrase").Dispose(), "wrong passphrase rejected");
            bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
            Reject(() => ControllerArchive.Read(path, password).Dispose(), "modified archive rejected");
            bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
            using var backup = ControllerArchive.Read(path, password);
            check(backup.Fingerprint == owner && backup.Count == 4, "backup verifies the original controller key and exact fingerprint");
            File.WriteAllText(controller, new string('D', 64));
            Reject(() => backup.Restore(root.FullName), "restore never replaces a different controller");
            File.Delete(controller);
            File.WriteAllText(pins.PathFor("outside"), new string('B', 64));
            Reject(() => backup.Restore(root.FullName), "pin collision rejects the entire restore");
            check(!File.Exists(controller) && pins.Known("example1.invalid") == null && Protocol.Find(StoreLocation.CurrentUser, owner) == null,
                "failed preflight leaves identity and unrelated pins untouched");
            File.Delete(pins.PathFor("outside"));

            var ssh = LinuxPairing.Pins(root.FullName);
            var conflict = sshKey with { Algorithm = "ssh-rsa" };
            ssh.Trust(endpoint, conflict);
            Reject(() => backup.Restore(root.FullName), "restore never replaces a conflicting SSH key");
            ssh.Forget(endpoint, conflict);
            check(backup.Restore(root.FullName) == 4 && File.ReadAllText(controller) == owner &&
                pins.List().SequenceEqual(entries) && backup.Restore(root.FullName) == 0,
                "restore persists the original identity and is idempotent");
            check(ssh.Read(endpoint) == sshKey && LinuxPairing.Read(root.FullName, endpoint) == linux &&
                LinuxPairing.Read(root.FullName, "web:22") == manual && LinuxPairing.List(root.FullName).Length == 2,
                "backup restores SSH-bound and manual Linux pairings including pending renewal");
            using var restored = Protocol.Find(StoreLocation.CurrentUser, owner) ?? throw new Exception("Missing restored key");
            using var second = ControllerArchive.Capture(restored, pins.List());
            check(second.Fingerprint == owner, "restored key permits future encrypted backups");
            File.Delete(pins.PathFor("outside"));
            check(second.Restore(root.FullName) == 1, "pairing recovery succeeds under the original identity");
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var server = new AgentServer(agent, owner, (_, _) => throw new Exception("Unexpected scan"), () => { });
            var listening = server.Start(IPAddress.Loopback, 0, stop.Token);
            try
            {
                var response = await Remote.Request("127.0.0.1", server.Port, restored, pins.Known(entries[0].Host)!, "status", stop.Token);
                check(response.Error == null && response.Protocol == 1, "restored controller authenticates to unchanged agent over mutual TLS");
            }
            finally { stop.Cancel(); await listening; }
        }
        finally
        {
            if (owner.Length > 0)
            {
                using var restored = Protocol.Find(StoreLocation.CurrentUser, owner);
                if (restored != null)
                {
                    using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
                    store.Open(OpenFlags.ReadWrite);
                    store.Remove(restored);
                    ControllerArchive.DeleteImportedKey(restored);
                }
            }
            root.Delete(true);
        }
    }
}
