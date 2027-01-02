using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;

namespace WuFu.Rda;

internal sealed record LocalInstall(string Owner, string Address, int Port, int LifetimeMonths = CertificateLifetime.Default,
    string? FirewallProfile = null)
{
    internal const string Help = """
        Remote Deployment Agent | Run as administrator on the target
          wu-fu-rda.exe --install --controller-pin SHA256 --controller-ip IPv4 [--port 54322]
                        [--certificate-lifetime-months 24] [--firewall-profile domain|private|public|all]
          wu-fu-rda.exe --upgrade     Install a newer build and keep settings and pairing.
          wu-fu-rda.exe --uninstall   Remove the local service, settings, key, rule and receipts.
          wu-fu-rda.exe --verify-release   Verify this portable RDA against the signed manifest.
          wu-fu-rda.exe --show-pin
        Use wu-fu.exe --init-controller on the controller to get its SHA-256 fingerprint.
        Use the controller's source IPv4 address. The default profile follows the route to that IP at install time.
        Specify one profile, a comma-separated list (domain,private), or all. The rule only allows the controller IP.
        Finish update jobs first. Use a portable copy outside the service directory.
        Install and upgrade require wu-fu-sha256sums.txt and wu-fu-sha256sums.txt.sig beside the executable.
        """;

    internal static LocalInstall Parse(string[] args)
    {
        if (args is not ["--install", ..] || args.Length % 2 == 0)
            throw new ArgumentException(Help);
        string? pin = null, address = null;
        int? port = null, lifetime = null;
        string? firewallProfile = null;
        for (int i = 1; i < args.Length; i += 2)
        {
            string value = args[i + 1];
            switch (args[i])
            {
                case "--controller-pin" when pin == null:
                    pin = value.ToUpperInvariant();
                    break;
                case "--controller-ip" when address == null:
                    address = value;
                    break;
                case "--firewall-profile" when firewallProfile == null:
                    firewallProfile = ParseFirewallProfile(value);
                    break;
                case "--port" when port == null:
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n is < 1 or > 65535)
                        throw new ArgumentException("Port must be 1..65535.");
                    port = n;
                    break;
                case "--certificate-lifetime-months" when lifetime == null:
                    lifetime = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int months) ? months : 0;
                    CertificateLifetime.Validate(lifetime.Value);
                    break;
                default: throw new ArgumentException(Help);
            }
        }
        if (!Protocol.IsPin(pin)) throw new ArgumentException("Provide the full 64-digit SHA-256 controller fingerprint with --controller-pin.");
        if (!ValidAddress(address))
            throw new ArgumentException("Provide one controller IPv4 address with --controller-ip.");
        return new(pin!, address!, port ?? 54322, lifetime ?? CertificateLifetime.Default, firewallProfile);
    }

    private static string ParseFirewallProfile(string value)
    {
        if (value.Equals("all", StringComparison.OrdinalIgnoreCase)) return "Any";
        string[] requested = value.Split(',', StringSplitOptions.TrimEntries);
        string[] profiles = ["Domain", "Private", "Public"];
        var selected = profiles.Where(p => requested.Contains(p, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (selected.Length != requested.Length)
            throw new ArgumentException("Use domain, private, public, a comma-separated list without duplicates, or all.");
        return string.Join(',', selected);
    }

    private static bool ValidAddress(string? address) =>
        IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
        ip.ToString() == address && !IPAddress.IsLoopback(ip) && ip.GetAddressBytes()[0] is > 0 and < 224;

    // Pass settings as data. The local CLI only selects these three fixed actions.
    internal const string Wrapper = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        # AGENT SETUP
        try {
            $request = @{
                Action = $env:WF_ACTION
                Local = $true
                Version = $env:WF_VERSION
                Agent = $env:WF_AGENT
                Owner = $env:WF_OWNER
                Address = $env:WF_ADDRESS
                FirewallProfile = $env:WF_FIREWALL_PROFILE
                Port = [int]$env:WF_PORT
                Months = [int]$env:WF_MONTHS
                Hash = $env:WF_HASH
            }
            $result = & $enrollment $request $env:WF_STAGE
            if ($env:WF_HANDOFF -eq '1') {
                foreach ($file in 'wu-fu-rda.exe','previous.exe','wu-fu-sha256sums.txt','wu-fu-sha256sums.txt.sig','wu-fu-sha256sums.txt.old','wu-fu-sha256sums.txt.sig.old') {
                    Remove-Item -LiteralPath (Join-Path $env:WF_STAGE $file) -Force -ErrorAction SilentlyContinue
                }
                [IO.Directory]::Delete($env:WF_STAGE)
            } else { [Console]::WriteLine([string]$result) }
        } catch {
            if ($env:WF_HANDOFF -eq '1') {
                $_.Exception.Message | Set-Content -LiteralPath (Join-Path $env:WF_STAGE 'failure.txt')
            } else { [Console]::WriteLine($_.Exception.Message) }
            exit 1
        }
        """;

    private static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

    internal static Settings ReadInstalled(string directory)
    {
        string path = Path.Combine(directory, "agent.json");
        if (!File.Exists(path)) throw new InvalidOperationException("No installed RDA settings found. Check the target installation.");
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Refusing redirected agent paths.");
        var config = JsonSerializer.Deserialize(File.ReadAllText(path), Wire.Default.Settings);
        if (config == null || !Protocol.IsPin(config.Owner) || !Protocol.IsPin(config.Agent) ||
            config.Port is < 1 or > 65535 || !ValidAddress(config.Address))
            throw new InvalidDataException("Invalid agent settings. Inspect the installation before maintenance.");
        return config;
    }

    internal static string ActionFor(string[] args) => args switch
    {
        ["--install", ..] => "Deploy",
        ["--upgrade"] => "Upgrade",
        ["--uninstall"] => "Uninstall",
        ["--show-pin"] => "Show",
        _ => throw new ArgumentException(Help)
    };

    internal static bool BackupNeeded(string previous, string installed)
    {
        if (!File.Exists(previous)) return false;
        try
        {
            using var backup = File.OpenRead(previous);
            using var current = File.OpenRead(installed);
            return !SHA256.HashData(backup).SequenceEqual(SHA256.HashData(current));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    internal static System.Diagnostics.ProcessStartInfo SetupProcess(string action, Settings config,
        string version, string hash, int months = CertificateLifetime.Default)
    {
        var start = AgentSetup.PowerShell(AgentSetup.Encode(Wrapper, action == "Uninstall" ? "INSTALL" : "UNINSTALL"));
        start.Environment["ProgramFiles"] = ProgramFiles;
        start.Environment["WF_ACTION"] = action;
        start.Environment["WF_VERSION"] = version;
        start.Environment["WF_HASH"] = hash;
        start.Environment["WF_OWNER"] = config.Owner;
        start.Environment["WF_AGENT"] = config.Agent;
        start.Environment["WF_ADDRESS"] = config.Address;
        start.Environment["WF_FIREWALL_PROFILE"] = config.FirewallProfile ?? "";
        start.Environment["WF_PORT"] = config.Port.ToString(CultureInfo.InvariantCulture);
        start.Environment["WF_MONTHS"] = months.ToString(CultureInfo.InvariantCulture);
        start.Environment.Remove("WF_HANDOFF");
        return start;
    }

    private static async Task<string> Apply(string action, Settings config, int months = CertificateLifetime.Default)
    {
        bool removing = action == "Uninstall";
        string hash = "", stage = "";
        if (!removing)
        {
            var package = await AgentSetup.VerifyPackage(default);
            if (!string.Equals(package.Path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Run the self-contained wu-fu-rda.exe from the release directory.");
            hash = package.Hash;
            stage = AppContext.BaseDirectory;
        }
        var start = SetupProcess(action, config, Build.FileVersion, hash, months);

        // The shared upgrade script saves rollback files beside the incoming binary.
        // Never put them in the release directory or overwrite a user's files there.
        string? scratch = null;
        try
        {
            if (action == "Upgrade")
            {
                stage = Path.Combine(ProgramFiles, "wu-fu-stage-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stage);
                scratch = stage;
                foreach (var file in new[] { "wu-fu-rda.exe", ReleaseProof.Name, ReleaseProof.SignatureName })
                    File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(stage, file));
            }
            start.Environment["WF_STAGE"] = stage;
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            return await AgentSetup.Run(start, limit.Token, default);
        }
        catch (Exception error) when (scratch != null && BackupNeeded(Path.Combine(scratch, "previous.exe"),
            Path.Combine(ProgramFiles, "wu-fu-rda", "wu-fu-rda.exe")))
        {
            string retained = scratch;
            scratch = null;
            throw new IOException($"{error.Message} Rollback unverified. Inspect the service and backup in {retained}.", error);
        }
        finally
        {
            if (scratch != null)
            {
                foreach (string file in new[] { "wu-fu-rda.exe", "previous.exe", "previous.json",
                    ReleaseProof.Name, ReleaseProof.SignatureName, ReleaseProof.Name + ".old", ReleaseProof.SignatureName + ".old" })
                    File.Delete(Path.Combine(scratch, file));
                Directory.Delete(scratch);
            }
        }
    }

    internal static async Task Run(string[] args)
    {
        string action = ActionFor(args);
        var install = action == "Deploy" ? Parse(args) : null;
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Run wu-fu-rda.exe as administrator on the target.");

        var directory = Path.Combine(ProgramFiles, "wu-fu-rda");
        if (action != "Show" && Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)
            .Equals(directory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Use a portable copy of wu-fu-rda.exe outside the service directory.");
        var config = install == null ? ReadInstalled(directory)
            : new Settings(install.Owner, "", install.Port, install.Address, FirewallProfile: install.FirewallProfile);
        string pin = config.Agent;
        if (action == "Uninstall")
        {
            if (await Apply(action, config) != "Removed") throw new InvalidDataException("Removal could not be verified.");
            Console.WriteLine("Local RDA removed. On the controller, replace HOST with the original host name or token.");
            Console.WriteLine($"wu-fu.exe --host HOST --forget-agent {pin}");
            return;
        }
        if (action == "Show")
        {
            using var certificate = Protocol.Find(StoreLocation.LocalMachine, pin);
            if (!Protocol.Matches(certificate, pin, Protocol.Server))
                throw new InvalidDataException("Missing or expired agent certificate.");
        }
        else
        {
            string result = await Apply(action, config, install?.LifetimeMonths ?? CertificateLifetime.Default);
            if (action == "Upgrade")
            {
                if (result != "Current" && result != pin)
                    throw new InvalidDataException("Unexpected upgrade response. Verify the installation and pairing.");
                Console.WriteLine(result == "Current" ? $"RDA {Build.FileVersion} is already installed."
                    : $"Upgraded to RDA {Build.FileVersion}. Settings and pairing preserved.");
                Console.WriteLine($"RDA SHA-256: {pin}");
                return;
            }
            if (!Protocol.IsPin(result)) throw new InvalidDataException("Invalid installation response. Check the service and run --show-pin.");
            pin = result;
            var profile = ReadInstalled(directory).FirewallProfile;
            Console.WriteLine($"Firewall profile: {(profile == "Any" ? "All" : profile)} for {config.Address} on TCP {config.Port}");
        }
        Console.WriteLine($"RDA SHA-256: {pin}");
        Console.WriteLine("On the controller, replace HOST with the target's full DNS name or configured host token.");
        Console.WriteLine($"wu-fu.exe --host HOST --enroll {pin} --port {config.Port}");
    }
}
