using System.Security.Cryptography;
using System.Text;

namespace WuFu.Native;

internal sealed record LinuxPackage(string Name, string Architecture, string Installed, string Candidate,
    string Repository, bool? Held = null, long? DownloadBytes = null, string? KeptReason = null)
{
    internal string Summary => $"{Name} ({Architecture})  {Installed} -> {Candidate}  {Repository}" +
        (Held == true ? "  HELD" : KeptReason != null ? "  KEPT" : "");
    internal static PatchId Id(string provider, string name, string arch, string version)
    {
        string key = $"{provider}\0{name}\0{arch}\0{version}";
        return new(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16)), 1);
    }

#if WINDOWS
    internal Patch Patch(string provider) => new(Summary, "", "", false, Id(provider, Name, Architecture, Candidate))
        { PackageHeld = Held == true };
#endif
    internal string Details => $"{Summary}" + (KeptReason == null ? "" : $" | {KeptReason}") +
        $" | Hold: {Held switch { true => "yes", false => "no", null => "unknown" }}" +
        $" | Download: {(DownloadBytes is long bytes ? $"{bytes:N0} bytes" : "unknown")} | Classification: unknown";
}

// The queue uses opaque identities. Dispatch resolves them against fresh metadata.
internal sealed record PackageScan(string Provider, bool CachedIndex, LinuxPackage[] Offers, bool RebootMarker)
#if WINDOWS
    : ScanResult(Offers.Select(p => p.Patch(Provider)).ToArray(), RebootMarker,
        Info: new(new(), Provider, "-", "-", "-", false))
#endif
{
    internal bool RebootKnown { get; init; } = Provider == "APT" || RebootMarker;
    internal bool PartialRepositories { get; init; }
    internal bool KeptUnknown { get; init; }
    internal AptHealth? Health { get; init; }
    internal PackageScan WithHealth(AptHealth? health) => this with
    {
        Health = health,
#if WINDOWS
        Warning = health?.Problem == null ? Warning : health.Report,
#endif
    };
    internal const string KeptWarning = "APT | Could not check kept-back packages. Review before installing.";
    internal string? DnfRepositories { get; init; }
    internal const string RepositoryWarning = "WARNING: partial repositories. Updates may be missing.";
#if WINDOWS
    internal HashSet<PatchId> KeptBack { get; init; } = Offers.Where(p => p.KeptReason != null)
        .Select(p => LinuxPackage.Id(Provider, p.Name, p.Architecture, p.Candidate)).ToHashSet();
    internal string Summary => (KeptUnknown ? "KEPT unknown | " : KeptBack.Count == 0 ? "" : $"{KeptBack.Count} kept back | ") +
        (PartialRepositories ? "WARN partial repos | " : "") +
        $"{Offers.Length} pending | {Provider}{(CachedIndex ? " cached" : "")} | reboot {(RebootRequired ? "yes" : RebootKnown ? "no" : "unknown")}";
    internal PackageScan WithRoute(UpdateRoute route) => this with { Info = Info! with { Route = route },
        KeptBack = Packages == null ? KeptBack : KeptBack.Union(Packages.Where(AptPreview.Deferred).Select(p => p.Identity)).ToHashSet() };
#endif
}

internal enum PackageQuery { RefreshApt, ListApt, ListDnf, ListDnf5, PartialApt, PartialDnf, PartialDnf5 }
internal delegate Task<string> RunPackageQuery(PackageQuery query, CancellationToken ct);

internal interface IPackageProvider
{
    string Name { get; }
    string InstallCommand(LinuxPackage[] selected, LinuxPolicy policy = default, string? repositories = null);
    Task<PackageScan> Scan(RunPackageQuery run, bool canRefreshAsRoot, Action<string> progress, CancellationToken ct);
}

internal static class PackageProviders
{
    // Retry only refresh failures. Parsing, authentication, cancellation and
    // transaction errors must never start another install or relax validation.
    internal static async Task<PackageScan> Scan(IPackageProvider provider, RunPackageQuery run,
        bool privileged, LinuxPolicy policy, Action<string> progress, CancellationToken ct)
    {
        bool refreshFailed = false;
        async Task<string> Query(PackageQuery query, CancellationToken token)
        {
            try { return await run(query, token); }
            catch (InvalidOperationException) when (query is PackageQuery.RefreshApt or PackageQuery.ListDnf or PackageQuery.ListDnf5)
            {
                refreshFailed = true;
                throw;
            }
        }
        try { return await provider.Scan(Query, privileged, progress, ct); }
        catch (InvalidOperationException) when (refreshFailed && policy.PartialRepositories)
        {
            ct.ThrowIfCancellationRequested();
            progress($"{provider.Name} | Refresh failed. Retrying with working repositories only");
            PackageScan scan;
            if (provider is AptProvider && privileged)
                scan = AptProvider.Parse(await run(PackageQuery.PartialApt, ct), false, progress);
            else if (provider is DnfProvider dnf)
            {
                var data = await run(provider.Name == "DNF5" ? PackageQuery.PartialDnf5 : PackageQuery.PartialDnf, ct);
                int end = data.IndexOf('\n');
                if (end < 8 || !data.StartsWith("#repos=", StringComparison.Ordinal))
                    throw new InvalidDataException("No usable DNF repositories.");
                string repos = data[7..end].TrimEnd('\r');
                PackageInstall.ValidateRepos(repos);
                scan = dnf.Parse(data[(end + 1)..]) with { DnfRepositories = repos };
            }
            else throw;
            progress($"{provider.Name} | {PackageScan.RepositoryWarning}");
            return scan with { PartialRepositories = true };
        }
    }

    internal static string Arguments(LinuxPackage[] selected, bool apt)
    {
        if (selected.Length == 0) throw new InvalidOperationException("No packages selected.");
        return string.Join(" ", selected.Select(p => PackageInstall.Specification(p, apt)));
    }

    internal static IPackageProvider? Detect(string tools)
    {
        var available = tools.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (available.Contains("apt-get")) return new AptProvider();
        if (available.Contains("dnf5")) return new DnfProvider(true);
        if (available.Contains("dnf")) return new DnfProvider(false);
        return null;
    }

    internal static IEnumerable<string> Lines(string data)
    {
        using var reader = new StringReader(data);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 4096 || line.Any(c => c < ' ' || c > '~'))
                throw new InvalidDataException("Invalid package metadata.");
            if (!string.IsNullOrWhiteSpace(line)) yield return line.Trim();
        }
    }

    internal static LinuxPackage[] Ordered(IEnumerable<LinuxPackage> packages) =>
        packages.OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Architecture, StringComparer.Ordinal).ToArray();
}
