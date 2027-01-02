using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace WuFu.Native;

internal static class ControllerRotation
{
    internal const string BackupWarning = "Older backups cannot authenticate to rotated agents.";
    internal const string BackupReminder = "Create and verify a new backup after rotation.";
    internal sealed record Endpoint(string Host, string Address, string Agent, bool Linux = false);
    internal delegate Task<Reply> Upgrade(Reply status, X509Certificate2 owner, string agent);
    internal sealed class UpgradeRequired(Reply status) : InvalidOperationException(
        $"RDA {status.Version} needs an upgrade for rotation. Use P with auto-upgrade enabled.")
    {
        internal Reply Status { get; } = status;
    }
    internal sealed record Journal(string Previous, string Next, int Port, Endpoint[] Targets, bool Strict, int Verified = 0)
    {
        internal int Total => Targets.Length + Verified;
        internal string Progress => $"{(Strict ? "Strict" : "Gradual")} {Verified}/{Total} verified, {Targets.Length} pending";
        internal bool Waiting(string host) => Targets.Any(t => t.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
    }
    internal static string PathFor(string root) => Path.Combine(root, "controller-rotation.dat");

    internal static void Save(string path, Journal journal)
    {
        byte[] bytes = UserProtection.Transform(JsonSerializer.SerializeToUtf8Bytes(journal), true);
        Identity.Save(path, Convert.ToBase64String(bytes));
    }

    internal static Journal Read(string path)
    {
        // Other hosts can commit a new journal while this worker reads its snapshot.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var bytes = UserProtection.Transform(Convert.FromBase64String(reader.ReadToEnd()), false);
        var state = JsonSerializer.Deserialize<Journal>(bytes);
        Validate(state);
        return state!;
    }

