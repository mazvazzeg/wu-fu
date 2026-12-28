using WuFu;
using WuFu.Native;

internal static class ProgressTests
{
    internal static void Run(Action<bool, string> check)
    {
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
