using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;

namespace WuFu.Native;

internal sealed class CertificateRenewal
{
    private readonly ConcurrentDictionary<string, (Target Host, DateTime Expiry)> contacts = new(StringComparer.OrdinalIgnoreCase);

    internal void Observe(Target host, Reply reply)
    {
        if (reply is { Error: null, Protocol: 1, PeerExpiryUtc: { } expiry } && !host.Local && host.SkipReason == null)
            contacts[host.Name] = (host, expiry);
    }

    internal void Observe(Target host, LinuxResponse reply)
    {
        if (reply.Error == null && reply.PeerExpiryUtc != default && !host.Local && host.SkipReason == null && host.Ssh != null)
            contacts[LinuxPairing.Key(host)] = (host, reply.PeerExpiryUtc);
    }

    internal static bool Due(DateTime expiryUtc, int days, DateTime nowUtc) =>
        expiryUtc > nowUtc && expiryUtc <= nowUtc.AddDays(days);

    internal static async Task<string> BeforeWork(Target host, Options options, CancellationToken ct,
        ControllerRotation.Upgrade? upgrade = null)
    {
        if (Identity.RotationPending)
            await ControllerRotation.OnContact(Identity.Root, host, options.Port, ct, upgrade);
        var pin = Identity.Pins.Read(host.Name) ?? throw new InvalidOperationException("Agent pairing no longer exists.");
        if (pin.Pending == null) return pin.Fingerprint!;
        using var controller = Identity.Controller(false);
        var verified = await VerifySwitch(host, options.Port, controller, pin, ct);
        Identity.WithProfile(Identity.Root, () => Commit(Identity.Pins, pin, verified));
        UpdateLog.Rotation($"Recovered RDA certificate for {host.Name}. Current pin {verified}");
        return verified;
    }

    // Only the two exact fingerprints saved before activation are eligible.
    // Probe the new certificate first in case the last acknowledgement was lost.
    internal static async Task<string> VerifySwitch(Target host, int port, X509Certificate2 controller, AgentPin pin, CancellationToken ct)
    {
        string selected = pin.Pending!;
        Reply result;
        try { result = await Remote.Request(host.Address, port, controller, selected, "status", ct); }
        catch (Remote.IdentityFailure)
        {
            selected = pin.Fingerprint!;
            result = await Remote.Request(host.Address, port, controller, selected, "status", ct);
        }
        if (result.Protocol != 1 || result.Error != null) throw new InvalidDataException(result.Error ?? "Invalid renewal response.");
        return selected;
    }

    internal static void Commit(AgentPinStore pins, AgentPin staged, string verified)
    {
        if (verified != staged.Pending && verified != staged.Fingerprint || pins.Read(staged.Host) != staged)
            throw new InvalidDataException("Pairing changed during RDA renewal.");
        foreach (var item in pins.List().Where(p => p.Fingerprint == staged.Fingerprint && p.Pending == staged.Pending))
            pins.Write(new(item.Host, verified));
    }

