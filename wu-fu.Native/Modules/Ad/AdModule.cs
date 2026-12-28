using System.Net;
using System.Text.RegularExpressions;

namespace WuFu.Native;

internal sealed class AdModule : IUpdateModule, IInventoryDiscovery, IAgentDeployment, IAgentRemoval, IUpdateInstaller
{
    private readonly Func<DomainScope, IEnumerable<DomainComputer>> read;
    private readonly Func<string, CancellationToken, Task>? ensure;
    private readonly Func<string?> joinedDomain;
    private readonly List<DomainScope> domains = [];
    private Target[] staticTargets = [];
    private string[] requestedNames = [];
    private string? directoryCredential;
    public string? DiscoveryLabel => domains.Count > 0 ? "Refresh AD" : requestedNames.Length == 0 ? "Discover AD" : null;

    public AdModule() : this(ActiveDirectory.Read, CredentialPrompt.EnsureAsync) { }

    internal AdModule(Func<DomainScope, IEnumerable<DomainComputer>> read,
        Func<string, CancellationToken, Task>? ensure = null, Func<string?>? joinedDomain = null)
    {
        this.joinedDomain = joinedDomain ?? ActiveDirectory.JoinedDomain;
        this.read = read;
        this.ensure = ensure;
    }

    public string DisplayName => "Active Directory";
    public string Settings(Options o) =>
        $"RDA {o.Port} Upgrade {(o.NoUpgrade ? "off" : "auto")} Deploy {(o.DeployMissing ? "auto" : "manual")}";
    public string Describe(Target host) => host.Local ? "Local" : "Kerberos";
    public Task<Assessment?> ShowHostAsync(Target host, Options options, CancellationToken ct, bool remove = false,
        Action<Target, Assessment>? pairingChanged = null)
        => HostMenu.Run(host, options, ct, remove, pairingChanged);
    public Task<Assessment> AssessAsync(Target host, Options options, Action<string, string?> report, CancellationToken ct)
        => Remote.Assess(host, options, report, ct);

    public async Task<Assessment> DeployAsync(Target host, Options options, Action<string, string?> report, CancellationToken ct)
        => await Remote.Manage(host, options, Mode.Deploy, report, ct)
            ?? throw new InvalidDataException("Deployment did not verify the RDA.");

    public Task<Assessment> UninstallAsync(Target host, Options options, Action<string, string?> report,
        Guid? unusedTicket, CancellationToken ct)
        => Remote.Uninstall(host, options, report, ct, afterJob: true, unusedTicket: unusedTicket);

    public async Task<ScanResult?> ScanAsync(Target host, Options options, Action<string, string?> report, CancellationToken ct)
    {
        if (!host.Local) return await Remote.Scan(host, options, report, ct);
        host.ReportedWindows = WindowsBuild.Local();
        report("Scanning Windows Update", "local");
        return await Task.Run(() => WindowsUpdate.Run(new("search", options.Route)), ct).WaitAsync(TimeSpan.FromMinutes(30), ct);
    }

    public async Task<ScanResult> InstallAsync(Target host, Options options, UpdateRoute route, PatchId[] updates,
        bool restart, Action<string> progress, CancellationToken ct, Guid? operation = null, bool reconnect = false,
        RestorePolicy restore = RestorePolicy.Off)
    {
        if (!host.Local) return await Remote.Install(host, options, route, updates, restart, progress, ct, operation, reconnect, restore);
        var request = new Request("install-stream", route, Updates: updates, Restart: restart, Restore: restore);
        var result = await Task.Run(() => reconnect ? WindowsUpdate.RecoverLocal(request, progress) :
            WindowsUpdate.Run(request, progress), ct);
        host.ReportedWindows = WindowsBuild.Local();
        return result;
    }

    public Task<ScanResult> RestartAsync(Target host, Options options, ScanResult installed, bool pendingOnly, bool alwaysRestart,
        UpdateCycle? cycle, InstallHistory history, Action<string> progress, CancellationToken ct, BootMarker? previous = null, Action<BootMarker>? record = null)
    {
        ct.ThrowIfCancellationRequested();
        if (installed.RestartScheduled || (pendingOnly ? !installed.RebootRequired :
            installed.Error != null || installed.Warning != null || !(installed.Installed || installed.Remaining != null)))
            throw new InvalidOperationException("Missing completed pass or pending restart.");
        if (!host.Local) return Remote.Restart(host, options, installed, pendingOnly, progress, ct, previous, record,
            reachable => history.Recorder?.Change(host, h => h.Probe(reachable, DateTimeOffset.UtcNow), save: false));
        if (previous != null) throw new InvalidOperationException("Verify local restart and sign-in continuation manually.");
        if (pendingOnly && !WindowsUpdate.PendingRestart())
            throw new InvalidOperationException("Windows Update no longer reports a pending restart. Rescan.");
        record?.Invoke(new(WindowsUpdate.BootTime(), Guid.Empty));
        if (!pendingOnly && (installed.Remaining != null || cycle != null || history.Progress?.RemoveCompleted == true))
            LocalResume.Schedule(installed, progress, options.Retry, options.ForceReplication, alwaysRestart, cycle, history);
        else
        {
            if (host.IsDc) progress("Local AD DC restarts last. Verify AD, DNS and replication manually after restart.");
            WindowsRestart.ScheduleLocal(progress);
        }
        return Task.FromResult(installed with { RestartScheduled = true, Error = null, Warning = null, RestartVerified = false });
    }

