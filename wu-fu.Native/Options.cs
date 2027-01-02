using System.Text.RegularExpressions;

namespace WuFu.Native;

internal enum Mode { Scan, Deploy, Inspect, Repair, Reset, Connect, Assess, Enroll, ForgetAgent }
internal sealed record Target(string Name, string Address, bool Local, string[] Groups, string? Credential = null,
    string? SkipReason = null, string[]? GroupPath = null)
{
    public bool Custom { get; init; }
    public bool AgentOnly { get; init; }
    internal SshSettings? Ssh { get; init; }
    internal SshPin? RequiredKey { get; init; }
    internal string? RequiredLinuxAgent { get; init; }
    internal bool LinuxBindingSet { get; init; }
    internal volatile bool LinuxEnrolled;
    internal volatile int LinuxRdaPort;
    internal volatile LinuxAssessment? Linux;
    internal volatile string[] RepositoryIssues = [];
    internal volatile SshPin? OfferedKey;
    internal bool UsesKerberos => !Local && !AgentOnly && Ssh == null;
    internal Target? DirectorySource { get; init; }
    public MachineRole? DirectoryRole { get; init; }
    internal string? CredentialDomain { get; init; }
    public string? DirectoryOS { get; init; }
    public Version? DirectoryWindows { get; init; }
    public volatile WindowsBuild? ReportedWindows;
    public volatile Version? ReportedAgent;

    internal void RecordVersions(Reply reply)
    {
        if (Local || reply.Protocol != 1 || reply.Error != null ||
            !Version.TryParse(reply.Version, out var agent) || agent.Revision < 0) return;
        ReportedAgent = agent;
        ReportedWindows = Version.TryParse(reply.WindowsVersion, out var os) && os.Build > 0
            ? new(os, WindowsBuild.ValidRelease(reply.WindowsRelease)) : null;
    }

    internal string WindowsLabel(bool compact = false, bool release = false)
    {
        if (Ssh != null) return Linux?.ShortName ?? "Linux";
        var reported = ReportedWindows;
        var os = reported?.Number ?? DirectoryWindows;
        if (os == null) return "-";
        string version = compact ? os.Build + (os.Revision < 0 ? "" : "." + os.Revision) : os.ToString();
        if (reported == null) version += " AD";
        if (!release) return version;
        var name = reported?.Release ?? (DirectoryWindows == null || DirectoryWindows.Build == os.Build
            ? WindowsBuild.ShortName(os.Build, DirectoryOS) : null);
        if (name == null) return version;
        return compact ? $"{name} {version}" : $"{version} ({name})";
    }

    private Version? AgentVersion(string? fallback) => Local ? null :
        ReportedAgent ?? (Version.TryParse(fallback, out var agent) && agent.Revision >= 0 ? agent : null);

    internal string AgentLabel(string? fallback = null) => Ssh != null ? ReportedAgent?.ToString() ?? "SSH" : Local ? "local" : AgentVersion(fallback)?.ToString() ?? "-";
    internal bool Outdated(string? fallback = null) => AgentVersion(fallback) is { } version && version < Build.AgentVersion;

    internal string VersionDetails(string? fallback = null) => Ssh != null ? Ssh.Details(this) :
        $"Windows {WindowsLabel(release: true)} | RDA {AgentLabel(fallback)}" +
        (string.IsNullOrWhiteSpace(DirectoryOS) ? "" : " | AD OS: " + Dashboard.Clean(DirectoryOS));

    public volatile MachineRole? ReportedRole;
    public volatile DcHealth? Health;
    public volatile DcAssessment? Baseline;
    public bool IsDc => DirectoryRole?.IsDc == true || ReportedRole?.IsDc == true;
    public string RoleDetails => RoleName +
        (Baseline is { } before ? " | " + before.Details : "") +
        (Health is { } after ? " | After restart: " + Dashboard.Clean(after.Details) : "");
    public string RoleName
    {
        get
        {
            var reported = ReportedRole;
            string description = reported?.Details ?? DirectoryRole?.Details ?? "Role not yet verified";
            if (DirectoryRole != null && reported != null && reported != DirectoryRole)
                description += $" (AD inventory: {DirectoryRole.Description})";
            return Dashboard.Clean(description);
        }
    }

    public string? CredentialTarget => Credential == null || Ssh != null ? null : "wu-fu/" + Credential;
    public string Label => SkipReason != null || Name.Equals(Address, StringComparison.OrdinalIgnoreCase)
        ? Name : $"{Name} ({Address})";
}
internal sealed partial class Options
{
    internal ReportMail Mail { get; } = new();
    public const string Help = """
        Usage: wu-fu.exe [--review | --scan] [--local] [--host NAME] [--config FILE] [--port N]
          Default       Built-in AD module. Review wu-fu.conf beside wu-fu.exe. Space marks hosts or groups.
                        D discovers the joined domain or refreshes configured AD scopes.
                        Insert adds a custom host. Delete removes one. C assigns a domain or SSH login.
                        Linux: management=ssh. Scan APT/DNF over SSH or deploy the x64 systemd RDA with P.
                        Enter reviews updates. F4 manages SSH or pairs a manual RDA. F2 opens agent logs.
                        Verify each new fingerprint independently. Y saves and continues. N or Esc skips.
                        Shift+F9 reviews and saves changes.
                        Left/Right fold or expand groups. Space marks and advances.
                        / filters by status, name or address. Try DTSRV01* or 192.168.1.*. Esc clears.
                        Hidden marks are kept and excluded from tree actions.
                        F10 quits. AD DC identifies domain controllers. F3 or I shows role and health.
                        A assesses in the tree. F3 or I shows details. 1 marks deploy/upgrade, 2 scan-ready.
                        P deploys or upgrades remote agents. Confirm with Y. No scan.
                        F9 opens Hosts, Updates, Plans, History and Options. J reviews an interrupted plan.
                        Plans saves named host sequences. Load one to scan and install in order.
          --run-plan NAME   Run a saved queue unattended, honoring its remove-completed setting.
          --restart         With --run-plan, also authorize reboots under restart_policy.
                        U uninstalls RDAs on marked hosts, or the highlighted computer if none are marked.
                        A assesses and S scans. With no visible marks, host actions use the highlighted computer.
                        Space marks hosts, groups, updates or HOLD entries.
                        Tree and update review: + marks all, - clears, * inverts. Use main keys or keypad.
                        Held updates stay unmarked.
                        F5 adds JOB, F6 adds HOLD. Shift with either allows reboot.
                        F2 offers fresh scans or exact updates in both tree and review.
                        F7 edits both sections. F8 pauses/resumes dispatch. Active steps finish.
                        Space marks updates. Tab moves marks immediately. Esc clears marks.
                        Without marks Tab transfers a waiting host or update. R changes reboot permission.
                        + moves up, - moves down, Delete removes a waiting host or exact update.
                        In F7, use F2 to start all or marked HOLD hosts when idle. * inverts HOLD marks.
                        F2 opens available actions. F9 shows unavailable actions and explains why.
                        In F7, F2 > Remove completed work sets cleanup. S saves marked HOLD hosts.
                        Manual updates default to skip. Force tries silent installation and respects license settings.
                        Shift+F5 allows reboot if required by default. B reboots pending hosts only.
                        Y confirms, Esc cancels.
                        Use F2 in the tree to queue updates from completed scans.
                        Update review installs marked updates or the highlighted one.
                        f forces the selection once. Shift+F follows the Shift+F5 restart policy.
                        L approves licenses for the selection if needed. Y starts the install.
          --review      Wait for A (assess), P (deploy) or S (scan). Redirected output prints the plan.
                        Enter shows scanned updates. Esc returns to the tree. F4 manages a remote host.
          --online      Request public Windows Update for this run.
          --restart-timeout MIN   Restart verification limit (default 45 minutes).
          --retry-interval SEC    Poll and reconnect interval (default 10 seconds).
          --health-timeout MIN    Post-restart DC health limit (default 30 minutes).
          --proxy HOST:PORT  Set the WUA session proxy, or use system for normal settings.
          --local       Include this PC when scanning remote targets.
          --scan        Start immediately, print results once and exit.
          --host NAME   Select a host token or domain DNS name. Repeatable.
                        Set address=IPv4 or management=agent in [host:NAME] for RDA-only access.
          --config FILE Use this inventory. Explicit --host options limit the selected targets.
                        [domain:example.test] loads AD computers in dn or the whole domain.
          --credentials [--config FILE]  Manage credentials and check config references without contacting AD.
          --set-credential NAME       Save or replace a Windows password.
          --set-smtp-credential NAME  Save or replace a separate SMTP password.
          --no-config   Ignore the automatic configuration file.
          --state-file PATH  Save queue and recovery here (default LocalAppData\wu-fu\plan.state).
          --no-state    Disable queue saving and controller recovery for this run.
          --port N      RDA TCP port (default 54322).
          --deploy      Enroll missing agents as persistent services, then scan.
          --assess      Check readiness and DC health (AD, DNS and replication).
                        No deployment, pairing, scan or restart.
          --init-controller [--config FILE | --no-config]  Create or show the controller fingerprint.
          --rotate-controller [--config FILE | --no-config]
                        Confirm or resume certificate rotation for ALL saved agent pairings.
          --verify-release   Verify this controller against the signed manifest.
          --no-upgrade  Skip older agents instead of automatically upgrading them.
        Interactive controller backup (FILE ends in .wufubak, passphrase prompted):
          --backup-controller FILE  Encrypt the controller key, certificate and all pairings.
          --verify-controller-backup FILE  Check the file without changing the Windows profile.
          --restore-controller FILE  Review the fingerprint and restore before enrolling.
        Single host administration (requires --host NAME):
          --enroll RDA_SHA256
                        Verify and save a manually installed agent's pin over mutual TLS.
          --forget-agent RDA_SHA256
                        Clear only the matching saved pin after local RDA removal.
          --inspect     Read enrollment, owner fingerprint and installed version only.
          --repair      Reinstall same-owner RDA, preserving settings and valid keys.
          --reset-agent OWNER_SHA256
                        Replace enrollment and settings, checking the old owner first.
          --version     Print release identifier.
        """;
    public List<Target> Targets { get; } = [];
    public Mode Mode { get; private set; }
    public string? PreviousOwner { get; private set; }
    public string? AgentPin { get; private set; }
    public int Port { get; private set; } = 54322;
    public int Parallel { get; private set; } = 4;
    public RetryOptions Retry { get; private set; } = new();
    public bool NoUpgrade { get; private set; }
    internal bool StrictRotation { get; private set; }
    internal int RenewalDays { get; private set; } = 90;
    internal int LifetimeMonths { get; private set; } = CertificateLifetime.Default;
    internal CertificateRenewal Renewals { get; } = new();
    public UpdateRoute Route { get; set; } = new();
    public bool DeployMissing { get; private set; }
    public bool ForceReplication { get; private set; } = true;
    public bool AlwaysRestart { get; private set; }
    public bool AutoRescan { get; private set; }
    public bool AutoUninstallRda { get; private set; }
    public int MaxPasses { get; private set; } = 3;
    public bool ContinueOnRestartFailure { get; private set; }
    public int RestartFailureThreshold { get; private set; } = 1;
    public bool Plain { get; private set; }
    internal string? RunPlan { get; private set; }
    internal bool PlanRestart { get; private set; }
    internal RestorePolicy Restore { get; private set; }
    internal bool AutoReport { get; private set; }
    internal string? DirectoryCredential { get; private set; }
    internal bool RestrictedHosts { get; private set; }
    public bool StartImmediately { get; private set; }
    public bool AssessFirst { get; private set; }
    public string? ConfigPath { get; private set; }
    public string StateSetting { get; private set; } = "default";
    public string? StateFile => StateSetting switch
    {
        "off" => null,
        "default" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wu-fu", "plan.state"),
        _ => StateSetting
    };

