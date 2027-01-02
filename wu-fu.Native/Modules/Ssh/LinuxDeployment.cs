using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;

namespace WuFu.Native;

internal static partial class SshProvider
{
    internal static async Task<Assessment> Deploy(Target host, Options options,
        Action<string, string?> report, CancellationToken ct)
    {
        // Resolve the pairing before touching SSH credentials, including for
        // manually registered hosts. Failed or missing pinned work never falls back.
        if (LinuxPairing.Find(host) is { } paired)
            return await LinuxClient.Assess(host, options, paired, report, ct, upgrade: true);
        var pinned = host.RequiredKey ?? host.OfferedKey ??
            (options.Mode == Mode.Deploy && options.RestrictedHosts ? SshPinStore.Default.Read(host.Ssh!.Endpoint(host)) : null);
        if (pinned == null) return new(Readiness.Issue, "Assess the SSH host before deploying.");
        var result = await Run(host with { RequiredKey = pinned }, report, ct, null, null, false, deploy: options);
        if (result.ReadyFor != Readiness.Scan) return new(Readiness.Issue, result.Message);
        var pair = LinuxPairing.Find(host) ?? throw new InvalidDataException("Linux RDA pairing was not saved.");
        report("Linux RDA | Checking mutual TLS", null);
        for (int i = 0; ; i++)
        {
            try { return await LinuxClient.Assess(host, options, pair, report, ct); }
            catch (System.Net.Sockets.SocketException) when (i < 5) { await Task.Delay(1000, ct); }
        }
    }
}

internal static class LinuxDeployment
{
    internal const string Binary = ReleaseProof.LinuxX64;
    // Install only the artifact whose hash is embedded in the signed controller.
    // Read the payload into a root-only directory. Never execute it from /tmp.
    internal static string Script(string digest, long size, string owner, int port, int months, string? source = null)
    {
        if (source != null && !LinuxService.ValidAddress(source) || !Protocol.IsPin(digest) || !Protocol.IsPin(owner) ||
            size is < 1 or > ReleaseProof.MaximumSize || port is < 1 or > 65535 || months is < 1 or > 120)
            throw new InvalidDataException("Invalid Linux RDA deployment parameters.");
        return $$"""
            set -eu
            PATH=/usr/sbin:/usr/bin:/sbin:/bin
            export PATH
            umask 077
            test "$(id -u)" = 0 && test "$(uname -m)" = x86_64 && test -d /run/systemd/system || exit 20
            command -v flock >/dev/null && command -v sha256sum >/dev/null || exit 20
            dir={{LinuxService.DirectoryPath}}
            state=/var/lib/wu-fu-rda
            unit=/etc/systemd/system/wu-fu-rda.service
            exe={{LinuxService.Executable}}
            for path in "$dir" "$state" "$unit" "$exe"; do test ! -L "$path" || exit 21; done
            test ! -e "$unit" && test ! -e "$exe" && test ! -e "$state/identity.json" || exit 21
            install -d -o root -g root -m 0700 "$dir" "$state"
            exec 8>"$state/deploy.lock"
            flock -n 8 || exit 22
            stage=$(mktemp -d "$dir/.upload.XXXXXXXX")
            tmp=$stage/wu-fu-rda-linux-x64
            trap 'rm -f -- "$tmp"; rmdir "$stage"' EXIT
            echo WUFU-READY
            head -c {{size}} > "$tmp"
            echo "{{digest}}  $tmp" | sha256sum -c --status - || exit 23
            chmod 0700 "$tmp"
            if command -v restorecon >/dev/null; then restorecon "$tmp" || exit 26; fi
            exec 9>>"$state/transaction.lock"
            flock -n 9 || exit 22
            pin=$("$tmp" --enroll {{owner}} {{port}} {{months}}{{(source == null ? "" : " " + source)}}) || {
              rc=$?
              case "$rc" in
                3[0-6]) exit "$rc" ;;
                126) exit 26 ;;
                127) exit 27 ;;
                *) exit 24 ;;
              esac
            }
            cat > "$unit.new" <<'WUFU_UNIT'
            {{LinuxService.Service}}
            WUFU_UNIT
            chmod 0644 "$unit.new"
            mv -f "$unit.new" "$unit"
            mv -f "$tmp" "$exe"
            if command -v restorecon >/dev/null; then restorecon "$exe" "$unit"; fi
            systemctl daemon-reload && systemctl enable wu-fu-rda.service &&
              systemctl restart wu-fu-rda.service && systemctl is-active --quiet wu-fu-rda.service || exit 25
            echo "$pin"
            """.Replace("\r", "");
    }

    internal static async Task<string> VerifyPayload(Stream file, ReleaseManifest manifest, CancellationToken ct)
    {
        var digest = manifest.LinuxHash;
        if (digest == null || file.Length > ReleaseProof.MaximumSize || Convert.ToHexString(await SHA256.HashDataAsync(file, ct)) != digest)
            throw new InvalidDataException("Linux RDA checksum mismatch. Restore the matching release.");
        file.Position = 0;
        return digest;
    }

