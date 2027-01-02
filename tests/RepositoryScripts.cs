using System.Diagnostics;
using WuFu.Native;

// Exercise the actual shell fragments with local fixtures. Never invoke
// the system package managers, sudo, credentials or a network connection.
internal static class RepositoryScripts
{
    internal static async Task Run(Action<bool, string> check)
    {
        string bash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe");
        if (!File.Exists(bash)) return;
        var temp = Directory.CreateTempSubdirectory("wu-fu-repository-tests-");
        try
        {
            string stderr = "";
            async Task<(int Exit, string Output)> RunScript(string command, string mode)
            {
                var start = new ProcessStartInfo(bash)
                {
                    WorkingDirectory = temp.FullName, UseShellExecute = false, RedirectStandardOutput = true,
                    RedirectStandardError = true, CreateNoWindow = true
                };
                start.Environment.Remove("BASH_ENV");
                start.Environment["MODE"] = mode;
                start.ArgumentList.Add("--noprofile");
                start.ArgumentList.Add("--norc");
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add((Mocks + "\n" + command).Replace("\r", "")
                    .Replace("/usr/bin/apt-get", "fixture_apt_get").Replace("/var/tmp/wu-fu-apt.", "./lists.")
                    .Replace("trap 'rm -rf -- \"$work\"' EXIT", ":"));
                start.ArgumentList.Add("wu-fu");
                start.ArgumentList.Add("install");
                start.ArgumentList.Add("example:amd64=2");
                using var process = Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                stderr = await error;
                if (process.ExitCode is not (0 or 1)) throw new Exception(stderr);
                return (process.ExitCode, (await output).Replace("\r", ""));
            }

            // Exercise the fixed uninstall script only against files in this fixture.
            var removalRequest = new LinuxRemoval(new string('A', 64), new string('B', 64));
            foreach (string scenario in new[] { "current", "old", "owner", "agent", "busy", "incomplete" })
            {
                var request = scenario == "old" ? removalRequest with { Agent = null } : removalRequest;
                string script = request.Script().Replace("/usr/local/", "./local/").Replace("/etc/systemd/system/", "./")
                    .Replace("/var/lib/wu-fu-rda", "./state").Replace("\"$exe\" --", "fixture_agent --");
                var reply = await RunScript(RemovalFixture + "\n" + script, scenario);
                string expected = scenario switch
                {
                    "current" or "old" => "WUFU-REMOVED",
                    "busy" or "incomplete" => "failed",
                    _ => scenario
                };
                check(reply == (0, expected + "\n"), "Linux RDA removal fixture " + scenario);
            }
            // Mimic APT closing the progress descriptor in a maintainer script.
            const string fakeApt = "/bin/sh -c 'echo status >&3 && exec 3>&- && echo postinst >&2 && echo safe' wu-fu";
            var fd = await RunScript(LinuxCommands.AptInstall.Replace("/usr/bin/apt-get", fakeApt), "fd");
            check(fd == (0, "safe\n"), "APT fd 3 closes without losing script stderr");
            const string audit = """
                mkdir -p boot
                touch boot/vmlinuz-6.1.0-61-amd64
                fixture_states() { echo "linux-image-6.1.0-61-amd64 installed"; echo "initramfs-tools half-configured"; }
                fixture_audit() { echo "unconfigured"; }
                """;
            string probe = AptHealth.Probe.Replace("/usr/bin/dpkg-query", "fixture_states")
                .Replace("/usr/bin/dpkg", "fixture_audit").Replace("/boot/", "./boot/").Replace("in /initrd.img", "in ./initrd.img");
            var health = await RunScript(audit + "\n" + probe, "audit");
            check(health.Exit == 0 && AptHealth.Parse(health.Output) is { Pending: true, Problem: { } problem } &&
                problem.Contains("initrd.img-6.1.0-61-amd64"), "dpkg shell detects unconfigured packages and an absent kernel initrd");
            // Git Bash can emulate links by copying. Stand in for link operations
            // explicitly, and keep every write inside the disposable boot tree.
            string repair = InitrdFixture + "\n" + InitrdRepair.Script
                .Replace("/boot", "./boot").Replace("/lib/modules", "./modules").Replace("/etc/fstab", "./fstab")
                .Replace("in /initrd.img", "in ./initrd.img").Replace("  /initrd.img)", "  ./initrd.img)")
                .Replace("exec 9<./boot", "exec 9<./boot/grub/grub.cfg")
                .Replace("mkdir -m 700", "mkdir") // Windows temp directories inherit their ACL.
                .Replace("-L \"$link\"", "-e \"$link.mock\"")
                .Replace("/usr/bin/dpkg-query", "fixture_query").Replace("/usr/bin/dpkg", "fixture_audit")
                .Replace("-x /usr/sbin/update-initramfs", "-x /bin/sh").Replace("-x /usr/sbin/update-grub", "-x /bin/sh")
                .Replace("/usr/sbin/update-initramfs", "fixture_image").Replace("/usr/sbin/update-grub", "fixture_grub");
            foreach (string mode in new[] { "missing", "zero", "dangling", "ambiguous", "dirty", "unmounted", "grub-fail", "retry" })
            {
                var result = await RunScript(repair, mode);
                var dir = Path.Combine(temp.FullName, mode == "retry" ? "grub-fail" : mode, "boot");
                bool pending = Directory.Exists(Path.Combine(dir, ".wu-fu-grub-pending"));
                string actions = string.Join(" ", File.ReadAllLines(Path.Combine(dir, "actions")));
                bool valid = mode switch
                {
                    "missing" => result.Exit == 0 && actions == "-c -k 6.1 grub" && !pending,
                    "zero" => result.Exit == 0 && actions == "-u -k 6.1 grub" && !pending,
                    "dangling" => result.Exit == 0 && actions == "link grub" && !pending,
                    "grub-fail" => result.Exit == 1 && actions == "-c -k 6.1 grub" && pending,
                    "retry" => result.Exit == 0 && actions == "-c -k 6.1 grub grub" && !pending,
                    _ => result.Exit == 1 && actions.Length == 0 && !pending
                };
                check(valid, $"Fixed initrd recovery script handles {mode}" +
                    (valid ? "" : $" (exit {result.Exit}, actions [{actions}])\n{stderr}"));
            }
            var apt = await RunScript(LinuxCommands.PartialApt, "partial");
            check(apt.Exit == 0 && AptProvider.Parse(apt.Output, false).Offers.Single().Candidate == "2",
                "APT shell fixture lists only newly fetched package indexes");
            check(AptProvider.Parse(apt.Output, false).Offers.Single().KeptReason == "Unmet dependency on systemd." &&
                !apt.Output.Contains("private"), "APT scan isolates the kept-back dependency name and omits raw diagnostics");
            var phased = await RunScript(LinuxCommands.PartialApt, "phased");
            check(AptProvider.Parse(phased.Output, false).Offers.Single().KeptReason?.Contains("phases") == true,
                "APT scan identifies phasing from the newer output format");
            var removal = await RunScript(LinuxCommands.PartialApt, "removal");
            check(AptProvider.Parse(removal.Output, false).Offers.Single().KeptReason?.Contains("remove libold:amd64") == true,
                "APT scan identifies a required removal without installation");
            var unknown = await RunScript(LinuxCommands.PartialApt, "unavailable");
            check(AptProvider.Parse(unknown.Output, false) is { KeptUnknown: true, Offers.Length: 1, KeptBack.Count: 0 },
                "APT scan preserves the listing and warns when the simulation is unavailable");
            var install = await RunScript(LinuxCommands.PartialAptInstall, "partial");
            check(install.Exit == 0 && install.Output.Contains("installed exact"), "APT shell passes exact version through isolated install");
            foreach (var mode in new[] { "empty", "system" })
                check((await RunScript(LinuxCommands.PartialAptInstall, mode)).Exit == 1, "APT shell rejects " + mode + " failure");
            foreach (var q in new[] { PackageQuery.PartialDnf, PackageQuery.PartialDnf5 })
            {
                var dnf = await RunScript(LinuxCommands.QueryFor(q), "partial");
                check(dnf.Exit == 0 && dnf.Output.StartsWith("#repos=baseos,updates\n") && dnf.Output.Contains("example|x86_64|2|updates"),
                    q + " shell confines the query to populated repositories");
                check((await RunScript(LinuxCommands.QueryFor(q), "empty")).Exit == 1, q + " shell rejects all unavailable");
            }
        }
        finally { temp.Delete(true); }
    }

