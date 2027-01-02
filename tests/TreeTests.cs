using WuFu;
using WuFu.Native;

internal static class TreeTests
{
    private static DomainComputer Host(string name, string location) =>
        new(Guid.NewGuid(), name, $"{name}.example.test", false, $"CN={name},{location},DC=example,DC=test");

    private static readonly DomainComputer[] Inventory =
    [
        Host("tower01", "OU=London,OU=Workstations") with { AccountFlags = 0x2000 },
        Host("tower02", "OU=London,OU=Workstations"),
        Host("laptop01", "OU=Workstations"),
        Host("app01", "OU=London,OU=Servers") with { AccountFlags = 0x4001000,
            OperatingSystem = "Windows Server 2019 Standard", OperatingSystemVersion = "10.0 (17763)" },
        Host("default01", "CN=Computers"),
        Host("special01", @"OU=North\, East,OU=Servers")
    ];

    public static async Task Run(string inventory, Action<bool, string> check)
    {
        int calls = 0;
        var ad = new AdModule(scope =>
        {
            calls++;
            check(scope.Credential == null && scope.BaseDn == "DC=example,DC=test", "machine domain and current credentials");
            return Inventory;
        }, joinedDomain: () => "example.test");
        var options = await Options.LoadAsync(["--no-config"], default, _ => ad);
        check(calls == 0 && options.Targets.Single().Local, "startup without a domain stays local");
        var first = await ad.DiscoverAsync(default);
        check(first.Length == 7 && calls == 1 && first[0].Local, "manual discovery keeps local target");
        var review = new ReviewSelection(first);
        int Find(string label) => review.Entries.FindIndex(e => e.Label == label);
        int domain = Find("Domain example.test");
        int workstations = Find("OU Workstations");
        check(Find("CN Computers") >= 0 && workstations > domain && Find("OU London") < 0, "domain expanded, containers and OUs folded");
        check(review.DeploymentTargets().Length == 0, "deployment never defaults to all hosts");
        check(review.Toggle(workstations) == workstations, "Space stays on last visible OU");
        Target[] frozen = review.DeploymentTargets();
        check(review.Count == 3 && review.ScanTargets().All(t => t.GroupPath![1] == "OU Workstations") &&
            review.MarkedIn(review.Entries[domain]) == 3, "collapsed parent marks subtree including direct members");
        review.Navigate(workstations, ConsoleKey.RightArrow);
        int london = Find("OU London");
        check(review.Toggle(london) == london + 1, "Space moves down a visible row after OU toggle");
        check(frozen.Length == 3 && review.DeploymentTargets().Single().Name == "laptop01.example.test",
            "deployment snapshots only the marked subtree");
        var mixed = new ReviewSelection([first[0], first[1] with { SkipReason = "disabled" }, first[2]]);
        mixed.Toggle(0);
        check(mixed.DeploymentTargets().Length == 0, "local-only selection cannot deploy");
        mixed.Toggle(1);
        check(mixed.DeploymentTargets().Single() == first[2], "skip disabled and local hosts in mixed deployment");
        check(review.ScanTargets().Single().Name == "laptop01.example.test" &&
            review.MarkedIn(review.Entries[workstations]) == 1, "partial OU after nested deselection");
        review.Navigate(london, ConsoleKey.Enter);
        check(review.Navigate(Find("tower01.example.test"), ConsoleKey.LeftArrow) == london, "left on leaf focuses parent");
        review.Navigate(Find("OU Servers"), ConsoleKey.RightArrow);
        check(Find("OU North, East") >= 0 && review.Entries.Count(e => e.Label == "OU London") == 2,
            "escaped comma and identical OU names in separate branches");
        check(DirectoryPath.ForComputer("x.test", @"CN=A\,B,OU=M\C3\BCnchen,OU=Design\\,DC=x,DC=test")
            .SequenceEqual(["Domain x.test", @"OU Design\", "OU München"]), "UTF-8 escapes and escaped backslashes");
        review.Navigate(domain, ConsoleKey.LeftArrow);
        check(review.Entries.Count == 2 && review.Count == 1, "collapse preserves hidden selection");
        var refreshed = new ReviewSelection(await ad.DiscoverAsync(default), review);
        check(refreshed.Entries.Count == 2 && refreshed.ScanTargets().Single().Name == "laptop01.example.test",
            "repeat lookup preserves fold state and marks without duplicates");

        var host1 = first.Single(t => t.Name == "tower01.example.test");
        var host2 = first.Single(t => t.Name == "tower02.example.test");
        var bulk = new ReviewSelection([first[0], host1 with { Groups = ["HQ", "Lab"] }, host2]);
        var root = bulk.Entries.Single(e => e.Label == "Domain example.test");
        bulk.Navigate(bulk.Entries.IndexOf(root), ConsoleKey.LeftArrow);
        bulk.Toggle(bulk.Entries.FindIndex(e => e.Label == "Lab"));
        check(bulk.ApplySelectionKey(ConsoleKey.Multiply) && bulk.Count == 2 &&
            bulk.ScanTargets().SequenceEqual([first[0], host2]) && bulk.MarkedIn(root) == 1 && root.Collapsed,
            "keypad invert includes hidden hosts and handles shared group memberships once");
        check(bulk.ApplySelectionKey(ConsoleKey.Add) && bulk.Count == 3 && bulk.ScanTargets().Length == 3 &&
            bulk.DeploymentTargets().Length == 2 &&
            bulk.MarkedIn(root) == 2, "keypad plus selects all inventory without changing deployment eligibility");
        check(bulk.ApplySelectionKey(ConsoleKey.Subtract) && bulk.Count == 0 &&
            bulk.DeploymentTargets().Length == 0 && bulk.ScanTargets().Length == 0,
            "keypad minus clears all deployment, assessment and scan targets");
        bool MainKey(char symbol, ConsoleKey key, bool shift = false) =>
            SelectionKeys.Resolve(new(symbol, key, shift, false, false)) is { } mapped && bulk.ApplySelectionKey(mapped);
        check(MainKey('+', ConsoleKey.OemPlus, true) && bulk.Count == 3 && root.Collapsed &&
            MainKey('-', ConsoleKey.OemMinus) && bulk.Count == 0,
            "main plus and minus include collapsed branches without unfolding them");
        bulk.Toggle(bulk.Entries.FindIndex(e => e.Label == "Lab"));
        check(MainKey('*', ConsoleKey.D8, true) && bulk.ScanTargets().SequenceEqual([first[0], host2]) &&
            bulk.MarkedIn(root) == 1, "main asterisk inverts each computer once across shared groups");
        check(!MainKey('8', ConsoleKey.D8) && !MainKey('=', ConsoleKey.OemPlus) &&
            !MainKey('_', ConsoleKey.OemMinus, true) && bulk.Count == 2,
            "plain 8, equals and underscore do not change selection");
        check(SelectionKeys.Resolve(new('+', ConsoleKey.D1, false, true, true)) == ConsoleKey.Add &&
            SelectionKeys.Resolve(new('*', ConsoleKey.OemPlus, true, false, false)) == ConsoleKey.Multiply &&
            SelectionKeys.Resolve(new('s', ConsoleKey.S, false, true, true)) == null,
            "selection follows the typed symbol on alternate layouts and leaves unrelated Ctrl+Alt actions blocked");
        bulk.ApplySelectionKey(ConsoleKey.Add);
        bulk.ApplySelectionKey(ConsoleKey.Multiply);
        check(bulk.ScanTargets().Length == 0 && new ReviewSelection([first[0]], refreshed).ScanTargets().Length == 0,
            "inverting all or losing marked hosts on refresh never widens the target scope");
        var app = first.Single(t => t.Name == "app01.example.test");
        check(first[0].WindowsLabel() == WindowsBuild.Local().Number.ToString() && first[0].AgentLabel() == "local",
            "controller uses local Windows build without claiming an RDA");
        check(app.WindowsLabel() == "10.0.17763 AD" && app.AgentLabel() == "-" &&
            Dashboard.HostDetails(app, null).Contains("Windows Server 2019 Standard"),
            "AD version before assessment includes the directory source");
        check((Inventory[3] with { OperatingSystemVersion = "bad" }).WindowsVersion == null &&
            (Inventory[3] with { OperatingSystem = "Linux" }).WindowsVersion == null,
            "unknown directory build cannot masquerade as Windows");
        var oldAgent = app with { };
        oldAgent.RecordVersions(new("0.1.0.29"));
        check(oldAgent.WindowsLabel() == "10.0.17763 AD" && oldAgent.AgentLabel() == "0.1.0.29",
            "older RDA keeps AD fallback and shows its actual version");
        oldAgent.RecordVersions(new("0.1.0.30", WindowsVersion: "10.0.17763.8123"));
        var beforeRefresh = new ReviewSelection([oldAgent]);
        beforeRefresh.Update(new Row(oldAgent, Done: true));
        var refreshedHost = app with { };
        _ = new ReviewSelection([refreshedHost], beforeRefresh);
        check(refreshedHost.WindowsLabel() == "10.0.17763.8123" && refreshedHost.AgentLabel() == "0.1.0.30",
            "directory refresh retains authenticated Windows and RDA versions for unchanged hosts");
        var changedOs = app with { DirectoryWindows = new Version(10, 0, 20348) };
        _ = new ReviewSelection([changedOs], beforeRefresh);
        check(changedOs.WindowsLabel() == "10.0.20348 AD", "changed AD build invalidates prior Windows observation");
        var columns = new HostColumns(79);
        var versionLine = columns.Host(refreshedHost, Row.Queued(refreshedHost), "   [x] AD DC ", "", "WAIT", "Queued");
        check(versionLine.Contains("2019 17763.8123") && versionLine.Contains("0.1.0.30") &&
            versionLine.IndexOf("Queued") == columns.Header("HOST").IndexOf("STATUS") &&
            new HostColumns(119).Host(refreshedHost, null, "", "", "DONE", "OK").Contains("2019 17763.8123"),
            "compact and wide version columns align without losing patch revision");
        check(WindowsBuild.ShortName(26100, "Windows 10 Pro", "24H2", "Client") == "W11 24H2" &&
            WindowsBuild.ShortName(26100, "Windows Server 2025 Datacenter") == "2025" &&
            WindowsBuild.ShortName(20348, null, null, "Server Core") == "2022" &&
            WindowsBuild.ShortName(17763, "Windows 10 Enterprise") == "W10 1809" &&
            WindowsBuild.ShortName(17763, null) == null, "Windows releases distinguish shared client and server builds");
        var client = app with { };
        client.RecordVersions(new(Build.FileVersion, WindowsVersion: "10.0.26100.12345", WindowsRelease: "W11 24H2"));
        check(columns.Host(client, null, "", "", "", "").Contains("W11 24H2 26100.12345") &&
            client.VersionDetails().Contains("10.0.26100.12345 (W11 24H2)"), "live Windows release overrides AD");
        client.RecordVersions(new("0.1.0.1", WindowsVersion: "10.0.20348.4529", WindowsRelease: "2022\nX"));
        check(client.WindowsLabel(true, true) == "20348.4529", "invalid Windows release and stale AD ignored");
        check(client.Outdated() && app.Outdated("0.1.0.1") && !app.Outdated() && !app.Outdated(Build.FileVersion) &&
            !app.Outdated($"{Build.AgentVersion.ToString(3)}.99999") && !first[0].Outdated("0.1.0.1"),
            "yellow only for outdated remote RDA versions");
        var verified = new ScanResult([], false, Installed: true, RestartVerified: true);
        var rebooted = new Row(app, Dashboard.ScanSummary(verified), Result: verified, Done: true);
        var summary = columns.Host(app, rebooted, "   [x] AD DC ", "", "DONE", rebooted.State);
        check(summary.Length <= 79 && summary.EndsWith("0 pending | reboot OK"),
            "compact status preserves the reboot result beside Windows release and RDA");
        check(host1.IsDc && host1.RoleDetails.Contains("example.test") && !host2.IsDc &&
            app.IsDc && app.RoleDetails.Contains("Read-only"), "writable and read-only DC flags independent of OU");
        var assessment = new ReviewSelection(first);
        assessment.Update(new Row(host1, "Checking Kerberos"));
        assessment.Update(host2, new Assessment(Readiness.Deploy, "Verified absent"));
        assessment.Update(app, new Assessment(Readiness.Scan, "Paired", "0.1.0.12"));
        assessment.Update(first[0], new Assessment(Readiness.Issue, "Failure"));
        check(assessment.Summary() == (3, 1, 1, 0, 0, 1) &&
            assessment.Summary(assessment.Entries[workstations].Members) == (1, 1, 0, 0, 0, 0),
            "roll up readiness under folded OUs without counting pending hosts");
        check(assessment.MarkReady(Readiness.Scan) == 1 && assessment.ScanTargets().Single() == app,
            "select scan-ready hosts only");
        var batch = assessment.ScanTargets();
        check(assessment.MarkReady(Readiness.Deploy) == 1 && assessment.ScanTargets().Single() == host2 &&
            batch.Single() == app, "new selection cannot change a running batch");
        assessment.Update(host2, new Assessment(Readiness.Pair, "Pair first"));
        check(assessment.MarkReady(Readiness.Deploy) == 0 && assessment.ScanTargets().Single() == host2,
            "empty readiness selection cannot widen scope");
        assessment.Update(host1, new Assessment(Readiness.Upgrade, "Update required"));
        check(assessment.MarkReady(Readiness.Deploy) == 1 && assessment.DeploymentTargets().Single() == host1,
            "deployment shortcut includes older agents, excludes pair-only hosts");
        check(assessment.MarkReady(Readiness.Scan) == 1 && assessment.Summary() == (4, 0, 1, 1, 1, 1),
            "upgrade and pairing are distinct from scan readiness");
        check(Dashboard.HostStatus(app, assessment.Status(app)).Text.Contains("Ready to scan") &&
            Dashboard.HostStatus(host1, assessment.Status(host1)).Text == "RDA upgrade required" &&
            Dashboard.HostStatus(host2, assessment.Status(host2)).Text.Contains("Pair"), "typed status labels");
        var refreshedHosts = first.Select(t => t == app ? t with { Credential = "changed" } : t).ToArray();
        var updated = new ReviewSelection(refreshedHosts, assessment);
        check(updated.Status(app) == null && updated.Status(host1)?.ReadyFor == Readiness.Upgrade,
            "refresh retains unchanged statuses and invalidates changed credentials");

        var configured = new AdModule(scope =>
        {
            check(scope.BaseDn.StartsWith("ou=workstations,") && scope.Credential == "example.test", "refresh retains OU boundary and credential");
            return Inventory.Take(3);
        }, joinedDomain: () => throw new Exception("unexpected domain fallback"));
        await Options.LoadAsync(["--config", inventory, "--host", "tower01.example.test"], default, _ => configured);
        check((await configured.DiscoverAsync(default)).Single().Name == "tower01.example.test", "refresh respects --host");
        var unjoined = new AdModule(_ => throw new Exception("should not reach LDAP"), joinedDomain: () => null);
        try { await unjoined.DiscoverAsync(default); throw new Exception("missing domain accepted"); }
        catch (InvalidOperationException ex) { check(ex.Message.Contains("not joined"), "workgroup message before LDAP"); }

        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "[group:Lab]\nhosts=tower01.example.test");
            var staticOnly = new AdModule(_ => Inventory, joinedDomain: () => "example.test");
            var plan = await Options.LoadAsync(["--config", path], default, _ => staticOnly);
            var merged = new ReviewSelection(await staticOnly.DiscoverAsync(default));
            var shared = merged.Entries.Single(e => e.Label == "Lab").Members.Single();
            merged.Update(shared, new Assessment(Readiness.Scan, "Paired"));
            check(merged.Summary().Scan == 1 && merged.Summary(merged.Entries.Single(e => e.Label == "OU Workstations").Members).Scan == 1,
                "overlapping groups share assessment results");
            merged.Toggle(merged.Entries.FindIndex(e => e.Label == "Lab"));
            check(merged.DeploymentTargets().Length == 1 && merged.ScanTargets().Length == 1 &&
                merged.MarkedIn(merged.Entries.Single(e => e.Label == "OU Workstations")) == 1,
                "discovery augments static groups without double counting");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { await staticOnly.DiscoverAsync(cancelled.Token); throw new Exception("cancellation ignored"); }
            catch (OperationCanceledException) { check(plan.Targets.Count == 1, "cancel leaves static inventory intact"); }
        }
        finally { File.Delete(path); }
    }

    // Manual TUI fixture. All operations stay in memory, even the scan action.
    internal sealed class PreviewModule : IUpdateModule, IInventoryDiscovery, IAgentDeployment, IAgentRemoval, IUpdateInstaller
    {
        internal List<string> RemovedAgents { get; } = [];
        internal bool FailRemoval { get; set; }
        public Task<Assessment> UninstallAsync(Target host, Options options, Action<string, string?> report,
            Guid? unusedTicket, CancellationToken ct)
        {
            if (FailRemoval) throw new InvalidOperationException("Simulated cleanup failure");
            lock (RemovedAgents) RemovedAgents.Add(host.Name);
            return Task.FromResult(new Assessment(Readiness.Deploy, "Simulated RDA removed"));
        }
        internal List<RestorePolicy> RestoreRequests { get; } = [];
        internal bool ManualDriver { get; init; }
        internal Func<PatchId[], UpdateRoute, ScanResult>? SimulateInstall { get; set; }
        private readonly AdModule directory = new(_ => Inventory, joinedDomain: () => "example.test");
        private int deployments, scans;
        public string DisplayName => "Test directory";
        public string? DiscoveryLabel => directory.DiscoveryLabel;
        public string Settings(Options options) => $"Deploys {deployments} Scans {scans}";
        public string Describe(Target host) => host.Address;
        public Task<Target[]> DiscoverAsync(CancellationToken ct) => directory.DiscoverAsync(ct);
        public Task LoadInventoryAsync(Options options, IReadOnlyList<InventorySection> sections,
            string[] requested, bool local, CancellationToken ct) =>
            directory.LoadInventoryAsync(options, sections, requested, local, ct);
        public async Task<Assessment> AssessAsync(Target host, Options options, Action<string, string?> report, CancellationToken ct,
            ConfirmHostKey? confirmKey = null)
        {
            report("Checking Kerberos", null);
            await Task.Delay(1300, ct);
            return host.Name.Split('.')[0] switch
            {
                "tower01" => (host.Baseline = new(DateTimeOffset.Now,
                    new(false, "OK (LDAP synchronized, SYSVOL, NETLOGON)", "OK (LDAP SRV and host address)",
                        "dc02 domain partition error 1722, failures 2"), null)).Apply(new(Readiness.Scan, "Verified", Build.FileVersion)),
                "tower02" => throw new IOException("Host unreachable"),
                "app01" => (host.Baseline = new(DateTimeOffset.Now,
                    new(true, "OK", "OK", "OK (2 inbound links)"), null)).Apply(new(Readiness.Pair, "Needs pairing")),
                "special01" => new(Readiness.Upgrade, "Needs upgrade"),
                _ => new(Readiness.Scan, "Verified", "0.1.0.13")
            };
        }
        public async Task<Assessment> DeployAsync(Target host, Options options, Action<string, string?> report, CancellationToken ct)
        {
            if (host.Local || host.SkipReason != null) throw new Exception("Invalid deployment target");
            Interlocked.Increment(ref deployments);
            report("Checking agent", null);
            await Task.Delay(950, ct);
            if (host.Name.StartsWith("tower02")) throw new IOException("Host unreachable");
            return new(Readiness.Scan, "Verified agent", Build.FileVersion);
        }
        private static UpdateInfo Info(UpdateRoute route) => new(route, "Managed (WSUS)", "wsus.invalid:8530",
            "no static proxy", route.Proxy ?? "auto", false);
        public async Task<ScanResult> InstallAsync(Target host, Options options, UpdateRoute route, PatchId[] updates,
            bool restart, Action<string> progress, CancellationToken ct, Guid? operation = null, bool reconnect = false,
            RestorePolicy restore = RestorePolicy.Off)
        {
            lock (RestoreRequests) RestoreRequests.Add(restore);
            if (SimulateInstall != null) return SimulateInstall(updates, route);
            RestoreOutcome? point = restore == RestorePolicy.Off ? null : new(true, "Created #7");
            for (int i = 0; i < updates.Length; i++)
            {
                progress(WindowsUpdate.PackageProgress("Install", updates.Select(_ => "Test package").ToArray(),
                    i, 50, (100 * i + 50) / updates.Length, new WindowsUpdate.WorkRange(0, 1, 1, false)));
                await Task.Delay(650, ct);
                if (restart && updates.Length > 1)
                    return new([], true, Info: Info(route), RestartTicket: Guid.NewGuid(), Remaining: updates[1..], RestorePoint: point);
            }
            Patch[] fresh = options.AutoRescan && updates.All(p => p.Revision < 3)
                ? [new("New test offer", "KB9012", "Important", false, new(Guid.NewGuid(), 3))] : [];
            if (host.Name.StartsWith("default01"))
                fresh = [new("Test reoffered package", "KB9876", "Important", true, updates[0]), .. fresh];
            return new ScanResult(fresh, host.IsDc, Info: Info(route), Installed: true, RestartTicket: restart ? Guid.NewGuid() : null,
                Packages: updates.Select(id => new PackageResult(id, true)).ToArray(),
                RestorePoint: point);
        }
        public async Task<ScanResult> RestartAsync(Target host, Options options, ScanResult installed, bool pendingOnly, bool alwaysRestart,
            UpdateCycle? cycle, InstallHistory history, Action<string> progress, CancellationToken ct, BootMarker? previous = null, Action<BootMarker>? record = null)
        {
            progress("Waiting for simulated restart");
            await Task.Delay(1200, ct);
            if (host.IsDc)
            {
                host.Health = new(false, "OK", "OK", "Waiting for inbound replication");
                progress("AD DC waiting. " + host.Health.Details);
                await Task.Delay(950, ct);
                host.Health = new(true, "OK", "OK", "OK (successful sync since boot)");
                progress(host.Health.Details);
            }
            var pending = installed.Remaining?.Select(id => new Patch("Test cumulative update", "KB5678",
                "Important", true, id)).ToArray() ?? installed.Updates;
            return new(pending, false, Info: installed.Info, Installed: installed.Installed,
                RestartScheduled: host.Local, RestartVerified: !host.Local);
        }
        public async Task<ScanResult?> ScanAsync(Target host, Options options, Action<string, string?> report, CancellationToken ct,
            ConfirmHostKey? confirmKey = null)
        {
            Interlocked.Increment(ref scans);
            host.RecordVersions(host.IsDc
                ? new("0.1.0.16", WindowsVersion: "10.0.17763.8123", WindowsRelease: "2019")
                : new(Build.FileVersion, WindowsVersion: "10.0.26100.12345", WindowsRelease: "W11 24H2"));
            report("Scanning via test RDA", "0.1.0.16");
            await Task.Delay(900, ct);
            return new ScanResult([new("Test security update", "KB1234", "Critical", false, new(Guid.Parse("00000000-0000-0000-0000-000000000123"), 1)),
                new(ManualDriver ? "Test driver" : "Test cumulative update", "KB5678", "Important", true, new(Guid.NewGuid(), 2))
                    { MayPrompt = ManualDriver, NeedsEula = ManualDriver }],
                host.Name.StartsWith("tower02"), Info: Info(options.Route));
        }
        public Task<Assessment?> ShowHostAsync(Target host, Options options, CancellationToken ct, bool remove = false,
            Action<Target, Assessment>? pairingChanged = null)
            => Task.FromResult<Assessment?>(null);
    }

    public static async Task Preview(bool recovery = false, bool concurrent = false, bool reopen = false)
    {
        using var stop = new CancellationTokenSource();
        var options = await Options.LoadAsync(["--no-config", "--review", "--no-state"], stop.Token,
            _ => new PreviewModule { ManualDriver = concurrent });
        var folder = Directory.CreateTempSubdirectory("wu-fu-preview-").FullName;
        async Task RunPreview()
        {
            using var session = new CancellationTokenSource();
            try { await Dashboard.Run(options, session, (_, _) => true, new(Path.Combine(folder, "plans.dat")),
                new(Path.Combine(folder, "holds.dat")), new(Path.Combine(folder, "History"))); }
            catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        }
        try
        {
            if (concurrent)
            {
                options.Targets.Clear();
                foreach (string name in new[] { "red.invalid", "green.invalid", "blue.invalid" })
                    options.Targets.Add(new(name, name, false, []));
                options.Edit("parallel", "2");
                options.SetStateFile(Path.Combine(folder, "preview.state"));
            }
            if (reopen) await RunPreview();
            if (!recovery) { await RunPreview(); return; }
            options.SetStateFile(Path.Combine(folder, "preview.state"));
            var host = options.Targets.Single();
            var scan = await options.Module.ScanAsync(host, options, (_, _) => { }, stop.Token);
            var plan = InstallPlan.Single(new Row(host, Result: scan, Done: true), scan!.Updates, false);
            using (new PlanStore(options.StateFile!, plan, options.Port)) { }
            await RunPreview();
        }
        finally { Directory.Delete(folder, true); }
    }
}