    internal static async Task Install(Target host, Options options, SshClient client, string elevation,
        string? password, SshPin trusted, Action<string, string?> report, CancellationToken ct)
    {
        if (LinuxPairing.Find(host) != null)
            throw new InvalidOperationException("Already paired. Reassess before upgrading.");
        var manifest = await ReleaseProof.VerifySelf(false);
        string path = Path.Combine(AppContext.BaseDirectory, Binary);
        if (!File.Exists(path)) throw new InvalidOperationException("Missing Linux RDA. Use the complete portable release.");
        using var file = File.OpenRead(path);
        var digest = await VerifyPayload(file, manifest, ct);
        using var controller = Identity.Controller(true, options.LifetimeMonths);
        string script = Script(digest, file.Length, Protocol.Pin(controller), options.Port, options.LifetimeMonths, host.Ssh!.FirewallControllerIp);
        var pin = await Transfer(client, file, script, elevation, password, report, ct);
        new LinuxPairing(trusted, pin).Remember(host, Protocol.Pin(controller));
    }

    internal static string Elevated(string script, string elevation, string? password)
    {
        static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
        string shell = "/bin/sh -c " + Quote(script);
        return elevation switch
        {
            "root" => shell,
            "sudo" => (password == null ? "sudo -n -- " : "sudo -S -p '' -- ") + shell,
            "su" => "su - root -c " + Quote(shell),
            _ => throw new InvalidOperationException("Linux RDA setup requires root privileges.")
        };
    }

    internal static async Task<string> Transfer(SshClient client, Stream file, string script, string elevation,
        string? password, Action<string, string?> report, CancellationToken ct)
    {
        string operation = Elevated(script, elevation, password);
        report("SSH | Preparing systemd deployment", "SSH");
        using var command = client.CreateCommand(operation);
        command.CommandTimeout = TimeSpan.FromMinutes(5);
        var running = command.ExecuteAsync(ct);
        using (var input = command.CreateInputStream())
        {
            if (password != null)
            {
                var bytes = Encoding.UTF8.GetBytes(password + "\n");
                try { await input.WriteAsync(bytes, ct); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            while (!running.IsCompleted && command.OutputStream.Length < 11)
                await Task.Delay(100, ct);
            if (!running.IsCompleted)
            {
                var ready = new byte[11];
                await command.OutputStream.ReadExactlyAsync(ready, ct);
                if (Encoding.ASCII.GetString(ready) != "WUFU-READY\n") throw new InvalidDataException("Unexpected SSH upload response.");
                report("SSH | Sending verified Linux RDA", "SSH");
                await file.CopyToAsync(input, ct);
                report("SSH | Enrolling and starting systemd service", "SSH");
            }
        }
        await running;
        if (command.ExitStatus != 0) throw new InvalidOperationException(DeploymentError(command.ExitStatus, command.Error));
        string pin = command.Result.Trim();
        const string filtered = " SOURCE-FILTER";
        if (pin.EndsWith(filtered, StringComparison.Ordinal))
        {
            pin = pin[..^filtered.Length];
            report("Linux RDA | Controller IP filter active. Host firewall unchanged.", "SSH");
        }
        if (!Protocol.IsPin(pin)) throw new InvalidDataException("Invalid Linux RDA enrollment response.");
        return pin;
    }

    internal static string DeploymentError(int? code, string error) => code switch
        {
            20 => "Missing systemd, flock or sha256sum, or insufficient privileges.",
            21 => "Conflicting Linux service or installation path. Inspect the host.",
            22 => "Linux RDA is busy. Retry after the transaction completes.",
            23 => "Linux RDA transfer failed checksum verification.",
            24 or 27 when error.Contains("libssl", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("OpenSSL", StringComparison.OrdinalIgnoreCase) => "Linux RDA needs a compatible OpenSSL library.",
            24 or 27 when error.Contains("GLIBC_", StringComparison.OrdinalIgnoreCase) => "Linux RDA needs a newer glibc runtime.",
            24 => "Linux RDA could not start enrollment. Check .NET 10 native dependencies.",
            25 => "Linux RDA service failed to start. Check journalctl -u wu-fu-rda.",
            26 => "Cannot execute Linux RDA. Check noexec mounts and SELinux.",
            27 => "Linux RDA loader missing. Check x64 glibc and native libraries.",
            (int)LinuxEnrollmentFailure.Privilege => "Linux RDA enrollment needs root. Check sudo or su.",
            (int)LinuxEnrollmentFailure.Arguments => "Invalid controller pin, port, lifetime or firewall IPv4.",
            (int)LinuxEnrollmentFailure.Existing => "Linux RDA already enrolled. Verify the pin with F4.",
            (int)LinuxEnrollmentFailure.Certificate => "Linux RDA certificate creation failed. Check OpenSSL.",
            (int)LinuxEnrollmentFailure.FirewallDetection => "Firewall detection failed. Check UFW and firewalld status.",
            (int)LinuxEnrollmentFailure.FirewallRule => "Firewall rule failed. Check the source IP, existing rules and permissions.",
            (int)LinuxEnrollmentFailure.IdentityFile => "Cannot save Linux RDA identity. Check /var/lib/wu-fu-rda.",
            _ => "Linux RDA deployment failed. Check privileges and journalctl -u wu-fu-rda."
        };
}