    public void SetStateFile(string input, string? relativeTo = null)
    {
        var value = input.Trim().Trim('"');
        if (value.Length == 0 || value.Any(char.IsControl)) throw new ArgumentException("Enter a path, default or off.");
        StateSetting = value.ToLowerInvariant() switch
        {
            "default" => "default", "off" => "off",
            _ => Path.GetFullPath(Environment.ExpandEnvironmentVariables(value), relativeTo ?? Environment.CurrentDirectory)
        };
    }
    public string DefaultAction { get; private set; } = "none";
    public IUpdateModule Module { get; private set; } = null!;
    private string? moduleId;

    public static async Task<Options> LoadAsync(string[] args, CancellationToken ct,
        Func<string, IUpdateModule>? createModule = null)
    {
        var o = new Options();
        var names = new List<string>();
        bool online = false, noUpgrade = false;
        string? proxy = null;
        bool local = false;
        bool noConfig = false;
        bool review = false;
        int? port = null;
        var retry = new Dictionary<string, string>();
        string? config = null, stateFile = null;
        void SetMode(Mode mode)
        {
            if (o.Mode != Mode.Scan) throw new ArgumentException("Choose only one deployment action.");
            o.Mode = mode;
        }
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => ++i < args.Length ? args[i] : throw new ArgumentException("Missing option value.");
            switch (args[i])
            {
                case "--online": online = true; break;
                case "--restart-timeout": retry["restart_timeout_minutes"] = Next(); break;
                case "--health-timeout": retry["health_timeout_minutes"] = Next(); break;
                case "--retry-interval": retry["retry_interval_seconds"] = Next(); break;
                case "--proxy": proxy = Next(); break;
                case "--local": local = true; break;
                case "--review": review = true; break;
                case "--scan": o.Plain = true; break;
                case "--run-plan" when o.RunPlan == null: o.RunPlan = Next().Trim(); break;
                case "--restart" when !o.PlanRestart: o.PlanRestart = true; break;
                case "--host": names.Add(Next()); break;
                case "--config": config = Next(); break;
                case "--no-config": noConfig = true; break;
                case "--state-file":
                case "--no-state":
                    if (stateFile != null) throw new ArgumentException("Choose only one state-file option.");
                    stateFile = args[i] == "--no-state" ? "off" : Next();
                    break;
                case "--port": port = int.Parse(Next()); break;
                case "--no-upgrade": noUpgrade = true; break;
                case "--deploy": SetMode(Mode.Deploy); break;
                case "--assess": SetMode(Mode.Assess); o.Plain = true; break;
                case "--inspect": SetMode(Mode.Inspect); break;
                case "--enroll":
                case "--forget-agent":
                    SetMode(args[i] == "--enroll" ? Mode.Enroll : Mode.ForgetAgent);
                    o.AgentPin = Next().ToUpperInvariant();
                    if (!Protocol.IsPin(o.AgentPin)) throw new ArgumentException("Specify the full RDA SHA-256 fingerprint.");
                    break;
                case "--repair": SetMode(Mode.Repair); break;
                case "--reset-agent":
                    SetMode(Mode.Reset);
                    o.PreviousOwner = Next().ToUpperInvariant();
                    if (!Protocol.IsPin(o.PreviousOwner)) throw new ArgumentException("Specify the full owner SHA-256 from --inspect.");
                    break;
                default: throw new ArgumentException($"Unsupported option {args[i]}. Run --help.");
            }
        }
        if (noConfig && config != null)
            throw new ArgumentException("Choose either --config or --no-config.");
        if (o.PlanRestart && o.RunPlan == null)
            throw new ArgumentException("--restart requires --run-plan NAME.");
        if (o.RunPlan != null)
        {
            if (o.RunPlan.Length == 0 || o.Plain || review || names.Count > 0 || o.Mode != Mode.Scan)
                throw new ArgumentException("Use --run-plan NAME without --host or any other action.");
            o.Plain = true;
        }
        if (review && (o.Plain || o.Mode != Mode.Scan))
            throw new ArgumentException("--review cannot be combined with an explicit action.");
        if (o.Mode is Mode.Enroll or Mode.ForgetAgent && o.Plain)
            throw new ArgumentException("Use pairing commands separately from --scan.");
        if (o.Mode is Mode.Reset or Mode.Repair or Mode.Inspect or Mode.Enroll or Mode.ForgetAgent)
        {
            if (local || names.Count != 1 || noUpgrade)
                throw new ArgumentException("Administration requires one explicit --host and no --local or --no-upgrade.");
            o.Plain = true;
        }
        if (config != null) o.Load(config);
        else if (!noConfig)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "wu-fu.conf");
            if (File.Exists(path)) o.Load(path);
        }
        o.NoUpgrade |= noUpgrade;
        if (stateFile != null) o.SetStateFile(stateFile);
        foreach (var item in retry) o.Retry = o.Retry.Change(item.Key, item.Value);
        if (online) o.Route = o.Route with { Online = true };
        if (proxy != null) o.Route = o.Route with { Proxy = UpdateRoute.ParseProxy(proxy) };
        o.Port = port ?? o.Port;
        o.AssessFirst = o.Mode == Mode.Assess ||
            (o.Mode == Mode.Scan && !o.Plain && !review && o.DefaultAction == "assess");
        o.StartImmediately = o.AssessFirst || o.Mode != Mode.Scan || o.Plain || (!review && o.DefaultAction == "scan");
        if (o.Port is < 1 or > 65535 || o.Parallel is < 1 or > 32)
            throw new ArgumentException("Port must be 1..65535 and parallel must be 1..32.");
        o.Module = (createModule ?? Modules.Create)(o.moduleId ?? "ad");
        o.RestrictedHosts = names.Count > 0;
        await o.Module.LoadInventoryAsync(o, o.Sections, names.ToArray(), local, ct);
        if (o.Mode is not (Mode.Scan or Mode.Assess) && o.Targets.Any(t => t.Ssh != null) &&
            !(o.Mode is Mode.Deploy or Mode.Enroll or Mode.ForgetAgent && o.RestrictedHosts && o.Targets.All(t => t.Ssh != null)))
            throw new ArgumentException(SshProvider.NoAgent);
        if (o.Targets.Count == 0) throw new InvalidOperationException("No computers in this inventory.");
        o.RememberConfiguration();
        return o;
    }

    internal static bool IsCredential(string value) => Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z");

    internal List<InventorySection> Sections { get; } = [];

    internal static Options ReadConfiguration(string path)
    {
        var options = new Options();
        options.Load(path);
        return options;
    }

    internal static int InitialLifetime(string[] args)
    {
        if (args is ["--init-controller", "--no-config"]) return CertificateLifetime.Default;
        string path = args is ["--init-controller", "--config", var specified] ? specified :
            Path.Combine(AppContext.BaseDirectory, "wu-fu.conf");
        return args.Length == 1 && !File.Exists(path) ? CertificateLifetime.Default : ReadConfiguration(path).LifetimeMonths;
    }

    private void Load(string path)
    {
        ConfigPath = Path.GetFullPath(path);
        InventorySection? section = null;
        bool global = false;
        loadedConfig = File.ReadAllBytes(ConfigPath);
        using var reader = new StreamReader(new MemoryStream(loadedConfig));
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var heading = line[1..^1].Split(':', 2, StringSplitOptions.TrimEntries);
                global = heading.Length == 1 && heading[0].Equals("global", StringComparison.OrdinalIgnoreCase);
                if (global) continue;
                if (heading.Length != 2 || heading[1].Length == 0)
                    throw new ArgumentException($"Invalid inventory section {line}.");
                section = new(heading[0].ToLowerInvariant(), heading[1]);
                Sections.Add(section);
                continue;
            }
            var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2) throw new ArgumentException("Expected key=value in config.");
            var key = parts[0].ToLowerInvariant();
            if (!global)
            {
                if (section == null) throw new ArgumentException("Expected a section before key=value.");
                section.Fields.Add((key, parts[1]));
                continue;
            }
            if (key.StartsWith("smtp_", StringComparison.Ordinal)) { Mail.Set(key, parts[1]); continue; }
            switch (key)
            {
                case "restore_point":
                    Restore = parts[1].ToLowerInvariant() switch
                    {
                        "off" => RestorePolicy.Off, "best_effort" => RestorePolicy.BestEffort, "required" => RestorePolicy.Required,
                        _ => throw new ArgumentException("restore_point must be off, best_effort or required.")
                    };
                    break;
                case "auto_email_report":
                    AutoReport = parts[1].ToLowerInvariant() switch
                    {
                        "yes" => true, "no" => false, _ => throw new ArgumentException("auto_email_report must be yes or no.")
                    };
                    break;
                case "module" when moduleId == null: moduleId = parts[1]; break;
                case "credential":
                    if (DirectoryCredential != null || !IsCredential(parts[1]))
                        throw new ArgumentException("Expected one credential=NAME for the default AD credential.");
                    DirectoryCredential = parts[1];
                    break;
                case "certificate_rotation":
                    StrictRotation = parts[1].ToLowerInvariant() switch
                    {
                        "strict" => true, "gradual" => false,
                        _ => throw new ArgumentException("certificate_rotation must be gradual or strict.")
                    };
                    break;
                case "certificate_lifetime_months":
                    LifetimeMonths = int.TryParse(parts[1], out int months) ? months : 0;
                    break;
                case "certificate_renewal_days":
                    RenewalDays = int.TryParse(parts[1], out int days) && days is >= 1 and <= 365 ? days :
                        throw new ArgumentException("certificate_renewal_days must be 1 to 365.");
                    break;
                case "auto_upgrade":
                    NoUpgrade = parts[1].ToLowerInvariant() switch
                    {
                        "yes" => false, "no" => true,
                        _ => throw new ArgumentException("auto_upgrade must be yes or no.")
                    };
                    break;
                case "restart_policy":
                    AlwaysRestart = parts[1].ToLowerInvariant() switch
                    {
                        "required" => false, "always" => true,
                        _ => throw new ArgumentException("restart_policy must be required or always.")
                    };
                    break;
                case "restart_failure_action":
                    ContinueOnRestartFailure = parts[1].ToLowerInvariant() switch
                    {
                        "abort" => false, "continue" => true,
                        _ => throw new ArgumentException("restart_failure_action must be abort or continue.")
                    };
                    break;
                case "restart_failure_threshold":
                    if (!int.TryParse(parts[1], out int threshold) || threshold < 1)
                        throw new ArgumentException("restart_failure_threshold must be a positive integer.");
                    RestartFailureThreshold = threshold;
                    break;
                case "max_passes":
                    if (!int.TryParse(parts[1], out int passes) || passes is < 1 or > UpdateCycle.Maximum)
                        throw new ArgumentException($"max_passes must be 1 to {UpdateCycle.Maximum}.");
                    MaxPasses = passes;
                    break;
                case "interactive_updates":
                    Route = Route.WithInteractiveAction(parts[1]);
                    break;
                case "accept_eula" or "force_replication" or "deploy_missing" or "auto_rescan" or "auto_uninstall_rda"
                    or "apt_allow_removals" or "allow_partial_repositories":
                    bool enabled = parts[1].ToLowerInvariant() switch
                    {
                        "yes" => true, "no" => false,
                        _ => throw new ArgumentException($"{key} must be yes or no.")
                    };
                    if (key == "accept_eula") Route = Route with { AcceptEula = enabled };
                    else if (key == "apt_allow_removals") Route = Route with { Linux = Route.Linux with { AptAllowRemovals = enabled } };
                    else if (key == "allow_partial_repositories") Route = Route with { Linux = Route.Linux with { PartialRepositories = enabled } };
                    else if (key == "force_replication") ForceReplication = enabled;
                    else if (key == "auto_rescan") AutoRescan = enabled;
                    else if (key == "auto_uninstall_rda") AutoUninstallRda = enabled;
                    else DeployMissing = enabled;
                    break;
                case "source":
                    Route = Route with { Online = parts[1].ToLowerInvariant() switch
                    {
                        "online" => true, "default" => false,
                        _ => throw new ArgumentException("source must be default or online.")
                    }};
                    break;
                case "proxy": Route = Route with { Proxy = UpdateRoute.ParseProxy(parts[1]) }; break;
                case "port": Port = int.Parse(parts[1]); break;
                case "restart_timeout_minutes" or "health_timeout_minutes" or "retry_interval_seconds":
                    Retry = Retry.Change(key, parts[1]); break;
                case "state_file": SetStateFile(parts[1], Path.GetDirectoryName(ConfigPath)); break;
                case "parallel": Parallel = int.Parse(parts[1]); break;
                case "default_action":
                    DefaultAction = parts[1].ToLowerInvariant();
                    if (DefaultAction is not ("none" or "assess" or "scan"))
                        throw new ArgumentException("default_action must be none, assess or scan.");
                    break;
                default: throw new ArgumentException($"Unsupported or duplicate global setting '{key}'. See wu-fu.conf.SAMPLE.");
            }
        }
        CertificateLifetime.Validate(LifetimeMonths, RenewalDays);
    }
}

internal sealed record RetryOptions(int RestartMinutes = 45, int HealthMinutes = 30, int IntervalSeconds = 10)
{
    public TimeSpan Restart => TimeSpan.FromMinutes(RestartMinutes);
    public TimeSpan Health => TimeSpan.FromMinutes(HealthMinutes);
    public TimeSpan Interval => TimeSpan.FromSeconds(IntervalSeconds);

    internal RetryOptions Change(string key, string text)
    {
        int max = key == "retry_interval_seconds" ? 300 : 240;
        if (!int.TryParse(text, out int n) || n < 1 || n > max)
            throw new ArgumentException($"Enter a number from 1 to {max}.");
        return key switch
        {
            "restart_timeout_minutes" => this with { RestartMinutes = n },
            "health_timeout_minutes" => this with { HealthMinutes = n },
            "retry_interval_seconds" => this with { IntervalSeconds = n },
            _ => throw new ArgumentException("Unknown retry setting.")
        };
    }
}
