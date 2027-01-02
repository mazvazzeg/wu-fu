using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using WuFu.Native;

namespace WuFu.Linux;

internal sealed record LinuxInstall(string Owner, string Address, int Port, int Months, string Firewall, string? Zone)
{
    internal static LinuxInstall Parse(string[] args)
    {
        if (args is not ["--install", ..] || args.Length % 2 == 0) throw new ArgumentException(LinuxSetup.Help);
        var values = new Dictionary<string, string>();
        for (int i = 1; i < args.Length; i += 2)
            if (args[i] is not ("--controller-pin" or "--controller-ip" or "--port" or "--certificate-lifetime-months" or
                "--firewall" or "--firewall-zone") || !values.TryAdd(args[i], args[i + 1]))
                throw new ArgumentException(LinuxSetup.Help);
        string owner = values.GetValueOrDefault("--controller-pin", "").ToUpperInvariant();
        string address = values.GetValueOrDefault("--controller-ip", "");
        string firewall = values.GetValueOrDefault("--firewall", "auto");
        string? zone = values.GetValueOrDefault("--firewall-zone");
        if (!Protocol.IsPin(owner) || !LinuxService.ValidAddress(address) || firewall is not ("auto" or "ufw" or "firewalld" or "none") ||
            zone != null && (!LinuxFirewall.ValidZone(zone) || firewall is "ufw" or "none") ||
            !int.TryParse(values.GetValueOrDefault("--port", "54322"), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < 1 or > 65535 ||
            !int.TryParse(values.GetValueOrDefault("--certificate-lifetime-months", "24"), NumberStyles.None,
                CultureInfo.InvariantCulture, out int months) || months is < 1 or > 120)
            throw new ArgumentException(LinuxSetup.Help);
        return new(owner, address, port, months, firewall, zone);
    }
}

internal sealed class FirewallDetectionException(string message) : InvalidOperationException(message);

internal sealed record LinuxFirewall(string Backend, string Address, int Port, string? Zone, bool Runtime, bool Permanent)
{
    internal static bool ValidZone(string? zone) => zone is { Length: > 0 and <= 64 } &&
        char.IsAsciiLetterOrDigit(zone[0]) && zone.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal string Rule => $"rule family=\"ipv4\" source address=\"{Address}\" port port=\"{Port}\" protocol=\"tcp\" accept";
    internal string[] UfwRule => ["allow", "proto", "tcp", "from", Address, "to", "any", "port", Port.ToString()];
    private string[] Firewalld(string verb, bool permanent) =>
        [.. permanent ? new[] { "--permanent" } : Array.Empty<string>(), "--zone=" + Zone, $"--{verb}-rich-rule=" + Rule];

    internal delegate (int Code, string Text) Command(string tool, params string[] args);

