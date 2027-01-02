namespace WuFu.Native;

internal sealed class AptProvider : IPackageProvider
{
    public string Name => "APT";
    public string InstallCommand(LinuxPackage[] selected, LinuxPolicy policy = default, string? repositories = null) =>
        "/usr/bin/env LC_ALL=C DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=a /usr/bin/apt-get -y -q " +
        "-o APT::Status-Fd=2 -o Dpkg::Use-Pty=0 " +
        (policy.AptAllowRemovals ? "" : "--no-remove ") +
        "--only-upgrade -o Dpkg::Options::=--force-confold install " +
        PackageProviders.Arguments(selected, true);

    public async Task<PackageScan> Scan(RunPackageQuery run, bool canRefreshAsRoot, Action<string> progress, CancellationToken ct)
    {
        if (canRefreshAsRoot)
        {
            progress("APT | Refreshing package indexes");
            await run(PackageQuery.RefreshApt, ct);
        }
        progress(canRefreshAsRoot ? "APT | Checking upgrades" : "APT | Checking cached indexes");
        return Parse(await run(PackageQuery.ListApt, ct), !canRefreshAsRoot, progress);
    }

    // LC_ALL=C. Preserve held candidates, which a simulated upgrade can omit.
    internal static PackageScan Parse(string data, bool cached, Action<string>? progress = null)
    {
        var holds = new HashSet<string>(StringComparer.Ordinal);
        var deferred = new Dictionary<string, string>(StringComparer.Ordinal);
        var packages = new List<LinuxPackage>();
        bool unavailable = false;
        bool reboot = false, listing = false, complete = false;
        foreach (var line in PackageProviders.Lines(data))
        {
            if (complete) throw Invalid();
            if (!listing)
            {
                if (line == "#reboot") reboot = true;
                else if (line == "#offers") listing = true;
                else if (line.All(c => char.IsAsciiLetterOrDigit(c) || "+.:-".Contains(c))) holds.Add(line);
                else throw Invalid();
                continue;
            }
            if (line == "#end") { complete = true; continue; }
            if (line == "#kept-unavailable") { unavailable = true; continue; }
            if (line.StartsWith("#kept "))
            {
                var fields = line.Split(' ');
                if (fields.Length is not (3 or 4) || !AptPreview.Valid([fields[1]]) ||
                    fields.Length == 4 && !AptPreview.Valid([fields[3]])) throw Invalid();
                deferred[fields[1]] = fields switch
                {
                    [_, _, "phased"] => "APT is rolling out this update in phases.",
                    [_, _, "kept"] => "APT kept this package back without giving a specific reason.",
                    [_, _, "conflict"] => "APT could not resolve the package dependencies.",
                    [_, _, "removal", var name] => $"Upgrading separately would remove {name}.",
                    [_, _, "Depends:" or "PreDepends:", var name] => $"Unmet dependency on {name}.",
                    [_, _, "Conflicts:", var name] => $"Conflicts with {name}.",
                    [_, _, "Breaks:", var name] => $"Would break {name}.",
                    _ => throw Invalid()
                };
                continue;
            }
            if (line is "Listing..." or "Listing... Done") continue;
            var parts = line.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
            const string from = "[upgradable from: ";
            int slash = parts[0].IndexOf('/');
            if (parts.Length != 4 || slash < 1 || slash == parts[0].Length - 1 ||
                !parts[3].StartsWith(from, StringComparison.Ordinal) || !parts[3].EndsWith(']') ||
                parts[3].Length <= from.Length + 1) throw Invalid();
            string packageName = parts[0][..slash];
            string arch = parts[2];
            packages.Add(new(packageName, arch, parts[3][from.Length..^1], parts[1], parts[0][(slash + 1)..],
                holds.Contains(packageName) || holds.Contains($"{packageName}:{arch}")));
        }
        if (!complete) throw Invalid();
        if (unavailable) progress?.Invoke(PackageScan.KeptWarning);
        if (deferred.Count > 0 && !unavailable)
        {
            var byName = packages.ToLookup(p => p.Name);
            for (int i = 0; i < packages.Count; i++)
            {
                var package = packages[i];
                if (package.Held == true) continue;
                string key = $"{package.Name}:{package.Architecture}";
                if (!deferred.TryGetValue(key, out string? reason) &&
                    (byName[package.Name].Count() != 1 || !deferred.TryGetValue(package.Name, out reason))) continue;
                packages[i] = package with { KeptReason = reason };
                progress?.Invoke($"APT | KEPT {key} | {reason}");
            }
        }
        return new("APT", cached, PackageProviders.Ordered(packages), reboot) { KeptUnknown = unavailable };
        static InvalidDataException Invalid() => new("Incomplete or unexpected APT package list.");
    }
}
