using System.Net;
using System.Text.RegularExpressions;

namespace WuFu.Native;

internal sealed partial class AdModule : IUpdateModule, IInventoryDiscovery, IAgentDeployment, IAgentRemoval, IUpdateInstaller
{
    private readonly Func<DomainScope, IEnumerable<DomainComputer>> read;
    private readonly Func<string, CancellationToken, Task>? ensure;
    private readonly Func<string?> joinedDomain;
    private readonly List<DomainScope> domains = [];
    private Target[] staticTargets = [];
    private string[] requestedNames = [];
    private string? directoryCredential;
    public string? DiscoveryLabel => requestedNames.Length > 0 && staticTargets.Any(t => !t.Local && !t.UsesKerberos) ? null :
        domains.Count > 0 ? "Refresh AD" : requestedNames.Length == 0 ? "Discover AD" : null;

    public AdModule() : this(ActiveDirectory.Read, CredentialPrompt.EnsureAsync) { }

    internal AdModule(Func<DomainScope, IEnumerable<DomainComputer>> read,
        Func<string, CancellationToken, Task>? ensure = null, Func<string?>? joinedDomain = null)
    {
        this.joinedDomain = joinedDomain ?? ActiveDirectory.JoinedDomain;
        this.read = read;
        this.ensure = ensure;
    }

    public string DisplayName => "Active Directory";
    public string Settings(Options o) => o.Targets.All(t => t.Ssh != null) ? $"APT / DNF   RDA {o.Port}   F4 Host keys" :
        o.Targets.Any(t => t.AgentOnly) && o.Targets.All(t => t.Local || t.AgentOnly)
        ? $"RDA {o.Port} Agent only  Upgrade {(o.NoUpgrade ? "off" : "auto")}" :
        $"RDA {o.Port} Upgrade {(o.NoUpgrade ? "off" : "auto")} Deploy {(o.DeployMissing ? "auto" : "manual")}";
    public string Describe(Target host) => host.Ssh is { } ssh ? $"SSH port {ssh.Port} ({ssh.Elevation})" :
        host.Local ? "Local" : host.AgentOnly ? "Agent only" : "Kerberos";
    public Task<Assessment?> ShowHostAsync(Target host, Options options, CancellationToken ct, bool remove = false,
        Action<Target, Assessment>? pairingChanged = null)
        => host.Ssh != null ? throw new InvalidOperationException(SshProvider.NoAgent) :
            HostMenu.Run(host, options, ct, remove, pairingChanged);
    public Task<Assessment> AssessAsync(Target host, Options options, Action<string, string?> report, CancellationToken ct,
        ConfirmHostKey? confirmKey = null)
        => host.Ssh == null ? Remote.Assess(host, options, report, ct) :
            LinuxPairing.Find(host) is { } pair ? LinuxClient.Assess(host, options, pair, report, ct) :
            SshProvider.Assess(host, report, ct, confirmKey: confirmKey);

    public async Task<Assessment> DeployAsync(Target host, Options options, Action<string, string?> report, CancellationToken ct)
        => host.Ssh != null ? await SshProvider.Deploy(host, options, report, ct) :
            await Remote.Manage(host, options, Mode.Deploy, report, ct)
            ?? throw new InvalidDataException("Deployment did not verify the RDA.");

    public Task<Assessment> UninstallAsync(Target host, Options options, Action<string, string?> report,
        Guid? unusedTicket, CancellationToken ct)
        => host.Ssh != null ? throw new InvalidOperationException(SshProvider.NoAgent) :
            Remote.Uninstall(host, options, report, ct, afterJob: true, unusedTicket: unusedTicket);

    public async Task<ScanResult?> ScanAsync(Target host, Options options, Action<string, string?> report, CancellationToken ct,
        ConfirmHostKey? confirmKey = null)
    {
        if (host.Ssh != null && LinuxPairing.Find(host) is { } pair)
            return await LinuxClient.Scan(host, options, pair, report, ct);
        if (host.Ssh != null)
            return (await SshProvider.Scan(host, report, ct, confirmKey: confirmKey, policy: options.Route.Linux) as PackageScan)?.WithRoute(options.Route);
        if (!host.Local) return await Remote.Scan(host, options, report, ct);
        host.ReportedWindows = WindowsBuild.Local();
        report("Scanning Windows Update", "local");
        return await Task.Run(() => WindowsUpdate.Run(new("search", options.Route)), ct).WaitAsync(TimeSpan.FromMinutes(30), ct);
    }