    internal static LinuxFirewall? Plan(LinuxInstall input, Command run, bool allowAgentFilter = false)
    {
        if (input.Firewall == "none") return null;
        var state = run("firewall-cmd", "--state");
        bool firewalld = state.Code == 0;
        var status = run("ufw", "status");
        bool ufw = status.Code == 0 && status.Text.StartsWith("Status: active", StringComparison.Ordinal);
        // Only a missing executable or a confirmed inactive manager is safe
        // to skip. Permission errors and a broken firewall still fail closed.
        if (allowAgentFilter && input.Firewall == "auto" && input.Zone == null &&
            state.Code is 127 or 252 && (status.Code == 127 || status.Code == 0 &&
                status.Text.StartsWith("Status: inactive", StringComparison.Ordinal))) return null;
        if (firewalld == ufw || input.Firewall == "ufw" && !ufw || input.Firewall == "firewalld" && !firewalld ||
            !firewalld && input.Zone != null)
            throw new FirewallDetectionException("Expected one active firewall (UFW or firewalld). Manage the exception yourself with --firewall none.");
        if (ufw)
        {
            var rule = new LinuxFirewall("ufw", input.Address, input.Port, null, true, false);
            var existing = run("ufw", "show", "added");
            if (allowAgentFilter && existing.Code == 0 && existing.Text.Split('\n').Any(line =>
            {
                string text = line.Split(" comment ", 2)[0].Trim();
                return text == "ufw " + string.Join(' ', rule.UfwRule) ||
                    text == $"ufw allow from {input.Address} to any port {input.Port} proto tcp";
            })) return null; // An existing administrator rule must never be removed on uninstall.
            if (existing.Code != 0 || existing.Text.Split('\n').Any(line =>
                line.Contains(input.Address, StringComparison.Ordinal) && line.Contains(input.Port.ToString(), StringComparison.Ordinal)))
                throw new InvalidOperationException("Inspect existing UFW rules or use --firewall none.");
            return rule;
        }
        var zone = input.Zone ?? run("firewall-cmd", "--get-default-zone").Text.Trim();
        if (!ValidZone(zone)) throw new InvalidOperationException("Invalid firewalld zone.");
        var plan = new LinuxFirewall("firewalld", input.Address, input.Port, zone, false, false);
        bool Missing(bool permanent) => run("firewall-cmd", plan.Firewalld("query", permanent)).Code switch
        {
            0 => false, 1 => true, _ => throw new InvalidOperationException("Cannot query firewalld zone " + zone)
        };
        return plan with { Runtime = Missing(false), Permanent = Missing(true) };
    }

    internal void Apply(Command run, bool remove)
    {
        if (!LinuxService.ValidAddress(Address) || Port is < 1 or > 65535) throw new InvalidDataException("Invalid firewall scope.");
        if (Backend == "ufw")
        {
            if (remove)
            {
                var added = run("ufw", "show", "added");
                if (added.Code != 0) throw new InvalidOperationException("Cannot inspect UFW rules.");
                if (!added.Text.Split('\n').Any(line => line.Contains("wu-fu-rda") && line.Contains("from " + Address + " ") &&
                    line.Contains("port " + Port + " "))) return;
            }
            var result = remove ? run("ufw", ["--force", "delete", .. UfwRule]) :
                run("ufw", [.. UfwRule, "comment", "wu-fu-rda"]);
            if (result.Code != 0) throw new InvalidOperationException("Unable to update UFW. " + result.Text);
            return;
        }
        if (Backend != "firewalld" || !ValidZone(Zone)) throw new InvalidDataException("Invalid firewall settings.");
        foreach (bool permanent in new[] { true, false })
        {
            if (!(permanent ? Permanent : Runtime)) continue;
            if (remove && run("firewall-cmd", Firewalld("query", permanent)).Code == 1) continue;
            var result = run("firewall-cmd", Firewalld(remove ? "remove" : "add", permanent));
            if (result.Code != 0) throw new InvalidOperationException("Unable to update firewalld. " + result.Text);
        }
    }
}

internal static class LinuxSetup
{
    internal const string State = "/var/lib/wu-fu-rda";
    internal const string DirectoryPath = LinuxService.DirectoryPath;
    private const string Binary = LinuxService.Executable;
    private const string Service = "wu-fu-rda.service";
    private const string Unit = "/etc/systemd/system/" + Service;
    private const string Firewall = State + "/firewall.json";
    internal const string Help = """
        WU-FU Linux RDA (root, systemd, x86_64 glibc)
          --install --controller-pin SHA256 --controller-ip IPv4 [--port 54322]
                    [--certificate-lifetime-months 24] [--firewall auto|ufw|firewalld|none]
                    [--firewall-zone ZONE]
          --upgrade       Preserve the service identity, pairing and firewall settings.
          --uninstall     Remove the service, keys, receipts and managed exception.
          --show-pin      Print the Linux RDA SHA-256 fingerprint.
          --verify-release
        Get the controller pin with wu-fu.exe --init-controller. Keep both signed checksum files
        beside the portable binary for install and upgrade. Auto requires one active firewall.
        """;

