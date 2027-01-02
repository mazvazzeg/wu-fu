using Renci.SshNet;

namespace WuFu.Native;

// Explicit, single-host maintenance. Never fall back to SSH from a failed RDA request.
internal sealed record LinuxRemoval(string Owner, string? Agent)
{
    internal string Script()
    {
        if (!Protocol.IsPin(Owner) || Agent != null && !Protocol.IsPin(Agent))
            throw new InvalidDataException("Invalid Linux RDA removal identity.");
        // A failed systemd start can leave an enrolled installation before the
        // controller receives the agent pin. Always verify its controller owner.
        // Only the installed executable knows how to remove its unit and rules.
        return $$"""
            set -eu
            PATH=/usr/sbin:/usr/bin:/sbin:/bin
            export PATH
            reject() { echo "$1"; exit 0; }
            test "$(id -u)" = 0 || reject privilege
            unit=/etc/systemd/system/wu-fu-rda.service
            state=/var/lib/wu-fu-rda
            identity=$state/identity.json
            exe={{LinuxService.Executable}}
            old=/usr/local/lib/wu-fu/{{ReleaseProof.LinuxX64}}
            if test -f "$old"; then
                test ! -e "$exe" || reject conflict
                exe=$old
            fi
            for path in "$unit" "$state" "$identity" "${exe%/*}" "$exe"; do
                test ! -L "$path" && test "$(stat -c %u "$path")" = 0 || reject conflict
            done
            test -f "$exe" && test "$(stat -c %a "$exe")" = 700 &&
                test "$(stat -c %a "${exe%/*}")" = 700 || reject conflict
            grep -Fxq "ExecStart=$exe --serve" "$unit" || reject conflict
            grep -Fq '"Owner":"{{Owner}}"' "$identity" || reject owner
            expected='{{Agent}}'
            if test -n "$expected"; then
                actual=$("$exe" --show-pin) || reject inspect
                test "$actual" = "$expected" || reject agent
            fi
            "$exe" --uninstall >/dev/null || reject failed
            for path in "$unit" "$exe" "$identity" "$state/firewall.json"; do
                test ! -e "$path" || reject failed
            done
            echo WUFU-REMOVED
            """;
    }

    internal async Task Execute(SshClient client, string elevation, string? password, CancellationToken ct)
    {
        var result = await SshTransport.Execute(client, LinuxDeployment.Elevated(Script(), elevation, password),
            password, ct, timeout: TimeSpan.FromMinutes(5));
        string reply = result.Success ? result.Text.Trim() : "";
        if (reply == "WUFU-REMOVED") return;
        throw new InvalidOperationException(reply switch
        {
            "owner" => "Controller fingerprint mismatch. Check ownership and pending rotation.",
            "agent" => "Linux RDA fingerprint changed. Verify it before removal.",
            "privilege" => "Linux RDA removal requires root.",
            "conflict" => "Missing or conflicting Linux RDA installation. Inspect the service and paths.",
            "inspect" => "Could not read the installed Linux RDA fingerprint.",
            _ => "Linux RDA removal unverified. Check privileges, active transactions and the service."
        });
    }
}

internal static partial class SshProvider
{
    internal static async Task<Assessment> RemoveLinux(Target host, Options options, LinuxPairing? pairing,
        Action<string, string?> report, ConfirmHostKey confirm, CancellationToken ct)
    {
        if (host.Local || host.SkipReason != null || host.Ssh == null || Remote.CheckRemoval(host, options))
            throw new InvalidOperationException("Select an idle SSH host outside the queue.");
        if (LinuxPairing.Stored(host) != pairing || pairing?.Pending != null)
            throw new InvalidOperationException("Linux pairing changed or renewal pending. Review it before removal.");
        using var controller = Identity.Controller(false);
        var request = new LinuxRemoval(Protocol.Pin(controller), pairing?.Agent);
        // A failed removal must leave both the live host and stored pairing intact.
        var target = host with { RequiredKey = pairing?.HostKey ?? SshPinStore.Default.Read(host.Ssh.Endpoint(host)) };
        var result = await Run(target, report, ct, null, confirm, false, removal: request);
        if (result.ReadyFor != Readiness.Deploy) return new(result.ReadyFor, result.Message);
        pairing?.Forget(host);
        host.Linux = target.Linux;
        host.OfferedKey = target.OfferedKey;
        host.ReportedAgent = null;
        host.LinuxEnrolled = false;
        host.LinuxRdaPort = 0;
        return new(Readiness.Deploy, result.Message, "SSH");
    }
}
