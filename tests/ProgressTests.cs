using WuFu;
using WuFu.Native;

internal static class ProgressTests
{
    private static void Linux(Action<bool, string> check)
    {
        var messages = new List<string>();
        var apt = new PackageProgress("APT", messages.Add);
        apt.Read("dlstatus:1:42.5000:Retrieving file 1 of 5 (4s remaining)");
        apt.Read("dlstatus:1:42.9000:Retrieving file 1 of 5");
        apt.Read("pmstatus:dpkg-exec:0.0000:Running dpkg");
        apt.Read("pmstatus:libc6:33.3333:Unpacking libc6 (2.40) private text");
        apt.Read("pmstatus:libc6:20.0:Configuring libc6");
        apt.Read("dlstatus:2:100.0:Retrieving file 2 of 5");
        apt.Read("pmstatus:libc6:100.0:Installed libc6");
        int?[] Values() => messages.Select(m => JobProgress.Reading(m).Value).ToArray();
        check(Values().SequenceEqual([21, 50, 66, 66, 99]) && messages[0].StartsWith("Download 1/5"),
            "APT download and dpkg progress share a monotonic range until verified");
        var host = new Target("deb", "deb.invalid", false, []) { Ssh = new() };
        var row = new Row(host, messages[2], WorkPercent: 66);
        check(JobProgress.Describe(row) == ("66 %", "Install Unpacking libc6 | APT") &&
            UpdateLog.Entry(row, null).Contains("Install Unpacking libc6 | APT | phase 33% | overall 66%") &&
            !messages.Any(m => m.Contains("private")), "SSH progress feeds the host row and log without raw output");
        check(JobProgress.Describe(row with { State = "APT | Verifying installed versions" }).Label == "66 %" &&
            JobProgress.Overall([row, Row.Queued(host)]) == 33, "hold last package reading during verification and include it in overall work");
        messages.Clear();
        var dnf = new PackageProgress("DNF", messages.Add);
        dnf.Read("Running transaction");
        dnf.Read("Preparing        :                              1/1");
        dnf.Read("  Upgrading      : openssl-1:3.0-2.el9.x86_64    1/4  ");
        dnf.Read("  Running scriptlet: private  2/4");
        dnf.Read("  Cleanup        : openssl-1:3.0-1.el9.x86_64    3/4");
        dnf.Read("  Verifying      : openssl-1:3.0-1.el9.x86_64    1/4");
        dnf.Read("  Verifying      : openssl-1:3.0-1.el9.x86_64    4/4");
        check(Values().SequenceEqual([25, 75, 75, 99]) && messages[0].Contains("1/4 Upgrading openssl"),
            "DNF tracks RPM steps without treating preparation or scriptlets as completed installs");
        messages.Clear();
        var dnf5 = new PackageProgress("DNF5", messages.Add);
        dnf5.Read("[1/1] unrelated-metadata 100% | 5 MiB/s");
        dnf5.Read("Downloading Packages:");
        dnf5.Read("[1/2] git-0:2.40.x86_64   100% | 5 MiB/s");
        dnf5.Read("[1/4] Verify package files 100% | 2 B/s");
        dnf5.Read("[2/4] Prepare transaction 100% | 2 B/s");
        dnf5.Read("[3/4] Installing git-0:2.40.x86_64  60% | 2 MiB/s");
        dnf5.Read("[4/4] Removing git-0:2.39.x86_64  100% | 2 MiB/s");
        check(Values().SequenceEqual([25, 62, 75, 82, 99]) && messages[3].Contains("3/4 Installing git"),
            "DNF5 combines transaction step count and per-step percentage");
        messages.Clear();
        foreach (var line in new[] { "pmerror:pkg:42:failure", "pmstatus:pkg:101:invalid",
            "pmstatus:pkg:-1:invalid", "[2/0] Installing bad 100% |", "Updating : pkg 0/3",
            "Updating : pkg 3/2", "pmstatus:https://host:42.0:private", "Scriptlet output: token" })
        {
            apt.Read(line);
            dnf5.Read(line);
        }
        check(messages.Count == 0, "ignore malformed package records and unrelated diagnostics");
    }