    private const string InitrdFixture = """
        if [ "$MODE" = retry ]; then
          cd grub-fail || exit 91
        else
          mkdir "$MODE" && cd "$MODE" || exit 91
          mkdir -p boot/grub modules/6.1
          touch boot/actions boot/vmlinuz-6.1 boot/vmlinuz-6.0
          echo existing >boot/initrd.img-6.0
          echo config >boot/grub/grub.cfg
          case "$MODE" in
            zero) touch boot/initrd.img-6.1;;
            dangling|ambiguous) echo good >boot/initrd.img-6.1; touch initrd.img.mock;;
            unmounted) echo "LABEL=test ./boot ext4 defaults 0 2" >fstab;;
          esac
        fi
        flock() { return 0; }
        mountpoint() { return 1; }
        fixture_audit() { if [ "$MODE" = dirty ]; then echo problem; fi; }
        fixture_query() {
          if [ "$#" = 2 ]; then
            echo 'linux-image-6.0 installed'
            echo 'linux-image-6.1 installed'
          elif [ "$3" = linux-image-6.1 ]; then echo installed; else return 1; fi
        }
        fixture_image() { echo "$*" >>boot/actions; echo generated >"boot/initrd.img-$3"; }
        fixture_grub() { echo grub >>boot/actions; [ "$MODE" != grub-fail ]; }
        readlink() { [ "$MODE" = dangling ] && echo ./boot/vmlinuz-6.1; }
        ln() {
          [ "$3" = ./boot/initrd.img-6.1 ] && [ "$4" = ./initrd.img ] || return 1
          echo link >>boot/actions
          echo linked >initrd.img
        }
        """;

