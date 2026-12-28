using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using WuFu;
using WuFu.Native;
using WuFu.Rda;

internal static class RecoveryTests
{
    internal static async Task Run(X509Certificate2 server, X509Certificate2 owner, Action<bool, string> check)
    {
        var route = new UpdateRoute(true, "test.invalid:4567");
        var info = new UpdateInfo(route, "WU", "-", "-", "-", false);
        var id = new PatchId(Guid.NewGuid(), 3);
        var patch = new Patch("Recovery selection", "KB123", "-", false, id);
        var operation = Guid.NewGuid();
        var ticket = Guid.NewGuid();
        var other = new PatchId(Guid.NewGuid(), 5);
        var localRequest = new Request("install-stream", route, Updates: [other, id], Restart: true);
        var scan = new ScanResult([patch], false, Info: info);
        ScanResult Never(Request request) => throw new Exception("Recovery submitted an unauthorized installation");
        bool rejected = false;
        try { WindowsUpdate.ReconcileLocal(localRequest, scan, [], Never); }
        catch (InvalidDataException) { rejected = true; }
        var reconciled = WindowsUpdate.ReconcileLocal(localRequest, scan, [other],
            r => scan with { Packages = [new(id, false, "failed")], Error = "Partial failure" });
        check(PlanProgress.Confirmed([other, id], reconciled).SetEquals([other]) &&
            PlanProgress.Confirmed([id], reconciled).Count == 0,
            "local reconciliation carries exact installed proof into partial retry receipts");
        check(rejected && WindowsUpdate.ReconcileLocal(localRequest, scan, [other],
            r => scan with { Installed = r.Updates!.SequenceEqual([id]) }).Installed &&
            WindowsUpdate.ReconcileLocal(localRequest, scan with { RebootRequired = true }, [other], Never)
                .Remaining!.SequenceEqual([id]), "local recovery requires installed revision proof and runs only remaining approved packages");
        var directory = Directory.CreateTempSubdirectory("wu-fu-recovery-").FullName;
        try
        {
            string path = Path.Combine(directory, "cycle.state"), config = Path.Combine(directory, "wu-fu.conf");
            File.WriteAllText(config, "[global]\nstate_file=cycle.state\n");
            var options = await Options.LoadAsync(["--config", config], default);
            check(options.StateFile == path && (await Options.LoadAsync(["--config", config, "--no-state"], default)).StateFile == null &&
                (await Options.LoadAsync(["--no-config", "--state-file", path], default)).StateFile == path, "recovery config path and CLI overrides");
            var host = options.Targets.Single();
            var row = new Row(host, Result: new([patch], false, Info: info), Done: true);
            options.Edit("restart_policy", "");
            options.Edit("auto_rescan", "");
            options.Edit("restore_point", "");
            var plan = InstallPlan.Single(row, [patch], true).WithPolicies(options);
            options.Edit("restore_point", "");
            options.Edit("restart_policy", "");
            options.Edit("auto_rescan", "");
            var before = new BootMarker("old-boot", Guid.NewGuid());
            SavedPlan first;
            using (var store = new PlanStore(path, plan, options.Port))
            {
                first = PlanStore.Read(path)!;
                bool locked = false;
                try { PlanStore.Discard(path, first); }
                catch (IOException) { locked = true; }
                check(locked && store.Get(host.Name).Phase == PlanPhase.Ready, "active plan has an exclusive writer lease");
                check(store.Get(host.Name).Cycle == new UpdateCycle(1, 3), "initial pass and approved cap persisted");
                store.Change(host.Name, h => h with { Phase = PlanPhase.Installing, Operation = operation,
                    Cycle = new(2, 3), Completed = [other], RestoreHandled = true });
            }
            var saved = PlanStore.Read(path)!;
            var resume = saved.Review(options);
            check(options.Restore == RestorePolicy.Required && resume.Restore == RestorePolicy.BestEffort &&
                saved.Hosts.Single().RestoreHandled, "resume preserves original protection policy and completed request");
            check(!options.AlwaysRestart && resume.AlwaysRestart && saved.AlwaysRestart,
                "recovery keeps the confirmed restart policy across settings changes");
            var choice = resume.Choices.Single();
            check(choice.Completed?.Single() == other, "recovery retains earlier successful update identity and revision");
            check(!options.AutoRescan && choice.Cycle == new UpdateCycle(2, 3),
                "recovery keeps the current pass and limit after options change");
            check(saved.Hosts.Single().Operation == operation && choice.Ids.SequenceEqual([id]) &&
                choice.Route == route && resume.Restart && !Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(patch.Title),
                "protected file restores exact revisions, route, operation and restart intent");
            bool stale = false;
            try { PlanStore.Discard(path, first); }
            catch (IOException) { stale = true; }
            check(stale, "stale confirmation cannot discard a newer saved step");
            using (var store = new PlanStore(path, resume, options.Port))
            {
                store.Change(host.Name, h => h with { Phase = PlanPhase.Restarting, Before = before,
                    Pass = new([], false, Info: info, Installed: true, RestartTicket: ticket) });
                var failed = new Row(host, Failed: true, Done: true);
                check(failed.BlocksRestarts(store) && !(failed with { ContinueQueue = true }).BlocksRestarts(store),
                    "recovery preserves failed restart for verification without overriding continue");
            }
            var restarting = PlanStore.Read(path)!;
            check(restarting.Hosts.Single().Before == before && restarting.Hosts.Single().Pass?.RestartTicket == ticket,
                "restart boundary preserves old boot and receipt for verify-only recovery");
            using (var store = new PlanStore(path, restarting.Review(options), options.Port))
                store.Change(host.Name, h => h with { Phase = PlanPhase.Finished });
            check(!File.Exists(path) && !File.Exists(path + ".lock"), "last completed host retires plan and lease");
            File.WriteAllText(path, "other file");
            try { using var collision = new PlanStore(path, plan, options.Port); }
            catch (InvalidDataException) { }
            check(File.ReadAllText(path) == "other file", "unrelated file is never overwritten");
        }
        finally { Directory.Delete(directory, true); }

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var disconnected = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var agent = new AgentServer(server, Protocol.Pin(owner), (request, progress) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            release.Task.Wait(stop.Token);
            return new([], false, Info: info, Installed: true);
        }, () => throw new Exception("Recovery must never dispatch a restart"));
        var listener = agent.Start(IPAddress.Loopback, 0, stop.Token);
        try
        {
            Task<Reply> Send(Guid key) => Remote.Request("127.0.0.1", agent.Port, owner,
                Protocol.Pin(server), "install-result", stop.Token, ticket: key);
            var request = Remote.Request("127.0.0.1", agent.Port, owner, Protocol.Pin(server),
                "install-stream", disconnected.Token, route, updates: [id], restart: true, operation: operation);
            await started.Task.WaitAsync(stop.Token);
            disconnected.Cancel();
            try { await request; } catch (OperationCanceledException) { }
            var recovered = Send(operation);
            var status = await Remote.Request("127.0.0.1", agent.Port, owner, Protocol.Pin(server), "status", stop.Token);
            check(status.Busy && !recovered.IsCompleted && (await Send(Guid.NewGuid())).Error != null,
                "disconnected job remains busy and rejects unrelated recovery IDs");
            release.TrySetResult();
            var result = (await recovered).Result;
            check(result?.RestartTicket != null && (await Send(operation)).Result?.RestartTicket == result.RestartTicket &&
                calls == 1, "TLS reattachment returns the original installation and restart receipt exactly once");
        }
        finally { release.TrySetResult(); stop.Cancel(); await listener; }
    }
}
