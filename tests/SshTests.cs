using System.Security;
using System.Security.Cryptography;
using WuFu;
using WuFu.Native;

internal static class SshTests
{
    internal static async Task Run(Action<bool, string> check)
    {
        string path = Path.GetTempFileName();
        Task<Options> Load(params string[] args) => Options.LoadAsync(["--config", path, .. args], default,
            _ => new AdModule(_ => throw new Exception("Unexpected AD query"),
                (_, _) => throw new Exception("Unexpected Windows credential prompt")));
        try
        {
            const string sample = "[host:web]\naddress=192.0.2.6\nmanagement=ssh\ncredential=lab-key\n" +
                "port=2222\nelevation=sudo\nelevation_credential=lab-sudo\nkey_passphrase_credential=lab-pass\n";
            File.WriteAllText(path, sample);
            var options = await Load();
            var host = options.Targets.Single();
            check(await SshMenu.FirewallSource(host.Address, default, ip =>
                ip.ToString() == host.Address ? "192.0.2.34" : null) == "192.0.2.34",
                "new SSH host suggests the controller IP for the destination route");
            check(await SshMenu.FirewallSource(host.Address, default, _ => "127.0.0.1") == null &&
                await SshMenu.FirewallSource(host.Address, default, _ => throw new System.Net.Sockets.SocketException()) == null,
                "no loopback or unreachable route in the firewall prompt");
            var waiting = new Row(host, SshProvider.WaitingForTrust);
            check(JobProgress.Describe(waiting).Label == "WAIT" && !waiting.CanRemove,
                "host key review shows WAIT without exposing an active worker to queue removal");
            var skipped = Row.FromAssessment(host, new(Readiness.Skipped, "SSH key declined."));
            check(!skipped.Failed && JobProgress.Describe(skipped).Label == "SKIP",
                "declining a fingerprint shows SKIP instead of a connection failure");
            check(host.Ssh == new SshSettings(2222, "sudo", "lab-sudo", "lab-pass") && !host.AgentOnly &&
                !host.UsesKerberos && host.CredentialTarget == null && !Remote.CanDeploy(host), "SSH bypasses Kerberos and RDA deployment");
            var review = new ReviewSelection([host]);
            review.Toggle(1);
            var context = CommandContext.DashboardView(options, review, 1, null,
                new(InstallPlan.EmptyDraft(), null), default, [], null, false, null, null, path);
            var actions = new CommanderMenu(options, MenuView.Tree, context: context).Available().Select(i => i.Key).ToHashSet();
            check(actions.IsSupersetOf([ConsoleKey.A, ConsoleKey.C, ConsoleKey.F4, ConsoleKey.S, ConsoleKey.U]) &&
                !actions.Overlaps([ConsoleKey.P, ConsoleKey.B]), "SSH allows explicit uninstall after a failed first deployment");
            var busyContext = CommandContext.DashboardView(options, review, 1, null,
                new(InstallPlan.EmptyDraft(), null), default, [Row.Queued(host)], null, false, null, null, path);
            check(!new CommanderMenu(options, MenuView.Tree, false, busyContext).Available().Any(i => i.Key == ConsoleKey.U) &&
                SshMenu.RemovalBlocked(host with { Credential = null }, new(InstallPlan.EmptyDraft(), null), false) != null &&
                SshMenu.RemovalBlocked(host, new(InstallPlan.EmptyDraft(), null), true) != null,
                "Linux uninstall requires SSH credentials, an idle target and no pending recovery");
            var ready = host with { OfferedKey = new("ssh-ed25519", "SHA256:" + new string('A', 43)),
                Linux = LinuxAssessment.Parse("Linux\nRocky 9.8\n5.14\nx86_64\n80\n0\ndnf\nrocky\n9.8\n-\nsystemd-glibc\n") };
            check(Remote.CanDeploy(ready) && !Remote.CanDeploy(ready with { Linux = ready.Linux with { Systemd = false } }) &&
                !Remote.CanDeploy(ready with { Linux = ready.Linux with { Architecture = "aarch64" } }),
                "P requires an assessed x64 glibc systemd host with root privileges");
            check((await Load("--host", "web", "--deploy")).Mode == Mode.Deploy, "Explicit Linux deployment command");
            check(Remote.CanDeploy(host with { LinuxEnrolled = true, Credential = null, OfferedKey = null }),
                "P is enabled for a paired Linux agent without an SSH credential or host key");
            var manualPin = new string('B', 64);
            check((await Load("--host", "web", "--enroll", manualPin)).Mode == Mode.Enroll &&
                (await Load("--host", "web", "--forget-agent", manualPin)).Mode == Mode.ForgetAgent,
                "CLI accepts targeted manual Linux RDA registration and removal");
            var task = new PendingTask(Dashboard.TreeAction.Assess, host.Name, host.Address, false, host.Ssh, host.Credential);
            check(task.Resolve(options) == host, "queued SSH assessment resolves by endpoint");
            check((task with { Action = Dashboard.TreeAction.Scan }).Resolve(options) == host, "queued SSH scan resolves by endpoint");
            host.OfferedKey = new("ssh-ed25519", "SHA256:" + new string('A', 43));
            await PackageTests(host, options, check);
            var ad = (AdModule)options.Module;
            ad.EditCustom(options, host, false, "lab-new", new(2200, "su", "rootpw"));
            var changed = new CredentialUsage.Index(options);
            check(!changed.For("lab-key").Referenced && !changed.For("lab-sudo").Referenced &&
                !changed.For("lab-pass").Referenced && changed.For("lab-new").Hosts.Keys.SequenceEqual(["web"]) &&
                changed.For("rootpw").Hosts.Count == 1, "unsaved SSH credential change replaces old login, elevation and key references");
            ad.AddCustom(options, "webtwo", "webtwo.example.test", false, new(), "other-key");
            options.SaveSettings();
            var reload = await Load("--assess", "--host", "web");
            var savedUsage = new CredentialUsage.Index(reload);
            check(!savedUsage.For("lab-key").Referenced && savedUsage.For("lab-new").Hosts.Count == 1 &&
                savedUsage.For("other-key").Hosts.ContainsKey("webtwo"), "saved credential usage retains hosts outside the filter");
            ((AdModule)reload.Module).EditCustom(reload, reload.Targets.Single(), true);
            check(!new CredentialUsage.Index(reload).For("lab-new").Referenced, "deleted SSH host no longer counted before saving");
            reload = await Load("--assess", "--host", "web");
            try { task.Resolve(reload); throw new Exception("Stale SSH task accepted"); }
            catch (InvalidDataException) { check(true, "restored SSH assessment refuses changed settings"); }
            check(reload.Targets.Single() is { Ssh: { Port: 2200, Elevation: "su", ElevationCredential: "rootpw", KeyPassphrase: null },
                Credential: "lab-new" } && (await Load()).Targets.Count == 2, "save SSH host and reload optional settings");
            File.WriteAllText(path, sample + "[domain:lab.example.test]\n");
            check((await Load("--host", "192.0.2.6", "--assess")).Targets.Single().Name == "web", "SSH CLI scope bypasses unrelated domains");
            check((await Load("--host", "web", "--scan")) is { Plain: true, StartImmediately: true, Targets: [{ Ssh.Port: 2222 }] },
                "CLI scan of one SSH host bypasses domain discovery");
            foreach (var bad in new[] { "firewall_controller_ip=192.0.2.0/24", "port=0", "port=65536", "elevation=admin", "elevation=none\nelevation_credential=test",
                "key_passphrase_credential=bad/value", "port=22\nport=23" })
            {
                File.WriteAllText(path, "[host:web]\naddress=web.example.test\nmanagement=ssh\n" + bad);
                try { await Load(); throw new Exception("Invalid SSH settings accepted"); }
                catch (ArgumentException) { check(true, "Reject SSH setting " + bad.Split('\n')[0]); }
            }
            var info = LinuxAssessment.Parse("Linux\nDebian GNU/Linux 12 (bookworm)\n6.1\nx86_64\n3661\n1000\n apt-get\ndebian\n12\n12.12\n");
            check(info.Uptime.TotalSeconds == 3661 && info.Packages == "apt-get" && info.Privilege.Contains("1000"),
                "Linux assessment parses uptime, package tools and unprivileged user");
            check(info.ShortName == "Debian 12.12" && info.Details.Contains("Debian GNU/Linux 12 (bookworm)"),
                "Debian point release in tree and full name in details");
            check(LinuxAssessment.ShortDistribution("Ubuntu 26.04 LTS", "ubuntu", "26.04", "trixie/sid") == "Ubuntu 26.04 LTS" &&
                LinuxAssessment.ShortDistribution("Rocky Linux 9.8 (Blue Onyx)", "rocky", "9.8", "-") == "Rocky 9.8",
                "compact Ubuntu LTS and Rocky releases");
            try { LinuxAssessment.Parse("Linux\nbad\u001b\n6.1\nx86_64\n100\n0\ndnf\nrocky\n9.8\n-\n"); throw new Exception("Malformed inventory accepted"); }
            catch (InvalidDataException) { check(true, "reject SSH terminal control characters"); }
        }
        finally { File.Delete(path); }
        await TrustPrompts(check);
        await RepositoryScripts.Run(check);
    }

