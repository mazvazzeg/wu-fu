using System.Globalization;

namespace WuFu.Native;

internal sealed record LinuxAssessment(string Distribution, string Kernel, string Architecture,
    TimeSpan Uptime, string Packages, string Privilege)
{
    public string ShortName { get; init; } = Distribution;
    public bool Systemd { get; init; }
    internal bool Deployable => Systemd && Architecture == "x86_64" && Privilege.StartsWith("Root", StringComparison.Ordinal)
        && PackageProviders.Detect(Packages) != null;

    internal static string ShortDistribution(string pretty, string id, string version, string debian)
    {
        string label = id switch
        {
            "debian" => "Debian", "ubuntu" => "Ubuntu", "rocky" => "Rocky", "almalinux" => "AlmaLinux",
            "rhel" => "RHEL", "centos" => pretty.Contains("Stream") ? "CentOS Stream" : "CentOS",
            "fedora" => "Fedora", "ol" => "Oracle", "linuxmint" => "Mint", "amzn" => "Amazon",
            "opensuse-leap" => "Leap", "alpine" => "Alpine", _ => pretty.Split(' ')[0]
        };
        if (id == "debian" && debian.StartsWith(version + ".", StringComparison.Ordinal) &&
            debian.Split('.').All(n => n.Length > 0 && n.All(char.IsAsciiDigit))) version = debian;
        if (version is "" or "-") return pretty.Split(" (")[0].Replace(" GNU/Linux", "");
        return $"{label} {version}" + (id == "ubuntu" && pretty.Contains("LTS") ? " LTS" : "");
    }

    internal string Details => $"{Distribution} {Architecture} | Kernel {Kernel} | Uptime {Uptime.Days}d {Uptime.Hours}h {Uptime.Minutes}m" +
        $" | Packages: {Packages} | {Privilege}";

    internal static LinuxAssessment Parse(string output)
    {
        var lines = output.TrimEnd().Replace("\r", "").Split('\n');
        if (lines.Length is not (10 or 11) || lines[0] != "Linux" || lines.Any(s => s.Length is 0 or > 160 ||
                s.Any(c => c < ' ' || c > '~' || c == '|')) ||
            !long.TryParse(lines[4], NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) ||
            seconds is < 0 or > 10000000000 || !uint.TryParse(lines[5], NumberStyles.None, CultureInfo.InvariantCulture, out uint uid))
            throw new InvalidDataException("Unexpected Linux assessment response. Check shell startup output and /proc.");
        return new(lines[1], lines[2], lines[3], TimeSpan.FromSeconds(seconds), lines[6].Trim(),
            uid == 0 ? "Root" : $"UID {uid} (unprivileged)")
            { ShortName = ShortDistribution(lines[1], lines[7], lines[8], lines[9]),
              Systemd = lines.Length == 11 && lines[10] == "systemd-glibc" };
    }
}

internal static class LinuxCommands
{
    internal const string Inventory = """
        export LC_ALL=C
        uname -s || exit 1
        awk '/^PRETTY_NAME=/{sub(/^PRETTY_NAME="?/,""); sub(/"$/,""); print; exit}' /etc/os-release
        uname -r
        uname -m
        cut -d. -f1 /proc/uptime
        id -u
        tools=""
        for tool in apt-get dnf dnf5 yum apk zypper; do
            if command -v "$tool" >/dev/null 2>&1; then tools="$tools $tool"; fi
        done
        echo "${tools:-unknown}"
        awk -F= '/^ID=/{gsub(/"/,"",$2); id=$2} /^VERSION_ID=/{gsub(/"/,"",$2); ver=$2}
          END {print (id ? id : "-"); print (ver ? ver : "-")}' /etc/os-release
        if [ -r /etc/debian_version ]; then head -n 1 /etc/debian_version; else echo -; fi
        if [ -d /run/systemd/system ] && command -v systemctl >/dev/null &&
           getconf GNU_LIBC_VERSION 2>/dev/null | grep -q '^glibc '; then echo systemd-glibc; else echo other; fi
        """;
    internal const string DpkgInventory = """
        export LC_ALL=C
        dpkg-query -W -f='${Package}|${Architecture}|${Version}|${db:Status-Status}\n' || exit 1
        echo '#end'
        """;
    internal const string RpmInventory = """
        export LC_ALL=C
        rpm -qa --qf '%{NAME}|%{ARCH}|%{EPOCHNUM}:%{VERSION}-%{RELEASE}|installed\n' || exit 1
        echo '#end'
        """;

