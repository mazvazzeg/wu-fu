namespace WuFu.Native;

internal sealed class DnfProvider(bool dnf5) : IPackageProvider
{
    public string Name => dnf5 ? "DNF5" : "DNF";
    public string InstallCommand(LinuxPackage[] selected, LinuxPolicy policy = default, string? repositories = null)
    {
        string restrict = "";
        if (repositories != null)
        {
            PackageInstall.ValidateRepos(repositories);
            restrict = string.Concat(repositories.Split(',').Select(id => " --repo=" + id));
        }
        return "/usr/bin/env LC_ALL=C PYTHONUNBUFFERED=1 " +
            (dnf5 ? "/usr/bin/dnf5" : "/usr/bin/dnf") + " -y --setopt=obsoletes=0" + restrict + " upgrade " +
            PackageProviders.Arguments(selected, false);
    }

    public async Task<PackageScan> Scan(RunPackageQuery run, bool canRefreshAsRoot, Action<string> progress, CancellationToken ct)
    {
        progress($"{Name} | Refreshing repositories and checking upgrades");
        return Parse(await run(dnf5 ? PackageQuery.ListDnf5 : PackageQuery.ListDnf, ct));
    }

    internal PackageScan Parse(string data)
    {
        var installed = new Dictionary<(string, string), List<string>>();
        var packages = new Dictionary<(string, string, string), LinuxPackage>();
        bool listing = false, complete = false;
        bool? reboot = null;
        foreach (var line in PackageProviders.Lines(data))
        {
            if (complete) throw Invalid();
            if (listing && line is "#reboot" or "#current") { reboot = line == "#reboot"; continue; }
            if (!listing && line == "#offers") { listing = true; continue; }
            if (listing && line == "#end") { complete = true; continue; }
            var parts = line.Split('|');
            if (parts.Length != (listing ? 5 : 3) || parts.Any(string.IsNullOrWhiteSpace)) throw Invalid();
            var key = (parts[0], parts[1]);
            string version = parts[2].StartsWith("0:", StringComparison.Ordinal) ? parts[2][2..] : parts[2];
            if (version.Length == 0) throw Invalid();
            if (!listing)
            {
                if (!installed.TryGetValue(key, out var versions)) installed[key] = versions = [];
                if (versions.Count >= 128) throw Invalid();
                versions.Add(version);
                continue;
            }
            // Kernels may have several installed versions. Avoid comparing RPM versions as strings.
            string current = installed.TryGetValue(key, out var prior) ? string.Join(", ", prior) : "unknown";
            if (!long.TryParse(parts[4], out long size) || size < 0) throw Invalid();
            var id = (parts[0], parts[1], version);
            string repo = packages.TryGetValue(id, out var existing) ? existing.Repository + "," + parts[3] : parts[3];
            if (repo.Length > 4096) throw Invalid();
            packages[id] = new(parts[0], parts[1], current, version, repo, DownloadBytes: size);
        }
        if (!complete || installed.Count == 0) throw Invalid();
        return new(Name, false, PackageProviders.Ordered(packages.Values), reboot == true) { RebootKnown = reboot != null };
        static InvalidDataException Invalid() => new("Incomplete or unexpected DNF package list.");
    }
}