    private static async Task PackageTests(Target host, Options options, Action<bool, string> check)
    {
        var apt = PackageProviders.Detect("apt-get")!;
        var dnf = PackageProviders.Detect("dnf yum")!;
        var dnf5 = PackageProviders.Detect("dnf dnf5")!;
        check(apt.Name == "APT" && dnf.Name == "DNF" && dnf5.Name == "DNF5" &&
            PackageProviders.Detect("apk yum") == null, "detect package provider and reject unsupported tools");
        const string aptList = "#reboot\nlibc6:amd64\n#offers\nListing...\n" +
            "libc6/stable,stable-security 2:2.41-2 amd64 [upgradable from: 2:2.41-1]\n" +
            "apt/bookworm 2.6.1 amd64 [upgradable from: 2.6.0]\n#end\n";
        const string rpmList = "kernel|x86_64|0:1.0-1\nkernel|x86_64|0:1.1-1\n#offers\n" +
            "kernel|x86_64|1:2.0-1|baseos|123\nkernel|x86_64|1:2.0-1|updates|123\n#end\n";
        var calls = new List<PackageQuery>();
        Task<string> Query(PackageQuery query, CancellationToken token)
        {
            calls.Add(query);
            return Task.FromResult(query switch
            {
                PackageQuery.RefreshApt => "",
                PackageQuery.ListApt => aptList,
                _ => rpmList
            });
        }
        var cached = await apt.Scan(Query, false, _ => { }, default);
        check(calls.SequenceEqual([PackageQuery.ListApt]) && cached.CachedIndex && cached.Summary.Contains("cached"),
            "APT without elevation labels cached metadata and avoids refresh");
        var scan = await apt.Scan(Query, true, _ => { }, default);
        check(calls.TakeLast(2).SequenceEqual([PackageQuery.RefreshApt, PackageQuery.ListApt]) &&
            scan.RebootRequired && scan.Offers.Length == 2 && scan.Offers[1] is { Held: true, Architecture: "amd64",
                Installed: "2:2.41-1", Candidate: "2:2.41-2", Repository: "stable,stable-security" }, "APT holds and candidate details");
        check(AptProvider.Parse("#offers\nListing...\n#end\n", false).Offers.Length == 0, "valid empty APT scan");
        var notices = new List<string>();
        var kept = AptProvider.Parse(aptList.Replace("#end", "#kept libc6 kept\n#kept apt:amd64 Depends: libapt-pkg\n#end"),
            true, notices.Add).WithRoute(new());
        check(kept.KeptBack.SetEquals([kept.Updates[0].Identity!]) && kept.Offers[1].KeptReason == null &&
            kept.Offers[1].Held == true && kept.Offers[0].Details.Contains("Unmet dependency on libapt-pkg") &&
            notices.Single().Contains("KEPT apt:amd64") && kept.Summary.Contains("1 kept back"),
            "cached APT scan distinguishes KEPT from explicit HELD and keeps an actionable reason");
        var ambiguous = AptProvider.Parse("#offers\npkg/stable 2 amd64 [upgradable from: 1]\n" +
            "pkg/stable 2 i386 [upgradable from: 1]\n#kept pkg kept\n#kept pkg:i386 conflict\n#end", false);
        check(ambiguous.KeptBack.Count == 1 && ambiguous.Offers[0].KeptReason == null && ambiguous.Offers[1].KeptReason != null,
            "APT scan does not guess the architecture for ambiguous packages");
        check(new DnfProvider(false).Parse("rpm|x86_64|0:1.0-1\n#offers\n#end\n").Offers.Length == 0, "valid empty DNF scan");
        try
        {
            await apt.Scan((query, _) => query == PackageQuery.RefreshApt ? throw new IOException("refresh") :
                throw new Exception("Stale indexes queried after failed refresh"), true, _ => { }, default);
            throw new Exception("Refresh failure ignored");
        }
        catch (IOException) { check(true, "APT refresh failure stops the scan without reporting cached candidates"); }
        var fallback = new LinuxPolicy(PartialRepositories: true);
        foreach (var provider in new[] { apt, dnf, dnf5 })
        {
            var log = new List<string>();
            Task<string> Partial(PackageQuery q, CancellationToken _) => q switch
            {
                PackageQuery.PartialApt => Task.FromResult(aptList),
                PackageQuery.PartialDnf or PackageQuery.PartialDnf5 => Task.FromResult("#repos=baseos,updates\n" + rpmList),
                PackageQuery.ListApt => throw new Exception("Stale system APT lists used"),
                _ => throw new InvalidOperationException("Repository failed.")
            };
            try
            {
                await PackageProviders.Scan(provider, Partial, true, default, log.Add, default);
                throw new Exception("Strict scan accepted failed repository");
            }
            catch (InvalidOperationException) { check(true, provider.Name + " fails closed by default"); }
            var usable = await PackageProviders.Scan(provider, Partial, true, fallback, log.Add, default);
            var partialRow = new Row(host with { RequiredKey = new("ssh-ed25519", "fixture") }, usable.Summary, Result: usable, Done: true);
            check(usable.PartialRepositories && usable.Warning == null && usable.Offers.Length > 0 &&
                log.Any(l => l.Contains(PackageScan.RepositoryWarning)) && Dashboard.HostStatus(host, partialRow).Color == ConsoleColor.Yellow &&
                UpdateLog.Entry(partialRow, null).Contains(PackageScan.RepositoryWarning) && InstallPlan.Single(partialRow, [usable.Updates[0]], false).Choices.Count == 1,
                provider.Name + " partial coverage warns in the TUI and logs and allows queueing");
            var args = PackageInstall.Command(provider, usable, [usable.Offers[0]], fallback, log.Add);
            check(provider == apt ? args.Contains("--no-remove") :
                args.Contains("--repo=baseos --repo=updates upgrade") && !args.Contains("allowerasing"),
                provider.Name + " fallback keeps removals disabled and restricts DNF sources");
            Task<string> Empty(PackageQuery q, CancellationToken _) =>
                q is PackageQuery.PartialApt or PackageQuery.PartialDnf or PackageQuery.PartialDnf5
                    ? Task.FromResult("") : throw new InvalidOperationException("Failed");
            try
            {
                await PackageProviders.Scan(provider, Empty, true, fallback, log.Add, default);
                throw new Exception("Missing sources reported up to date");
            }
            catch (InvalidDataException) { check(true, provider.Name + " rejects empty repository recovery"); }
        }
        foreach (string ids in new[] { "", "*", "main,,test", "baseos;test", "other --repo=all" })
        {
            try { PackageInstall.ValidateRepos(ids); throw new Exception("Unsafe repository id accepted"); }
            catch (InvalidDataException) { check(true, "Restricted DNF sources reject unsafe or empty IDs"); }
        }
        foreach (var provider in new[] { dnf, dnf5 })
        {
            var result = await provider.Scan(Query, false, _ => { }, default);
            check(calls.Last() == (provider == dnf ? PackageQuery.ListDnf : PackageQuery.ListDnf5) &&
                result.Summary.Contains("reboot unknown") && result.Offers.Single() is { Name: "kernel",
                    Candidate: "1:2.0-1", Installed: "1.0-1, 1.1-1", DownloadBytes: 123, Repository: "baseos,updates" },
                provider.Name + " preserves parallel installs and merges duplicate repositories");
        }
        foreach (var provider in new[] { apt, dnf })
        {
            foreach (var data in new[] { "", "#offers\nbad\n#end", "name|arch|1\n#offers\n", "#offers\nx\u001b\n#end" })
            {
                try
                {
                    await provider.Scan((_, _) => Task.FromResult(data), false, _ => { }, default);
                    throw new Exception("Invalid package response accepted");
                }
                catch (InvalidDataException) { check(true, provider.Name + " rejects damaged or truncated output"); }
            }
        }
        var row = new Row(host, scan.Summary, "SSH", scan, Done: true, ReadyFor: Readiness.Scan);
        var review = new UpdateReview(row);
        check(Dashboard.HostStatus(host, row).Text.Contains("2 pending | APT") &&
            UpdateReview.PackageLine(120, scan.Offers[1]).Contains("HELD libc6"), "Linux review lists held packages and pending count");
        review.Input(ConsoleKey.Spacebar, true);
        review.Input(ConsoleKey.F3, true);
        check(review.HasMarks && review.ShowingInfo && review.CanQueue &&
            review.Input(ConsoleKey.B, true)?.Choices.Single().PendingOnly == true && review.Input(ConsoleKey.F, true) == null,
            "Linux review allows pending restart but no forced installs");
        var exact = review.SelectionForQueue(true)!.AsJob().WithPolicies(options);
        var choice = exact.Choices.Single();
        check(choice.Ids.Length == 1 && choice.Patches.Single().Title.StartsWith("apt ") && choice.Restart &&
            !choice.NeedsScan && choice.Route.Exact, "review queues only marked SSH packages with restart permission");
        var selected = PackageInstall.Resolve(scan, choice.Ids);
        check(apt.InstallCommand(selected).EndsWith(" install apt:amd64=2.6.1") &&
            !apt.InstallCommand(selected).Contains("libc6"), "APT transaction pins package and version and excludes holds");
        var dnfScan = await dnf.Scan(Query, true, _ => { }, default);
        check(dnf.InstallCommand(dnfScan.Offers).EndsWith(" upgrade kernel-1:2.0-1.x86_64") &&
            !dnf.InstallCommand(dnfScan.Offers).Contains("Status-Fd") && !dnf5.InstallCommand(dnfScan.Offers).Contains("Status-Fd") &&
            dnf5.InstallCommand(dnfScan.Offers).Contains("/usr/bin/dnf5 "), "DNF uses exact version and architecture");
        foreach (var invalid in new[] { "-h", "../pkg", "name;echo", "a*b", "bad name", "pkg\nsudo" })
        {
            try { apt.InstallCommand([selected[0] with { Name = invalid }]); throw new Exception("Unsafe package accepted"); }
            catch (InvalidDataException) { check(true, "reject malformed package argument"); }
        }
        foreach (var ids in new[] { new[] { scan.Updates[1].Identity! }, new[] { new PatchId(Guid.NewGuid(), 1) } })
        {
            try { PackageInstall.Resolve(scan, ids); throw new Exception("Held or stale package selected"); }
            catch (InvalidOperationException) { check(true, "stop on held or changed package"); }
        }
        var auto = InstallPlan.Ordered("Linux", [host], options.Route, false);
        var bound = auto.Choices.Single().Row.Host;
        check(auto.Choices.Single().NeedsScan && auto.SelectFresh(0, row with { Host = bound })!.Ids.SequenceEqual(choice.Ids),
            "automatic SSH plan resolves all eligible updates and respects APT holds");
        var saved = NamedPlan.Capture("lab", [host], [choice]);
        var tree = new ReviewSelection([host]);
        tree.Update(row);
        var hold = new PlanQueue(InstallPlan.EmptyDraft(), null);
        hold.Append(review.SelectionForQueue(true)!);
        check(hold.Prepare(tree, [host], all: true).Plan.Choices.Single().Ids.SequenceEqual(choice.Ids),
            "HOLD promotion preserves the exact scan and SSH binding");
        var loaded = InstallPlan.Ordered(saved, [host], options.Route, true);
        check(loaded.Choices.Single().Ids.SequenceEqual(choice.Ids) && loaded.Choices.Single().Row.Host.RequiredKey == host.OfferedKey,
            "named Linux plan preserves exact versions and pinned endpoint");
        var backup = SavedPlan.Capture(exact, options.Port);
        check(backup.Controller == null && backup.Review(options).Choices.Single().Ids.SequenceEqual(choice.Ids),
            "SSH recovery retains selections without an RDA pin");
        try { saved.Resolve([host with { Credential = "other" }]); throw new Exception("Changed SSH credentials accepted"); }
        catch (InvalidDataException) { check(true, "SSH plan rejects changed login reference"); }
        var boot = new BootMarker(Guid.NewGuid().ToString("D"), Guid.Empty);
        var pass = scan.WithRoute(choice.Route) with { Installed = true, InstallBoot = boot,
            Packages = PackageInstall.Verify("APT", "apt|amd64|2.6.1|installed\n#end\n", choice.Ids) };
        var queued = await InstallFlow.Run(choice, null, false, false, _ => Task.FromResult<ScanResult>(pass),
            _ => throw new Exception("Reboot outside serial queue"), _ => { }, _ => { }, default);
        check(queued.Queued, "Linux installation hands off to the shared restart queue");
        var done = await InstallFlow.Run(choice, pass, false, false, _ => throw new Exception("Duplicate install"),
            _ => Task.FromResult<ScanResult>(new PackageScan("APT", false, [], false).WithRoute(choice.Route) with { RestartVerified = true }),
            _ => { }, _ => { }, default);
        check(!done.Queued && done.Result.RestartVerified, "serial Linux restart verifies and rescans");
        review.Input(ConsoleKey.Escape, true);
        check(!review.Closed && !review.ShowingInfo, "Esc returns from Linux package details");
    }

