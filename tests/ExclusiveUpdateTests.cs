using WuFu;
using WuFu.Native;
using System.Text.Json;

// Managed stand-ins for the IDispatch members consumed by WindowsUpdate.
internal static class ExclusiveUpdateTests
{
    private sealed record Update(string Title, int Impact = 0, bool EulaAccepted = true, bool IsDownloaded = true,
        bool CanRequestUserInput = false)
    {
        public PatchId Id { get; set; } = new(Guid.NewGuid(), 1);
        public bool EulaAccepted { get; private set; } = EulaAccepted;
        public void AcceptEula() => EulaAccepted = true;
        public object Identity => new { UpdateID = Id.Id.ToString(), RevisionNumber = Id.Revision };
        public object InstallationBehavior => new { Impact, CanRequestUserInput };
        public object KBArticleIDs => new { Count = 0 };
        public string MsrcSeverity => "-";
    }

    private sealed class Collection : List<Update>
    {
        public Update Item(int index) => this[index];
    }

    private sealed class ScanSession(bool failCache, int freshCount)
    {
        public List<(bool Live, int Source)> Searches { get; } = [];
        public object WebProxy => new { Address = "", AutoDetect = true };
        public Searcher CreateUpdateSearcher() => new(this, failCache, freshCount);
        public ScanResult Scan(bool online)
        {
            var route = new UpdateRoute(online);
            return WindowsUpdate.RunSession(new("search", route), null,
                new(route, "test", "-", "-", "-", false), id => id switch
                {
                    "Microsoft.Update.Session" => this,
                    "Microsoft.Update.SystemInfo" => new { RebootRequired = false },
                    _ => throw new Exception(id)
                });
        }
    }

    private sealed class Searcher(ScanSession session, bool failCache, int freshCount)
    {
        public bool Online { get; set; }
        public int ServerSelection { get; set; }
        public object Search(string criteria)
        {
            session.Searches.Add((Online, ServerSelection));
            if (!Online && failCache) throw new InvalidOperationException("No cache");
            return new { ResultCode = 2, Updates = new Offers(Online ? freshCount : 4) };
        }
    }

    private sealed class Offers(int count)
    {
        public int Count => count;
        public object Item(int i) => new
        {
            Title = "Current", KBArticleIDs = new Articles(i), MsrcSeverity = "Important",
            EulaAccepted = true, InstallationBehavior = new { CanRequestUserInput = false },
            IsDownloaded = true, Identity = new { UpdateID = Guid.NewGuid().ToString(), RevisionNumber = 1 }
        };
    }
    private sealed class Articles(int id)
    {
        public int Count => 1;
        public string Item(int i) => (123400 + id).ToString();
    }

    private sealed class Session(params Update[] offers)
    {
        public Collection Pending { get; } = [.. offers];
        public List<string> Calls { get; } = [];
        public List<(bool Online, string Criteria)> Searches { get; } = [];
        public List<string> Progress { get; } = [];
        public bool NeedsRestart { get; init; }
        public UpdateRoute Route { get; init; } = new();
        public RestorePolicy Restore { get; init; }
        public bool CanRestore { get; init; }
        public bool Fail { get; init; }
        public int? InteractiveError { get; init; }
        public bool ThrowError { get; init; }
        public Action? AfterInstall { get; init; }
        public object WebProxy => new { Address = "", AutoDetect = true };
        public bool Online { get; set; }
        public Session CreateUpdateSearcher() => this;
        public Worker CreateUpdateInstaller() => new(this);
        public Worker CreateUpdateDownloader() => new(this);
        public object Search(string criteria)
        {
            Calls.Add("search");
            Searches.Add((Online, criteria));
            Collection matches = Online ? Pending : [.. Pending.Where(p =>
                criteria.Contains($"UpdateID='{p.Id.Id:D}' and RevisionNumber={p.Id.Revision}"))];
            return new { ResultCode = 2, Updates = matches };
        }

        public ScanResult Run(params Update[] selection) => RunWithRestart(true, selection);
        public ScanResult RunWithRestart(bool restart, params Update[] selection) =>
            WindowsUpdate.RunSession(new("install-stream", Route, Updates: selection.Select(x => x.Id).ToArray(),
                Restart: restart, Restore: Restore), Progress.Add, new(Route, "fake", "-", "-", "-", false), id => id switch
                {
                    "Microsoft.Update.Session" => this,
                    "Microsoft.Update.SystemInfo" => new { RebootRequired = false },
                    "Microsoft.Update.UpdateColl" => new Collection(),
                    _ => throw new Exception(id)
                }, () =>
                {
                    Calls.Add("restore");
                    return new(CanRestore, CanRestore ? "Created #12" : "No new point verified");
                });
    }

