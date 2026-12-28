using WuFu;
using WuFu.Native;

internal static class CycleTests
{
    internal static async Task Run(Action<bool, string> check)
    {
        var route = new UpdateRoute(true);
        var info = new UpdateInfo(route, "WU", "-", "-", "-", false);
        Patch Offer(int revision) => new($"patch {revision}", "KB", "-", false, new(Guid.NewGuid(), revision));
        var a = Offer(1);
        var b = Offer(2);
        var c = Offer(3);
        var host = new Target("test.invalid", "test.invalid", false, []);
        var row = new Row(host, Result: new([a, b], false, Info: info), Done: true);
        var options = await Options.LoadAsync(["--no-config", "--review", "--no-state"], default);
        var once = InstallPlan.Single(row, [a, b], true).WithPolicies(options);
        check(once.Choices.Single().Cycle == null, "automatic follow-up requires opt-in");
        options.Edit("auto_rescan", "");
        var subset = InstallPlan.Single(row, [a], true);
        check(subset.WithPolicies(options).Choices.Single().Cycle == null &&
            subset.Draft([0], true).WithPolicies(options).Choices.Single().Cycle == null,
            "a partial selection never expands through review or draft");
        options.Route = route;
        var named = InstallPlan.Ordered("repeat", [host], route, true).WithPolicies(options);
        var first = named.SelectFresh(0, row)!;
        check(first.Cycle == new UpdateCycle(1, 3), "named plan fresh scan retains pass limit");

        var calls = new List<string>();
        ScanResult Installed(Patch[] offers, bool reboot = false) =>
            new(offers, reboot, Info: info, Installed: true, RestartTicket: Guid.NewGuid());
        Task<ScanResult> NoRestart(ScanResult _) => throw new Exception("Unexpected reboot");
        void Advance(InstallChoice step) => calls.Add(step.Cycle!.Label);
        Task<ScanResult> Install(PatchId[] ids)
        {
            calls.Add("install " + string.Join(",", ids.Select(id => id.Revision)));
            return Task.FromResult(Installed(ids[0] == a.Identity ? [c] : []));
        }
        var result = await InstallFlow.Run(first with { Restart = false }, null, false, false,
            Install, NoRestart, Advance, _ => { }, default);
        check(calls.SequenceEqual(["install 1,2", "Pass 2/3", "install 3"]) &&
            result.Result.Updates.Length == 0 && !result.Queued && !result.LimitReached,
            "install-only consumes fresh offers and finishes at zero");
        calls.Clear();
        var pending = Installed([c], true);
        result = await InstallFlow.Run(first with { Restart = false }, null, false, false,
            _ => Task.FromResult(pending), NoRestart, Advance, _ => { }, default);
        check(result.Result.RebootRequired && !result.Queued && calls.Count == 0,
            "install-only stops at a required reboot");
        result = await InstallFlow.Run(first, null, false, false, _ => Task.FromResult(pending),
            NoRestart, Advance, _ => { }, default);
        check(result.Queued && calls.Count == 0, "required reboot precedes expansion");
        var boundary = new ScanResult([], true, Info: info, Remaining: [b.Identity!], RestartTicket: Guid.NewGuid());
        Task<ScanResult> Reboot(ScanResult pass)
        {
            calls.Add("verify");
            return Task.FromResult(Installed(pass.Remaining != null ? [b, c] : [c]) with { RestartVerified = true });
        }
        result = await InstallFlow.Run(first, boundary, false, false, ids =>
        {
            calls.Add("install " + string.Join(",", ids.Select(id => id.Revision)));
            return Task.FromResult(ids[0] == b.Identity ? Installed([a], true) : Installed([]));
        }, Reboot, Advance, _ => { }, default);
        check(calls.SequenceEqual(["verify", "install 2", "verify", "Pass 2/3", "install 3"]) &&
            !result.Queued && result.Result.Updates.Length == 0,
            "intermediate reboot retains exact revisions and only verified final scan starts another pass");
        calls.Clear();
        var driver = a with { MayPrompt = true };
        var manualReview = new UpdateReview(row with { Result = row.Result! with
            { Updates = [driver, b with { MayPrompt = true }] } });
        manualReview.Input(ConsoleKey.Add, true);
        var oneRun = manualReview.Input(ConsoleKey.F, true, true, options.Route)!.WithPolicies(options);
        var selected = oneRun.Choices.Single();
        var onceInfo = info with { Route = selected.Route };
        result = await InstallFlow.Run(selected, boundary with { Info = onceInfo }, oneRun.AlwaysRestart, false, ids =>
        {
            calls.Add("install " + string.Join(",", ids.Select(id => id.Revision)));
            return Task.FromResult(Installed([c]) with { Info = onceInfo });
        }, async pass => (await Reboot(pass)) with { Info = onceInfo }, Advance, _ => { }, default);
        check(selected.Route.ForceInteractive && selected.Cycle == null && calls.SequenceEqual(["verify", "install 2"]) &&
            !result.Queued && result.Result.Updates.Single() == c,
            "Shift+F verifies the intermediate restart, installs remaining marks and leaves new offers alone");
        calls.Clear();
        var forcedOptions = new Options { Route = route with { ForceInteractive = true } };
        forcedOptions.Edit("auto_rescan", "");
        var forced = InstallPlan.Single(row, [driver, b], true).WithPolicies(forcedOptions).Choices.Single();
        var forcedInfo = info with { Route = forced.Route };
        var waiting = Installed([driver], true) with { Info = forcedInfo, Packages = [
            new(driver.Identity!, false, "0x80242004", Skipped: true, Interactive: true), new(b.Identity!, true)] };
        result = await InstallFlow.Run(forced, waiting, false, false, ids =>
        {
            calls.Add("install " + string.Join(",", ids.Select(id => id.Revision)));
            return Task.FromResult(Installed([driver]) with { Info = forcedInfo });
        }, _ => Task.FromResult(new ScanResult([driver, c], false, Info: forcedInfo, RestartVerified: true)),
            Advance, _ => { }, default);
        check(forced.Route.ForceInteractive && calls.SequenceEqual(["Pass 2/3", "install 3"]) &&
            result.Result.Updates is [{ Interactive: true, Reoffered: false }] && !result.LimitReached,
            "after reboot, install new offers once and retain INTERACTIVE without retrying the driver");
        calls.Clear();
        var d = Offer(4);
        result = await InstallFlow.Run(first with { Cycle = new(2, 3) }, null, false, false,
            ids => Task.FromResult(Installed(ids[0] == c.Identity ? [d] : [c])), NoRestart, Advance, _ => { }, default);
        check(result.LimitReached && calls.SequenceEqual(["Pass 3/3"]) && result.Result.Updates.Single() == d &&
            result.Result.Warning!.Contains("limit"), "resumed cycle stops at cap and keeps pending offers");
        var capped = row with { Cycle = new(3, 3), Result = result.Result, Failed = true, LimitReached = true };
        check(JobProgress.Describe(capped).Label == "LIMIT" &&
            Dashboard.HostStatus(host, capped).Text == "Pass 3/3 | 1 pending", "pass cap is distinct from installation failure");
        calls.Clear();
        result = await InstallFlow.Run(first, null, false, false,
            _ => Task.FromResult(Installed([c]) with { Warning = "partial" }), NoRestart, Advance, _ => { }, default);
        check(result.Result.Warning == "partial" && calls.Count == 0, "partial result never starts another pass");
        foreach (var bad in new[] { Installed([c, c]), Installed([c]) with { Info = info with { Route = new() } } })
        {
            try { first.Cycle!.Next(bad, route, out _); throw new Exception("Unsafe expansion"); }
            catch (InvalidDataException) { check(true, "invalid follow-up identities or route rejected"); }
        }
        var progress = JobProgress.Describe(row with { Done = false, Cycle = new(2, 3), State = "Install overall 9%" });
        check(progress.Label == "54 %" && progress.Status.Contains("Pass 2/3"), "pass number preserves package progress");

        calls.Clear();
        var reports = new List<string>();
        var revised = b with { Identity = b.Identity! with { Revision = 8 } };
        result = await InstallFlow.Run(first, null, false, false, ids =>
        {
            calls.Add(string.Join(",", ids.Select(id => id.Revision)));
            return Task.FromResult(Installed(ids[0] == a.Identity ? [a, revised, c] : [a]));
        }, NoRestart, Advance, reports.Add, default);
        check(calls.SequenceEqual(["1,2", "Pass 2/3", "8,3"]) && !result.LimitReached &&
            result.Result.Updates.Single().Reoffered && reports.Any(s => s.Contains("REOFFERED") &&
                s.Contains(a.Identity!.Id.ToString()) && s.Contains(a.Title) && s.Contains(a.Kb)),
            "reoffered update logged and held while same KB, different update and new revision proceed");
        var held = row with { Result = result.Result, Failed = true };
        check(JobProgress.Describe(held).Label == "HOLD" && Dashboard.HostStatus(host, held).Text.Contains("reoffered") &&
            Dashboard.Detail(result.Result.Updates.Single()).Contains("REOFFERED") &&
            new UpdateReview(held).Input(ConsoleKey.I, true) == null, "repeated offers are flagged in the tree and review");
        var mixed = held with { Result = result.Result with { Updates = [result.Result.Updates.Single(), d] },
            Completed = [a.Identity!] };
        var next = InstallPlan.Single(mixed, mixed.Result.Updates, true).Choices.Single();
        check(next.Ids.Single() == d.Identity && next.Completed!.Single() == a.Identity,
            "manual mixed selection retains unrelated packages and excludes the reoffer");
        var afterInstall = row with { Result = pending, Completed = [a.Identity!] };
        var pendingChoice = InstallPlan.Reboot(afterInstall).Choices.Single();
        result = await InstallFlow.Run(pendingChoice, pending, false, false,
            _ => throw new Exception("B must not install"), _ => Task.FromResult(Installed([a]) with { RestartVerified = true }),
            Advance, reports.Add, default);
        check(result.Result.ReofferedCount == 1, "pending-only reboot carries over successful install history");
        calls.Clear();
        result = await InstallFlow.Run(first, boundary, false, false, ids =>
        {
            calls.Add(string.Join(",", ids.Select(id => id.Revision)));
            return Task.FromResult(Installed([a, b]));
        }, _ => Task.FromResult(Installed([a, b]) with { RestartVerified = true }), Advance, reports.Add, default);
        check(calls.SequenceEqual(["2"]) && result.Result.ReofferedCount == 2,
            "intermediate pass records completed revisions only and still installs the remaining selection");
        result = await InstallFlow.Run(first with { Cycle = null, Completed = [c.Identity!] }, null, false, false,
            _ => Task.FromResult(Installed([c])), NoRestart, Advance, reports.Add, default);
        check(result.Result.ReofferedCount == 1, "completed revision history detects reoffers even without additional passes");
        await BootTests.Run(check);
    }
}
