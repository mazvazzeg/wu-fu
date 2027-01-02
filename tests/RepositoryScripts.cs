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
                if (process.ExitCode is not (0 or 1)) throw new Exception(await error);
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
            *" install example:amd64=2") echo "installed exact";;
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