    private static (int Code, string Text) RunTool(string tool, params string[] args)
    {
        string? path = new[] { "/usr/bin", "/usr/sbin", "/bin", "/sbin" }.Select(dir => Path.Combine(dir, tool)).FirstOrDefault(File.Exists);
        if (path == null) return (127, tool + " not found");
        var start = new ProcessStartInfo(path) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["LC_ALL"] = "C";
        start.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start " + tool);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(120000)) { process.Kill(true); throw new TimeoutException(tool + " timed out."); }
        return (process.ExitCode, (output.Result + error.Result).Trim());
    }

    internal static void Require(string tool, params string[] args)
    {
        var result = RunTool(tool, args);
        if (result.Code != 0) throw new InvalidOperationException(tool + " failed. " + result.Text);
    }

    internal static void RequireRoot()
    {
        if (RunTool("id", "-u") != (0, "0")) throw new InvalidOperationException("Run the Linux RDA as root.");
    }

    internal static void Verify()
    {
        var manifest = ReleaseProof.Read(AppContext.BaseDirectory).Verify();
        using var stream = File.OpenRead("/proc/self/exe");
        if (manifest.Version != Build.AgentVersion || manifest.LinuxHash != Convert.ToHexString(SHA256.HashData(stream)))
            throw new InvalidDataException("Linux RDA checksum or version mismatch.");
    }

    internal static LinuxIdentity ConfigureFirewall(LinuxIdentity identity, string address)
    {
        if (!LinuxService.ValidAddress(address)) throw new InvalidDataException("Invalid firewall address.");
        if (File.Exists(Firewall))
        {
            var previous = JsonSerializer.Deserialize<LinuxFirewall>(File.ReadAllBytes(Firewall));
            if (previous?.Address == address && previous.Port == identity.Port) return identity;
            throw new InvalidOperationException("Existing firewall scope differs. Inspect the managed rule first.");
        }
        var plan = LinuxFirewall.Plan(new(identity.Owner, address, identity.Port, 24, "auto", null), RunTool, allowAgentFilter: true);
        if (plan == null) return identity with { SourceFilter = address };
        LinuxIdentity.WritePrivate(Firewall, JsonSerializer.SerializeToUtf8Bytes(plan));
        try { plan.Apply(RunTool, false); }
        catch { RemoveFirewall(); throw; }
        return identity;
    }

    private static void RemoveFirewall()
    {
        if (!File.Exists(Firewall)) return;
        var managed = JsonSerializer.Deserialize<LinuxFirewall>(File.ReadAllBytes(Firewall))
            ?? throw new InvalidDataException("Invalid firewall record.");
        managed.Apply(RunTool, true);
        File.Delete(Firewall);
    }

    private static void Start()
    {
        Require("systemctl", "daemon-reload");
        Require("systemctl", "enable", Service);
        Require("systemctl", "restart", Service);
        Require("systemctl", "is-active", "--quiet", Service);
    }

