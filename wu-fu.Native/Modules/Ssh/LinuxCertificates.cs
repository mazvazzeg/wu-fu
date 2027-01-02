using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace WuFu.Native;

internal static class LinuxCertificates
{
    internal static async Task<string> Register(Target host, int port, string pin, CancellationToken ct)
    {
        if (host.Ssh == null || host.SkipReason != null || host.Local || !Protocol.IsPin(pin))
            throw new InvalidOperationException("Select a remote Linux host and enter the RDA SHA-256 fingerprint.");
        pin = pin.ToUpperInvariant();
        var existing = LinuxPairing.Stored(host);
        if (existing != null && existing.Agent != pin)
            throw new InvalidOperationException("Linux RDA fingerprint changed. Verify the host before forgetting its pin.");
        using var controller = Identity.Controller(false);
        var pairing = existing ?? new LinuxPairing(SshPinStore.Default.Read(LinuxPairing.Key(host)), pin);
        var reply = await new LinuxClient(host, port, pin, controller).Call(new("hello"), ct);
        if (reply.Inventory == null) throw new InvalidDataException("Missing Linux RDA inventory.");
        pairing.Remember(host, Protocol.Pin(controller));
        host.LinuxEnrolled = true;
        return reply.Version;
    }

    private static LinuxClient Connect(ControllerRotation.Endpoint target, int port, X509Certificate2 cert) =>
        new(new Target(target.Host, target.Address, false, []) { Ssh = new() }, port, target.Agent, cert);

    private static async Task<LinuxResponse> Ready(LinuxClient client, CancellationToken ct)
    {
        var hello = await client.Call(new("hello"), ct);
        if (hello.Inventory == null) throw new InvalidDataException("Missing Linux RDA inventory.");
        if (hello.Busy || hello.Scheduled) throw new InvalidOperationException("Linux RDA busy or restarting.");
        return hello;
    }

    internal static Task<LinuxResponse> Check(ControllerRotation.Endpoint target, int port, X509Certificate2 cert,
        CancellationToken ct) => Ready(Connect(target, port, cert), ct);

    internal static async Task Switch(ControllerRotation.Endpoint target, int port, X509Certificate2 previous,
        X509Certificate2 next, CancellationToken ct)
    {
        var original = Connect(target, port, previous);
        var replacement = Connect(target, port, next);
        await Ready(original, ct);
        string pin = Protocol.Pin(next);
        if ((await original.Call(new("prepare-rotation", Pin: pin), ct)).Pin != pin ||
            (await replacement.Call(new("activate-rotation", Pin: Protocol.Pin(previous)), ct)).Pin != pin)
            throw new InvalidDataException("Unexpected Linux controller handoff response.");
        await Ready(replacement, ct);
    }

    internal static async Task<LinuxPairing> BeforeWork(Target host, int port, LinuxPairing pair, CancellationToken ct)
    {
        if (Identity.RotationPending) await ControllerRotation.OnContact(Identity.Root, host, port, ct);
        if (pair.Pending == null) return pair;
        using var controller = Identity.Controller(false);
        var verified = await Verify(host, port, controller, pair, ct);
        Identity.WithProfile(Identity.Root, () => Commit(Identity.Root, host, pair, verified));
        UpdateLog.Rotation($"Recovered Linux RDA certificate for {host.Name}. Current pin {verified.Agent}");
        return verified;
    }

    internal static async Task<LinuxPairing> Verify(Target host, int port, X509Certificate2 controller, LinuxPairing pair, CancellationToken ct)
    {
        var selected = pair.Pending!;
        try { await new LinuxClient(host, port, selected, controller).Call(new("hello"), ct); }
        catch (AuthenticationException)
        {
            selected = pair.Agent;
            await new LinuxClient(host, port, selected, controller).Call(new("hello"), ct);
        }
        return pair with { Agent = selected, Original = pair.Binding, Pending = null };
    }

    private static void Commit(string root, Target host, LinuxPairing staged, LinuxPairing verified)
    {
        if (LinuxPairing.Read(root, LinuxPairing.Key(host)) != staged)
            throw new InvalidDataException("Linux pairing changed during renewal.");
        foreach (var item in LinuxPairing.List(root).Where(e => e.Pair.Agent == staged.Agent && e.Pair.Pending == staged.Pending))
            (item.Pair with { Agent = verified.Agent, Original = item.Pair.Binding, Pending = null }).Save(root, item.Endpoint);
    }

    // Called with the controller profile locked and no queued transactions.
    internal static async Task Renew(string root, Target host, Options options, X509Certificate2 controller, Action<string> log, CancellationToken ct)
    {
        var key = LinuxPairing.Key(host);
        var pair = LinuxPairing.Read(root, key);
        if (pair == null || pair.Pending != null || ControllerRotation.Pending(root)?.Targets.Any(t => t.Agent == pair.Agent) == true) return;
        var client = new LinuxClient(host, options.Port, pair.Agent, controller);
        var hello = await Ready(client, ct);
        if (!CertificateRenewal.Due(hello.PeerExpiryUtc, options.RenewalDays, DateTime.UtcNow)) return;
        log(ControllerRotation.BackupWarning + " " + ControllerRotation.BackupReminder);
        var proposal = await client.Call(new("prepare-rda", Pin: pair.Agent, Months: options.LifetimeMonths), ct);
        if (!Protocol.IsPin(proposal.Pin) || proposal.Pin == pair.Agent) throw new InvalidDataException("Invalid Linux renewal proposal.");
        var staged = pair with { Pending = proposal.Pin };
        foreach (var alias in LinuxPairing.List(root).Where(e => e.Pair.Agent == pair.Agent))
            (alias.Pair with { Pending = proposal.Pin }).Save(root, alias.Endpoint);
        if ((await client.Call(new("activate-rda", Pin: proposal.Pin), ct)).Pin != proposal.Pin)
            throw new InvalidDataException("Unverified Linux RDA renewal.");
        var verified = await Verify(host, options.Port, controller, staged, ct);
        if (verified.Agent != proposal.Pin) throw new InvalidDataException("Linux RDA did not activate its new key.");
        Commit(root, host, staged, verified);
        log($"Renewed Linux RDA certificate for {host.Name}. Create and verify a new backup. New pin {verified.Agent}");
    }
}