    private const string RemovalFixture = """
        id() { echo 0; }
        stat() { if test "$2" = %u; then echo 0; else echo 700; fi; }
        mkdir "$MODE" && cd "$MODE" || exit 91
        location=bin
        if test "$MODE" = old; then location=lib; fi
        mkdir -p "./local/$location/wu-fu" state
        file="./local/$location/wu-fu/wu-fu-rda-linux-x64"
        touch "$file"
        echo "ExecStart=$file --serve" >wu-fu-rda.service
        owner=$(printf 'A%.0s' {1..64})
        if test "$MODE" = owner; then owner=other; fi
        printf '{"Owner":"%s"}' "$owner" >state/identity.json
        fixture_agent() {
            case "$1" in
                --show-pin)
                    if test "$MODE" = agent; then echo different; else printf 'B%.0s' {1..64}; fi;;
                --uninstall)
                    case "$MODE" in
                        busy|owner|agent) return 1;;
                        incomplete) return 0;;
                    esac
                    mv "$file" removed && mv wu-fu-rda.service previous && mv state/identity.json previous.json;;
                *) return 1;;
            esac
        }
        """;

    private const string Mocks = """
        export PATH=/usr/bin:/bin
        fixture_apt_get() {
          [ "$2" = "Dir::State::lists=$lists" ] || exit 91
          case "$*" in
            *" update")
              if [ "$MODE" != empty ]; then echo fixture >"$lists/main_Packages.lz4"; fi
              echo 'E: Failed to fetch https://bad.invalid/InRelease' >&2
              if [ "$MODE" = system ]; then echo 'E: Unable to acquire the dpkg frontend lock' >&2; fi
              return 100;;
            *"--simulate -q -o APT::Color=0 --with-new-pkgs --no-remove upgrade")
              case "$MODE" in
                phased) echo 'Not upgrading yet due to phasing:';;
                removal) echo 'Not upgrading:';;
                unavailable) return 100;;
                *) echo 'The following packages have been kept back:';;
              esac
              echo '  example'
              echo '0 upgraded, 0 newly installed, 0 to remove and 1 not upgraded.';;
            *"--simulate -q -o APT::Color=0 --only-upgrade install example")
              if [ "$MODE" = removal ]; then echo 'Remv libold:amd64 [1.0]'; return 0; fi
              echo ' example : Depends: systemd (= 1.0) but 2.0 is to be installed'
              echo 'E: Unable to correct problems, you have held broken packages. private' >&2
              return 100;;
            *" install example:amd64=2") (echo status >&3 && exec 3>&- && echo postinst >&2 && echo "installed exact");;
            *) exit 92;;
          esac
        }
        apt-mark() { :; }
        apt() {
          [ "$2" = "Dir::State::lists=$lists" ] || exit 93
          echo 'example/stable 2 amd64 [upgradable from: 1]'
        }
        rpm() { echo 'example|x86_64|0:1'; }
        dnf5() { dnf "$@"; }
        dnf() {
          case "$*" in
            *skip_if_unavailable=True*--available*)
              if [ "$MODE" = partial ]; then printf 'updates\n\nbaseos\nupdates\n'; fi;;
            *"--repo=baseos --repo=updates"*skip_if_unavailable=False*--upgrades*)
              echo 'example|x86_64|2|updates|123';;
            *needs-restarting*) return 0;;
            *) exit 94;;
          esac
        }
        """;
}
