using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using WuFu;
using WuFu.Native;
using WuFu.Linux;

internal static class LinuxRdaTests
{
    private sealed class Packages : ILinuxPackages
    {
        public Guid Boot { get; set; } = Guid.NewGuid();
        internal int Calls;
        internal LinuxPolicy LastPolicy;
        internal int Restarts;
        internal AptHealth Health = new(false, null);
        internal TaskCompletionSource Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<LinuxAssessment> Inventory(CancellationToken ct) => Task.FromResult(
            LinuxAssessment.Parse("Linux\nDebian GNU/Linux 12\n6.1\nx86_64\n30\n0\napt-get\ndebian\n12\n12.12\nsystemd-glibc\n"));
        public async Task<LinuxResult> Run(PatchId[]? selection, Action<string> progress, Action<string> diagnostic, CancellationToken ct,
            LinuxPolicy policy = default, bool preview = false, string[]? approved = null)
        {
            LastPolicy = policy;
            if (preview) return new("APT", [], false, true, Removals: ["obsolete-lib"]);
            if (policy.PartialRepositories) diagnostic("Repository warning | mirror.invalid - Repository DNS lookup failed.");
            if (selection == null) return new("APT", [new("example", "amd64", "1", "2", "main", KeptReason: "Unmet dependency on systemd.")], true, true,
                PartialRepositories: policy.PartialRepositories, Health: Health);
            Interlocked.Increment(ref Calls);
            progress("Install test | phase 50% | overall 75%");
            await Completed.Task.WaitAsync(ct);
            return new("APT", [], true, true, selection.Select(p => new PackageResult(p, true)).ToArray());
        }
        public Task Restart(CancellationToken ct) { Restarts++; return Task.CompletedTask; }
        public Task<AptHealth> CheckApt(AptAction action, Action<string> diagnostic, CancellationToken ct) =>
            Task.FromResult(Health);
    }

