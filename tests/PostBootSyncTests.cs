using WuFu;
using WuFu.Native;

internal static class PostBootSyncTests
{
    internal static async Task Run(Action<bool, string> check)
    {
        const string host = "dc1.example.test";
        var command = PostBootSync.Command(host);
        check(command.FileName == Path.Combine(Environment.SystemDirectory, "repadmin.exe") &&
            !command.UseShellExecute && command.CreateNoWindow &&
            command.ArgumentList.SequenceEqual(["/syncall", host, "/A", "/d", "/e"]),
            "repadmin uses a fixed noninteractive inbound sync across naming contexts and sites");

        int calls = 0;
        var completed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = new PostBootSync(target =>
        {
            if (target != host) throw new Exception("Wrong local DC");
            Interlocked.Increment(ref calls);
            return completed.Task;
        });
        var healthy = (true, "OK (fresh inbound replication)");
        var waiting = (false, "Waiting for inbound replication");
        sync.Observe(host, false, true, true, false, waiting);
        sync.Observe(host, true, false, true, false, waiting);
        var sole = sync.Observe(host, true, true, false, false, (true, "N/A"));
        check(calls == 0 && sole == (true, "N/A"), "repadmin waits for AD, DNS and partners and skips sole DC");
        var first = sync.Observe(host, true, true, true, false, waiting);
        var second = sync.Observe(host, true, true, true, false, healthy);
        check(calls == 1 && !first.Ready && !second.Ready && first.Text.Contains("repadmin"),
            "repeated DC health polls share one active sync and hold the queue");
        completed.SetResult(0);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!sync.Completed) await Task.Delay(5, limit.Token);
        var stale = sync.Observe(host, true, true, true, false, healthy);
        var failed = sync.Observe(host, true, true, true, true, waiting);
        var ready = sync.Observe(host, true, true, true, true, healthy);
        check(!stale.Ready && !failed.Ready && ready.Ready && calls == 1 && ready.Text.Contains("completed"),
            "successful repadmin exit requires a fresh healthy inbound snapshot");
        var dc = new Target(host, host, false, []) { Health = new(true, "OK", "OK", ready.Text) };
        var row = new Row(dc, dc.Health.Details);
        check(UpdateLog.Entry(row, null).Contains("repadmin /syncall completed") &&
            Dashboard.HostDetails(dc, row).Contains("repadmin /syncall completed"),
            "post-boot repadmin result reaches the log and host details");
        var capture = new PostBootSync.Capture();
        await capture.Drain(new StringReader("first" + new string('x', 200000) + "last"), default);
        check(capture.Text.StartsWith("first") && capture.Text.EndsWith("last") &&
            capture.Text.Contains("truncated") && capture.Text.Length < PostBootSync.Capture.Limit + 100,
            "repadmin capture drains long output and preserves the beginning and final errors");
        var folder = Directory.CreateTempSubdirectory("wu-fu-sync-log-");
        try
        {
            var output = new RepadminOutput("exit 5", "From: CN=DC2\r\nTo: CN=DC1", "1722 RPC unavailable");
            int polls = 0, writes = 0;
            await Remote.WaitForDirectory(_ => Task.FromResult(new DcHealth(++polls > 1, "OK", "OK", "Waiting", output)),
                state => check(state.Output == null, "repadmin transcript stays out of TUI"), TimeSpan.FromSeconds(2),
                TimeSpan.FromMilliseconds(1), default, data =>
                {
                    writes++;
                    check(UpdateLog.Replication(dc, data, folder.FullName), "repadmin transcript logged");
                });
            var lines = File.ReadAllLines(folder.GetFiles().Single().FullName);
            check(writes == 1 && lines.Length == 4 && lines.All(l => l.Contains(host)) &&
                lines[1].EndsWith("stdout | From: CN=DC2") && lines[3].EndsWith("stderr | 1722 RPC unavailable"),
                "repadmin log identifies partner and error once across repeated probes");
        }
        finally { folder.Delete(true); }
        foreach (int code in new[] { 5, -1 })
        {
            var error = new PostBootSync(_ => code == 5 ? Task.FromResult(code) :
                throw new TimeoutException("Timed out"));
            error.Observe(host, true, true, true, false, waiting);
            var outcome = error.Observe(host, true, true, true, error.Completed, waiting);
            check(!outcome.Ready && outcome.Text.Contains(code == 5 ? "exit 5" : "Timed out"),
                "repadmin failure remains visible while awaiting independent replication proof");
        }
    }
}
