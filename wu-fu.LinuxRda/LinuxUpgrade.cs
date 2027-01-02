using System.Security.Cryptography;
using WuFu.Native;

namespace WuFu.Linux;

// The sender supplies a signed release and raw bytes only. All paths, the
// executable name and the systemd operation are chosen by the installed agent.
internal sealed class LinuxUpgrade(Version installed, string[] trusted, string directory, Action<string> apply)
{
    internal const string Stage = LinuxSetup.DirectoryPath + "/.upgrade";
    internal Version InstalledVersion => installed;
    internal static LinuxUpgrade Installed() => new(Build.AgentVersion, ReleaseProof.TrustedKeys, Stage, Launch);

    private static void Launch(string executable)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (File.Exists("/usr/sbin/restorecon")) LinuxSetup.Require("restorecon", executable);
        // The transient service survives the package installer's restart of our
        // main unit. --wait keeps the old worker reserved if startup fails.
        LinuxSetup.Require("systemd-run", "--quiet", "--wait", "--collect", "--property=Type=exec",
            "--unit=wu-fu-rda-upgrade.service", executable, "--apply-upgrade");
    }

    internal static void Clean(string path)
    {
        if (new DirectoryInfo(path).LinkTarget != null) throw new InvalidDataException("Redirected Linux upgrade directory.");
        if (!Directory.Exists(path)) return;
        File.Delete(Path.Combine(path, ReleaseProof.LinuxX64));
        File.Delete(Path.Combine(path, ReleaseProof.Name));
        File.Delete(Path.Combine(path, ReleaseProof.SignatureName));
        Directory.Delete(path);
    }

    internal async Task Receive(Stream channel, LinuxRequest request, LinuxResponse status, CancellationToken ct)
    {
        if (!request.Valid || request.Action != "upgrade-rda") throw new InvalidDataException("Invalid Linux RDA upgrade.");
        var proof = request.Proof!;
        var manifest = proof.Verify(trusted);
        manifest.RequireNewer(installed);
        if (manifest.LinuxHash == null) throw new InvalidDataException("Signed Linux x64 digest required.");
        Clean(directory);
        if (OperatingSystem.IsLinux())
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, ReleaseProof.LinuxX64);
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                await Protocol.Send(channel, status with { Progress = "send-rda" }, LinuxWire.Default.LinuxResponse, ct);
                byte[] buffer = new byte[65536];
                int remaining = request.Length;
                while (remaining > 0)
                {
                    int count = await channel.ReadAsync(buffer.AsMemory(0, Math.Min(remaining, buffer.Length)), ct);
                    if (count == 0) throw new EndOfStreamException("Incomplete Linux RDA transfer.");
                    await file.WriteAsync(buffer.AsMemory(0, count), ct);
                    remaining -= count;
                }
                file.Flush(true);
                file.Position = 0;
                if (Convert.ToHexString(await SHA256.HashDataAsync(file, ct)) != manifest.LinuxHash)
                    throw new InvalidDataException("Linux RDA checksum mismatch.");
            }
            LinuxIdentity.WritePrivate(Path.Combine(directory, ReleaseProof.Name), proof.Manifest);
            LinuxIdentity.WritePrivate(Path.Combine(directory, ReleaseProof.SignatureName), proof.Signature);
            ct.ThrowIfCancellationRequested();
        }
        catch { Clean(directory); throw; }
    }

    internal void Apply()
    {
        try
        {
            string path = Path.Combine(directory, ReleaseProof.LinuxX64);
            var manifest = ReleaseProof.Read(directory).Verify(trusted);
            manifest.RequireNewer(installed);
            using (var file = File.OpenRead(path))
                if (file.Length is <= 0 or > ReleaseProof.MaximumSize ||
                    Convert.ToHexString(SHA256.HashData(file)) != manifest.LinuxHash)
                    throw new InvalidDataException("Staged Linux RDA checksum mismatch.");
            apply(path);
        }
        finally { Clean(directory); }
    }
}
