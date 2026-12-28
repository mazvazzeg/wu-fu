using System.Security.Cryptography.X509Certificates;
using System.Net;
using WuFu;
using WuFu.Native;
using WuFu.Rda;

internal static class RestartFlowTests
{
    internal static async Task Run(X509Certificate2 server, X509Certificate2 owner, Action<bool, string> check)
    {
        var host = new Target("dc01", "dc01", false, []);
        var route = new UpdateRoute(true, "proxy.invalid:8080");
        var info = new UpdateInfo(route, "WU", "-", "-", "-", false);
        var ids = Enumerable.Range(0, 4).Select(i => new PatchId(Guid.NewGuid(), i)).ToArray();
        Patch PatchAt(int i) => new($"update {i}", "KB", "-", false, ids[i]);
        var patches = Enumerable.Range(0, 3).Select(PatchAt).ToArray();
        var row = new Row(host, Result: new(patches, false, Info: info), Done: true);
        var choice = new InstallChoice(row, patches, true);
        ScanResult Boundary(PatchId[] remaining) =>
            new([], true, Info: info, RestartTicket: Guid.NewGuid(), Remaining: remaining);
        var first = Boundary(ids[1..3]);
        var now = DateTimeOffset.UtcNow;
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var plan = new LocalCheckpoint(Guid.NewGuid(), Environment.MachineName, identity.User!.Value,
            "previous", MachineRole.Local(), now.AddHours(24), route, ids[1..3], AlwaysRestart: true);
        object scheduler = LocalResume.Scheduler();
        dynamic task = LocalResume.Definition(scheduler, plan, Environment.ProcessPath!);
        string payload = task.Data;
        var saved = System.Text.Json.JsonSerializer.Deserialize<LocalCheckpoint>(payload)!;
        var afterPass = plan with { Remaining = [], Cycle = new(2, 3) };
        var recoveredPass = System.Text.Json.JsonSerializer.Deserialize<LocalCheckpoint>(
            System.Text.Json.JsonSerializer.Serialize(afterPass))!;
        check(recoveredPass.Valid(plan.Id, plan.User, "new", now) && recoveredPass.Cycle == new UpdateCycle(2, 3) &&
            !(afterPass with { Cycle = null }).Valid(plan.Id, plan.User, "new", now) &&
            !(afterPass with { Cycle = new(4, 3) }).Valid(plan.Id, plan.User, "new", now),
            "local post-reboot scan requires a valid approved pass and retains its budget");
        check(saved.Valid(plan.Id, plan.User, "new", now) && !saved.Valid(plan.Id, plan.User, "previous", now) &&
            !saved.Valid(plan.Id, "wrong", "new", now) && !saved.Valid(Guid.NewGuid(), plan.User, "new", now) &&
            !saved.Valid(plan.Id, plan.User, "new", now.AddDays(1)) && saved.Route == route &&
            saved.AlwaysRestart && saved.Remaining.SequenceEqual(ids[1..3]) && (int)task.Triggers.Count == 1 && (int)task.Actions.Count == 1,
            "in-memory logon definition retains approved route and IDs and rejects wrong boot, user, nonce or expiry");
        var scan = new ScanResult([PatchAt(3), PatchAt(2), PatchAt(1)], false, Info: info, RestartVerified: true);
        var events = new List<string>();
        Task<ScanResult> Install(PatchId[] updates)
        {
            events.Add("install " + string.Join(",", updates.Select(p => p.Revision)));
            return Task.FromResult(updates.Length > 1 ? Boundary(updates[1..]) :
                new ScanResult([], false, Info: info, Installed: true, RestartTicket: Guid.NewGuid()));
        }
        await Dashboard.RunSequential(2, async index =>
        {
            if (index == 1) { events.Add("next host"); return true; }
            await RestartFlow.Run(choice, first, pass =>
            {
                events.Add("restart, health, scan");
                return Task.FromResult(scan);
            }, Install, _ => { }, default);
            return true;
        }, default);
        check(events.SequenceEqual(["restart, health, scan", "install 1,2", "restart, health, scan",
            "install 2", "next host"]), "required policy keeps intermediate restarts and skips the optional final restart");
        events.Clear();
        var optional = new ScanResult([PatchAt(3)], false, Info: info, Installed: true, RestartTicket: Guid.NewGuid());
        Task<ScanResult> Restart(ScanResult pass)
        {
            events.Add("restart");
            return Task.FromResult(scan);
        }
        var complete = await RestartFlow.Run(choice, optional, Restart, Install, events.Add, default);
        check(complete == (optional with { RestartTicket = null }) && events.Count == 1 &&
            events[0].Contains("no restart required"), "optional reboot skipped, preserving post-install scan and logging the decision");
        events.Clear();
        await RestartFlow.Run(choice, optional with { RebootRequired = true }, Restart, Install, _ => { }, default);
        check(events.SequenceEqual(["restart"]), "required final restart still runs");
        events.Clear();
        await RestartFlow.Run(choice, first, Restart, Install, _ => { }, default, alwaysRestart: true);
        check(events.SequenceEqual(["restart", "install 1,2", "restart", "install 2", "restart"]),
            "always policy restarts even after optional final pass");
        events.Clear();
        await RestartFlow.Run(choice, optional, Restart, Install, _ => { }, default, verifyPrevious: true);
        check(events.SequenceEqual(["restart"]), "already dispatched reboot still enters verification on recovery");
        events.Clear();
        int visited = 0;
        await Dashboard.RunSequential(2, async index =>
        {
            visited++;
            try
            {
                await RestartFlow.Run(choice, first, _ => throw new TimeoutException("DC health deadline"),
                    Install, _ => { }, default);
                return true;
            }
            catch (TimeoutException) { return false; }
        }, default);
        check(visited == 1 && events.Count == 0, "DC health timeout blocks continuation and subsequent hosts");
        async Task<bool> Stops(ScanResult pass, ScanResult after)
        {
            try
            {
                await RestartFlow.Run(choice, pass, _ => Task.FromResult(after), Install, _ => { }, default);
                return false;
            }
            catch (InvalidDataException) { return true; }
        }
        check(await Stops(first, scan with { Updates = [PatchAt(2), PatchAt(1) with { Identity = ids[1] with { Revision = 8 } }] }) &&
            await Stops(first, scan with { Warning = "partial" }) && await Stops(first, scan with { RestartVerified = false }) &&
            await Stops(first, scan with { RebootRequired = true }) && await Stops(first, scan with { Info = info with { Route = new() } }) &&
            await Stops(Boundary(ids[..3]), scan) && await Stops(Boundary([ids[3]]), scan) &&
            await Stops(Boundary([ids[1], ids[1]]), scan) && events.Count == 0,
            "never resume after failed verification, incomplete rescan, changed route or invalid remaining IDs");

        var pending = row with { Result = new([], true, Info: info) };
        var reboot = new UpdateReview(pending).Input(ConsoleKey.B, true)!;
        check(reboot.PendingOnly && reboot.Choices.Single().Ids.Length == 0 && reboot.Input(ConsoleKey.Y) &&
            UpdateLog.Entry(pending, reboot.Choices.Single()).Contains("reboot-only") && InstallPlan.Reboot(row).Excluded == 1,
            "B confirms pending restart with zero available updates and records reboot-only");
        var inventory = new ReviewSelection([host, host with { Name = "other" }]);
        inventory.Update(pending);
        inventory.Update(row with { Host = host with { Name = "other" } });
        inventory.Toggle(0);
        inventory.Toggle(1);
        var marked = InstallPlan.MarkedHosts(inventory, false, true);
        check(marked.Restart && marked.Excluded == 1 && marked.Choices.Single().Row.Host == host,
            "tree reboot skips nonpending hosts");
        await RestartFlow.Run(reboot.Choices.Single(), first, _ => Task.FromResult(scan), Install, _ => { }, default);
        check(events.Count == 0, "B never resumes or installs packages");

        bool pendingNow = false;
        int scheduled = 0;
        var agent = new AgentServer(server, Protocol.Pin(owner), (_, _) => first with { RestartTicket = null },
            () => scheduled++, pendingRestart: () => pendingNow);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = agent.Start(IPAddress.Loopback, 0, stop.Token);
        try
        {
            Task<Reply> Send(string action, Guid? ticket = null) =>
                Remote.Request("127.0.0.1", agent.Port, owner, Protocol.Pin(server), action, stop.Token, ticket: ticket);
            Guid instance = (await Send("boot")).Boot!.Agent;
            check(!(await Send("restart-pending", instance)).Scheduled && scheduled == 0, "RDA rechecks pending state at reboot time");
            pendingNow = true;
            check(!(await Send("restart-pending", Guid.NewGuid())).Scheduled &&
                !(await Send("restart-pending")).Scheduled && (await Send("restart-pending", instance)).Scheduled &&
                scheduled == 1, "pending-only restart requires current authenticated RDA instance");
            var result = (await Remote.Request("127.0.0.1", agent.Port, owner, Protocol.Pin(server),
                "install-stream", stop.Token, route, updates: ids[..3], restart: true)).Result!;
            check(result.Remaining!.SequenceEqual(ids[1..3]) && result.RestartTicket != null &&
                (await Send("complete-install", result.RestartTicket)).Scheduled &&
                !(await Send("complete-install", result.RestartTicket)).Scheduled && scheduled == 2,
                "intermediate RDA receipt crosses TLS and schedules exactly one simulated restart");
        }
        finally { stop.Cancel(); await listener; }
    }
}