    // Call at a batch boundary. Recovery records must keep the original pins until
    // installation receipts and restart authorizations have been reconciled.
    internal async Task Flush(Options options, CancellationToken ct, Action<string>? notify = null, string? root = null)
    {
        if (contacts.IsEmpty || ct.IsCancellationRequested) return;
        root ??= Identity.Root;
        var seen = contacts.Values.ToArray();
        contacts.Clear();
        void Log(string message)
        {
            if (root == Identity.Root) UpdateLog.Rotation(message);
            notify?.Invoke(message);
        }
        try
        {
            using var exclusive = Identity.LockProfile(rotating: true, root);
            var pins = new AgentPinStore(root);
            string marker = Path.Combine(root, "controller.sha256");
            if (!File.Exists(marker)) return;
            var journal = ControllerRotation.Pending(root);
            if (journal is { Strict: true }) return;
            var now = DateTime.UtcNow;
            using var original = Identity.Open(File.ReadAllText(marker).Trim());
            bool renewController = journal == null && Due(original.NotAfter.ToUniversalTime(), options.RenewalDays, now);
            if (!renewController && !seen.Any(item => Due(item.Expiry, options.RenewalDays, now))) return;
            if (options.StateFile is { } file)
            {
                var state = PlanStore.ReadState(file);
                if (state.Plans.Count != 0 || state.Queue is { Tasks.Length: > 0 })
                {
                    Log("Certificate renewal deferred until saved work finishes.");
                    return;
                }
            }
            if (renewController)
            {
                try
                {
                    var names = seen.Select(item => LinuxPairing.Key(item.Host)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    await ControllerRotation.Run(root, options, _ => Task.FromResult(true), Log, ct, names);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log("Automatic controller renewal incomplete. " + ex.Message);
                }
                journal = ControllerRotation.Pending(root);
                if (journal is { Strict: true }) return;
            }

            using var current = Identity.Open(File.ReadAllText(marker).Trim());
            foreach (var (host, expiry) in seen)
            {
                if (!Due(expiry, options.RenewalDays, now) || journal?.Waiting(LinuxPairing.Key(host)) == true) continue;
                try
                {
                    if (host.Ssh != null)
                    {
                        await LinuxCertificates.Renew(root, host, options, current, Log, ct);
                        continue;
                    }
                    var pin = pins.Read(host.Name);
                    if (pin == null || pin.Pending != null || journal?.Targets.Any(t => t.Agent == pin.Fingerprint) == true) continue;
                    await RenewAgent(pins, host, options, current, pin, Log, ct);
                    Log($"Renewed RDA certificate for {host.Name}. Create and verify a new backup. New pin {pins.Known(host.Name)}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { Log($"RDA renewal deferred for {host.Name}. {ex.Message}"); }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { Log("Certificate renewal deferred. " + ex.Message); }
    }

    private static async Task RenewAgent(AgentPinStore pins, Target host, Options options, X509Certificate2 controller,
        AgentPin pin, Action<string> log, CancellationToken ct)
    {
        string old = pin.Fingerprint!;
        Task<Reply> Ask(string action, string? expected = null) =>
            Remote.Request(host.Address, options.Port, controller, old, action, ct, rotationPin: expected);
        var status = await Ask("status");
        if (status.Error != null || status.Protocol != 1 || !status.CanRenew ||
            options.LifetimeMonths != CertificateLifetime.Default && Remote.NeedsUpgrade(status))
            throw new InvalidOperationException(status.Error ?? "Upgrade RDA to enable certificate renewal.");
        if (status.Busy) throw new InvalidOperationException("Agent busy or awaiting restart.");
        if (status.PeerExpiryUtc is not { } expiry || !Due(expiry, options.RenewalDays, DateTime.UtcNow))
            throw new InvalidOperationException("Certificate no longer due.");
        log(ControllerRotation.BackupWarning + " " + ControllerRotation.BackupReminder);
        var proposal = await Remote.Request(host.Address, options.Port, controller, old, "prepare-rda", ct,
            rotationPin: old, lifetimeMonths: options.LifetimeMonths);
        if (proposal.Protocol != 1 || proposal.Error != null || !Protocol.IsPin(proposal.RotationPin) || proposal.RotationPin == old)
            throw new InvalidDataException(proposal.Error ?? "Invalid renewal proposal.");
        var staged = pin with { Pending = proposal.RotationPin };
        foreach (var alias in pins.List().Where(p => p.Fingerprint == old))
            pins.Write(alias with { Pending = staged.Pending });
        var reply = await Ask("activate-rda", staged.Pending);
        if (reply.Protocol != 1 || reply.Error != null || reply.RotationPin != staged.Pending)
            throw new InvalidDataException(reply.Error ?? "Unverified RDA renewal.");
        var verified = await VerifySwitch(host, options.Port, controller, staged, ct);
        if (verified != staged.Pending) throw new InvalidDataException("RDA did not activate its new key.");
        Commit(pins, staged, verified);
    }
}