    public async Task<ScanResult> InstallAsync(Target host, Options options, UpdateRoute route, PatchId[] updates,
        bool restart, Action<string> progress, CancellationToken ct, Guid? operation = null, bool reconnect = false,
        RestorePolicy restore = RestorePolicy.Off)
    {
        if (host.Ssh != null && LinuxPairing.Find(host) is { } pair)
        {
            pair = await LinuxCertificates.BeforeWork(host, options.Port, pair, ct);
            using var cert = Identity.Controller(false);
            return await new LinuxClient(host, options.Port, pair.Agent, cert, options.Renewals).Install(route, updates,
                operation ?? throw new InvalidOperationException("Missing Linux installation ID."), reconnect, options.Retry, progress, ct);
        }
        if (host.Ssh != null) return await SshProvider.Install(host, route, updates, progress, ct, reconnect);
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
        if (host.Ssh != null && LinuxPairing.Find(host) is { } pair)
        {
            async Task<ScanResult> RestartLinux()
            {
                pair = await LinuxCertificates.BeforeWork(host, options.Port, pair, ct);
                using var cert = Identity.Controller(false);
                return await new LinuxClient(host, options.Port, pair.Agent, cert, options.Renewals).Restart(options.Retry, installed,
                    pendingOnly, alwaysRestart, progress, ct, previous, record, reachable =>
                        history.Recorder?.Change(host, h => h.Probe(reachable, DateTimeOffset.UtcNow), save: false));
            }
            return RestartLinux();
        }
        if (host.Ssh != null) return SshProvider.Restart(host, options.Retry, installed, pendingOnly,
            alwaysRestart, progress, ct, previous, record, reachable =>
                history.Recorder?.Change(host, h => h.Probe(reachable, DateTimeOffset.UtcNow), save: false));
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
        directoryCredential = options.DirectoryCredential;
        var custom = new Dictionary<string, Target>(comparer);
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
                    if (!custom.TryAdd(token, ParseCustom(section))) throw new ArgumentException($"Duplicate [host:{token}].");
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

        IEnumerable<string> names = groups.Keys.Union(custom.Keys, comparer);
        // A configured address is an alias for the original pairing token, including
        // on the command line. Never create a second, Kerberos-managed DNS target.
        var aliases = custom.Values.ToLookup(t => t.Address, comparer);
        requestedNames = requested = requested.Select(n =>
        {
            if (custom.ContainsKey(n) || !aliases.Contains(n)) return n;
            if (aliases[n].Count() > 1) throw new ArgumentException($"Ambiguous host address '{n}'.");
            return aliases[n].Single().Name;
        }).ToArray();
        bool agentScope = requested.Length > 0 && requested.All(n => custom.GetValueOrDefault(n) is { UsesKerberos: false });
        if ((domains.Count == 0 || agentScope) && requested.Length > 0) names = requested;
        var targets = options.Targets;
        if (!names.Any() && domains.Count == 0 && options.Mode is not (Mode.Scan or Mode.Assess))
            throw new ArgumentException("No remote hosts specified.");
        if (local || (!names.Any() && domains.Count == 0))
            targets.Add(LocalTarget());
        var endpoints = new HashSet<string>(comparer);
        foreach (string host in names.Distinct(comparer))
        {
            ValidateAddress(host);
            var target = custom.GetValueOrDefault(host) ?? new Target(host, host, false, []);
            if (!endpoints.Add(target.Address))
                throw new ArgumentException($"Multiple hosts point to '{target.Address}'. Use one host token across groups.");
            targets.Add(target with { Groups = groups.GetValueOrDefault(host)?.ToArray() ?? [] });
        }

        staticTargets = targets.ToArray();
        if (agentScope) return;

        // Prompts are serialized on the UI path, never inside parallel assessment or scan workers.
        var checkedNames = new HashSet<string>(comparer);
        async Task Ensure(string? reference)
        {
            if (ensure != null && !options.Plain && reference != null && checkedNames.Add(reference))
                await ensure(reference, ct);
        }
        foreach (var domain in domains) await Ensure(domain.Credential);
        if (domains.Count == 0 && requested.Length == 0 && options.Mode == Mode.Scan && targets.Any(t => t.Ssh == null && !t.AgentOnly))
            await Ensure(directoryCredential);
        if (domains.Count > 0) await ExpandDomains(targets, domains, requested, ct, startup: true);
        foreach (var host in targets.Where(h => h.SkipReason == null && h.UsesKerberos)) await Ensure(host.Credential);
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
                string name = dns ?? $"{Dashboard.Clean(computer.Name)} [{computer.Id.ToString("N")[..8]}]";
                var discovered = new Target(name, dns ?? "", false, [], domain.Credential, reason, path)
                {
                    CredentialDomain = domain.Credential == null ? null : domain.Name, DirectoryRole = role,
                    DirectoryWindows = computer.WindowsVersion, DirectoryOS = computer.OperatingSystem
                };
                if (dns != null && byDns.TryGetValue(dns, out int index))
                {
                    var existing = targets[index];
                    if (existing.Ssh != null)
                    {
                        targets[index] = existing with { DirectorySource = discovered, GroupPath = path };
                        continue;
                    }
                    targets[index] = existing with
                    {
                        DirectorySource = discovered, GroupPath = path, DirectoryRole = role, DirectoryWindows = computer.WindowsVersion,
                        DirectoryOS = computer.OperatingSystem,
                        Credential = existing.AgentOnly ? existing.Credential : existing.Credential ?? domain.Credential,
                        CredentialDomain = !existing.AgentOnly && existing.Credential == null && domain.Credential != null ? domain.Name : null,
                        SkipReason = reason
                    };
                    continue;
                }
                if (!byName.TryAdd(name, targets.Count))
                    throw new ArgumentException($"AD name {name} conflicts with an inventory token.");
                if (dns != null) byDns.Add(dns, targets.Count);
                targets.Add(discovered);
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
