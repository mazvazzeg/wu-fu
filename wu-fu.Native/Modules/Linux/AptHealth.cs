namespace WuFu.Native;

internal enum AptAction { Check, Configure, RepairInitrd }

// A scan can report zero offers while dpkg still has unconfigured packages.
// Recheck on the machine, including immediately before scheduling a reboot.
internal sealed record AptHealth(bool Pending, string? Problem, bool AuditFault = false, bool InitrdFault = false)
{
    internal bool CanRepairInitrd => InitrdFault && !Pending && !AuditFault;
    internal const string Unavailable = "Cannot verify dpkg and initrd state. Restart blocked.";
    internal const string Healthy = "APT | dpkg audit and kernel initrd checks passed.";
    internal const string Checking = "APT | Checking dpkg and kernel initrd files";
    internal string Flag => Problem switch
    {
        null => "",
        Unavailable => "APT CHECK UNKNOWN",
        _ when InitrdFault || Problem.Contains("initrd.img") => Pending || AuditFault || Problem.Contains("dpkg") ? "DPKG + INITRD" : "INITRD",
        _ => "DPKG"
    };
    internal string Report => Problem == null ? Healthy : $"{Flag} | {Problem}";

    // Keep an unavailable audit distinct from a clean one. The repository
    // listing is still useful for review, even on an unhealthy host.
    internal static async Task<AptHealth> Inspect(Func<Task<AptHealth>> audit, Action<string> report)
    {
        report(Checking);
        AptHealth health;
        try { health = await audit(); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or TimeoutException)
        { health = new(false, Unavailable); }
        report(health.Report);
        return health;
    }

    internal async Task<PackageScan> ScanWithHealth(Func<Task<PackageScan>> scan)
    {
        try { return (await scan()).WithHealth(this); }
        catch (Exception ex) when (Problem != null && ex is InvalidOperationException or InvalidDataException)
        {
            throw new InvalidOperationException($"{Report} | {ex.Message}", ex);
        }
    }
    internal static readonly string Probe = """
        export LC_ALL=C
        audit=$(/usr/bin/dpkg --audit 2>&1) || exit 1
        if [ -n "$audit" ]; then echo '#audit'; fi
        states=$(/usr/bin/dpkg-query -W -f='${Package} ${db:Status-Status}\n') || exit 1
        [ -n "$states" ] || exit 1
        printf '%s\n' "$states" | while read -r pkg state; do
          case "$state" in
            unpacked|half-configured|triggers-awaited|triggers-pending) echo "#pending $pkg";;
            half-installed) echo '#audit';;
          esac
          case "$pkg" in
            linux-image-[0-9]*|linux-image-unsigned-[0-9]*)
              case "$state" in config-files|not-installed) continue;; esac
              ver=${pkg#linux-image-}
              ver=${ver#unsigned-}
              image="/boot/initrd.img-$ver"
              if [ -f "/boot/vmlinuz-$ver" ] && { [ ! -f "$image" ] || [ ! -s "$image" ]; }; then
                echo "#missing $ver"
              fi;;
          esac
        done || exit 1
        for link in /initrd.img /boot/initrd.img; do
          if [ -L "$link" ] && { [ ! -f "$link" ] || [ ! -s "$link" ]; }; then echo "#broken $link"; fi
        done
        if [ -d /boot/.wu-fu-grub-pending ]; then echo '#grub'; fi
        echo '#end'
        """.Replace("\r", "");

    internal static AptHealth Parse(string output)
    {
        bool audit = false, end = false;
        var boot = new List<string>();
        var pending = new List<string>();
        foreach (var line in PackageProviders.Lines(output))
        {
            if (end) throw new InvalidDataException(Unavailable);
            if (line == "#audit") audit = true;
            else if (line == "#broken") boot.Add("Broken initrd.img link.");
            else if (line is "#broken /initrd.img" or "#broken /boot/initrd.img") boot.Add($"Broken {line[8..]} link.");
            else if (line == "#grub") boot.Add("GRUB refresh pending.");
            else if (line == "#end") end = true;
            else if (line.StartsWith("#pending ") && Name(line[9..])) pending.Add(line[9..]);
            else if (line.StartsWith("#missing ") && Name(line[9..])) boot.Add($"Missing or empty /boot/initrd.img-{line[9..]}.");
            else throw new InvalidDataException(Unavailable);
        }
        if (!end) throw new InvalidDataException(Unavailable);
        var issues = new List<string>();
        if (pending.Count != 0)
            issues.Add($"dpkg configuration pending ({pending.Count}): {string.Join(", ", pending.Take(4))}. F2 to review recovery.");
        else if (audit) issues.Add("dpkg --audit reported problems. Inspect the host.");
        issues.AddRange(boot);
        return new(pending.Count != 0, issues.Count == 0 ? null : "Restart blocked. " + string.Join(" ", issues),
            audit, boot.Count != 0);

        static bool Name(string s) => s.Length is > 0 and <= 256 &&
            s.All(c => char.IsAsciiLetterOrDigit(c) || ".+-_~".Contains(c));
    }

    internal void RequireSafe()
    {
        if (Problem != null) throw new InvalidOperationException(Problem);
    }

    internal (string Label, string Script) Recovery(AptAction action) => action switch
    {
        AptAction.Configure when Pending => ("dpkg --configure -a", LinuxCommands.Configure),
        AptAction.RepairInitrd when CanRepairInitrd => ("initrd repair and GRUB refresh", InitrdRepair.Script),
        _ => throw new InvalidOperationException(Problem ?? "No pending APT recovery.")
    };
}