    internal static void Run(Action<bool, string> check)
    {
        Linux(check);
        Target dc = new("dc1.example.test", "dc1.example.test", false, ["Servers"]);
        Target web = new("web.example.test", "web.example.test", false, ["Servers"]);
        Target file = new("file.example.test", "file.example.test", false, ["Servers"]);
        var queued = Row.Queued(dc);
        var running = new Row(dc, "Checking AD, DNS and replication");
        var done = new Row(dc, "Successful", Done: true);
        check(JobProgress.Describe(null).Label == "" && JobProgress.Describe(queued).Label == "WAIT" &&
            JobProgress.Describe(running).Label == "RUN" && JobProgress.Describe(done).Label == "DONE",
            "progress distinguishes untouched, queued, active and completed jobs");
        check(JobProgress.Describe(queued with { State = "Restart queued" }).Label == "WAIT" &&
            JobProgress.Describe(queued with { Done = true, Failed = true }).Label == "SKIP" &&
            JobProgress.Describe(done with { Failed = true }).Label == "FAIL",
            "progress distinguishes pending restart, deferred work and failure");

        var installing = new Row(dc, WindowsUpdate.PackageProgress("Install", ["KB123 Test"], 0, 73, 9));
        check(JobProgress.Describe(installing) == ("54 %", "Install 1/1 73% KB123 Test") &&
            Dashboard.HostStatus(dc, installing).Text == "Install 1/1 73% KB123 Test" &&
            UpdateLog.Entry(installing, null).Contains("73% KB123 Test | phase 9% | overall 54%"),
            "progress moves overall percentage out of status and keeps complete logs");
        check(JobProgress.Describe(new(dc, WindowsUpdate.PackageProgress("Download", [], 0, 0, 99))) == ("49 %", "Download") &&
            JobProgress.Describe(new(dc, "Download overall 100%")).Label == "50 %" &&
            JobProgress.Describe(new(dc, "Install overall 0%")).Label == "50 %" &&
            JobProgress.Describe(new(dc, "Install overall 101%")).Label == "RUN" &&
            JobProgress.Describe(new(dc, "Install 1/2 50%")).Label == "RUN",
            "progress reads only valid overall percentages");
        int? Read(string method, int n, bool download = true) => JobProgress.Reading(
            WindowsUpdate.PackageProgress(method, ["KB"], 0, 87, n, new WindowsUpdate.WorkRange(0, 1, 1, download))).Value;
        check(new[] { Read("Download", 0), Read("Download", 50), Read("Download", 100), Read("Install", 0),
            Read("Install", 20), Read("Install", 100) }.SequenceEqual([0, 25, 50, 50, 60, 100]) &&
            Read("Install", 20, false) == 20, "50/50 phase weighting and cached installation-only progress");
        check(JobProgress.Scale(25, 4, 3, 20) == 40 && JobProgress.Scale(58, 4, 3, 40) == 58 &&
            JobProgress.Overall([done, installing, queued]) == 51,
            "intermediate reboot preserves package share, ignores backward samples and includes waiting hosts");

        Target[] hosts = [dc, web, file];
        var review = new ReviewSelection(hosts);
        HashSet<string> batch = [dc.Name, web.Name];
        check(JobProgress.Group(review, hosts, null).Label == "", "untouched groups have blank progress");
        review.Update(done with { Host = file });
        review.Update(queued);
        review.Update(Row.Queued(web));
        check(JobProgress.Group(review, hosts, batch).Label == "WAIT", "group progress excludes another batch");
        review.Update(installing);
        check(JobProgress.Group(review, hosts, batch).Jobs.Contains("Run 1  Wait 1") &&
            JobProgress.Group(review, [dc], batch).Label == "54 %" &&
            JobProgress.Group(review, hosts, batch).Label == "27 %", "folded groups include fractional work on active hosts");
        review.Update(done);
        check(JobProgress.Group(review, hosts, batch).Label == "50 %", "group progress counts completed jobs");
        review.Update(done with { Host = web });
        check(JobProgress.Group(review, hosts, batch).Label == "DONE", "group progress finishes with last member");
        foreach (int width in new[] { 48, 79, 119 })
        {
            var columns = new HostColumns(width);
            int header = columns.Header("GROUP / HOST").IndexOf("STATUS");
            check(new[] { "", "WAIT", "09 %", "100 %", "DONE" }.All(p =>
                columns.Host(dc, queued, new string('x', 120), "", p, "Example").IndexOf("Example") == header &&
                columns.Group(new string('x', 120), p, "Example").IndexOf("Example") == header),
                $"progress aligns status at width {width}");
        }
    }
}