    private static ConsoleKeyInfo Input(ConsoleKey key) => new('\0', key, false, false, false);

    private static async Task TrustPrompts(Action<bool, string> check)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var queue = new SshTrustQueue();
        var pin = new SshPin("ssh-ed25519", "SHA256:" + new string('A', 43));
        Task<bool> Ask(int i, CancellationToken token) => queue.ConfirmAsync($"host{i}", $"192.0.2.{i}:22", pin, token);
        var tasks = new Task<bool>[6];
        tasks[0] = Ask(1, ct);
        var initial = queue.Current!.Value;
        for (int i = 1; i < tasks.Length; i++) tasks[i] = Ask(i + 1, ct);
        var first = queue.Current!.Value;
        check(initial.Total == 1 && first.Total == 6 && initial.Item == first.Item, "late SSH requests update the total without changing focus");
        check(first is { Index: 1, Total: 6 } && first.Item.Message.Contains("host1") &&
            first.Item.Message.Contains("192.0.2.1:22") && first.Item.Message.Contains(pin.Fingerprint),
            "first SSH prompt identifies host, endpoint and key");
        queue.Handle(first, Input(ConsoleKey.Y), false);
        queue.Handle(first, Input(ConsoleKey.Enter), true);
        check(queue.Current == first, "truncated SSH prompt or Enter cannot approve a fingerprint");
        queue.Handle(first, Input(ConsoleKey.Y), true);
        check(await tasks[0] && tasks.Skip(1).All(t => !t.IsCompleted), "only the confirmed SSH worker resumes");
        var second = queue.Current!.Value;
        queue.Handle(first, Input(ConsoleKey.Y), true);
        check(second is { Index: 2, Total: 6 } && second.Item.Message.Contains("host2") && queue.Current == second,
            "a stale SSH answer cannot approve the next host");
        for (int i = 1; i < tasks.Length; i++)
        {
            queue.Handle(queue.Current!.Value, Input(i == 1 ? ConsoleKey.N : ConsoleKey.Escape), true);
            check(!await tasks[i], $"skip SSH host {i + 1} without trusting");
        }
        using var stop = new CancellationTokenSource();
        var cancelled = Ask(7, stop.Token);
        stop.Cancel();
        try { await cancelled; throw new Exception("SSH prompt ignored cancellation"); }
        catch (OperationCanceledException) { check(queue.Current == null, "cancel removes pending SSH prompt"); }