    private const string RefreshOptions = " -o APT::Update::Error-Mode=any update";
    internal const string Refresh = "/usr/bin/apt-get -qq" + RefreshOptions;
    internal const string RefreshWithDiagnostics = "/usr/bin/apt-get -q" + RefreshOptions;
    // Both scans use the same lists for listing and simulating. Only explicit
    // APT decisions count. A missing Inst line alone isn't evidence of a hold.
    // Limit individual read-only probes on hosts with many deferred packages.
    private const string AptDecisions = """
        if resolution=$(simulate --with-new-pkgs --no-remove upgrade 2>/dev/null); then
          printf '%s\n' "$resolution" | awk '
            /^The following packages have been kept back:|^Not upgrading:/{kind="kept"; next}
            /^The following upgrades have been deferred due to phasing:|^Not upgrading yet due to phasing:/{kind="phased"; next}
            /^[^[:space:]]/{kind=""}
            kind && /^[[:space:]]/ {
              for (i=1; i<=NF; i++) if ($i ~ /^[a-z0-9][a-z0-9.+-]*(:[a-z0-9][a-z0-9-]*)?$/) print kind, $i
            }' | (
            probes=0
            while read -r kind pkg; do
              reason=$kind
              if [ "$kind" = kept ] && [ "$probes" -lt 8 ]; then
                probes=$((probes + 1))
                detail=$(simulate --only-upgrade install "$pkg" 2>&1 | awk '
                  /^Remv |^Purg / { if (!why) why="removal " $2 }
                  /Depends: |Conflicts: |Breaks: / {
                    for (i=1; i<NF; i++) if ($i ~ /^(PreDepends|Depends|Conflicts|Breaks):$/ && !why) why=$i " " $(i+1)
                  }
                  /^E: / && /held broken packages|unmet dependencies|Unable to satisfy dependencies/ { if (!why) why="conflict" }
                  END { if (why ~ /^(removal|Depends:|PreDepends:|Conflicts:|Breaks:) [a-z0-9][a-z0-9.+:-]*$/ || why=="conflict") print why }')
                if [ -n "$detail" ]; then reason=$detail; fi
              fi
              printf '#kept %s %s\n' "$pkg" "$reason"
            done
          )
        else
          echo '#kept-unavailable'
        fi
        echo '#end'
        """;
    internal const string Apt = """
        export LC_ALL=C
        found=no
        for file in /var/lib/apt/lists/*_Packages*; do
          if [ -s "$file" ]; then found=yes; break; fi
        done
        [ "$found" = yes ] || exit 1
        if [ -f /run/reboot-required ]; then echo '#reboot'; fi
        apt-mark showhold || exit 1
        echo '#offers'
        apt -o APT::Color=0 list --upgradable || exit 1
        simulate() { /usr/bin/apt-get --simulate -q -o APT::Color=0 "$@"; }
        """ + "\n" + AptDecisions;

    // Start from empty metadata. APT can retain obsolete lists after update
    // failures, so neither the normal lists nor binary caches are eligible.
    private const string IsolatedApt = """
        export LC_ALL=C
        work=$(mktemp -d /var/tmp/wu-fu-apt.XXXXXXXX) || exit 1
        trap 'rm -rf -- "$work"' EXIT
        lists=$work/lists
        mkdir -m 0755 "$lists" || exit 1
        (umask 077; : >"$work/refresh.err") || exit 1
        chmod 0711 "$work" || exit 1
        isolated() {
          tool=$1
          shift
          "$tool" -o Dir::State::lists="$lists" -o Dir::Cache::pkgcache= -o Dir::Cache::srcpkgcache= "$@"
        }
        isolated /usr/bin/apt-get -q -o APT::Update::Error-Mode=any update >/dev/null 2>"$work/refresh.err"
        rc=$?
        cat "$work/refresh.err" >&2
        if [ "$rc" != 0 ]; then
          [ "$rc" = 100 ] || exit 1
          awk '/^E: / { seen=1; if ($0 !~ /^E: (Failed to fetch |The repository |Release file for |Some index files failed)/) bad=1 }
               END { exit (!seen || bad) }' "$work/refresh.err" || exit 1
        fi
        usable=no
        for index in "$lists"/*_Packages "$lists"/*_Packages.*; do
          if [ -s "$index" ]; then usable=yes; break; fi
        done
        [ "$usable" = yes ] || exit 1
        """;