    internal static bool IsName(string value) => value.Length <= 253 &&
        value.Split('.').All(x => Regex.IsMatch(x, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z"));

    internal static void ValidateAddress(string value)
    {
        if (!IsName(value) || IPAddress.TryParse(value, out _) || value.All(c => char.IsAsciiDigit(c) || c == '.') ||
            value.Split('.')[0].Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ||
            value.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Invalid AD computer '{value}'. Use a domain DNS name or --local for this PC.");
    }

    public async Task LoadInventoryAsync(Options options, IReadOnlyList<InventorySection> sections,
        string[] requested, bool local, CancellationToken ct)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        requestedNames = requested;
        directoryCredential = options.DirectoryCredential;
        var addresses = new Dictionary<string, string>(comparer);
        var credentials = new Dictionary<string, string>(comparer);
        var groups = new Dictionary<string, HashSet<string>>(comparer);
        foreach (var section in sections)
        {
            string token = section.Name;
            switch (section.Kind)
            {
                case "domain":
                    var scope = new DomainScope(token);
                    if (domains.Any(d => comparer.Equals(d.Name, token)))
                        throw new ArgumentException($"Duplicate [domain:{token}].");
                    foreach (var (key, value) in section.Fields) scope.Set(key, value);
                    if (scope.Credential == null && directoryCredential != null) scope.Set("credential", directoryCredential);
                    domains.Add(scope);
                    break;
                case "host":
                    ValidateAddress(token);
                    if (addresses.ContainsKey(token)) throw new ArgumentException($"Duplicate [host:{token}].");
                    foreach (var (key, value) in section.Fields)
                    {
                        if (key == "address" && addresses.TryAdd(token, value))
                        {
                            ValidateAddress(value);
                            continue;
                        }
                        if (key == "credential" && Options.IsCredential(value) && credentials.TryAdd(token, value)) continue;
                        throw new ArgumentException($"Invalid or duplicate field '{key}' in [host:{token}]. Use address and credential.");
                    }
                    if (!addresses.ContainsKey(token)) throw new ArgumentException($"Missing address in [host:{token}].");
                    break;
                case "group":
                    foreach (var (key, value) in section.Fields)
                    {
                        if (key != "hosts") throw new ArgumentException($"Expected hosts in [group:{token}].");
                        foreach (var host in value.Split(',', StringSplitOptions.TrimEntries))
                        {
                            ValidateAddress(host);
                            if (!groups.TryGetValue(host, out var membership)) groups[host] = membership = new(comparer);
                            membership.Add(token);
                        }
                    }
                    break;
                default: throw new ArgumentException($"Unsupported AD section [{section.Kind}:{token}].");
            }
        }

        IEnumerable<string> names = groups.Count > 0 ? groups.Keys : addresses.Keys;
        if (domains.Count == 0 && requested.Length > 0) names = requested;
        var targets = options.Targets;
        if (!names.Any() && domains.Count == 0 && options.Mode is not (Mode.Scan or Mode.Assess))
            throw new ArgumentException("No remote hosts specified.");
        if (local || (!names.Any() && domains.Count == 0))
            targets.Add(new(Environment.MachineName, Environment.MachineName, true, [])
                { ReportedRole = MachineRole.Local(), ReportedWindows = WindowsBuild.Local() });
        var endpoints = new HashSet<string>(comparer);
        foreach (string host in names.Distinct(comparer))
        {
            string address = addresses.GetValueOrDefault(host, host);
            ValidateAddress(address);
            if (!endpoints.Add(address))
                throw new ArgumentException($"Multiple hosts point to '{address}'. Use one host token across groups.");
            targets.Add(new(host, address, false, groups.GetValueOrDefault(host)?.ToArray() ?? [],
                credentials.GetValueOrDefault(host)));
        }

        staticTargets = targets.ToArray();

        // Prompts are serialized on the UI path, never inside parallel assessment or scan workers.
        var checkedNames = new HashSet<string>(comparer);
        async Task Ensure(string? reference)
        {
            if (ensure != null && !options.Plain && reference != null && checkedNames.Add(reference))
                await ensure(reference, ct);
        }
        foreach (var domain in domains) await Ensure(domain.Credential);
        if (domains.Count == 0 && requested.Length == 0 && options.Mode == Mode.Scan) await Ensure(directoryCredential);
        if (domains.Count > 0) await ExpandDomains(targets, domains, requested, ct, startup: true);
        foreach (var host in targets.Where(h => h.SkipReason == null)) await Ensure(host.Credential);
    }

    public async Task<Target[]> DiscoverAsync(CancellationToken ct)
    {
        if (DiscoveryLabel == null) throw new InvalidOperationException("Discovery is limited by --host.");
        IReadOnlyList<DomainScope> scopes = domains;
        if (scopes.Count == 0)
        {
            var name = await Task.Run(joinedDomain, ct).WaitAsync(ct);
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException("This PC is not joined to an Active Directory domain.");
            var joined = new DomainScope(name);
            if (directoryCredential != null) joined.Set("credential", directoryCredential);
            scopes = [joined];
        }

        // Rebuild from static definitions so a failed refresh cannot leave a partial inventory.
        var targets = staticTargets.ToList();
        await ExpandDomains(targets, scopes, requestedNames, ct, startup: false);
        return targets.ToArray();
    }

    private async Task ExpandDomains(List<Target> targets, IReadOnlyList<DomainScope> domains,
        string[] requested, CancellationToken ct, bool startup)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var byName = targets.Select((t, i) => (t.Name, i)).ToDictionary(x => x.Name, x => x.i, comparer);
        var byDns = targets.Select((t, i) => (t, i)).Where(x => !x.t.Local)
            .ToDictionary(x => x.t.Address, x => x.i, comparer);
        var seen = new HashSet<string>(comparer);
        foreach (var domain in domains)
        {
            if (startup && !Console.IsOutputRedirected) Console.Error.WriteLine($"Reading AD computers in {domain.BaseDn} ...");
            var results = await Task.Run(() => read(domain).ToArray(), ct).WaitAsync(ct);
            var computers = results.OrderBy(c => c.Dns ?? c.Name, comparer).ToArray();
            if (computers.Length == 0)
                throw new InvalidOperationException($"No computer objects found in {domain.BaseDn}. Check the search base and directory permissions.");
            foreach (var computer in computers)
            {
                var role = MachineRole.FromAccount(domain.Name, computer.AccountFlags);
                string? dns = computer.Dns;
                var path = DirectoryPath.ForComputer(domain.Name, computer.DistinguishedName);
                string? reason = computer.Unavailable(domain.Name);
                if (dns != null && !IsName(dns)) dns = null;
                if (dns != null && !seen.Add(dns))
                    throw new InvalidDataException($"Ambiguous AD inventory. Multiple objects use {dns}.");
                if (dns != null && byDns.TryGetValue(dns, out int index))
                {
                    var existing = targets[index];
                    targets[index] = existing with
                    {
                        GroupPath = path, DirectoryRole = role, DirectoryWindows = computer.WindowsVersion,
                        DirectoryOS = computer.OperatingSystem,
                        Credential = existing.Credential ?? domain.Credential,
                        CredentialDomain = existing.Credential == null && domain.Credential != null ? domain.Name : null,
                        SkipReason = reason
                    };
                    continue;
                }
                string name = dns ?? $"{Dashboard.Clean(computer.Name)} [{computer.Id.ToString("N")[..8]}]";
                if (!byName.TryAdd(name, targets.Count))
                    throw new ArgumentException($"AD name {name} conflicts with an inventory token.");
                if (dns != null) byDns.Add(dns, targets.Count);
                targets.Add(new(name, dns ?? "", false, [],
                    domain.Credential, reason, path) { CredentialDomain = domain.Credential == null ? null : domain.Name,
                        DirectoryRole = role, DirectoryWindows = computer.WindowsVersion,
                        DirectoryOS = computer.OperatingSystem });
            }
        }
        if (requested.Length == 0) return;
        var selected = new HashSet<int>();
        foreach (var name in requested)
        {
            if (!byName.TryGetValue(name, out int i) && !byDns.TryGetValue(name, out i))
                throw new ArgumentException($"'{name}' is outside the configured inventory. Use a listed FQDN or host token.");
            selected.Add(i);
        }
        var subset = targets.Where((t, i) => t.Local || selected.Contains(i)).ToArray();
        targets.Clear();
        targets.AddRange(subset);
    }
}