        var options = await Options.LoadAsync(["--no-config", "--local"], ct);
        options.Edit("parallel", "2");
        var pool = new WorkPool(options);
        var waiting = pool.Run(async () => { await Ask(8, ct); }, ct).AsTask();
        await pool.Run(() => ValueTask.CompletedTask, ct);
        check(!waiting.IsCompleted && pool.Free == 1 && !pool.Paused, "another worker runs during host key review");
        queue.Handle(queue.Current!.Value, Input(ConsoleKey.Y), true);
        await waiting;
        var removal = queue.ConfirmRemovals("apt-host", ["a", "b", "c", "d", "e"], true, ct);
        var page = queue.Current!.Value;
        queue.Handle(page, Input(ConsoleKey.Y), true);
        queue.Handle(page, Input(ConsoleKey.PageDown), true);
        queue.Handle(page, Input(ConsoleKey.Y), true);
        check(!removal.IsCompleted && queue.Current!.Value.Page == 1, "APT removal preview requires the last visible page");
        queue.Handle(queue.Current!.Value, Input(ConsoleKey.Y), true);
        check(await removal, "APT removal preview permits explicit approval");
        var blocked = queue.ConfirmRemovals("apt-host", ["a"], false, ct);
        queue.Handle(queue.Current!.Value, Input(ConsoleKey.Y), true);
        queue.Handle(queue.Current!.Value, Input(ConsoleKey.F), false);
        check(!blocked.IsCompleted, "Y or hidden F cannot override disabled APT removal policy");
        queue.Handle(queue.Current!.Value, Input(ConsoleKey.Escape), true);
        check(!await blocked, "APT removal preview cancels without installation");
        var once = queue.ConfirmRemovals("apt-host", ["old-lib"], false, ct);
        queue.Handle(queue.Current!.Value, Input(ConsoleKey.F), true);
        var original = new UpdateRoute();
        var approved = original.ApproveAptRemovals(["old-lib"]);
        check(await once && approved.Linux.AptAllowRemovals && approved.ApprovedRemovals is ["old-lib"] &&
            !original.Linux.AptAllowRemovals && original.ApprovedRemovals == null, "F allows APT removals once without changing policy");
    }

    // Only the optional loopback fixture uses temporary entries in the current user's credential vault.
    internal static async Task Loopback(int port, string fingerprint)
    {
        var folder = Directory.CreateTempSubdirectory("wu-fu-ssh-");
        var store = new SshPinStore(folder.FullName);
        var refs = new List<CredentialInfo>();
        string AddPassword(string user, string value)
        {
            var name = Guid.NewGuid().ToString("N");
            using var password = new SecureString();
            foreach (char c in value) password.AppendChar(c);
            WindowsCredential.Write(name, CredentialKind.SshPassword, user, password, null);
            refs.Add(WindowsCredential.Find(name)!);
            return name;
        }
        try
        {
            var login = AddPassword("lab", "lab-password");
            var root = AddPassword("root", "root-test");
            var host = new Target("fixture", "127.0.0.1", false, [], login) { Ssh = new(port, "sudo") };
            string endpoint = host.Ssh.Endpoint(host);
            async Task Test(Target target, string expected, bool ok = true, ConfirmHostKey? confirm = null)
            {
                var result = await SshProvider.Assess(target, (_, _) => { }, default, store, confirm);
                var readiness = ok ? Readiness.Scan : expected == "declined" ? Readiness.Skipped : Readiness.Issue;
                if (result.ReadyFor != readiness || !result.Message.Contains(expected))
                    throw new Exception($"Expected {expected}, got {result.Message}");
                Console.WriteLine("PASS  " + expected);
            }
            await Test(host, "Untrusted", false);
            var pin = host.OfferedKey!;
            if (pin.Fingerprint != fingerprint) throw new Exception("Wrong server key");
            var wrong = pin with { Fingerprint = "SHA256:" + new string('A', 43) };
            store.Trust(endpoint, wrong);
            await Test(host, "CHANGED", false, (_, _, _, _) => throw new Exception("Prompt for changed key"));
            store.Forget(endpoint, wrong);
            var queue = new SshTrustQueue();
            async Task Decide(Task work, ConsoleKey key)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (queue.Current == null && !work.IsCompleted) await Task.Delay(10, limit.Token);
                var dialog = queue.Current ?? throw new Exception("Missing SSH trust prompt");
                if (!dialog.Item.Message.Contains(fingerprint)) throw new Exception("Wrong fingerprint displayed");
                queue.Handle(dialog, Input(key), true);
                await work;
            }
            await Decide(Test(host, "declined", false, queue.ConfirmAsync), ConsoleKey.N);
            if (store.Read(endpoint) != null) throw new Exception("Declined SSH key saved");
            await Decide(Test(host, "Root via sudo", true, queue.ConfirmAsync), ConsoleKey.Y);
            if (store.Read(endpoint) != pin) throw new Exception("Approved SSH key not saved");
            using (var method = new Renci.SshNet.PasswordAuthenticationMethod("lab", "lab-password"))
            using (var client = SshTransport.Client(host, method, pin))
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                await client.ConnectAsync(timeout.Token);
                byte[] data = Enumerable.Range(0, 262144).Select(i => (byte)i).ToArray();
                var script = LinuxDeployment.Script(Convert.ToHexString(SHA256.HashData(data)), data.Length,
                    new string('A', 64), 54322, 24);
                var enrolled = await LinuxDeployment.Transfer(client, new MemoryStream(data), script,
                    "sudo", "lab-password", (_, _) => { }, timeout.Token);
                if (enrolled != new string('B', 64)) throw new Exception("Unexpected deployment reply");
                Console.WriteLine("PASS  SSH Linux RDA binary transfer and fingerprint response");
                var removal = new LinuxRemoval(new string('A', 64), enrolled);
                await removal.Execute(client, "sudo", "lab-password", timeout.Token);
                try
                {
                    await (removal with { Owner = new string('C', 64) }).Execute(client, "sudo", "lab-password", timeout.Token);
                    throw new Exception("Uninstall accepted a different controller");
                }
                catch (InvalidOperationException ex) when (ex.Message.StartsWith("Controller fingerprint mismatch"))
                { Console.WriteLine("PASS  SSH Linux RDA removal checks ownership and requires explicit success"); }
                var events = new List<string>();
                string Setup(string source) => LinuxDeployment.Script(Convert.ToHexString(SHA256.HashData(data)), data.Length,
                    new string('A', 64), 54322, 24, source);
                var filtered = await LinuxDeployment.Transfer(client, new MemoryStream(data), Setup("192.0.2.10"),
                    "sudo", "lab-password", (message, _) => events.Add(message), timeout.Token);
                if (filtered != enrolled || !events.Any(line => line.Contains("IP filter active")))
                    throw new Exception("Missing source filter confirmation");
                Console.WriteLine("PASS  SSH enrollment accepts the pinned response with an agent-side IPv4 filter");
                try
                {
                    await LinuxDeployment.Transfer(client, new MemoryStream(data), Setup("192.0.2.11"),
                        "sudo", "lab-password", (_, _) => { }, timeout.Token);
                    throw new Exception("Missing firewall failure");
                }
                catch (InvalidOperationException ex) when (ex.Message.StartsWith("Firewall rule failed") &&
                    !ex.Message.Contains("private-output"))
                { Console.WriteLine("PASS  SSH enrollment returns the specific firewall error without remote stderr"); }
            }
            await Test(host with { Ssh = new(port, "su", root) }, "Root via su");
            await Test(host with { Ssh = new(port, "su", login) }, "su failed", false);
            await Test(host with { Ssh = new(port) }, "unprivileged");
            async Task Scan(Target target, string provider, bool cached)
            {
                var result = await SshProvider.Scan(target, (_, _) => { }, default, store, queue.ConfirmAsync);
                if (result is not PackageScan packages || packages.Provider != provider || packages.CachedIndex != cached ||
                    (provider == "APT" ? packages.Health is not { Problem: null } : packages.Health != null) ||
                    packages.Offers.Single().Name != (provider == "APT" ? "curl" : "openssl"))
                    throw new Exception("Unexpected package scan result");
                if (provider == "APT" && (packages.KeptBack.Count != 1 || !packages.Offers.Single().Details.Contains("remove obsolete-lib:amd64")))
                    throw new Exception("Missing kept-back reason during SSH scan");
                Console.WriteLine($"PASS  {provider} scan with {target.Ssh!.Elevation}, cached={cached}");
            }
            store.Forget(endpoint, pin);
            await Decide(Scan(host, "APT", false), ConsoleKey.Y);
            await Scan(host with { Ssh = new(port, "su", root) }, "APT", false);
            await Scan(host with { Ssh = new(port) }, "APT", true);
            var keyName = Guid.NewGuid().ToString("N");
            string file = Path.Combine(folder.FullName, "key");
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            File.WriteAllText(file, key.ExportECPrivateKeyPem());
            WindowsCredential.ImportPrivateKey(keyName, "key-user", file, null);
            refs.Add(WindowsCredential.Find(keyName)!);
            File.Delete(file);
            await Test(host with { Credential = keyName }, "Root via sudo");
            await Scan(host with { Credential = keyName }, "DNF", false);
            async Task Transaction(Target target, string provider, bool reboot)
            {
                target = target with { RequiredKey = pin };
                var offers = (PackageScan)(await SshProvider.Scan(target, (_, _) => { }, default, store))!;
                PatchId[] ids = [offers.Updates.Single().Identity!];
                if (provider == "APT")
                {
                    var opts = await Options.LoadAsync(["--no-config", "--local"], default);
                    var preview = await SshProvider.Preview(target, opts, default, ids, _ => { }, default, store);
                    if (preview is not ["obsolete-lib:amd64"]) throw new Exception("Wrong SSH simulation result");
                    Console.WriteLine("PASS  SSH APT removal preview with exact version and no installation");
                }
                var events = new List<(string Message, long At)>();
                var result = await SshProvider.Install(target, new(), ids, s => events.Add((s, Environment.TickCount64)),
                    default, false, store);
                string first = provider == "APT" ? "Install Unpacking curl" : "Install 1/2 Upgrading openssl";
                string last = provider == "APT" ? "Install Configuring curl" : "Install 2/2 Cleanup openssl";
                var start = events.Single(e => e.Message.StartsWith(first));
                var end = events.Single(e => e.Message.StartsWith(last));
                if (end.At - start.At < 150 || events.Exists(e => e.Message.Contains("private-output")) ||
                    !events[^1].Message.EndsWith("overall 100%"))
                    throw new Exception($"Missing live {provider} progress or unfiltered output");
                Console.WriteLine($"PASS  {provider} progress arrives during installation, including the final buffered line");
                if (!result.SuccessfulPass(ids) || result.RebootRequired != reboot || result.Updates.Length != 0)
                    throw new Exception($"Unverified {provider} install");
                var recovered = await SshProvider.Install(target, new(), ids, _ => { }, default, true, store);
                if (!recovered.SuccessfulPass(ids)) throw new Exception("Recovery did not verify installed versions");
                if (reboot)
                {
                    await Test(target, "DPKG + INITRD", false);
                    var broken = await SshProvider.Scan(target, (_, _) => { }, default, store);
                    if (broken is not PackageScan { Offers.Length: 0, Health.Pending: true, Warning: { } warning } ||
                        !warning.Contains("initramfs-tools") || !warning.Contains("initrd.img-6.1.0-61"))
                        throw new Exception("SSH scan hid a broken installation");
                    Console.WriteLine("PASS  SSH assessment and empty package scan flag pre-existing dpkg and initrd issues");
                    BootMarker? boot = null;
                    try
                    {
                        await SshProvider.Restart(target, new(1, 1, 1), result, false, true,
                            _ => { }, default, null, b => boot = b, _ => { }, store);
                        throw new Exception("Unsafe SSH reboot was allowed");
                    }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("initrd.img-6.1.0-61") && boot == null) { }
                    var health = await SshProvider.CheckApt(target, AptAction.Check, _ => { }, default, store);
                    var repair = new List<string>();
                    if (!health.Pending || !(await SshProvider.CheckApt(target, AptAction.Configure, repair.Add, default, store)).CanRepairInitrd ||
                        (await SshProvider.CheckApt(target, AptAction.RepairInitrd, repair.Add, default, store)).Problem != null ||
                        !repair.Any(s => s.Contains("Generating /boot/initrd.img-6.1.0-61")) ||
                        !repair.Any(s => s.Contains("Updating GRUB")))
                        throw new Exception("SSH package recovery failed");
                    Console.WriteLine("PASS  SSH blocked unsafe restart, configured dpkg, repaired initrd separately and rechecked");
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    var verified = await SshProvider.Restart(target, new(1, 1, 1), result, false, false,
                        _ => { }, limit.Token, null, b => boot = b, _ => { }, store);
                    if (!verified.RestartVerified || verified.RebootRequired || boot != result.InstallBoot)
                        throw new Exception("Restart verification failed");
                }
                Console.WriteLine($"PASS  {provider} exact installation, recovery and restart={reboot}");
            }
            await Transaction(host, "APT", true);
            await Transaction(host with { Credential = keyName }, "DNF", false);
            string encrypted = Guid.NewGuid().ToString("N");
            File.WriteAllText(file, key.ExportEncryptedPkcs8PrivateKeyPem("test-phrase",
                new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10000)));
            WindowsCredential.ImportPrivateKey(encrypted, "key-user", file, null);
            refs.Add(WindowsCredential.Find(encrypted)!);
            File.Delete(file);
            var phrase = AddPassword("key-user", "test-phrase");
            await Test(host with { Credential = encrypted, Ssh = new(port, "none", KeyPassphrase: phrase) }, "unprivileged");
            await Test(host with { Credential = encrypted, Ssh = new(port, "none", KeyPassphrase: root) }, "Cannot load SSH key", false);
            var generator = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");
            if (File.Exists(generator))
            {
                using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(generator)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    ArgumentList = { "-q", "-t", "ed25519", "-N", "test-phrase", "-f", file }
                })!;
                await child.WaitForExitAsync();
                if (child.ExitCode != 0) throw new Exception("Test key generation failed");
                var ed = Guid.NewGuid().ToString("N");
                WindowsCredential.ImportPrivateKey(ed, "key-user", file, null);
                refs.Add(WindowsCredential.Find(ed)!);
                await Test(host with { Credential = ed, Ssh = new(port, "none", KeyPassphrase: phrase) }, "unprivileged");
            }
            await Test(host with { Credential = root }, "authentication failed", false);
            store.Forget(endpoint, pin);
        }
        finally
        {
            foreach (var entry in refs) WindowsCredential.Delete(entry);
            folder.Delete(true);
        }
    }
}