    private static async Task AptRecovery(Action<bool, string> check)
    {
        int installs = 0, repairs = 0, restarts = 0, imageRepairs = 0;
        const string pending = "#audit\n#pending initramfs-tools\n#missing 6.1.0-61-amd64\n#broken\n#end";
        string state = pending;
        var log = new List<string>();
        var packages = new LinuxPackages((path, args, output, error, ct) =>
        {
            if (path == "/usr/bin/apt-get" && args.Contains("--simulate")) return Task.FromResult(0);
            string script = args[1];
            if (script == LinuxCommands.Inventory.Replace("\r", ""))
                output("Linux\nDebian GNU/Linux 12\n6.1\nx86_64\n30\n0\napt-get\ndebian\n12\n12.8\nsystemd-glibc");
            else if (script == LinuxCommands.Apt.Replace("\r", ""))
                output(installs == 0 ? "#offers\nlinux-image-amd64/stable 2 amd64 [upgradable from: 1]\n#end" : "#offers\n#end");
            else if (script == LinuxCommands.AptInstall)
            {
                installs++;
                check(args.Contains("APT::Status-Fd=3") && script.Contains("3>&2") && args[^1] == "linux-image-amd64:amd64=2",
                    "APT uses an independent status descriptor and exact version");
                error("pmerror:linux-image-6.1.0-61-amd64:91.9:installed linux-image-6.1.0-61-amd64 package post-installation script subprocess returned error exit status 1");
                error("run-parts: /etc/kernel/postinst.d/initramfs-tools exited with return code 1");
                error("private-output token=secret");
            }
            else if (script == LinuxCommands.DpkgInventory.Replace("\r", "")) output("linux-image-amd64|amd64|2|installed\n#end");
            else if (script == AptHealth.Probe) output(state);
            else if (script == LinuxCommands.Configure)
            {
                repairs++;
                state = "#end";
                output("update-initramfs: Generating /boot/initrd.img-6.1.0-61-amd64");
            }
            else if (script == InitrdRepair.Script)
            {
                imageRepairs++;
                state = imageRepairs == 1 ? "#grub\n#end" : "#end";
                if (imageRepairs == 1) { error("wu-fu-initrd: grub"); return Task.FromResult(1); }
            }
            else if (script == "/usr/sbin/shutdown -r +1") restarts++;
            else if (script != LinuxCommands.RefreshWithDiagnostics) throw new Exception("Unexpected recovery command");
            return Task.FromResult(0);
        });
        var scanned = await packages.Run(null, log.Add, log.Add, default);
        check(scanned.Health is { Pending: true, Flag: "DPKG + INITRD" } && scanned.Offers.Length == 1 &&
            log.Any(s => s.Contains("DPKG + INITRD") && s.Contains("6.1.0-61")) && installs == 0 && repairs == 0,
            "RDA scan logs a pre-existing dpkg and initrd fault while preserving available updates");
        var result = await packages.Run([LinuxPackage.Id("APT", "linux-image-amd64", "amd64", "2")],
            log.Add, log.Add, default);
        check(result.Packages is [{ Installed: true }] && result.Error?.Contains("initrd.img-6.1.0-61") == true &&
            log.Any(s => s.Contains("post-installation script exited 1")) && log.Any(s => s.Contains("initramfs-tools exited")) &&
            !log.Any(s => s.Contains("private-output")), "APT audit blocks a verified selection with a failed kernel dependency and logs safe details");
        foreach (var problem in new[] { "#broken\n#end", "#missing 6.1\n#end", "#audit\n#end", "#pending dbus\n#end", "truncated" })
        {
            state = problem;
            var empty = await packages.Run(null, log.Add, log.Add, default);
            check(empty.Health?.Problem != null && empty.Offers.Length == 0 && log.Contains(empty.Health.Report),
                $"RDA flags {empty.Health?.Flag} even when the update list is empty");
            try { await packages.Restart(default); throw new Exception("Unsafe reboot allowed"); }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) { }
        }
        state = pending;
        check((await packages.CheckApt(AptAction.Check, log.Add, default)).Pending && restarts == 0 && repairs == 0,
            "RDA blocks unsafe restarts and check alone makes no changes");
        check((await packages.CheckApt(AptAction.Configure, log.Add, default)).Problem == null && repairs == 1 && installs == 1,
            "dpkg recovery configures once and verifies without replaying APT");
        try { await packages.CheckApt(AptAction.Configure, log.Add, default); throw new Exception("Unneeded recovery ran"); }
        catch (InvalidOperationException) { }
        foreach (var blocked in new[] { pending, "#audit\n#broken /initrd.img\n#end", "#end" })
        {
            state = blocked;
            try { await packages.CheckApt(AptAction.RepairInitrd, log.Add, default); throw new Exception("Unsafe recovery ran"); }
            catch (InvalidOperationException) { }
        }
        state = "#missing 6.1.0-61-amd64\n#broken /boot/initrd.img\n#end";
        check((await packages.CheckApt(AptAction.Check, log.Add, default)).CanRepairInitrd && imageRepairs == 0,
            "RDA allows separate initrd repair only when dpkg is clean and boot files need attention");
        try { await packages.CheckApt(AptAction.RepairInitrd, log.Add, default); throw new Exception("Failed GRUB ignored"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("GRUB refresh pending")) { }
        try { await packages.Restart(default); throw new Exception("GRUB failure allowed reboot"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("GRUB refresh pending")) { }
        check((await packages.CheckApt(AptAction.RepairInitrd, log.Add, default)).Problem == null && imageRepairs == 2 &&
            repairs == 1 && restarts == 0 && log.Any(s => s.Contains("GRUB refresh failed")),
            "RDA retries GRUB and rechecks boot health without configuring dpkg or rebooting");
        await packages.Restart(default);
        check((await packages.Run(null, log.Add, log.Add, default)).Health is { Problem: null },
            "Clean rescan clears previous dpkg and initrd issues");
        check(restarts == 1 && repairs == 1, "RDA rechecks safety and only permits a restart after recovery");
        check(!new LinuxRequest("apt-repair-initrd", Always: true).Valid && !new LinuxRequest("apt-repair-initrd", Updates: []).Valid &&
            !new LinuxRequest("apt-configure", Always: true).Valid && !new LinuxRequest("apt-check", Guid.NewGuid()).Valid,
            "APT maintenance accepts no caller-supplied arguments");
    }

    private static async Task FailedApt(Action<bool, string> check)
    {
        var names = Enumerable.Range(1, 11).Select(i => $"fixture{i}").ToArray();
        int attempts = 0;
        var packages = new LinuxPackages((path, args, output, error, ct) =>
        {
            if (path == "/usr/bin/apt-get" && args.Contains("--simulate")) return Task.FromResult(0);
            if (path == "/bin/sh" && args[1] == LinuxCommands.AptInstall)
            {
                attempts++;
                error("E: Could not get lock /var/lib/dpkg/lock-frontend. It is held by process 4321");
                return Task.FromResult(100);
            }
            string script = args[1];
            if (script == LinuxCommands.Inventory.Replace("\r", ""))
                output("Linux\nDebian GNU/Linux 12\n6.1\nx86_64\n30\n0\napt-get\ndebian\n12\n12.12\nsystemd-glibc");
            else if (script == LinuxCommands.Apt.Replace("\r", ""))
            {
                output("#offers");
                foreach (var name in names) output($"{name}/stable 2 amd64 [upgradable from: 1]");
                output("#end");
            }
            else if (script == AptHealth.Probe) output("#end");
            else if (script == LinuxCommands.DpkgInventory.Replace("\r", ""))
            {
                foreach (var name in names) output($"{name}|amd64|1|installed");
                output("#end");
            }
            else if (script != LinuxCommands.RefreshWithDiagnostics) throw new Exception("Unexpected package command");
            return Task.FromResult(0);
        });
        var local = new List<string>();
        var progress = new List<string>();
        var result = await packages.Run(names.Select(n => LinuxPackage.Id("APT", n, "amd64", "2")).ToArray(),
            progress.Add, local.Add, default);
        check(attempts == 1 && result.Error!.StartsWith("APT exited 100. Verified 0/11 versions. Package database locked.") &&
            !result.Error.Contains("4321") && !progress.Any(l => l.Contains("4321")) && local.Any(l => l.Contains("process 4321")) &&
            local.Count(l => l.StartsWith("NOT verified")) == 11 && local.Contains("APT exited 100"),
            "APT exit 100 verifies all eleven versions once and keeps the original manager diagnostic on the RDA");
    }

    private static async Task PartialInstall(Action<bool, string> check)
    {
        foreach (bool remove in new[] { false, true })
        {
            int installs = 0;
            var notes = new List<string>();
            var service = new LinuxPackages((path, args, output, error, ct) =>
            {
                var script = args[1];
                if (script == LinuxCommands.Inventory.Replace("\r", ""))
                    output("Linux\nDebian GNU/Linux 12\n6.1\nx86_64\n30\n0\napt-get\ndebian\n12\n12.12\nsystemd-glibc");
                else if (script == LinuxCommands.RefreshWithDiagnostics)
                {
                    error("E: Failed to fetch https://bad.invalid 404 Not Found");
                    return Task.FromResult(100);
                }
                else if (script == LinuxCommands.PartialApt.Replace("\r", ""))
                    output(installs == 0 ? "#offers\nexample/stable 2 amd64 [upgradable from: 1]\n#end" : "#offers\n#end");
                else if (script == LinuxCommands.PartialAptInstall)
                {
                    if (args.Contains("--simulate"))
                    {
                        output("Remv legacy-driver:amd64 [1.0]");
                        output("Inst example [1] (2 stable)");
                        return Task.FromResult(0);
                    }
                    installs++;
                    check(path == "/bin/sh" && args.Contains("APT::Status-Fd=3") && script.Contains("3>&2") &&
                        args.Contains("--no-remove") != remove && args.Contains("--only-upgrade") &&
                        args[^1] == "example:amd64=2" && !args.Any(a => a.StartsWith("--allow-")) &&
                        !script.Contains("example:amd64") && script.Contains("Dir::State::lists="),
                        "partial APT install uses isolated indexes and explicit removal consent " + remove);
                }
                else if (script == AptHealth.Probe) output("#end");
                else if (script == LinuxCommands.DpkgInventory.Replace("\r", "")) output("example|amd64|2|installed\n#end");
                else throw new Exception("Unexpected command in partial installation");
                return Task.FromResult(0);
            });
            PatchId[] selected = [LinuxPackage.Id("APT", "example", "amd64", "2")];
            var simulation = await service.Run(selected, notes.Add, notes.Add, default, new(false, true), preview: true);
            check(installs == 0 && simulation.Removals is ["legacy-driver:amd64"], "partial APT removal preview never installs");
            try
            {
                await service.Run(selected, notes.Add, notes.Add, default, new(true, true), approved: ["some-other-package"]);
                throw new Exception("Removal change accepted");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("removal list changed"))
            { check(installs == 0, "changed APT removal preview aborts before installation"); }
            var result = await service.Run(selected,
                notes.Add, notes.Add, default, new(remove, true));
            check(installs == 1 && result is { Error: null, PartialRepositories: true, Packages: [{ Installed: true }] } &&
                notes.Any(l => l.Contains("WARNING: partial")) && notes.Any(l => l.Contains("removals allowed")) == remove,
                "partial APT install verifies versions and logs the policies without replay");
        }
    }

    private static async Task KeptBack(Action<bool, string> check)
    {
        var offers = new[] { "libpam-systemd", "curl", "openssl", "libc6" }
            .Select(name => new LinuxPackage(name, "amd64", "1", "2", "buster")).ToArray();
        var host = new Target("buster", "192.0.2.11", false, []) { Ssh = new() };
        var scan = new PackageScan("APT", false, offers, false).WithRoute(new());
        var choice = new InstallChoice(new(host, Result: scan), scan.Updates, true, Cycle: new(1, 3));
        foreach (bool all in new[] { true, false })
        {
            int installs = 0;
            var log = new List<string>();
            var agent = new LinuxPackages((path, args, output, error, ct) =>
            {
                if (path == "/usr/bin/apt-get" && args[0] == "--simulate")
                {
                    if (args[^1] == "upgrade")
                    {
                        if (!args.Contains("--no-remove") || !args.Contains("--with-new-pkgs")) throw new Exception("Unsafe fallback");
                        if (all) output("0 upgraded, 0 newly installed, 0 to remove and 1 not upgraded.");
                        else
                        {
                            output("Inst unrelated [1] (2 Debian [amd64])");
                            output("Inst libpam-systemd [1] (3 Debian [amd64])");
                            output("Inst libpam-systemd:i386 [1] (2 Debian [i386])");
                            foreach (var p in offers.Skip(1)) output($"Inst {p.Name} [1] (2 Debian [amd64])");
                        }
                    }
                    else if (args.Contains("libpam-systemd:amd64=2"))
                    {
                        error("E: Unable to correct problems, you have held broken packages.");
                        return Task.FromResult(100);
                    }
                    else foreach (var p in offers.Skip(1)) output($"Inst {p.Name} [1] (2 Debian [amd64])");
                }
                else if (args[1] == AptHealth.Probe) output("#end");
                else if (path == "/bin/sh" && args[1] == LinuxCommands.AptInstall)
                {
                    installs++;
                    check(args.Contains("--no-remove") && args.TakeLast(3).SequenceEqual(
                        new[] { "curl:amd64=2", "openssl:amd64=2", "libc6:amd64=2" }) &&
                        args[^4] == "install", "kept-back fallback only installs selected exact versions without removals");
                }
                else if (args[1] == LinuxCommands.Inventory.Replace("\r", ""))
                    output("Linux\nDebian GNU/Linux 10\n4.19\nx86_64\n30\n0\napt-get\ndebian\n10\n10.13\nsystemd-glibc");
                else if (args[1] == LinuxCommands.Apt.Replace("\r", ""))
                {
                    output("#offers");
                    foreach (var p in offers.Take(installs > 0 ? 1 : 4)) output($"{p.Name}/buster 2 amd64 [upgradable from: 1]");
                    output("#end");
                }
                else if (args[1] == LinuxCommands.DpkgInventory.Replace("\r", ""))
                {
                    foreach (var p in offers.Skip(1)) output($"{p.Name}|amd64|2|installed");
                    output("#end");
                }
                else if (args[1] != LinuxCommands.RefreshWithDiagnostics) throw new Exception("Unexpected fallback command");
                return Task.FromResult(0);
            });
            var preview = await agent.Run(choice.Ids, log.Add, log.Add, default, preview: true);
            check(installs == 0 && preview.Removals is [] && log.Any(s => s.Contains("APT kept back libpam-systemd")),
                "Debian kept-back preview logs the exact package without running install");
            var result = await agent.Run(choice.Ids, log.Add, log.Add, default, new(true));
            check(result.Error == null && installs == (all ? 0 : 1) && result.Packages![0].Skipped &&
                result.Packages!.Select(p => p.Identity).SequenceEqual(choice.Ids) &&
                result.Packages.Count(AptPreview.Deferred) == (all ? 4 : 1), "kept-back receipts retain selection order and verified subset");
            var pass = (new PackageScan("APT", false, result.Offers, !all)
            {
                Installed = AptPreview.Completed(result.Packages), Packages = result.Packages,
                InstallBoot = new(Guid.NewGuid().ToString("D"), Guid.Empty)
            }).WithRoute(choice.Route);
            var report = new HostReport { Name = host.Name, Before = "Debian" };
            report.Select(choice.Patches);
            report.Record(choice.Ids, pass);
            check(report.Packages.First().Outcome.StartsWith("Skipped (APT kept back") &&
                PlanProgress.Confirmed(choice.Ids, pass).Count == (all ? 0 : 3),
                "kept-back packages are skipped in history and retained in saved plans");
            var queued = await InstallFlow.Run(choice, null, true, false, _ => Task.FromResult<ScanResult>(pass),
                _ => throw new Exception("Unexpected reboot"), _ => throw new Exception("Unexpected retry"), log.Add, default);
            check(queued.Queued == !all && pass.OnlyManual == all && pass.Summary.Contains("kept back"),
                "fully kept-back batch avoids a reboot even with always restart enabled");
            if (!all)
            {
                var done = await InstallFlow.Run(choice, pass, false, false, _ => throw new Exception("Unexpected retry"),
                    _ => Task.FromResult<ScanResult>(new PackageScan("APT", false, result.Offers, false)
                        .WithRoute(choice.Route) with { RestartVerified = true }),
                    _ => throw new Exception("Unexpected next pass"), log.Add, default);
                check(done.Result is PackageScan { KeptBack.Count: 1, RestartVerified: true } && !done.Queued,
                    "kept-back version stays deferred after serial reboot and rescan");
            }
        }
    }

    private static async Task FailedRefresh(Action<bool, string> check)
    {
        var records = new List<string>();
        var service = new LinuxPackages((path, args, output, error, ct) =>
        {
            if (args[1] == LinuxCommands.Inventory.Replace("\r", ""))
            {
                output("Linux\nDebian GNU/Linux 12\n6.1\nx86_64\n30\n0\napt-get\ndebian\n12\n12.12\nsystemd-glibc");
                return Task.FromResult(0);
            }
            if (args[1] == AptHealth.Probe) { output("#end"); return Task.FromResult(0); }
            if (args[1] != LinuxCommands.RefreshWithDiagnostics) throw new Exception("Scan continued after refresh failure");
            output("Hit:1 https://notlogged.invalid stable InRelease");
            output("Err:2 https://user:private@mirror.invalid:8443/debian bookworm InRelease");
            error("E: The repository 'https://mirror.invalid:8443/debian bookworm InRelease' is not signed.");
            output("  401  Unauthorized [IP: 192.0.2.9 8443]");
            error("E: Failed to fetch https://mirror.invalid:8443/debian/dists/bookworm/InRelease?token=private#hidden  401 Unauthorized");
            return Task.FromResult(100);
        });
        try { await service.Run(null, _ => { }, records.Add, default); throw new Exception("APT refresh failure ignored"); }
        catch (InvalidOperationException ex)
        {
            check(ex.Message == "APT index refresh failed (exit 100). Repository authentication failed (HTTP 401)." &&
                records.Any(l => l.Contains("Err:2 https://mirror.invalid:8443/debian bookworm InRelease")) &&
                records.Any(l => l.Contains("401  Unauthorized [IP: 192.0.2.9 8443]")) &&
                records.Any(l => l.Contains("debian/dists/bookworm/InRelease  401 Unauthorized")) &&
                records.All(l => !l.Contains("private") && !l.Contains("user:") && !l.Contains("hidden") && !l.Contains("notlogged")),
                "APT refresh captures both streams, keeps mirror/suite and reports HTTP status without URL credentials");
        }
        foreach (var (message, detail, hint) in new[]
        {
            ("W: GPG error: http://deb.invalid/debian stable InRelease: NO_PUBKEY 1234567890ABCDEF", "NO_PUBKEY 1234567890ABCDEF", "Missing repository signing key"),
            ("E: The repository 'https://deb.invalid/debian oldstable Release' does not have a Release file.", "oldstable Release", "Missing repository Release file"),
            ("E: Failed to fetch https://deb.invalid/private/debian  Temporary failure resolving 'deb.invalid'", "deb.invalid", "DNS lookup failed"),
            ("E: Failed to fetch http://user:private@deb.invalid 407 Proxy Authentication Required", "407 Proxy Authentication Required", "HTTP 407"),
            ("E: Failed to fetch https://deb.invalid/debian?auth=private  Certificate verification failed: issuer unknown", "issuer unknown", "TLS certificate check failed"),
            ("W: GPG error: http://deb.invalid The following signatures were invalid: EXPKEYSIG AABBCCDD user@private.invalid", "EXPKEYSIG AABBCCDD", "signing key expired"),
            ("Error: Failed to download metadata for repo 'apps': https://deb.invalid/private/repodata/repomd.xml 403 Forbidden", "repo 'apps'", "HTTP 403")
        })
        {
            records.Clear();
            var diagnostics = new PackageDiagnostics(records.Add);
            diagnostics.Read(message);
            check(records.Single().Contains(detail) && !records[0].Contains("private") && diagnostics.Hint.Contains(hint),
                $"Linux package diagnostics retain {detail} and classify {hint}");
        }
        records.Clear();
        var safe = new PackageDiagnostics(records.Add);
        foreach (string value in new[] { "Authorization: Basic private", "password private", "Bearer private",
            "proxy-authorization: private", "api_key=private", "access_token=private", "https://private@/bad", "user:private@proxy.invalid" })
            safe.Read("E: Repository unavailable. " + value);
        check(records.Count == 8 && records.All(l => l.Contains("Repository unavailable.") && !l.Contains("private")),
            "auth headers, token fields and malformed credentials are removed without hiding the failure");
    }

    internal static async Task Run(X509Certificate2 certificate, X509Certificate2 owner, Action<bool, string> check)
    {
        TestSetup(check);
        await AptRecovery(check);
        await FailedApt(check);
        await FailedRefresh(check);
        await PartialInstall(check);
        await KeptBack(check);
        var warnings = new RepositoryWarnings();
        var apt = new PackageDiagnostics(null, true, warnings.Record);
        apt.Read("E: Failed to fetch https://user:private@mirror.invalid/debian/dists/stable/InRelease?token=hidden  403 Forbidden");
        var rpm = new PackageDiagnostics(null, false, warnings.Record);
        rpm.Read("Errors during downloading metadata for repository 'appstream':");
        rpm.Read("  - Curl error (6): Couldn't resolve host name for https://repo.invalid/private");
        rpm.Read("Error: Failed to download metadata for repo 'appstream': Cannot download repomd.xml");
        rpm.Read("Errors during downloading metadata for repository 'baseos':");
        rpm.Read("  - Status code: 404 for https://secret.invalid/rpm?token=private");
        var reasons = warnings.Snapshot();
        check(reasons.Length == 3 && reasons.Any(s => s.Contains("mirror.invalid/debian/dists/stable") && s.Contains("HTTP 403")) &&
            reasons.Any(s => s.Contains("appstream") && s.Contains("DNS")) &&
            reasons.Any(s => s.Contains("baseos") && s.Contains("HTTP 404")) &&
            reasons.All(s => !s.Contains("private") && !s.Contains("hidden") && !s.Contains("user:")),
            "APT and DNF repository warnings keep individual reasons and redact credentials and paths");
        var temp = Directory.CreateTempSubdirectory("wu-fu-linux-");
        var logs = new List<string>();
        var diagnostic = new PackageDiagnostics(logs.Add);
        diagnostic.Read("arbitrary script output private");
        diagnostic.Read("E: Could not get lock /var/lib/dpkg/lock-frontend. It is held by process 1234");
        diagnostic.Read("E: Failed to fetch https://user:private@example.invalid/file");
        diagnostic.Read("W: Authorization: Bearer private");
        check(diagnostic.Hint.StartsWith("Package database locked.") && logs[0].Contains("process 1234") &&
            !diagnostic.Hint.Contains("process 1234") && logs.All(line => !line.Contains("private")),
            "Linux package errors keep details local and omit script output and credentials");
        var deps = new PackageDiagnostics(logs.Add);
        deps.Read("E: Packages need to be removed but remove is disabled.");
        check(deps.Hint.StartsWith("Upgrade requires package removal."), "APT removal refusal is explained without weakening package policy");
        var path = Path.Combine(temp.FullName, "rda.log");
        using (var large = File.Create(path)) large.SetLength(AgentLog.Limit);
        new AgentLog(temp.FullName).Write("test\r\nrecord");
        check(File.Exists(path + ".1") && File.ReadAllLines(path) is [var safe] && safe.EndsWith("test  record"),
            "RDA log rolls at its size limit and replaces control characters");
        new AgentLog(path).Write("Unwritable log cannot fail an operation");
        var log = new AgentLog(temp.FullName);
        using (var large = File.OpenWrite(path + ".1")) large.SetLength(AgentLog.MaxSnapshot + 1);
        try { await log.Read(true, default); throw new Exception("Oversized log accepted"); }
        catch (InvalidDataException) { check(true, "RDA rejects oversized snapshots before loading the file"); }
        using (var large = File.OpenWrite(path + ".1")) large.SetLength(AgentLog.Limit);
        var display = AgentLogView.Decode("abcdefgh\r\nE: failed\u001b\u202e"u8.ToArray());
        var layout = AgentLogView.Layout(display, 4);
        check(display == "abcdefgh\nE: failed  " && layout.Count == 5 && layout[1] == (4, 4, false) &&
            layout.Skip(2).All(r => r.Error), "RDA viewer strips terminal controls and wraps highlighted errors");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = limit.Token;
        var packages = new Packages();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var worker = new LinuxWorker(temp.FullName, packages);
        var identity = LinuxIdentity.Enroll(Protocol.Pin(owner), port, 1);
        var restricted = identity with { SourceFilter = "192.0.2.10" };
        restricted.Save(temp.FullName);
        var loaded = LinuxIdentity.Read(temp.FullName)!;
        check(loaded.Allows(new IPEndPoint(IPAddress.Parse("192.0.2.10"), 49001)) &&
            !loaded.Allows(new IPEndPoint(IPAddress.Parse("192.0.2.11"), 49001)) &&
            !loaded.Allows(null), "Linux RDA source filter persists and admits only the controller IPv4");
        identity.Save(temp.FullName);
        using var keys = new LinuxKeys(temp.FullName, identity);
        using var initial = LinuxIdentity.Load(identity.Pfx);
        var server = new LinuxServer(keys, worker).Listen(listener, ct);
        var host = new Target("fixture", "127.0.0.1", false, []) { Ssh = new() };
        var client = new LinuxClient(host, port, Protocol.Pin(initial), owner);
        try
        {
            var hello = await client.Call(new("hello"), ct);
            check(hello.InitrdRepair && LinuxClient.NeedsAudit(hello) && (await client.CheckApt(AptAction.Check, ct)).Problem == null,
                "Pinned Linux RDA advertises APT safety and serves dpkg health");
            try { LinuxClient.NeedsAudit(hello with { AptSafety = false }); throw new Exception("Legacy APT agent allowed"); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Press P")) { }
            check((await client.Call(new(AgentLog.Previous), ct)).Log?.Length == AgentLog.Limit &&
                !new LinuxRequest(AgentLog.Current, Always: true).Valid && !new LinuxRequest("read-log/identity.json").Valid,
                "Linux RDA serves a full rotated log over pinned TLS and accepts only fixed log actions");
            check(await client.EnsureCurrent(hello, false, (_, _) => throw new Exception("Unneeded upgrade"), ct) == hello,
                "Current Linux agent skips transfer");
            try
            {
                await client.EnsureCurrent(hello with { Version = "0.2.7.109" }, false,
                    (_, _) => throw new Exception("Unexpected transfer"), ct);
                throw new Exception("Unexpected in-place upgrade of a library-path installation");
            }
            catch (InvalidOperationException ex) when (ex.Message == LinuxClient.Redeploy)
            { check(true, "Old Linux installation directs the operator to U then P before transfer"); }
            foreach (bool disabled in new[] { true, false })
            {
                try
                {
                    await client.EnsureCurrent(hello with { Version = "0.2.7.0", Busy = !disabled }, disabled,
                        (_, _) => throw new Exception("Blocked transfer"), ct);
                    throw new Exception("Unexpected upgrade");
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains(disabled ? "disabled" : "busy"))
                { check(true, disabled ? "Linux auto_upgrade=no blocks upgrade" : "Linux busy agent defers upgrade"); }
            }
            check(hello.Inventory is { ShortName: "Debian 12.12", Deployable: true } &&
                host.AgentLabel() == Build.FileVersion, "Linux RDA mutual TLS, inventory and version");
            try
            {
                await new LinuxClient(host, port, new string('0', 64), owner).Call(new("hello"), ct);
                throw new Exception("Invalid server accepted");
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            { check(true, "Linux RDA rejects a changed server key"); }

            try
            {
                await new LinuxClient(host, port, Protocol.Pin(initial), certificate).Call(new("hello"), ct);
                throw new Exception("Wrong controller accepted");
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            { check(true, "Linux RDA rejects a different controller"); }

            check(hello.PeerExpiryUtc == initial.NotAfter.ToUniversalTime(),
                "Linux RDA renewal uses expiry from the authenticated peer certificate");
            var scan = await client.Call(new("scan"), ct);
            check(scan.Result?.Offers.Single().KeptReason == "Unmet dependency on systemd.",
                "Linux RDA scan carries the kept-back reason over mutual TLS");
            check(scan.Result is { Offers.Length: 1, Reboot: true }, "Linux RDA scan returns pending package and reboot");
            packages.Health = AptHealth.Parse("#audit\n#pending initramfs-tools\n#missing 6.1.0-61-amd64\n#end");
            var assessment = await client.CheckApt(AptAction.Check, ct);
            var unhealthy = LinuxClient.ConvertResult(await client.Call(new("scan"), ct), new());
            var issueRow = new Row(host, unhealthy.Summary + " | " + unhealthy.Warning, Result: unhealthy, Done: true,
                Failed: unhealthy.Warning != null);
            var selection = new ReviewSelection([host]);
            selection.Update(issueRow);
            var (label, color) = Dashboard.HostStatus(host, issueRow);
            check(assessment == packages.Health && unhealthy.Health == assessment &&
                color == ConsoleColor.Red && label.StartsWith("DPKG + INITRD | 1 pending") &&
                selection.Summary().Issues == 1 && Dashboard.HostDetails(host, issueRow).Contains("initramfs-tools") &&
                UpdateLog.Entry(issueRow, null).Contains("/boot/initrd.img-6.1.0-61-amd64") &&
                !new UpdateReview(issueRow).CanQueue,
                "RDA assessment and scan carry APT faults over TLS to the tree, issue count, F3, review and logs");
            packages.Health = new(false, null);
            check(LinuxClient.ConvertResult(await client.Call(new("scan"), ct), new()).Warning == null,
                "Healthy Linux RDA scan clears APT warning");
            PatchId[] ids = [LinuxPackage.Id("APT", "example", "amd64", "2")];
            var op = Guid.NewGuid();
            var policy = new LinuxPolicy(true, true);
            var limited = await client.Call(new("scan", Policy: policy with { AptAllowRemovals = false }), ct);
            check(limited.Result?.PartialRepositories == true && !new LinuxRequest("hello", Policy: policy).Valid &&
                !new LinuxRequest("scan", Policy: policy).Valid, "RDA reports incomplete coverage and refuses removal policy on non-install calls");
            var job = new LinuxRequest("install", op, ids, Policy: policy);
            check(limited.RepositoryIssues is [{ } issue] && issue.Contains("DNS lookup") &&
                Dashboard.HostDetails(host, null).Contains("mirror.invalid"), "RDA repository warning survives TLS into host details");
            var preview = await client.Call(new("preview", Updates: ids), ct);
            check(preview.Result?.Removals is ["obsolete-lib"] && packages.Calls == 0 &&
                !new LinuxRequest("preview").Valid && !(job with { ApprovedRemovals = ["-invalid"] }).Valid,
                "Linux RDA removal preview over TLS leaves no installation receipt");
            check(!new LinuxRequest("shell").Valid && !new LinuxRequest("result").Valid &&
                !(job with { Updates = [ids[0], ids[0]] }).Valid, "Linux RDA accepts only fixed, valid operations");
            check((await client.Call(job, ct)).Busy, "Linux RDA starts a detached operation");
            var live = await client.Call(new(AgentLog.Current), ct);
            check(live.Log != null && AgentLogView.Decode(live.Log).Contains("test  record") &&
                !packages.Completed.Task.IsCompleted, "Linux log is readable while the installer is busy");
            check((await worker.Handle(job with { Operation = Guid.NewGuid() }, ct)).Error != null &&
                (await worker.Handle(job with { Updates = [new(Guid.NewGuid(), 1)] }, ct)).Error != null,
                "Linux RDA excludes concurrent installs and rejects mismatched receipts");
            try
            {
                await client.Call(new("prepare-rotation", Pin: Protocol.Pin(certificate)), ct);
                throw new Exception("Allowed rotation during installation");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("busy"))
            { check(true, "Linux RDA blocks rotation while installing"); }
            var recovery = new LinuxWorker(temp.FullName, packages);
            check((await recovery.Handle(job, ct)).Error?.Contains("Interrupted") == true,
                "Linux RDA service recovery never replays an unfinished install");
            var events = new List<string>();
            var result = await client.Install(new(), ids, op, true, new(), line =>
            {
                events.Add(line);
                if (line.Contains("75%")) packages.Completed.TrySetResult();
            }, ct);
            check(packages.LastPolicy == policy, "RDA install carries both confirmed Linux settings across reconnect");
            check(result.Installed && packages.Calls == 1 && events.Any(l => l.Contains("75%")) &&
                result.InstallBoot?.Time == packages.Boot.ToString("D"), "Linux RDA reconnect follows the same transaction and progress");
            string entry = UpdateLog.Entry(new Row(host, "Done") { InstallOperation = op }, null);
            var records = File.ReadAllLines(path).Where(line => line.Contains($"op={op:D}")).ToArray();
            check(AgentLogView.Decode((await client.Call(new(AgentLog.Current), ct)).Log!).Contains($"op={op:D} | Install complete"),
                "RDA log refresh includes the detached installation outcome");
            check(entry.Contains("Linux RDA (mTLS)") && entry.Contains($"127.0.0.1:{port}") && entry.Contains($"op={op:D}") &&
                !entry.Contains("SSH") && records.Any(line => line.Contains("75%")) &&
                records.Count(line => line.Contains("Starting install")) == 1 && records.Last().Contains("Install complete"),
                "Linux RDA detached progress and controller entries share the operation ID and real transport");
            check(UpdateLog.Entry(new Row(host with { LinuxRdaPort = 0 }, "Direct"), null).Contains("| SSH | Direct | 127.0.0.1:22"),
                "direct SSH logs the SSH transport and configured endpoint");
            check((await recovery.Handle(job, ct)).Result?.Packages is [{ Installed: true }] && packages.Calls == 1,
                "Linux RDA finished receipt survives service restart and deduplicates repeat submission");
            check((await recovery.Handle(job with { Action = "result", Operation = Guid.NewGuid(), Policy = default }, ct)).Error != null,
                "Linux RDA missing receipt never submits work");
            check((await worker.Handle(new("restart", Boot: Guid.NewGuid()), ct)).Error != null && packages.Restarts == 0,
                "Linux RDA rejects an outdated boot marker");
            BootMarker? previous = null;
            var after = await client.Restart(new(1,1,1), result, false, false, line =>
            {
                if (line.Contains("Waiting")) packages.Boot = Guid.NewGuid();
            }, ct, null, marker => previous = marker, _ => { });
            check(previous == result.InstallBoot && after.RestartVerified && packages.Restarts == 1,
                "Linux RDA verifies a new boot and rescans");
            var options = new Options();
            options.Edit("port", port.ToString());
            options.Edit("certificate_lifetime_months", "36");
            var pair = new LinuxPairing(null, Protocol.Pin(initial));
            var endpoint = LinuxPairing.Key(host);
            pair.Save(temp.FullName, endpoint);
            var unconfirmed = pair with { Pending = Protocol.Pin(certificate) };
            check((await LinuxCertificates.Verify(host, port, owner, unconfirmed, ct)).Agent == pair.Agent,
                "Linux renewal recovers a lost proposal before activation");
            await LinuxCertificates.Renew(temp.FullName, host, options, owner, _ => { }, ct);
            var renewed = LinuxPairing.Read(temp.FullName, endpoint)!;
            check(renewed.Agent != pair.Agent && renewed.Pending == null && renewed.Binding == pair.Agent,
                "Linux RDA renewal commits a new pin and keeps the original queue binding");
            using var renewedCert = LinuxIdentity.Load(LinuxIdentity.Read(temp.FullName)!.Pfx);
            check(Protocol.Pin(renewedCert) == renewed.Agent && renewedCert.NotAfter > DateTime.Now.AddMonths(35) &&
                (await LinuxCertificates.Verify(host, port, owner, pair with { Pending = renewed.Agent }, ct)) == renewed,
                "Linux renewal survives restart and lost activation receipt with configured lifetime");
            using var next = Identity.CreateStored();
            string? final = null;
            try
            {
                var oldClient = new LinuxClient(host, port, renewed.Agent, owner);
                await oldClient.Call(new("prepare-rotation", Pin: Protocol.Pin(next)), ct);
                try
                {
                    await new LinuxClient(host, port, renewed.Agent, next).Call(new("scan"), ct);
                    throw new Exception("Proposed controller was allowed to scan");
                }
                catch (Exception ex) when (ex is IOException or AuthenticationException)
                { check(true, "Pending Linux controller may only activate"); }
                var target = new ControllerRotation.Endpoint(endpoint, host.Address, renewed.Agent, true);
                await ControllerRotation.Switch(target, port, owner, next, ct);
                check(LinuxIdentity.Read(temp.FullName) is { PendingOwner: null } saved && saved.Owner == Protocol.Pin(next),
                    "Linux controller rotation verifies new key and persists it");
                try
                {
                    await oldClient.Call(new("hello"), ct);
                    throw new Exception("Previous controller still accepted");
                }
                catch (Exception ex) when (ex is AuthenticationException or IOException)
                { check(true, "Linux RDA rejects previous owner after rotation"); }
                // Simulate an offline Linux agent at automatic renewal, then move
                // the controller before contacting it again.
                string root = temp.FullName;
                File.WriteAllText(Path.Combine(root, "controller.sha256"), Protocol.Pin(next));
                options.SetStateFile(Path.Combine(root, "jobs.state"));
                options.Targets.Add(host);
                final = await ControllerRotation.Run(root, options, _ => Task.FromResult(true), _ => { }, ct,
                    new HashSet<string>());
                var journal = ControllerRotation.Pending(root);
                check(journal?.Targets is [{ Linux: true }] && journal.Waiting(endpoint),
                    "Gradual rotation retains an offline Linux endpoint");
                string moved = Directory.CreateDirectory(Path.Combine(root, "moved")).FullName;
                using var replacement = Identity.Open(final!);
                using var backup = ControllerArchive.Capture(replacement, [], journal, LinuxPairing.List(root));
                backup.Restore(moved);
                await ControllerRotation.OnContact(moved, host, port, ct);
                check(ControllerRotation.Pending(moved) == null && LinuxIdentity.Read(root)?.Owner == final &&
                    LinuxPairing.Read(moved, endpoint) == renewed, "Restored controller completes Linux handoff on contact");
            }
            finally
            {
                using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                if (final != null)
                {
                    using var replacement = Identity.Open(final);
                    store.Remove(replacement);
                    ControllerArchive.DeleteImportedKey(replacement);
                }
                store.Remove(next);
                ControllerArchive.DeleteImportedKey(next);
            }
            string script = LinuxDeployment.Script(new string('F',64), 100, Protocol.Pin(owner), 54322, 24);
            check(LinuxSetup.DirectoryPath == "/usr/local/bin/wu-fu" &&
                LinuxUpgrade.Stage == LinuxSetup.DirectoryPath + "/.upgrade" &&
                LinuxService.Service.Contains("ExecStart=/usr/local/bin/wu-fu/wu-fu-rda-linux-x64 --serve") &&
                script.Contains("dir=" + LinuxSetup.DirectoryPath + "\n") && script.Contains("exe=" + LinuxService.Executable + "\n") &&
                script.Contains("restorecon \"$exe\"") && !script.Contains("/usr/local/lib/"),
                "Linux setup, SSH, systemd and upgrade staging share a private executable directory");
            check(script.Contains("systemctl enable wu-fu-rda.service") &&
                script.IndexOf("sha256sum -c") < script.IndexOf("--enroll") && !script.Contains('\r'),
                "systemd deployment verifies the exact payload before enrollment");
            check(LinuxDeployment.Script(new string('F',64), 100, Protocol.Pin(owner), 54322, 24, "192.0.2.10")
                .Contains("54322 24 192.0.2.10"), "SSH deployment passes the optional firewall scope to the installer");
        }
        finally
        {
            packages.Completed.TrySetResult();
            limit.Cancel();
            try { await server; } catch (OperationCanceledException) { }
            temp.Delete(true);
        }
    }
    internal static async Task RejectUpgrades(X509Certificate2 owner, string[] trusted, ReleaseProof windows,
        ReleaseProof unified, byte[] payload, Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wu-fu-linux-proof-");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var identity = LinuxIdentity.Enroll(Protocol.Pin(owner), port, 12);
        using var cert = LinuxIdentity.Load(identity.Pfx);
        using var keys = new LinuxKeys(temp.FullName, identity);
        var client = new LinuxClient(new Target("linux", "127.0.0.1", false, []) { Ssh = new() },
            port, Protocol.Pin(cert), owner);
        int launches = 0;
        string stage = Path.Combine(temp.FullName, "stage");
        var receiver = new LinuxUpgrade(new Version(0, 0, 0, 0), trusted, stage, _ => launches++);
        var worker = new LinuxWorker(temp.FullName, new Packages(), receiver);
        var service = new LinuxServer(keys, worker).Listen(listener, ct);
        var request = new LinuxRequest("upgrade-rda", Proof: unified, Length: payload.Length);
        try
        {
            check(request.Valid && !(request with { Length = ReleaseProof.MaximumSize + 1 }).Valid &&
                !(request with { Pin = identity.Owner }).Valid && !(request with { Action = "scan" }).Valid,
                "Linux upgrade rejects oversized and mixed requests");
            foreach (var proof in new[] { windows, unified with { Signature = new byte[64] }, unified })
            {
                var corrupted = payload.ToArray();
                corrupted[^1] ^= 1;
                using var input = new MemoryStream(corrupted);
                try
                {
                    await client.Call(request with { Proof = proof }, ct, input);
                    throw new Exception("Invalid Linux payload accepted");
                }
                catch (InvalidOperationException)
                {
                    check(input.Position == (proof == unified ? payload.Length : 0) && launches == 0 &&
                        !Directory.Exists(stage), "Linux RDA rejects Windows-only proof, invalid signer or altered bytes");
                }
            }
            using var interrupted = new MemoryStream();
            try
            {
                await receiver.Receive(interrupted, request, new(Build.FileVersion, Guid.NewGuid()), ct);
                throw new Exception("Truncated Linux RDA accepted");
            }
            catch (EndOfStreamException) { check(!Directory.Exists(stage), "Incomplete Linux upload removes staging files"); }
            var same = new LinuxUpgrade(Build.AgentVersion, trusted, stage, _ => launches++);
            try
            {
                await same.Receive(interrupted, request, new(Build.FileVersion, Guid.NewGuid()), ct);
                throw new Exception("Same version accepted");
            }
            catch (InvalidDataException) { check(launches == 0, "Linux RDA rejects signed version replay"); }
        }
        finally
        {
            limit.Cancel();
            try { await service; } catch (OperationCanceledException) { }
            temp.Delete(true);
        }
    }

    internal static async Task UpgradePackage(X509Certificate2 owner, Action<bool, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("wu-fu-linux-package-");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var first = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var ct = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var identity = LinuxIdentity.Enroll(Protocol.Pin(owner), port, 12);
        identity.Save(temp.FullName);
        using var cert = LinuxIdentity.Load(identity.Pfx);
        using var keys = new LinuxKeys(temp.FullName, identity);
        var host = new Target("linux", "127.0.0.1", false, []) { Ssh = new(), LinuxEnrolled = true };
        var client = new LinuxClient(host, port, Protocol.Pin(cert), owner);
        var current = Build.AgentVersion;
        var old = new Version(current.Major, current.Minor, current.Build, current.Revision - 1);
        string stage = Path.Combine(temp.FullName, "stage");
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new LinuxUpgrade(old, ReleaseProof.TrustedKeys, stage, path =>
        {
            using var stream = File.OpenRead(path);
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
            result.SetResult(ReleaseProof.Read(stage).Verify().LinuxHash == hash);
            first.Cancel();
        });
        var packages = new Packages();
        var service = new LinuxServer(keys, new LinuxWorker(temp.FullName, packages, receiver)).Listen(listener, first.Token);
        try
        {
            var status = await client.Call(new("hello"), ct);
            check(status.Version == old.ToString(), "Linux upgrade starts with earlier build over pinned TLS");
            var upgrade = client.EnsureCurrent(status, false, (line, _) => Console.WriteLine(line), ct);
            var completed = await Task.WhenAny(result.Task, upgrade);
            if (completed == upgrade) await upgrade;
            check(await result.Task.WaitAsync(ct), "Signed Linux ELF and proof verified independently before handoff");
            try { await service; } catch (OperationCanceledException) { }
            service = new LinuxServer(keys, new LinuxWorker(temp.FullName, packages)).Listen(listener, ct);
            var updated = await upgrade;
            check(updated.Version == Build.FileVersion && updated.Boot == status.Boot && !Directory.Exists(stage),
                "Linux RDA upgrade verifies the exact version on pinned reconnect without SSH or reboot");
        }
        finally
        {
            limit.Cancel();
            try { await service; } catch (OperationCanceledException) { }
            temp.Delete(true);
        }
    }

    private static void TestSetup(Action<bool, string> check)
    {
        string[] install = ["--install", "--controller-pin", new string('A', 64), "--controller-ip", "192.0.2.1"];
        var input = LinuxInstall.Parse(install);
        check(input is { Port: 54322, Months: 24, Firewall: "auto" } &&
            LinuxFirewall.Plan(input with { Firewall = "none" }, (_, _) => throw new Exception()) == null,
            "Manual Linux setup defaults and unmanaged firewall");
        foreach (var invalid in new[] { "0.0.0.0", "127.0.0.1", "192.0.2.0/24", "192.0.2.1;invalid", "192.0.2.001" })
        {
            try { LinuxInstall.Parse([.. install[..^1], invalid]); throw new Exception("Invalid firewall address accepted"); }
            catch (ArgumentException) { check(true, "Linux installer rejects unsafe controller scope " + invalid); }
        }
        var commands = new List<string>();
        check(LinuxFirewall.Plan(input, (_, _) => (127, "missing"), allowAgentFilter: true) == null &&
            LinuxFirewall.Plan(input, (tool, _) => tool == "ufw" ? (0, "Status: inactive") : (252, "not running"),
                allowAgentFilter: true) == null, "SSH setup tolerates missing or inactive UFW and firewalld");
        foreach (bool automatic in new[] { true, false })
        {
            try
            {
                LinuxFirewall.Plan(input, (_, _) => automatic ? (253, "denied") : (127, "missing"),
                    allowAgentFilter: automatic);
                throw new Exception("Invalid firewall status accepted");
            }
            catch (FirewallDetectionException)
            { check(true, automatic ? "SSH firewall query errors stop installation" : "manual auto firewall still requires a backend"); }
        }
        check(LinuxFirewall.Plan(input, (tool, args) => tool != "ufw" ? (127, "") :
            args[0] == "status" ? (0, "Status: active") :
            (0, "ufw allow from 192.0.2.1 to any port 54322 proto tcp"), allowAgentFilter: true) == null,
            "existing matching UFW exception stays administrator-owned");
        check(LinuxDeployment.DeploymentError(24, "private text GLIBC_2.38").Contains("glibc") &&
            !LinuxDeployment.DeploymentError(24, "private text GLIBC_2.38").Contains("private text") &&
            LinuxDeployment.DeploymentError(26, "").Contains("noexec"), "SSH enrollment classifies native failures without leaking stderr");
        (int, string) Firewalld(string tool, string[] args)
        {
            commands.Add(string.Join(" ", args));
            if (tool == "ufw") return (127, "");
            if (args.Contains("--get-default-zone")) return (0, "public");
            if (args.Last().StartsWith("--query") && !args.Contains("--permanent") && commands.Count < 6) return (1, "no");
            return (0, "yes");
        }
        var plan = LinuxFirewall.Plan(input, Firewalld)!;
        plan.Apply(Firewalld, false);
        plan.Apply(Firewalld, true);
        check(plan.Runtime && !plan.Permanent && commands.Any(c => c.Contains("--add-rich-rule") && c.Contains("192.0.2.1") &&
            c.Contains("54322")) && commands.Count(c => c.Contains("--remove-rich-rule")) == 1,
            "Linux installer preserves an existing permanent firewalld rule");
        commands.Clear();
        (int, string) Ufw(string tool, string[] args)
        {
            commands.Add(string.Join(" ", args));
            if (tool != "ufw") return (127, "");
            if (args[0] == "status") return (0, "Status: active");
            return (0, commands.Any(c => c.StartsWith("allow")) ? "ufw allow from 192.0.2.1 to any port 54322 proto tcp comment 'wu-fu-rda'" : "");
        }
        var ufw = LinuxFirewall.Plan(input, Ufw)!;
        ufw.Apply(Ufw, false);
        ufw.Apply(Ufw, true);
        check(commands.Any(c => c == "allow proto tcp from 192.0.2.1 to any port 54322 comment wu-fu-rda") &&
            commands.Any(c => c.StartsWith("--force delete allow")), "Linux UFW rule scopes TCP to the controller and removes the managed exception");
    }
}