    internal static Journal? Pending(string root)
    {
        try { return Read(PathFor(root)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static void Validate(Journal? state)
    {
        if (state == null || !Protocol.IsPin(state.Previous) || !Protocol.IsPin(state.Next) ||
            state.Previous == state.Next || state.Port is < 1 or > 65535 || state.Targets == null ||
            state.Verified < 0 || state.Verified > int.MaxValue - state.Targets.Length ||
            state.Targets.Any(t => t?.Host == null || (t.Linux
                ? !LinuxPairing.ValidEndpoint(t.Host) || t.Address != LinuxPairing.Address(t.Host)
                : !AdModule.IsName(t.Host)) || t.Address == null ||
                !AdModule.IsName(t.Address) || !Protocol.IsPin(t.Agent)) ||
            state.Targets.DistinctBy(t => t.Host, StringComparer.OrdinalIgnoreCase).Count() != state.Targets.Length)
            throw new InvalidDataException("Invalid controller rotation journal.");
    }

    internal static Endpoint[] Resolve(AgentPin[] pins, Options options)
    {
        var inventory = options.Targets.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        return pins.Select(pin =>
        {
            if (!Protocol.IsPin(pin.Fingerprint))
                throw new InvalidDataException($"Inspect the unreadable pin for {pin.Host} before rotating.");
            var target = inventory.GetValueOrDefault(pin.Host);
            if (target is { Local: true } or { SkipReason: not null })
                throw new InvalidOperationException($"{pin.Host} is not an eligible remote target.");
            if (target == null) AdModule.ValidateAddress(pin.Host);
            return new Endpoint(pin.Host, target?.Address ?? pin.Host, pin.Fingerprint!);
        }).ToArray();
    }

    internal static async Task<string?> Show(Options options, CancellationToken ct)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            throw new InvalidOperationException("Controller rotation requires interactive confirmation.");
        using var exclusive = Identity.LockProfile(rotating: true);
        bool logged = true;
        void Report(string message)
        {
            logged &= UpdateLog.Rotation(message);
            ConsoleForm.Line(0, " WU-FU   |   CONTROLLER CERTIFICATE ROTATION", ConsoleColor.Cyan);
            ConsoleForm.Line(2, " " + message, ConsoleColor.White);
        }
        try
        {
            var result = await Run(Identity.Root, options, async message =>
            {
                bool yes = await ControllerBackupView.Confirm("ROTATE CONTROLLER CERTIFICATE", message, ct);
                Console.Clear();
                return yes;
            }, Report, ct);
            if (result == null) return null;
            return (logged ? "" : "Log unavailable. ") + (Pending(Identity.Root)?.Progress ?? "Rotated.") + " Back up and verify now.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UpdateLog.Rotation("Stopped. " + ex.Message);
            throw;
        }
        finally { Console.Clear(); }
    }

    // The caller holds identity.lock for the whole operation. Only fingerprints
    // and routing data go into the journal. Both private keys stay in Windows.
    internal static async Task<string?> Run(string root, Options options, Func<string, Task<bool>> confirm,
        Action<string> report, CancellationToken ct, ISet<string>? contacted = null)
    {
        string path = PathFor(root), currentFile = Path.Combine(root, "controller.sha256");
        if (!File.Exists(currentFile)) throw new InvalidOperationException("Initialize or restore a controller first.");
        string current = File.ReadAllText(currentFile).Trim();
        if (options.StateFile is { } file)
        {
            var recovery = PlanStore.ReadState(file);
            if (recovery.Plans.Count != 0 || recovery.Queue is { Tasks.Length: > 0 })
                throw new InvalidOperationException("Finish or reconcile saved jobs before certificate rotation.");
        }
        var pins = new AgentPinStore(root).List();
        var pending = Pending(root);
        var linux = LinuxPairing.List(root);
        var targets = pending?.Targets ?? Resolve(pins, options).Concat(linux.Select(p =>
            new Endpoint(p.Endpoint, LinuxPairing.Address(p.Endpoint), p.Pair.Agent, Linux: true))).ToArray();
        if (pending == null && (pins.Any(p => p.Pending != null) || linux.Any(p => p.Pair.Pending != null)))
            throw new InvalidOperationException("Finish pending RDA certificate renewals first.");
        if (pending != null && pending.Previous != current && pending.Next != current)
            throw new InvalidDataException("Controller changed during rotation. Inspect the profile.");
        bool strict = pending?.Strict ?? options.StrictRotation;
        string mode = strict ? "Strict. All agents must pass preflight." : "Gradual. Offline agents switch on next contact.";
        string prompt = pending == null
            ? $"Rotate ALL {targets.Length} pairings? Lifetime {options.LifetimeMonths} months.\n{mode}\nCurrent controller SHA-256\n{current}"
            : $"Resume rotation? {pending.Progress}\nNew SHA-256\n{pending.Next}";
        if (!await confirm($"{prompt}\n{BackupWarning}\n{BackupReminder}")) return null;

        bool resuming = pending != null;
        if (pending == null)
        {
            using var original = Identity.Open(current);
            if (strict)
            {
                for (int i = 0; i < targets.Length; i++)
                {
                    var target = targets[i];
                    report($"Checking {i + 1}/{targets.Length}  {target.Host}");
                    try { await Check(target, options.Port, original, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    { throw new IOException($"{target.Host}: {ex.Message} No pins changed.", ex); }
                }
            }
            ct.ThrowIfCancellationRequested();
            report(BackupWarning + " " + BackupReminder);
            using var replacement = Identity.CreateStored(options.LifetimeMonths);
            pending = new(current, Protocol.Pin(replacement), options.Port, targets, strict);
            Save(path, pending);
            report($"Started {mode} {pending.Previous} -> {pending.Next}");
        }
        using var next = Identity.Open(pending.Next);
        if (!strict && current != pending.Next) Identity.Save(currentFile, pending.Next);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            if (!strict && contacted != null && !contacted.Contains(target.Host)) continue;
            ct.ThrowIfCancellationRequested();
            report($"Rotating {target.Host}  {pending.Progress}");
            try
            {
                if (target.Linux ? !linux.Any(p => p.Endpoint == target.Host && p.Pair.Agent == target.Agent) :
                    !pins.Any(p => p.Host.Equals(target.Host, StringComparison.OrdinalIgnoreCase) && p.Fingerprint == target.Agent))
                    throw new InvalidDataException("Pairing changed during rotation.");
                await Handoff(target, pending, next, resuming || !seen.Add(target.Agent), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (strict) throw new IOException($"{target.Host}: {ex.Message} Resume rotation with C.", ex);
                report($"Pending {target.Host}. {ex.Message}");
                continue;
            }
            pending = Verified(path, pending, target);
            report($"Verified {target.Host}  {pending.Progress}");
        }
        if (pending.Targets.Length == 0) Finish(root, pending, report);
        else report(pending.Progress + ". Back up both keys now and verify the backup.");
        return pending.Next;
    }

    private static async Task Handoff(Endpoint target, Journal journal, X509Certificate2 next, bool uncertain,
        CancellationToken ct, Upgrade? upgrade = null)
    {
        if (uncertain && await AlreadyRotated(target, journal.Port, next, ct)) return;
        using var previous = Identity.Open(journal.Previous);
        if (target.Linux)
        {
            await Switch(target, journal.Port, previous, next, ct);
            return;
        }
        // Only a pinned, idle RDA that authenticates the previous controller may
        // request an in-place upgrade. A failed handshake is never authorization.
        var status = await Remote.Request(target.Address, journal.Port, previous, target.Agent, "status", ct);
        RequireIdle(status);
        if (!status.CanRotate && upgrade != null)
        {
            status = await upgrade(status, previous, target.Agent);
            RequireIdle(status);
        }
        RequireRotation(status);
        await Switch(target, journal.Port, previous, next, ct);
    }

    private static Journal Verified(string path, Journal journal, Endpoint target)
    {
        var updated = journal with { Targets = journal.Targets.Where(t => t != target).ToArray(), Verified = journal.Verified + 1 };
        Save(path, updated);
        return updated;
    }

    private static void Finish(string root, Journal journal, Action<string> report)
    {
        string marker = Path.Combine(root, "controller.sha256");
        if (File.ReadAllText(marker).Trim() != journal.Next) Identity.Save(marker, journal.Next);
        File.Delete(PathFor(root));
        report($"New controller SHA-256 {journal.Next}");
        report($"Rotated {journal.Verified} pairings. Create and verify a new backup.");
    }

    // Only the affected host needs to wait. Never use the previous key to do regular work.
    internal static async Task OnContact(string root, Target host, int port, CancellationToken ct, Upgrade? upgrade = null)
    {
        void Log(string message) { if (root == Identity.Root) UpdateLog.Rotation(message); }
        var journal = Pending(root);
        if (journal == null) return;
        if (journal.Strict) throw new InvalidOperationException("Resume strict rotation with C in Controller options.");
        var target = journal.Targets.FirstOrDefault(t => t.Host.Equals(LinuxPairing.Key(host), StringComparison.OrdinalIgnoreCase));
        if (target == null) return;
        if (host.Local || host.SkipReason != null || journal.Port != port ||
            File.ReadAllText(Path.Combine(root, "controller.sha256")).Trim() != journal.Next ||
            (target.Linux ? LinuxPairing.Read(root, target.Host)?.Agent : new AgentPinStore(root).Known(host.Name)) != target.Agent)
            throw new InvalidOperationException("Controller, RDA port or pairing changed during rotation. Inspect Controller options.");
        using var next = Identity.Open(journal.Next);
        try
        {
            await Handoff(target with { Address = host.Address }, journal, next, true, ct, upgrade);
            Identity.WithProfile(root, () =>
            {
                var latest = Pending(root);
                if (latest?.Next != journal.Next || !latest.Targets.Contains(target)) return;
                latest = Verified(PathFor(root), latest, target);
                Log($"Verified {host.Name} on contact. {latest.Progress}");
                if (latest.Targets.Length == 0) Finish(root, latest, Log);
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"Pending {host.Name}. {ex.Message}");
            throw;
        }
    }

    internal static void Forget(string root, string host)
    {
        if (Pending(root) is not { Strict: false } journal || !journal.Waiting(host)) return;
        var remaining = journal.Targets.Where(t => !t.Host.Equals(host, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (remaining.Length == 0) Finish(root, journal, message => UpdateLog.Rotation(message));
        else Save(PathFor(root), journal with { Targets = remaining });
    }

    private static async Task Check(Endpoint target, int port, X509Certificate2 cert, CancellationToken ct)
    {
        if (target.Linux)
        {
            await LinuxCertificates.Check(target, port, cert, ct);
            return;
        }
        var reply = await Remote.Request(target.Address, port, cert, target.Agent, "status", ct);
        RequireIdle(reply);
        RequireRotation(reply);
    }

    private static void RequireIdle(Reply reply)
    {
        bool older = Remote.NeedsUpgrade(reply);
        if (reply.Busy) throw new InvalidOperationException("Agent busy or awaiting restart.");
        if (!reply.CanRotate && !older)
            throw new InvalidOperationException("Installed RDA lacks rotation support. Check the installed build.");
    }

    private static void RequireRotation(Reply reply)
    {
        if (!reply.CanRotate) throw new UpgradeRequired(reply);
    }

    private static async Task<bool> AlreadyRotated(Endpoint target, int port, X509Certificate2 next, CancellationToken ct)
    {
        try { await Check(target, port, next, ct); return true; }
        catch (Remote.IdentityFailure) { throw; }
        catch (Exception ex) when (ex is AuthenticationException or IOException or System.Net.Sockets.SocketException)
        { return false; }
    }

    internal static async Task Switch(Endpoint target, int port, X509Certificate2 previous, X509Certificate2 next, CancellationToken ct)
    {
        if (target.Linux)
        {
            await LinuxCertificates.Switch(target, port, previous, next, ct);
            return;
        }
        string pin = Protocol.Pin(next);
        async Task Exchange(X509Certificate2 cert, string action, string expected)
        {
            var reply = await Remote.Request(target.Address, port, cert, target.Agent, action, ct, rotationPin: expected);
            if (reply.Protocol != 1 || reply.Error != null || reply.RotationPin != pin)
                throw new InvalidDataException(reply.Error ?? "Unverified rotation response.");
        }
        await Exchange(previous, "prepare-rotation", pin);
        await Exchange(next, "activate-rotation", Protocol.Pin(previous));
        await Check(target, port, next, ct);
    }
}
