using Renci.SshNet;

namespace WuFu.Native;

internal sealed class PackageSession(SshClient client, IPackageProvider provider, string elevation,
    string? password, Action<string> progress, LinuxPolicy policy = default, Target? host = null)
{
    private readonly RepositoryWarnings warnings = new();
    internal async Task<PackageScan> Scan(CancellationToken ct)
    {
        try
        {
            return await PackageProviders.Scan(provider,
                (query, token) => SshPackageQueries.Run(client, query, elevation, password, token, warnings.Record),
                elevation != "none", policy, progress, ct);
        }
        finally { if (host != null) host.RepositoryIssues = warnings.Snapshot(); }
    }

    private const string Boot = "cat /proc/sys/kernel/random/boot_id";
    internal async Task<BootMarker> ReadBoot(CancellationToken ct)
    {
        var result = await SshTransport.Execute(client, Boot, null, ct);
        if (!result.Success || !Guid.TryParseExact(result.Text.Trim(), "D", out var id) || id == Guid.Empty)
            throw new InvalidDataException("Could not verify the Linux boot ID.");
        return new(id.ToString("D"), Guid.Empty);
    }

    private Task<(bool Success, string Text)> Privileged(string fixedCommand, CancellationToken ct, bool install = false)
    {
        // Only built-in operations and validated version specs. No shell metacharacters in specs.
        string command = SshPackageQueries.Elevate(fixedCommand, elevation, password);
        return SshTransport.Execute(client, command, password, ct, packageQuery: true,
            progress: install ? new PackageProgress(provider.Name, progress) : null);
    }

    internal async Task ScheduleRestart(CancellationToken ct)
    {
        if (!(await Privileged("/usr/sbin/shutdown -r +1", ct)).Success)
            throw new InvalidOperationException("Linux rejected the restart. Check shutdown and elevation permissions.");
    }

    internal async Task<AptPreview.Plan> Preview(PackageScan scan, LinuxPackage[] selected, CancellationToken ct)
    {
        if (provider is not AptProvider) return new(selected, [], []);
        var executable = scan.PartialRepositories ? "/bin/sh -c " + SshPackageQueries.Quote(LinuxCommands.PartialAptInstall) +
            " wu-fu " : "/usr/bin/env LC_ALL=C /usr/bin/apt-get ";
        async Task<string?> Simulate(string[] args)
        {
            var diagnostics = new WuFu.Linux.PackageDiagnostics(null);
            var command = SshPackageQueries.Elevate(executable + string.Join(' ', args), elevation, password);
            var result = await SshTransport.Execute(client, command, password, ct, packageQuery: true, diagnostics: diagnostics.Read);
            if (result.Success) return result.Text;
            if (diagnostics.DependencyConflict) return null;
            throw new InvalidOperationException("APT simulation failed. " + diagnostics.Hint);
        }
        return await AptPreview.Resolve(selected, Simulate, progress);
    }

    internal async Task<PackageScan> Install(PatchId[] requested, bool verifyOnly, CancellationToken ct, string[]? approved = null)
    {
        if (elevation == "none" && !verifyOnly)
            throw new InvalidOperationException("Linux updates require root, sudo or su. Configure elevation with F4.");
        string name = provider.Name;
        var before = await ReadBoot(ct);
        bool success = true;
        bool partial = false;
        AptPreview.Plan? plan = null;
        if (!verifyOnly)
        {
            progress($"{name} | Rechecking selected versions");
            var scan = await Scan(ct);
            var selected = PackageInstall.Resolve(scan, requested);
            if (provider is AptProvider) plan = await Preview(scan, selected, ct);
            if (approved != null) AptPreview.Verify(approved, plan?.Removals ?? []);
            if (plan != null) selected = plan.Selected;
            if (selected.Length == 0) return scan with { Packages = plan!.Skipped };
            partial = scan.PartialRepositories;
            var transaction = plan?.Skipped.Length > 0 ? policy with { AptAllowRemovals = false } : policy;
            string command = PackageInstall.Command(provider, scan, selected, transaction, progress);
            if (partial && provider is AptProvider)
                command = "/bin/sh -c " + SshPackageQueries.Quote(LinuxCommands.PartialAptInstall) +
                    " wu-fu " + string.Join(' ', PackageInstall.AptArguments(command.Split(' ')));
            foreach (var item in selected) progress($"{name} | Selected {item.Summary}");
            progress($"{name} | Installing {selected.Length} package(s) and required dependencies");
            ct.ThrowIfCancellationRequested();
            success = (await Privileged(command, ct, install: true)).Success;
        }
        progress($"{name} | Verifying installed versions");
        var data = await SshTransport.Execute(client, name == "APT" ? LinuxCommands.DpkgInventory : LinuxCommands.RpmInventory, null, ct, packageQuery: true);
        if (!data.Success) throw new InvalidOperationException("Package verification failed. Check this host before retrying.");
        var attempted = plan?.Ids ?? requested;
        var receipts = PackageInstall.Verify(name, data.Text, attempted);
        int count = receipts.Count(r => r.Installed);
        progress($"{name} | Verified {count}/{attempted.Length} installed");
        var result = await Scan(ct);
        string? error = !success ? $"{name} transaction failed. Verified {count}/{attempted.Length}. Check package logs." :
            count != attempted.Length ? $"Verified {count}/{attempted.Length} versions. Check this host before retrying." :
            await ReadBoot(ct) != before ? "Linux restarted during installation. Verify the host." : null;
        if (error == null)
            progress($"Install {count}/{attempted.Length} verified | {name} | phase 100% | overall 100%");
        return result with { Packages = plan?.Receipts(requested, receipts) ?? receipts, Installed = error == null, InstallBoot = before, Error = error,
            PartialRepositories = partial || result.PartialRepositories };
    }
}
