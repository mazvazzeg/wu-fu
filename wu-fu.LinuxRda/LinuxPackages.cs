using System.Diagnostics;
using System.Text;
using WuFu.Native;

namespace WuFu.Linux;

internal interface ILinuxPackages
{
    Guid Boot { get; }
    Task<LinuxAssessment> Inventory(CancellationToken ct);
    Task<LinuxResult> Run(PatchId[]? selection, Action<string> progress, Action<string> diagnostic, CancellationToken ct,
        LinuxPolicy policy = default, bool preview = false, string[]? approved = null);
    Task Restart(CancellationToken ct);
}

internal delegate Task<int> PackageCommand(string path, string[] arguments, Action<string> stdout,
    Action<string> stderr, CancellationToken ct);

internal sealed class LinuxPackages(PackageCommand? run = null) : ILinuxPackages
{
    private readonly PackageCommand execute = run ?? Execute;
    public Guid Boot => Guid.Parse(File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim());

    public async Task<LinuxAssessment> Inventory(CancellationToken ct) =>
        LinuxAssessment.Parse(await Query(LinuxCommands.Inventory, ct)) with { Privilege = "Linux RDA (root)" };

    public async Task Restart(CancellationToken ct) =>
        _ = await Query("/usr/sbin/shutdown -r +1", ct);

