using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using WuFu;
using WuFu.Native;
using WuFu.Rda;

internal static class ReceiptTests
{
    internal static async Task Run(X509Certificate2 certificate, X509Certificate2 owner, Action<bool, string> check)
    {
        string directory = Directory.CreateTempSubdirectory("wu-fu-receipt-").FullName;
        try
        {
            string path = Path.Combine(directory, "install.receipt");
            string pin = Protocol.Pin(certificate), controller = Protocol.Pin(owner);
            int calls = 0, scheduled = 0;
            bool clean = false;
            string boot = "first";
            var route = new UpdateRoute(true);
            PatchId[] selected = [new(Guid.NewGuid(), 1), new(Guid.NewGuid(), 2)];
            Guid operation = Guid.NewGuid(), ticket = Guid.Empty;
            var store = new ReceiptStore(path);
            async Task Session(Func<AgentServer, CancellationToken, Task> test)
            {
                var server = new AgentServer(certificate, controller, (request, progress) =>
                {
                    calls++;
                    if (clean) return new([], false, Info: new(route, "WU", "-", "-", "-", false), Installed: true);
                    return new([], true, Info: new(route, "WU", "-", "-", "-", false), Remaining: selected[1..]);
                }, () => scheduled++, readRole: () => new(false, null, "test"),
                    receipts: new ReceiptStore(path), bootTime: () => boot);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var listener = server.Start(IPAddress.Loopback, 0, stop.Token);
                try { await test(server, stop.Token); }
                finally { stop.Cancel(); await listener; }
            }
            Task<Reply> Ask(AgentServer server, CancellationToken ct, string action, Guid? id = null) =>
                Remote.Request("127.0.0.1", server.Port, owner, pin, action, ct, ticket: id);
            async Task Issue(AgentServer server, CancellationToken ct)
            {
                var response = await Remote.Request("127.0.0.1", server.Port, owner, pin, "install-stream",
                    ct, route, updates: selected, restart: true, operation: operation);
                ticket = response.Result!.RestartTicket!.Value;
            }
            await Session(Issue);
            var disk = store.Load(controller, pin, DateTimeOffset.UtcNow)!;
            check(disk.Result?.RestartTicket == ticket && disk.Result.InstallBoot?.Time == boot &&
                disk.Result.Remaining!.SequenceEqual(selected[1..]) &&
                store.Load(pin, controller, DateTimeOffset.UtcNow) == null &&
                store.Load(controller, pin, DateTimeOffset.UtcNow.AddDays(2)) == null,
                "disk receipt binds both identities, reboot proof, remaining revisions and expiry");
            await Session(async (server, ct) =>
            {
                var result = (await Ask(server, ct, "install-result", operation)).Result!;
                var current = (await Ask(server, ct, "boot")).Boot!;
                check((await Ask(server, ct, "release-install", ticket)).Error != null && (await Ask(server, ct, "status")).Busy,
                    "cleanup cannot release an intermediate reboot");
                check(result.RestartTicket == ticket && calls == 1 && !Remote.ChangedBoot(result.InstallBoot!, current) &&
                    (await Ask(server, ct, "complete-install", ticket)).Scheduled, "RDA service restart restores receipt without reinstalling");
            });
            await Session(async (server, ct) =>
            {
                check(!(await Ask(server, ct, "complete-install", ticket)).Scheduled && scheduled == 1,
                    "consumed restart permission cannot replay across service restarts");
                var previous = operation;
                operation = Guid.NewGuid();
                await Issue(server, ct);
                check((await Ask(server, ct, "install-result", previous)).Error != null, "new install replaces prior receipt");
            });
            boot = "second";
            await Session(async (server, ct) =>
            {
                var result = (await Ask(server, ct, "install-result", operation)).Result!;
                var current = (await Ask(server, ct, "boot")).Boot!;
                check(Remote.ChangedBoot(result.InstallBoot!, current) && result.Remaining!.SequenceEqual(selected[1..]) &&
                    !(await Ask(server, ct, "complete-install", ticket)).Scheduled &&
                    !(await Ask(server, ct, "status")).Busy && calls == 2 && scheduled == 1,
                    "prior Windows reboot is recognized and old ticket cannot schedule another");
            });
            store.Save(disk with { Operation = operation, Result = null });
            await Session(async (server, ct) => check((await Ask(server, ct, "install-result", operation)).Error != null &&
                calls == 2, "unfinished receipt never repeats an uncertain installation"));
            File.WriteAllText(path, "corrupt");
            await Session(async (server, ct) => check((await Ask(server, ct, "install-result", operation)).Error != null &&
                !(await Ask(server, ct, "complete-install", ticket)).Scheduled, "corrupt receipt grants no restart authority"));

            clean = true;
            operation = Guid.NewGuid();
            await Session(async (server, ct) =>
            {
                await Issue(server, ct);
                check((await Ask(server, ct, "release-install", Guid.NewGuid())).Error != null &&
                    (await Ask(server, ct, "status")).Busy, "cleanup rejects another job's ticket");
                check((await Ask(server, ct, "release-install", ticket)).Error == null &&
                    !(await Ask(server, ct, "status")).Busy && scheduled == 1, "cleanup retires unused ticket without a restart");
            });
            await Session(async (server, ct) => check(!(await Ask(server, ct, "status")).Busy &&
                !(await Ask(server, ct, "complete-install", ticket)).Scheduled &&
                (await Ask(server, ct, "install-result", operation)).Result?.Installed == true,
                "release survives RDA restart and keeps the receipt without restart authorization"));

            var config = Path.Combine(directory, "wu-fu.conf");
            File.WriteAllText(config, "[global]\nrestart_timeout_minutes=65\nretry_interval_seconds=22\nhealth_timeout_minutes=12\n");
            var options = await Options.LoadAsync(["--config", config, "--retry-interval", "7"], default);
            check(options.ForceReplication, "post-boot force_replication defaults to yes");
            check(!options.AlwaysRestart && options.GlobalValues()["restart_policy"] == "required",
                "Shift+F5 defaults to reboot only when required");
            var menu = new CommanderMenu(options, MenuView.Tree);
            void Key(ConsoleKey key, char c = '\0') => menu.Input(new(c, key, false, false, false));
            Key(ConsoleKey.LeftArrow);
            Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.RightArrow);
            Key(ConsoleKey.Enter);
            check(!options.AutoRescan && options.MaxPasses == 3, "auto rescan defaults off with three passes");
            check(!options.AutoUninstallRda, "automatic RDA removal defaults off");
            Key(ConsoleKey.End);
            Key(ConsoleKey.Enter);
            check(options.AutoUninstallRda, "F9 toggles automatic RDA removal");
            Key(ConsoleKey.UpArrow);
            Key(ConsoleKey.UpArrow);
            Key(ConsoleKey.Enter);
            Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.Enter);
            Key(ConsoleKey.D5, '5');
            Key(ConsoleKey.Enter);
            Key(ConsoleKey.LeftArrow);
            Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.Enter);
            Key(ConsoleKey.Enter);
            Key(ConsoleKey.D8, '8');
            Key(ConsoleKey.D0, '0');
            Key(ConsoleKey.Enter);
            for (int i = 0; i < 3; i++) Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.Enter);
            check(!options.ForceReplication, "F9 toggles Force DC replication");
            Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.Enter);
            check(options.AlwaysRestart, "F9 toggles Shift+F5 restart policy to always");
            check(options.AutoRescan && options.MaxPasses == 5, "F9 edits automatic passes and limit");
            check(!new RestartFailures(options).Record().Continue, "restart failure defaults to abort on one failure");
            Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.Enter);
            Key(ConsoleKey.DownArrow);
            Key(ConsoleKey.Enter);
            Key(ConsoleKey.D2, '2');
            Key(ConsoleKey.Enter);
            Key(ConsoleKey.Escape);
            Key(ConsoleKey.End);
            Key(ConsoleKey.Enter);
            options.SaveSettings();
            var read = await Options.LoadAsync(["--config", config], default);
            check(read.ContinueOnRestartFailure && read.RestartFailureThreshold == 2,
                "restart failure action and threshold survive F9 config save");
            var unlimited = new RestartFailures(read);
            check(Enumerable.Range(0, 4).All(_ => unlimited.Record().Continue), "continue ignores abort threshold");
            read.Edit("restart_failure_action", "");
            var limited = new RestartFailures(read);
            check(limited.Record().Continue && !limited.Record().Continue, "abort threshold permits only the first failed restart");
            check(read.AutoRescan && read.MaxPasses == 5, "F9 automatic install settings survive config reload");
            check(read.AutoUninstallRda, "automatic RDA removal survives config reload");
            check(read.AlwaysRestart && File.ReadAllText(config).Contains("restart_policy=always"),
                "saved restart_policy=always survives reload");
            read.Edit("restart_policy", "");
            read.SaveSettings();
            check(!(await Options.LoadAsync(["--config", config], default)).AlwaysRestart &&
                File.ReadAllText(config).Contains("restart_policy=required"), "restart policy can return to required");
            check(!read.ForceReplication && File.ReadAllText(config).Contains("force_replication=no"),
                "saved force_replication=no survives reload");
            check(menu.Save && read.Route.Online && read.Retry == new RetryOptions(80, 12, 7),
                "F9 options edits, config persistence and CLI retry overrides");
            int attempts = 0;
            var before = new BootMarker("old", Guid.NewGuid());
            var messages = new List<string>();
            await Remote.WaitForRestart(before, _ => ++attempts == 1
                ? throw new AuthenticationException("TLS", new IOException("transient handshake"))
                : Task.FromResult(new BootMarker("new", Guid.NewGuid())), TimeSpan.FromSeconds(2),
                TimeSpan.FromMilliseconds(1), default, messages.Add);
            check(attempts == 2 && messages.Single().Contains("transient handshake"), "temporary TLS handshake errors retry and log the cause");
            try
            {
                await Remote.WaitForRestart(before, _ => throw new Remote.IdentityFailure(), TimeSpan.FromSeconds(1),
                    TimeSpan.FromMilliseconds(1), default);
                throw new Exception("Invalid certificate accepted");
            }
            catch (Remote.IdentityFailure) { check(true, "certificate mismatch stops immediately"); }
        }
        finally { Directory.Delete(directory, true); }
    }
}