    internal static readonly string PartialApt = IsolatedApt + "\n" + """
        if [ -f /run/reboot-required ]; then echo '#reboot'; fi
        isolated apt-mark showhold || exit 1
        echo '#offers'
        isolated apt -o APT::Color=0 list --upgradable || exit 1
        simulate() { isolated /usr/bin/apt-get --simulate -q -o APT::Color=0 "$@"; }
        """ + "\n" + AptDecisions;
    // APT sets FD_CLOEXEC on its progress fd before exec'ing dpkg. Give it a
    // duplicate of stderr so fd 2 stays open for maintainer scripts. Only
    // validated apt-get arguments are passed as positional parameters.
    private const string AptEnvironment = "export LC_ALL=C DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=a\n";
    internal const string AptInstall = AptEnvironment + "exec /usr/bin/apt-get \"$@\" 3>&2 </dev/null";
    internal static readonly string PartialAptInstall = (IsolatedApt +
        "\n" + AptEnvironment + "isolated /usr/bin/apt-get \"$@\" 3>&2 </dev/null").Replace("\r", "");
    internal const string Configure = AptEnvironment + "exec /usr/bin/dpkg --force-confold --configure -a </dev/null";

    private const string Rpm = """
        export LC_ALL=C
        rpm -qa --qf '%{NAME}|%{ARCH}|%{EPOCHNUM}:%{VERSION}-%{RELEASE}\n' || exit 1
        echo '#offers'
        """;
    private const string Query = """
        -q --refresh --setopt='*.skip_if_unavailable=False' repoquery --upgrades --latest-limit=1 --queryformat '%{name}|%{arch}|%{evr}|%{repoid}|%{downloadsize}\n' || exit 1
        if [ -f /run/reboot-required ]; then
          echo '#reboot'
        else
          hint=$("$manager" needs-restarting -r 2>/dev/null)
          rc=$?
          if [ "$rc" = 0 ]; then echo '#current'
          elif [ "$rc" = 1 ] && printf '%s\n' "$hint" | grep -Eiq 'reboot (is )?(required|recommended|needed)|require a reboot'; then echo '#reboot'
          fi
        fi
        echo '#end'
        """;

    // Ask DNF which repositories actually provided packages after refresh.
    // Restrict both the upgrade query and transaction to those exact IDs.
    private static string PartialDnf(string manager) => "manager=" + manager + "\n" + """
        export LC_ALL=C
        available=$("$manager" -q --refresh --setopt='*.skip_if_unavailable=True' repoquery --available --queryformat '%{repoid}\n') || exit 1
        repos=$(printf '%s\n' "$available" | sed '/^$/d' | sort -u | paste -sd, -) || exit 1
        case "$repos" in ''|,*|*,|*,,*|*[!a-zA-Z0-9._:,-]*) exit 1;; esac
        set --
        oldifs=$IFS
        IFS=,
        for id in $repos; do set -- "$@" "--repo=$id"; done
        IFS=$oldifs
        echo "#repos=$repos"
        """ + "\n" + Rpm + "\n\"$manager\" \"$@\" " + Query;

    internal static string QueryFor(PackageQuery query) => query switch
    {
        PackageQuery.RefreshApt => Refresh,
        PackageQuery.ListApt => Apt,
        PackageQuery.PartialApt => PartialApt,
        PackageQuery.PartialDnf => PartialDnf("dnf"),
        PackageQuery.PartialDnf5 => PartialDnf("dnf5"),
        PackageQuery.ListDnf => Rpm + "\nmanager=dnf\ndnf " + Query,
        PackageQuery.ListDnf5 => Rpm + "\nmanager=dnf5\ndnf5 " + Query,
        _ => throw new InvalidOperationException("Unsupported package query.")
    };
}