    internal static void Run(string[] args)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        if (args is ["--show-pin"])
        {
            var saved = LinuxIdentity.Read(State) ?? throw new InvalidOperationException("Linux RDA not installed.");
            using var current = LinuxIdentity.Load(saved.Pfx);
            Console.WriteLine(Protocol.Pin(current));
            return;
        }
        var input = args is ["--install", ..] ? LinuxInstall.Parse(args) : null;
        bool remove = args is ["--uninstall"];
        bool remote = args is ["--apply-upgrade"];
        if (input == null && !remove && !remote && args is not ["--upgrade"]) throw new ArgumentException(Help);
        if (!Directory.Exists("/run/systemd/system")) throw new InvalidOperationException("A running systemd is required.");
        if (!remove) Verify();
        foreach (string path in new[] { State, DirectoryPath, Binary, Unit })
            if (new FileInfo(path).LinkTarget != null) throw new InvalidOperationException("Refusing symbolic link " + path);
        if (input == null && !Directory.Exists(State)) throw new InvalidOperationException("Linux RDA not installed.");
        if (input != null && (File.Exists(Unit) || File.Exists(Binary) || Directory.Exists(DirectoryPath) || Directory.Exists(State) ||
            RunTool("systemctl", "cat", Service).Code == 0))
            throw new InvalidOperationException("Existing service or state directory. Uninstall older /usr/local/lib installations first. Otherwise use --upgrade.");
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var firewall = input == null ? null : LinuxFirewall.Plan(input, RunTool);
        Directory.CreateDirectory(State, owner);
        using var deploy = File.Open(State + "/deploy.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var lease = File.Open(State + "/transaction.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var previous = LinuxIdentity.Read(State);
        if (remote && (previous == null || previous.Version >= Build.AgentVersion))
            throw new InvalidOperationException("Only a strictly newer Linux RDA can be installed.");
        string unit = LinuxService.Service.Replace("\r", "") + "\n";
        if (input == null && (previous == null || !File.Exists(Binary) || File.ReadAllText(Unit).TrimEnd() != unit.TrimEnd()))
            throw new InvalidOperationException("Missing or conflicting Linux RDA installation.");
        if (remove)
        {
            Require("systemctl", "disable", "--now", Service);
            RemoveFirewall();
            LinuxUpgrade.Clean(LinuxUpgrade.Stage);
            File.Delete(Unit);
            File.Delete(Binary);
            Require("systemctl", "daemon-reload");
            foreach (string name in new[] { "identity.json", "installation.json", "installation.json.tmp", "rda.log", "rda.log.1" })
                File.Delete(State + "/" + name);
            Console.WriteLine("Linux RDA removed. Forget the pairing on the controller.");
        }
        else
        {
            if (previous != null && previous.Version > Build.AgentVersion)
                throw new InvalidOperationException("RDA downgrade blocked.");
            var identity = input != null ? LinuxIdentity.Enroll(input.Owner, input.Port, input.Months)
                : previous! with { Version = Build.AgentVersion };
            using var certificate = LinuxIdentity.Load(identity.Pfx);
            string staging = Binary + "." + Guid.NewGuid().ToString("N");
            string backup = staging + ".previous";
            bool replaced = false;
            try
            {
                Directory.CreateDirectory(DirectoryPath, owner);
                using (var running = File.OpenRead("/proc/self/exe"))
                using (var stage = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    running.CopyTo(stage);
                    stage.Flush(true);
                }
                File.SetUnixFileMode(staging, owner);
                if (previous != null) File.Replace(staging, Binary, backup);
                else File.Move(staging, Binary);
                replaced = true;
                identity.Save(State);
                if (input != null)
                {
                    using var file = new FileStream(Unit, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    file.Write(System.Text.Encoding.UTF8.GetBytes(unit));
                }
                if (File.Exists("/usr/sbin/restorecon")) Require("restorecon", Binary, Unit);
                Start();
                if (firewall != null)
                {
                    LinuxIdentity.WritePrivate(Firewall, JsonSerializer.SerializeToUtf8Bytes(firewall));
                    firewall.Apply(RunTool, false);
                }
                Console.WriteLine("Linux RDA " + Build.FileVersion + " installed. RDA SHA-256");
                Console.WriteLine(Protocol.Pin(certificate));
                return;
            }
            catch
            {
                if (previous != null && replaced)
                {
                    File.Move(backup, Binary, true);
                    previous.Save(State);
                    Start();
                }
                if (input == null) throw;
                RemoveFirewall();
                if (replaced)
                {
                    if (File.Exists(Unit) && File.ReadAllText(Unit) == unit)
                    {
                        RunTool("systemctl", "disable", "--now", Service);
                        File.Delete(Unit);
                        RunTool("systemctl", "daemon-reload");
                    }
                    File.Delete(Binary);
                    File.Delete(State + "/identity.json");
                }
                Cleanup();
                throw;
            }
            finally { File.Delete(staging); File.Delete(backup); }
        }
        Cleanup();
        void Cleanup()
        {
            File.Delete(State + "/transaction.lock");
            File.Delete(State + "/deploy.lock");
            foreach (var path in new[] { State, DirectoryPath })
                if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
    }
}
