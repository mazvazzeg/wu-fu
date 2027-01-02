namespace WuFu.Native;

internal static class AptPreview
{
    internal const string KeptBack = "APT kept back";
    internal static bool Deferred(PackageResult p) => p is { Installed: false, Skipped: true, Interactive: false } &&
        p.Error?.StartsWith(KeptBack + " ", StringComparison.Ordinal) == true;

    internal static bool Completed(PackageResult[]? packages) =>
        packages is { Length: > 0 } && packages.Any(p => p.Installed) &&
        packages.All(p => p is { Installed: true, Skipped: false, Error: null } || Deferred(p));
    internal sealed record Plan(LinuxPackage[] Selected, string[] Removals, PackageResult[] Skipped)
    {
        internal PatchId[] Ids => Selected.Select(p => LinuxPackage.Id("APT", p.Name, p.Architecture, p.Candidate)).ToArray();
        internal PackageResult[] Receipts(PatchId[] requested, PackageResult[] verified)
        {
            if (Skipped.Length == 0) return verified;
            var results = verified.Concat(Skipped).ToDictionary(p => p.Identity);
            return requested.Select(id => results[id]).ToArray();
        }
    }

    // A null simulation means a recognized dependency conflict. Other errors
    // (including locks, authentication and repository failures) must propagate.
    internal static async Task<Plan> Resolve(LinuxPackage[] selected, Func<string[], Task<string?>> simulate,
        Action<string> progress)
    {
        var exact = await simulate(Arguments(selected));
        if (exact != null) return new(selected, Parse(exact), []);

        progress("APT | Dependency conflict. Checking safe upgrades without removals");
        var safe = await simulate(["--simulate", "-q", "--with-new-pkgs", "--no-remove", "upgrade"]);
        if (safe == null || Parse(safe).Length != 0)
            throw new InvalidOperationException("APT could not resolve a safe upgrade. Check package dependencies.");
        var eligible = Candidates(safe, selected);
        if (eligible.Length == selected.Length)
            throw new InvalidOperationException("APT exact versions conflict. Review selected dependencies.");
        if (eligible.Length > 0)
        {
            var subset = await simulate(Arguments(eligible));
            if (subset == null || Parse(subset).Length != 0)
                throw new InvalidOperationException("APT cannot safely install the remaining selection without removals.");
        }
        var skipped = selected.Except(eligible).Select(p =>
        {
            string reason = $"{KeptBack} {p.Name}:{p.Architecture}={p.Candidate} (dependency resolution)";
            progress("Skipped | " + reason);
            return new PackageResult(LinuxPackage.Id("APT", p.Name, p.Architecture, p.Candidate), false, reason, Skipped: true);
        }).ToArray();
        return new(eligible, [], skipped);
    }

    // Only the intersection with the original exact selection may be passed
    // to install. The unrestricted upgrade command is always a simulation.
    private static LinuxPackage[] Candidates(string output, LinuxPackage[] selected)
    {
        var allowed = new HashSet<LinuxPackage>();
        bool recognized = false;
        foreach (var raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("0 upgraded, 0 newly installed, 0 to remove and ") ||
                line.StartsWith("0 upgraded, 0 newly installed, 0 to remove,")) recognized = true;
            if (!line.StartsWith("Inst ")) continue;
            recognized = true;
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int open = Array.FindIndex(fields, f => f.StartsWith('('));
            if (open < 2 || fields[open].Length < 2) throw new InvalidDataException("Unexpected APT upgrade simulation.");
            string version = fields[open][1..].TrimEnd(')');
            string? arch = fields[^1].StartsWith('[') && fields[^1].EndsWith("])") ? fields[^1][1..^2] : null;
            var found = selected.Where(p => (fields[1] == p.Name || fields[1] == p.Name + ":" + p.Architecture) &&
                p.Candidate == version && (arch == null || arch == p.Architecture)).ToArray();
            if (found.Length == 1) allowed.Add(found[0]);
        }
        if (!recognized)
            throw new InvalidDataException("Incomplete APT upgrade simulation.");
        return selected.Where(allowed.Contains).ToArray();
    }

    internal static string[] Arguments(LinuxPackage[] selected) =>
        ["--simulate", "-q", "--only-upgrade", "-o", "Dpkg::Options::=--force-confold", "install",
            .. selected.Select(p => PackageInstall.Specification(p, true))];

    internal static bool Valid(string[] names) => names.Length <= 1024 && names.All(name =>
        name is { Length: > 0 and <= 256 } && char.IsAsciiLetterOrDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || ".+-:".Contains(c)));

    // apt-get --simulate emits dpkg operations in the C locale. Return only
    // validated package names. Never send resolver output to the controller.
    internal static string[] Parse(string output)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (!line.StartsWith("Remv ") && !line.StartsWith("Purg ")) continue;
            string[] fields = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2 || !Valid([fields[1]]) || !names.Add(fields[1]) || names.Count > 1024)
                throw new InvalidDataException("Invalid APT removal preview.");
        }
        return names.Order(StringComparer.Ordinal).ToArray();
    }

    internal static void Verify(string[] expected, string[] actual)
    {
        if (!Valid(expected) || !actual.SequenceEqual(expected))
            throw new InvalidOperationException("APT removal list changed. Rescan and review again.");
    }
}
