namespace WuFu.Native;

internal static class PackageInstall
{
    internal static string[] AptArguments(string[] words)
    {
        int index = Array.IndexOf(words, "/usr/bin/apt-get");
        if (index < 0) throw new InvalidDataException("Missing APT command.");
        return words[(index + 1)..];
    }

    internal static void ValidateRepos(string repos)
    {
        if (repos.Length is 0 or > 8192 || repos.Split(',').Any(id => id.Length is 0 or > 256 ||
            !id.All(c => char.IsAsciiLetterOrDigit(c) || "._:-".Contains(c))))
            throw new InvalidDataException("Invalid DNF repository list.");
    }

    internal static string Command(IPackageProvider provider, PackageScan scan, LinuxPackage[] selected,
        LinuxPolicy policy, Action<string> progress)
    {
        if (scan.PartialRepositories && (!policy.PartialRepositories || provider is DnfProvider && scan.DnfRepositories == null))
            throw new InvalidDataException("Partial repository scan cannot be used with this policy. Rescan.");
        string command = provider.InstallCommand(selected, policy, scan.DnfRepositories);
        if (provider is AptProvider && policy.AptAllowRemovals)
            progress("APT | WARNING: package removals allowed for this upgrade.");
        if (command.Length > 96000) throw new InvalidDataException("Select a smaller package batch.");
        return command;
    }

    internal static LinuxPackage[] Resolve(PackageScan scan, PatchId[] requested)
    {
        if (requested.Length is 0 or > LinuxRequest.BatchLimit || requested.Distinct().Count() != requested.Length ||
            scan.CachedIndex) throw new InvalidDataException("A fresh scan and a nonempty selection are required.");
        var offers = scan.Offers.ToLookup(p => LinuxPackage.Id(scan.Provider, p.Name, p.Architecture, p.Candidate));
        var selected = new List<LinuxPackage>();
        foreach (var id in requested)
        {
            var match = offers[id].ToArray();
            if (match.Length != 1 || match[0].Held == true)
                throw new InvalidOperationException("A selected package changed, disappeared or is held. Rescan before installing.");
            selected.Add(match[0]);
        }
        if (selected.DistinctBy(p => (p.Name, p.Architecture)).Count() != selected.Count)
            throw new InvalidDataException("Conflicting package versions. Rescan.");
        return selected.ToArray();
    }

    // Only canonical names from a fresh scan reach the package manager. In
    // particular, reject option prefixes, wildcards, URLs and shell syntax.
    internal static string Specification(LinuxPackage package, bool apt)
    {
        static bool Valid(string text, string extra) => text.Length is > 0 and <= 256 &&
            char.IsAsciiLetterOrDigit(text[0]) && text.All(c => char.IsAsciiLetterOrDigit(c) || extra.Contains(c));
        if (!Valid(package.Name, ".+_-") || !Valid(package.Architecture, "_-") ||
            !Valid(package.Candidate, ".+_-:~^"))
            throw new InvalidDataException("Unsupported package name, architecture or version. Review on the host.");
        return apt ? $"{package.Name}:{package.Architecture}={package.Candidate}" :
            $"{package.Name}-{package.Candidate}.{package.Architecture}";
    }

    internal static PackageResult[] Verify(string provider, string output, PatchId[] requested)
    {
        var installed = new HashSet<PatchId>();
        bool complete = false;
        foreach (string line in PackageProviders.Lines(output))
        {
            if (complete) throw new InvalidDataException("Unexpected installed package data.");
            if (line == "#end") { complete = true; continue; }
            var fields = line.Split('|');
            if (fields.Length != 4) throw new InvalidDataException("Invalid package database response.");
            if (fields[3] != "installed") continue;
            var version = fields[2];
            if (provider != "APT" && version.StartsWith("0:", StringComparison.Ordinal)) version = version[2..];
            installed.Add(LinuxPackage.Id(provider, fields[0], fields[1], version));
        }
        if (!complete) throw new InvalidDataException("Incomplete package database response.");
        return requested.Select(id => installed.Contains(id) ? new PackageResult(id, true) :
            new PackageResult(id, false, "Selected version not verified.")).ToArray();
    }
}
