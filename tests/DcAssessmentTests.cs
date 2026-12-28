using System.Net;
using System.Security.Cryptography.X509Certificates;
using WuFu;
using WuFu.Native;
using WuFu.Rda;

internal static class DcAssessmentTests
{
    internal static async Task Run(X509Certificate2 certificate, X509Certificate2 owner, Action<bool, string> check)
    {
        int probes = 0, postBootProbes = 0;
        var role = MachineRole.FromAccount("example.test", 8192)!;
        var unhealthy = new DcHealth(false, "OK (LDAP)", "OK (SRV)", "dc02 error 1722, failures 2");
        var healthy = new DcHealth(true, "OK", "OK", "N/A (single DC confirmed)");
        var agent = new AgentServer(certificate, Protocol.Pin(owner),
            (_, _) => throw new InvalidOperationException("Unexpected update operation"),
            () => throw new InvalidOperationException("Unexpected restart"), () => role,
            () => Interlocked.Increment(ref probes) == 1 ? unhealthy : healthy,
            bootTime: () => "after", readPostBootHealth: _ =>
            {
                Interlocked.Increment(ref postBootProbes);
                return new(true, "OK", "OK", "OK. repadmin /syncall completed",
                    new("exit 0", "From: CN=DC2\r\nTo: CN=DC1", "partner message"));
            });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = agent.Start(IPAddress.Loopback, 0, stop.Token);
        var directory = Directory.CreateTempSubdirectory("wu-fu-assessment-");
        try
        {
            var host = new Target("dc01", "127.0.0.1", false, []);
            string pin = Protocol.Pin(certificate);
            var status = await Remote.Request(host.Address, agent.Port, owner, pin, "status", stop.Token);
            async Task Assess(Target t, Reply reply) => await Remote.AssessRole(t, agent.Port, owner, pin,
                reply, (_, _) => { }, stop.Token);

            await Assess(host, status);
            check(probes == 1 && host.IsDc && host.Baseline?.Health == unhealthy,
                "one authenticated DC probe during assessment, including static hosts");
            var readiness = new Assessment(Readiness.Scan, "Verified", status.Version);
            var failed = host.Baseline!.Apply(readiness);
            var row = Row.FromAssessment(host, failed);
            var tree = new ReviewSelection([host]);
            tree.Update(row);
            check(row.Failed && tree.MarkReady(Readiness.Scan) == 0 && tree.Summary().Issues == 1 &&
                  Dashboard.HostStatus(host, row).Text.Contains("Repl FAIL"), "unhealthy DC flagged before scanning");
            check(UpdateLog.Append(directory.FullName, row, null), "assessment log written");
            string log = File.ReadAllText(directory.GetFiles().Single().FullName);
            check(log.Contains("| assessment |") && log.Contains("AD: OK (LDAP)") && log.Contains("DNS: OK (SRV)") &&
                log.Contains("Replication: dc02 error 1722"), "assessment log contains individual checks");
            host.Health = healthy;
            var rescanned = row with { State = "Scan done", Result = new([], false), Check = null };
            tree.Update(rescanned);
            var next = host with { Health = null, Baseline = null };
            var refresh = new ReviewSelection([next], tree);
            string details = Dashboard.HostDetails(next, refresh.Status(next));
            check(details.Contains("Assessment ") && details.Contains("dc02 error") && details.Contains("After restart:") &&
                details.Contains("single DC"), "assessment and restart health stay distinct through scan and refresh");
            await Assess(host, status);
            check(probes == 2 && host.Baseline!.Ready && host.Baseline.Apply(readiness).ReadyFor == Readiness.Scan &&
                host.Baseline.Summary.Contains("Repl N/A"), "repeat assessment replaces failed baseline");
            await Assess(host, status with { Role = null });
            check(host.Baseline?.Health == null && !host.Baseline!.Ready &&
                host.Baseline.Apply(new(Readiness.Upgrade, "Old agent")).ReadyFor == Readiness.Upgrade,
                "older agent stays upgradeable with unverified health");
            var member = new Target("member", host.Address, false, []);
            await Assess(member, status with { Role = new(false, "example.test", "Member server") });
            check(probes == 2 && member.Baseline == null, "no DC health query on a member");
            check(postBootProbes == 0, "assessments never trigger post-boot sync");
            var boot = (await Remote.Request(host.Address, agent.Port, owner, pin, "boot", stop.Token)).Boot!;
            async Task<Reply> BootProbe(Guid? instance, bool restart = false) =>
                await Remote.Request(host.Address, agent.Port, owner, pin, "dc-post-boot", stop.Token,
                    ticket: instance, restart: restart);
            check((await BootProbe(null)).Error != null && (await BootProbe(Guid.NewGuid())).Error != null &&
                (await BootProbe(boot.Agent, true)).Error != null && postBootProbes == 0,
                "post-boot DC check rejects missing, stale and malformed agent tickets");
            var after = await Remote.ReadHealth(host, agent.Port, owner, pin, status, stop.Token, boot.Agent);
            check(after.Ready && after.Details.Contains("repadmin") && postBootProbes == 1 && probes == 2 &&
                after.Output is { Stdout: "From: CN=DC2\r\nTo: CN=DC1", Stderr: "partner message" },
                "authenticated post-boot DC check is separate from passive assessment");
            var passive = await Remote.ReadHealth(host, agent.Port, owner, pin, status, stop.Token, null);
            check(passive == healthy && postBootProbes == 1 && probes == 3,
                "disabled sync still checks DC health without running repadmin");
            role = new(false, "example.test", "Member server");
            check((await BootProbe(boot.Agent)).Error != null && postBootProbes == 1,
                "member server refuses post-boot DC sync");
            var missing = await DcAssessment.Run(_ => throw new IOException("probe unavailable"), stop.Token);
            check(!missing.Ready && missing.Details.Contains("probe unavailable"), "probe errors are unverified, never healthy");
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try
            {
                await DcAssessment.Run(token => Task.FromCanceled<DcHealth>(token), cancel.Token);
                throw new Exception("Assessment cancellation ignored");
            }
            catch (OperationCanceledException) { check(true, "DC assessment respects cancellation"); }
        }
        finally
        {
            stop.Cancel();
            await listener;
            directory.Delete(true);
        }
    }
}