    public async Task<LinuxResult> Run(PatchId[]? selection, Action<string> progress, Action<string> diagnostic, CancellationToken ct,
        LinuxPolicy policy = default, bool preview = false, string[]? approved = null)
    {
        var provider = PackageProviders.Detect((await Inventory(ct)).Packages)
            ?? throw new InvalidOperationException("No APT or DNF provider.");
        Task<PackageScan> Scan() => PackageProviders.Scan(provider,
            (q, token) => Query(q == PackageQuery.RefreshApt ? LinuxCommands.RefreshWithDiagnostics : LinuxCommands.QueryFor(q),
                token, diagnostic, q == PackageQuery.RefreshApt ? "APT index refresh" : provider.Name + " package listing"),
            true, policy, progress, ct);
        var scan = await Scan();
        if (selection == null) return LinuxResult.From(scan);

        var selected = PackageInstall.Resolve(scan, selection);
        bool partial = scan.PartialRepositories;
        AptPreview.Plan? plan = null;
        if (provider is AptProvider)
        {
            async Task<string?> Simulate(string[] args)
            {
                var simulation = new StringBuilder();
                void Output(string line)
                {
                    if (line.StartsWith("Remv ") || line.StartsWith("Purg ") ||
                        line.StartsWith("Inst ") || line.StartsWith("0 upgraded,"))
                    {
                        if (simulation.Length > 512 * 1024) throw new InvalidDataException("APT preview too large.");
                        simulation.AppendLine(line);
                    }
                }
                var issues = new PackageDiagnostics(diagnostic, issue: diagnostic);
                int status = partial
                    ? await execute("/bin/sh", ["-c", LinuxCommands.PartialAptInstall, "wu-fu", .. args], Output, issues.Read, ct)
                    : await execute("/usr/bin/apt-get", args, Output, issues.Read, ct);
                if (status == 100 && issues.DependencyConflict) return null;
                if (status != 0) throw new InvalidOperationException($"APT simulation failed ({status}). {issues.Hint}");
                return simulation.ToString();
            }
            plan = await AptPreview.Resolve(selected, Simulate, progress);
            foreach (string name in plan.Removals) diagnostic("APT would remove " + name);
            selected = plan.Selected;
            if (plan.Skipped.Length != 0) policy = policy with { AptAllowRemovals = false };
        }
        if (preview) return LinuxResult.From(scan) with { Offers = [], Removals = plan?.Removals ?? [] };
        if (approved != null) AptPreview.Verify(approved, plan?.Removals ?? []);
        if (selected.Length == 0) return LinuxResult.From(scan) with { Packages = plan!.Skipped };
        string command = PackageInstall.Command(provider, scan, selected, policy, progress);
        foreach (var item in selected) diagnostic($"Selected {item.Name}:{item.Architecture}={item.Candidate}");
        progress($"{provider.Name} | Installing {selected.Length} packages and required dependencies");
        var parser = new PackageProgress(provider.Name, progress);
        // Execute the selected provider directly. Only locally resolved, validated
        // specifications are accepted. Package script output never goes on the wire.
        string[] words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var errors = new PackageDiagnostics(diagnostic);
        void Read(string line)
        {
            lock (parser)
            {
                parser.Read(line);
                errors.Read(line);
            }
        }
        int exit = partial && provider is AptProvider
            ? await execute("/bin/sh", ["-c", LinuxCommands.PartialAptInstall, "wu-fu", .. PackageInstall.AptArguments(words)], Read, Read, ct)
            : await execute(words[0], words[1..], Read, Read, ct);
        diagnostic($"{provider.Name} exited {exit}");
        progress($"{provider.Name} | Verifying installed versions");
        string inventory = await Query(provider.Name == "APT" ? LinuxCommands.DpkgInventory : LinuxCommands.RpmInventory,
            ct, diagnostic, provider.Name + " version verification");
        var packages = PackageInstall.Verify(provider.Name, inventory, plan?.Ids ?? selection);
        int count = packages.Count(p => p.Installed);
        for (int i = 0; i < packages.Length; i++)
            diagnostic($"{(packages[i].Installed ? "Verified" : "NOT verified")} {selected[i].Name}:{selected[i].Architecture}={selected[i].Candidate}");
        string? failure = exit != 0 || count != selected.Length
            ? $"{provider.Name} exited {exit}. Verified {count}/{selected.Length} versions. {errors.Hint}" : null;
        try { scan = await Scan(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failure = (failure + " Verification rescan failed. Rescan before continuing.").Trim();
        }
        return LinuxResult.From(scan) with { Packages = plan?.Receipts(selection, packages) ?? packages, Error = failure,
            PartialRepositories = partial || scan.PartialRepositories };
    }

    // Only the built-in inventory and package query scripts use the shell.
    private async Task<string> Query(string script, CancellationToken ct, Action<string>? diagnostic = null,
        string stage = "Linux command")
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        var data = new StringBuilder();
        bool overflow = false;
        bool refresh = script == LinuxCommands.RefreshWithDiagnostics;
        var errors = new PackageDiagnostics(diagnostic, refresh, diagnostic);
        void ReadError(string line) { lock (errors) errors.Read(line); }
        int exit = await execute("/bin/sh", ["-c", script.Replace("\r", "")], line =>
        {
            // apt-get prints Err: and the following reason on stdout, then
            // writes its final E: summary to stderr. Never log inventory data.
            if (refresh) { ReadError(line); return; }
            if (data.Length + line.Length > 16 * 1024 * 1024) overflow = true;
            else data.AppendLine(line);
        }, ReadError, limit.Token);
        if (exit != 0) throw new InvalidOperationException($"{stage} failed (exit {exit}). {errors.Hint}");
        if (overflow) throw new InvalidOperationException($"{stage} exceeded the output limit.");
        return data.ToString();
    }

    private static async Task<int> Execute(string path, string[] arguments, Action<string> stdout,
        Action<string> stderr, CancellationToken ct)
    {
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true
        };
        info.Environment["LC_ALL"] = "C";
        info.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Cannot start package manager.");
        child.StandardInput.Close();
        static async Task Drain(StreamReader stream, Action<string> read)
        {
            while (await stream.ReadLineAsync() is { } line) read(line);
        }
        var output = Drain(child.StandardOutput, stdout);
        var errors = Drain(child.StandardError, stderr);
        try { await child.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            throw;
        }
        await Task.WhenAll(output, errors);
        return child.ExitCode;
    }
}