    private sealed class Worker(Session session)
    {
        private int? installError;
        public Collection Updates { get; set; } = [];
        public bool IsBusy => false;
        public bool RebootRequiredBeforeInstallation => false;
        public bool AllowSourcePrompts { get; set; }
        public bool ForceQuiet { get; set; }
        public bool IsCompleted => true;
        public void CleanUp() { }
        public Worker BeginDownload(object progress, object done, string state) => this;
        public Worker BeginInstall(object progress, object done, string state) => this;
        public Worker EndDownload(object job)
        {
            session.Calls.Add("download " + string.Join(",", Updates.Select(x => x.Title)));
            return this;
        }
        public Worker EndInstall(object job)
        {
            session.Calls.Add("install " + string.Join(",", Updates.Select(x => x.Title)));
            if (Updates.Any(x => x.CanRequestUserInput))
            {
                if (!ForceQuiet || AllowSourcePrompts || Updates.Count != 1)
                    throw new Exception("Interactive installers must run alone in quiet mode.");
                installError = session.InteractiveError;
                if (session.ThrowError && installError is { } code)
                    throw new System.Runtime.InteropServices.COMException("Simulated WUA error", code);
            }
            if (!session.Fail && installError == null) foreach (var update in Updates) session.Pending.Remove(update);
            session.AfterInstall?.Invoke();
            return this;
        }
        public Worker GetUpdateResult(int index) => this;
        public bool RebootRequired => session.NeedsRestart;
        public int ResultCode => session.Fail || installError != null ? 4 : 2;
        public int HResult => installError ?? unchecked((int)0x80240016);
    }

