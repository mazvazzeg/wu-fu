using WuFu;
using WuFu.Native;

internal static class HoldTests
{
    internal static async Task Run(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("wu-fu-hold-");
        try
        {
            var path = Path.Combine(folder.FullName, "holds.dat");
            var host = new Target("web", "web.example.test", false, []);
            var other = new Target("file", "file.example.test", false, []);
            var id = new PatchId(Guid.NewGuid(), 3);
            var revised = id with { Revision = 4 };
            var independent = new PatchId(Guid.NewGuid(), 3);
            var info = new UpdateInfo(new(), "WU", "-", "-", "-", false);
            Patch Offer(PatchId key) => new("Security update", "KB1234", "Important", false, key);
            ScanResult Scan(params PatchId[] ids) => new(ids.Select(Offer).ToArray(), false, Info: info);
            var history = new InstallHistory(null, new(path), host);
            history.Record([id], Scan() with { Installed = true });
            var flagged = history.Flag(Scan(id), _ => { });
            var reopened = new HoldStore(path);
            var fresh = reopened.Apply(host with { Address = "WEB.EXAMPLE.TEST." }, Scan(id, revised, independent));
            check(flagged.ReofferedCount == 1 && fresh.ReofferedCount == 1 && fresh.Updates[0].Reoffered &&
                reopened.Apply(other, Scan(id)).ReofferedCount == 0,
                "HOLD survives a new store and scan, scoped by host and exact revision");
            var row = new Row(host, Result: fresh, Done: true, Failed: true, Completed: [id]);
            var plan = InstallPlan.Single(row, fresh.Updates, true);
            check(plan.Choices.Single().Ids.SequenceEqual([revised, independent]), "mixed review excludes only held updates");
            var named = InstallPlan.Ordered("holds", [host], info.Route, true);
            check(named.SelectFresh(0, row with { Failed = false })!.Ids.SequenceEqual([revised, independent]),
                "named plan scans skip stored holds");
            try { reopened.CheckSelection(host, [id]); throw new Exception("Stale selection installed"); }
            catch (InvalidOperationException) { check(true, "saved or stale selection cannot install a held update"); }
            var view = new UpdateReview(row);
            view.Input(ConsoleKey.R, false);
            check(view.PendingRelease == null, "release is disabled during an operation");
            view.Input(ConsoleKey.R, true);
            check(view.PendingRelease?.Identity == id && view.ConfirmRelease(false, reopened, _ => true) == null &&
                reopened.Apply(host, Scan(id)).ReofferedCount == 1, "cancel keeps hold");
            view.Input(ConsoleKey.R, true);
            string? log = null;
            var released = view.ConfirmRelease(true, reopened, r => { log = UpdateLog.Entry(r, null); return true; })!;
            check(log!.Contains("HOLD RELEASED") && log.Contains(id.Id.ToString()) && !released.Failed &&
                released.Completed!.Length == 0 && view.SelectionForQueue(highlighted: true)!.Choices.Single().Ids.Single() == id &&
                new HoldStore(path).Apply(host, Scan(id)).ReofferedCount == 0, "confirmed release persists and enables an explicit retry");
            await Task.WhenAll(new[] { id, independent }.Select(key => Task.Run(() =>
                new HoldStore(path).Apply(host, Scan(key), [key]))));
            check(reopened.Apply(host, Scan(id, independent)).ReofferedCount == 2, "parallel hold writes preserve both updates");
            reopened.Release(host, id);
            check(reopened.Apply(host, Scan(id, independent)).ReofferedCount == 1, "release preserves other holds");
            File.WriteAllText(path, "not a hold file");
            try { reopened.CheckSelection(host, [id]); throw new Exception("Corrupt holds bypassed"); }
            catch (InvalidDataException) { check(true, "unreadable hold store blocks dispatch"); }
        }
        finally { folder.Delete(true); }

        var options = await Options.LoadAsync(["--no-config", "--review", "--no-state"], default);
        options.Edit("parallel", "2");
        options.Edit("restart_failure_threshold", "2");
        var failures = new RestartFailures(options);
        var target = options.Targets.Single();
        int visited = await Dashboard.RunOrdered(4, (i, reboot) =>
        {
            bool failed = reboot && i != 1;
            return Task.FromResult(new Row(target, Done: reboot, Failed: failed,
                ContinueQueue: failed && failures.Record().Continue));
        }, default);
        check(visited == 3, "ordered plans stop at the second failure even with an intervening success");
        foreach (bool unlimited in new[] { false, true })
        {
            if (unlimited) options.Edit("restart_failure_action", "");
            var policy = new RestartFailures(options);
            var attempts = new List<int>();
            await Dashboard.RunPhases(4, new(options), (_, _) => ValueTask.CompletedTask, i =>
            {
                attempts.Add(i);
                return Task.FromResult(i == 1 || policy.Record().Continue);
            }, default, ordered: true);
            check(attempts.SequenceEqual(Enumerable.Range(0, unlimited ? 4 : 3)),
                unlimited ? "continue drains reboot queue beyond the threshold" : "abort defers later reboots at threshold");
        }
    }
}
