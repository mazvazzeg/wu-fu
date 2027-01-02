namespace WuFu.Native;

// Keep the confirmed controller and peer identities with each waiting removal.
// An SSH deployment that failed during service startup may have no agent pin yet.
internal sealed record RdaRemoval(string Controller, string? Agent, SshPin? HostKey)
{
    internal static Target[] Candidates(Target[] scope, PlanQueue hold, Row[] busy, bool recovering, out string? reason)
    {
        reason = recovering ? "Resolve the saved queue or recovery before uninstalling." :
            scope.Length == 0 ? "Mark hosts or highlight one computer to uninstall." : null;
        if (reason != null) return [];
        string? Blocked(Target host)
        {
            if (host.Local || host.SkipReason != null) return "Select an eligible remote host.";
            if (host.AgentOnly) return Remote.ManualService;
            if (host.Ssh != null) return SshMenu.RemovalBlocked(host, hold, false);
            return hold.Contains(host) ? "Remove this host from HOLD before uninstalling." : null;
        }
        var eligible = WorkPool.IdleTargets(scope.Where(t => Blocked(t) == null), busy);
        if (eligible.Length == 0)
            reason = scope.Length == 1 ? Blocked(scope[0]) ?? "Host is busy or queued." :
                "No eligible idle hosts. Check HOLD, SSH logins and management modes.";
        return eligible;
    }

    internal static RdaRemoval Capture(Target host)
    {
        if (host.Local || host.SkipReason != null || host.AgentOnly)
            throw new InvalidOperationException("Uninstall requires a managed remote host.");
        var controller = Identity.ControllerPin;
        if (!Protocol.IsPin(controller)) throw new InvalidOperationException("Controller not enrolled.");
        if (host.Ssh == null)
            return new(controller, Identity.Known(host.Name) ??
                throw new InvalidOperationException("Windows RDA not paired."), null);
        var pair = LinuxPairing.Stored(host);
        if (host.Credential == null || pair?.Pending != null || host.LinuxEnrolled && pair == null)
            throw new InvalidOperationException("Check SSH login and pending Linux RDA certificate renewal.");
        return new(controller, pair?.Agent, SshPinStore.Default.Read(host.Ssh.Endpoint(host)));
    }

    internal void Verify(Target host)
    {
        if (Capture(host) != this)
            throw new InvalidOperationException($"Trust changed for {host.Name}. Review the uninstall again.");
    }

    internal async Task<Assessment> Run(Target host, Options options, Action<string, string?> report,
        ConfirmHostKey confirm, CancellationToken ct)
    {
        Verify(host);
        if (host.Ssh == null) return await Remote.Uninstall(host, options, report, ct);
        var pair = LinuxPairing.Stored(host);
        if (pair?.Agent != Agent) throw new InvalidOperationException("Linux pairing changed. Review the uninstall again.");
        return await SshProvider.RemoveLinux(host, options, pair, report, confirm, ct);
    }
}