    internal static void Run(Action<bool, string> check)
    {
        var oldCache = new ScanSession(false, 0);
        var zero = oldCache.Scan(false);
        var target = new Target("dc.invalid", "dc.invalid", false, []);
        var row = new Row(target, Result: zero, Done: true);
        check(oldCache.Searches.SequenceEqual([(false, 0), (true, 0)]) &&
            zero is { Error: null, Updates.Length: 0, Info.Scan: { PriorCount: 4, FreshCount: 0 } } &&
            Dashboard.HostStatus(target, row).Color == ConsoleColor.Yellow &&
            Dashboard.HostDetails(target, row).Contains("KB123403") && UpdateLog.Entry(row, null).Contains("Prior cache 4"),
            "WUA four cached offers vs zero live offers visible without adding stale packages");
        var emptyCache = new ScanSession(true, 1);
        var live = emptyCache.Scan(true);
        check(emptyCache.Searches.SequenceEqual([(false, 2), (true, 2)]) &&
            live is { Error: null, Updates.Length: 1, Info.Scan: { PriorCount: null, FreshCount: 1 } } &&
            UpdateLog.Entry(row with { Result = live }, null).Contains("Fresh KBs: KB123400"),
            "WUA cache failure does not block public online search or lose live KB evidence");
        var a = new Update("A");
        var ssu = new Update("SSU", 2, IsDownloaded: false);
        var b = new Update("B", 1);
        var other = new Update("exclusive", 2);
        var exact = new Session(a, other, b) { Route = new(Exact: true) };
        check(exact.Run(b, a) is { Installed: true, Error: null } &&
            exact.Calls.SequenceEqual(["search", "install B,A", "search"]) &&
            exact.Searches is [(false, var query), (true, _)] &&
            query.Contains(b.Id.Id.ToString()) && !query.Contains(other.Id.Id.ToString()),
            "exact queue resolves only selected revisions offline, live scan follows installation");
        var changedRevision = new Session(a with { Id = a.Id with { Revision = 2 } }, b) { Route = new(Exact: true) };
        check(changedRevision.Run(a, b).Error?.Contains("Exact revision unavailable") == true &&
            changedRevision.Calls.SequenceEqual(["search"]) && !changedRevision.Searches[0].Online,
            "missing exact revision blocks the entire host without a fresh scan or substitute");
        var many = Enumerable.Range(1, 21).Select(n => new Update("item" + n)).ToArray();
        var chunks = new Session(many) { Route = new(Exact: true) };
        check(chunks.Run(many.Reverse().ToArray()).Packages!.Select(p => p.Identity).SequenceEqual(many.Reverse().Select(p => p.Id)) &&
            chunks.Searches is [(false, _), (false, _), (true, _)],
            "offline identity lookups retain package order across search chunks");
        var good = new Session(ssu, a) { Restore = RestorePolicy.Required, CanRestore = true };
        check(good.Run(ssu, a) is { Installed: true, RestorePoint.Created: true } &&
            good.Calls.SequenceEqual(["search", "restore", "download SSU", "install SSU", "search", "install A", "search"]),
            "one verified restore point before download and exclusive installs");
        check(good.Progress.Select(s => JobProgress.Reading(s).Value).Where(v => v != null)
            .SequenceEqual([0, 25, 25, 50, 50, 100]), "exclusive update and cached batch occupy separate progress ranges");
        var strict = new Session(ssu) { Restore = RestorePolicy.Required };
        check(strict.Run(ssu) is { Installed: false, RestorePoint.Created: false, Error: not null } &&
            strict.Calls.SequenceEqual(["search", "restore"]), "required restore blocks an unprotected install");
        var optional = new Session(a) { Restore = RestorePolicy.BestEffort };
        check(optional.Run(a) is { Installed: true, RestorePoint.Created: false } &&
            optional.Progress.Any(s => s.Contains("No new point verified")), "best effort records unavailable and proceeds");
        check(!new Request("search", new(), Restore: RestorePolicy.Required).ValidOperation &&
            !new Request("install-stream", new(), Updates: [a.Id], Restore: (RestorePolicy)77).ValidOperation,
            "scan and unknown policy cannot trigger restore point creation");
        var mixed = new Session(a, ssu, b, other, new Update("unselected", 2));
        var result = mixed.Run(a, b, ssu, other);
        check(result.Packages?.Where(p => p.Installed).Select(p => p.Identity)
            .SequenceEqual([ssu.Id, other.Id, a.Id, b.Id]) == true,
            "WUA package receipts distinguish successful installs from downloads and unselected offers");
        check(result is { Installed: true, Error: null, Updates: [{ Title: "unselected" }] } &&
            mixed.Calls.SequenceEqual(["search", "download SSU", "install SSU", "search", "install exclusive",
                "search", "install A,B", "search"]) && mixed.Progress.Any(x => x.Contains("separately")),
            "isolate each exclusive update, recheck, then batch only approved ordinary updates");

        var blocked = new Update("blocked", EulaAccepted: false);
        var invalid = new Session(other, blocked) { Route = new(AbortInteractive: true) };
        check(invalid.Run(other, blocked).Error?.StartsWith("License not accepted for blocked.") == true &&
            invalid.Calls.SequenceEqual(["search"]), "unaccepted license stops the batch before exclusive installation");
        foreach (bool accepted in new[] { true, false })
        {
            var driver = new Update("Broadcom Inc. - System - 9.8.30.0", EulaAccepted: accepted,
                IsDownloaded: false, CanRequestUserInput: true);
            var session = new Session(driver, a) { Route = new(AbortInteractive: true) };
            var stopped = session.Run(driver);
            check(stopped.Error is { } message && message.Contains(driver.Title) &&
                message.Contains("License not accepted") == !accepted && message.Contains("may prompt") &&
                message.Contains("rescan") && !message.Contains("separately") &&
                session.Calls.SequenceEqual(["search"]), $"single interactive driver reports exact blockers (accepted={accepted})");
            check(session.Run(a).Installed && session.Calls.Contains("install A"),
                "an unselected interactive driver does not block the selected update");
        }
        var manual = new Update("driver", EulaAccepted: false, CanRequestUserInput: true);
        var skip = new Session(blocked, a, manual, b);
        var filtered = skip.Run(b, blocked, manual, a);
        check(filtered is { Installed: true, Error: null, Updates.Length: 2 } &&
            filtered.Packages!.Count(p => p.Skipped) == 2 && !blocked.EulaAccepted && !manual.EulaAccepted &&
            skip.Calls.SequenceEqual(["search", "install B,A", "search"]) &&
            Dashboard.ScanSummary(filtered).Contains("MANUAL 2"), "skip MANUAL, install in queue order and report remaining manual updates");
        var consent = new UpdateRoute(AcceptEula: true);
        var force = new UpdateRoute(ForceInteractive: true);
        var driverPatch = filtered.Updates.Single(p => p.Identity == manual.Id);
        var authorized = force with { AcceptEula = true };
        var noConsent = new Session(manual) { Route = force };
        check(noConsent.Run(manual).OnlyManual && !manual.EulaAccepted && noConsent.Calls.SequenceEqual(["search", "search"]) &&
            driverPatch.Label(force) == "MANUAL" && driverPatch.Label(authorized) == "FORCED",
            "force never grants EULA consent");
        var broadcom = new Update("Broadcom", EulaAccepted: false, IsDownloaded: false, CanRequestUserInput: true);
        var attempt = new Session(a, broadcom, b, ssu) { Route = authorized with { Exact = true } };
        var tried = attempt.Run(a, broadcom, b, ssu);
        check(tried is { Error: null, Installed: true, Packages.Length: 4 } && broadcom.EulaAccepted &&
            attempt.Calls.Where(c => c.StartsWith("install")).SequenceEqual(["install SSU", "install A", "install Broadcom", "install B"]) &&
            attempt.Calls.Contains("download Broadcom") && attempt.Progress.Any(s => s.Contains("FORCE")) &&
            attempt.Searches.SkipLast(1).All(s => !s.Online),
            "force installs an exact Broadcom driver quietly by itself after exclusives, retaining queue order");
        foreach (var code in new[] { unchecked((int)0x80242004), unchecked((int)0x8024200A) })
        foreach (bool throws in new[] { false, true })
        {
            var unsupported = new Session(broadcom, b) { Route = force, InteractiveError = code, ThrowError = throws };
            var attempted = unsupported.Run(broadcom, b);
            var serialized = JsonSerializer.Serialize(new Reply("test", Result: attempted), Wire.Default.Reply);
            var returned = JsonSerializer.Deserialize(serialized, Wire.Default.Reply)!.Result!;
            var revisions = new[] { broadcom.Id, b.Id };
            var log = new HostReport { Name = "test", Before = "-" };
            log.Select(returned.Updates);
            log.Record(revisions, returned);
            check(returned is { Installed: true, Error: null, Packages: [{ Interactive: true, Skipped: true }, { Installed: true }] } &&
                returned.Info?.Route == force && returned.Updates.Single().Label(force) == "INTERACTIVE" &&
                Dashboard.ScanSummary(returned).Contains("INTERACTIVE") &&
                log.Packages.Single().Outcome.Contains($"0x{code:X8}") &&
                unsupported.Progress.Any(p => p.Contains($"0x{code:X8}")) &&
                PlanProgress.Confirmed(revisions, returned).SetEquals([b.Id]),
                $"unsupported silent driver 0x{code:X8} (COM exception={throws}) reports skip, installs next update");
            var tracking = new InstallHistory();
            tracking.Record(revisions, returned);
            var resumed = new InstallHistory(tracking.Snapshot(), interactive: tracking.Interactive);
            var fresh = returned.Updates.Single() with { Interactive = false };
            var newer = fresh with { Identity = broadcom.Id with { Revision = 2 } };
            var scan = resumed.Flag(returned with { Packages = null, Updates = [fresh, newer] }, _ => { });
            check(scan.ReofferedCount == 0 && scan.Updates[0].Interactive && resumed.Snapshot().SequenceEqual([b.Id]) &&
                resumed.FollowUp(scan, _ => { }).Updates.SequenceEqual([newer]),
                "recovery skips the same interactive revision without creating HOLD or blocking a new revision");
        }
        var driver2 = new Update("Second driver", CanRequestUserInput: true);
        var twoDrivers = new Session(broadcom, driver2, a, b) { Route = force };
        var mixedDrivers = twoDrivers.Run(broadcom, driver2, a, b);
        check(mixedDrivers is { Error: null, Installed: true, Packages.Length: 4 } &&
            twoDrivers.Calls.Where(c => c.StartsWith("install")).SequenceEqual(["install Broadcom", "install Second driver", "install A,B"]),
            "two forced drivers install separately and ordinary updates remain batched");
        var onlyForced = new Session(broadcom) { Route = force, InteractiveError = unchecked((int)0x80242004) };
        check(onlyForced.Run(broadcom) is { OnlyManual: true, Installed: false, Error: null, RestartScheduled: false },
            "unsupported silent-only selection cannot authorize a restart");
        var fatal = new Session(broadcom, b) { Route = force, InteractiveError = unchecked((int)0x8024200B) };
        check(fatal.Run(broadcom, b).Error?.Contains("0x8024200B") == true && !fatal.Calls.Contains("install B"),
            "force preserves unrelated Windows Update installation failures");
        var wire = JsonSerializer.Serialize(new Reply("test", Result: filtered), Wire.Default.Reply);
        var receipt = JsonSerializer.Deserialize(wire, Wire.Default.Reply)!.Result!;
        var history = new InstallHistory();
        history.Record([b.Id, blocked.Id, manual.Id, a.Id], receipt);
        var pending = history.Flag(receipt, _ => { });
        check(pending.ReofferedCount == 0 && pending.Updates.All(p => p.Label(new()) == "MANUAL") &&
            pending.Updates.Single(p => p.Identity == blocked.Id).Label(consent) == "EULA" &&
            history.FollowUp(pending, _ => { }).Updates.Length == 0 && history.Snapshot().Length == 2,
            "RDA wire preserves manual flags and skip receipts, no HOLD or repeat pass for skipped updates");
        var request = new Request("install-stream", consent with { AbortInteractive = true }, Updates: [blocked.Id]);
        check(JsonSerializer.Deserialize(JsonSerializer.Serialize(request, Wire.Default.Request), Wire.Default.Request)?.Route == request.Route,
            "RDA request preserves explicit installation policy");
        var only = new Session(manual) { Route = consent, Restore = RestorePolicy.Required };
        check(only.Run(manual) is { OnlyManual: true, Installed: false, RestartScheduled: false } &&
            only.Calls.SequenceEqual(["search", "search"]) && !manual.EulaAccepted,
            "interactive-only selection never accepts a license, restores, installs or reboots");
        var abort = new Session(blocked, manual) { Route = consent with { AbortInteractive = true } };
        check(abort.Run(blocked, manual).Error != null && !blocked.EulaAccepted && abort.Calls.SequenceEqual(["search"]),
            "abort preflights every package before accepting any license");
        var allow = new Session(blocked, manual) { Route = consent };
        check(allow.Run(blocked).Installed && blocked.EulaAccepted && !manual.EulaAccepted &&
            allow.Progress.Any(s => s.Contains("Accepted EULA")), "explicit consent accepts only selected silent updates");
        var pause = new Session(other, a) { NeedsRestart = true };
        check(pause.RunWithRestart(false, a, other) is { Installed: false, RebootRequired: true, RestartScheduled: false,
            Error: { } reason } && reason.Contains("Restart and rescan") &&
            pause.Calls.SequenceEqual(["search", "install exclusive"]), "mid-batch reboot blocks further work and restart authorization");
        var resume = new Session(other, a) { NeedsRestart = true };
        var boundary = resume.Run(a, other);
        check(boundary.SuccessfulPass([a.Id, other.Id]) && boundary.Remaining!.SequenceEqual([a.Id]) &&
            !boundary.Installed && resume.Calls.SequenceEqual(["search", "install exclusive"]),
            "R returns only uninstalled approved revisions at a successful intermediate boundary");
        var failed = new Session(other, a) { Fail = true };
        var failure = failed.Run(other, a);
        check(failure.Packages is [{ Installed: false, Error: { } reasonCode }] && reasonCode.Contains("0x80240016"),
            "failed package receipt preserves HRESULT");
        check(failure.Error?.Contains("0x80240016") == true &&
            failed.Calls.SequenceEqual(["search", "install exclusive"]), "preserve WUA failure and stop on failed exclusive install");
        var changed = new Session(other, a) { AfterInstall = () => a.Id = a.Id with { Revision = 2 } };
        check(changed.Run(other, a).Error?.Contains("revision changed") == true &&
            changed.Calls.SequenceEqual(["search", "install exclusive", "search"]), "never substitute a changed revision");
        var single = new Session(other) { NeedsRestart = true };
        check(single.Run(other) is { Installed: true, RebootRequired: true, Error: null } &&
            single.Calls.SequenceEqual(["search", "install exclusive", "search"]), "final exclusive install allows normal restart handling");
    }
}
