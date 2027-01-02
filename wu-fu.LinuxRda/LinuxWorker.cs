using System.Text.Json;
using WuFu.Native;

namespace WuFu.Linux;

// The operation belongs to the service, never to the requesting TCP connection.
internal sealed class LinuxWorker(string directory, ILinuxPackages packages, LinuxUpgrade? upgrade = null)
{
    private readonly object gate = new();
    private readonly AgentLog log = new(directory);
    private bool busy;
    private bool upgrading;
    private Guid scheduledBoot;
    private DateTime scheduledUntil;
    private bool RestartPending(Guid boot) => boot == scheduledBoot && DateTime.UtcNow < scheduledUntil;
    private Guid active;
    private volatile string? progress;
    private string ReceiptPath => Path.Combine(directory, "installation.json");

    private LinuxReceipt? Receipt()
    {
        if (!File.Exists(ReceiptPath)) return null;
        return JsonSerializer.Deserialize(File.ReadAllBytes(ReceiptPath), LinuxWire.Default.LinuxReceipt)
            ?? throw new InvalidDataException("Invalid installation receipt.");
    }

    private void Save(LinuxReceipt receipt)
    {
        string temp = ReceiptPath + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, receipt, LinuxWire.Default.LinuxReceipt);
            file.Flush(true);
        }
        File.Move(temp, ReceiptPath, true);
    }

    internal async Task<LinuxResponse> Handle(LinuxRequest request, CancellationToken ct,
        LinuxKeys? keys = null, LinuxIdentity? snapshot = null, string? client = null, Stream? channel = null)
    {
        var reply = new LinuxResponse(upgrade?.InstalledVersion.ToString() ?? Build.FileVersion, packages.Boot, Operation: request.Operation);
        if (!request.Valid) return reply with { Error = "Invalid Linux RDA request." };
        if (request.Action is AgentLog.Current or AgentLog.Previous)
        {
            lock (gate) keys?.Authorize(snapshot!, client!, request.Action);
            try { return reply with { Log = await log.Read(request.Action == AgentLog.Previous, ct) }; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { return reply with { Error = "Cannot read the Linux RDA log." }; }
        }
        if (request.Action == "hello")
        {
            lock (gate) keys?.Authorize(snapshot!, client!, request.Action);
            var inventory = await packages.Inventory(ct);
            lock (gate) return reply with { Inventory = inventory, Busy = busy, Upgrading = upgrading,
                Scheduled = RestartPending(reply.Boot), AptSafety = true, InitrdRepair = true };
        }
        FileStream lease;
        lock (gate)
        {
            keys?.Authorize(snapshot!, client!, request.Action);
            if (request.Action is "install" or "result")
            {
                var old = Receipt();
                if (old?.Operation == request.Operation)
                {
                    if (!request.Updates!.SequenceEqual(old.Updates))
                        return reply with { Error = "Receipt does not match the selected packages." };
                    if (active == old.Operation) return reply with { Busy = true, Progress = progress };
                    if (old.Result == null && old.Error == null)
                        return reply with { Error = "Interrupted package transaction. Inspect package logs and rescan." };
                    return reply with { Result = old.Result, Boot = old.Boot, Error = old.Error, RepositoryIssues = old.RepositoryIssues };
                }
                if (request.Action == "result")
                    return reply with { Error = "No matching installation receipt. Inspect the host before retrying." };
            }
            if (busy || RestartPending(reply.Boot)) return reply with { Error = "Linux RDA is busy or restarting." };
            // Deployment takes the same exclusive lock before replacing the service.
            lease = File.Open(Path.Combine(directory, "transaction.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            if (request.CertificateAction)
            {
                using (lease) return reply with { Pin = (keys ?? throw new InvalidOperationException("Missing identity.")).Change(request) };
            }
            if (request.Action == "install")
            {
                var receipt = new LinuxReceipt(request.Operation, request.Updates!, reply.Boot);
                try { Save(receipt); }
                catch { lease.Dispose(); throw; }
                busy = true;
                active = request.Operation;
                progress = "Linux RDA | Rechecking package versions";
                _ = Task.Run(() => Install(receipt, lease, request.Policy, request.ApprovedRemovals));
                return reply with { Busy = true, Progress = progress };
            }
            busy = true;
        }

        var warnings = new RepositoryWarnings();
        void Diagnostic(string line) { warnings.Record(line); log.Write(line); }
        Task<LinuxResult> Scan() => packages.Run(null, line => log.Write(line), Diagnostic, ct, request.Policy);
        try
        {
            log.Write($"Starting {request.Action}");
            if (request.Action == "upgrade-rda")
            {
                if (upgrade == null || channel == null || keys == null)
                    throw new InvalidOperationException("Linux RDA upgrade unavailable.");
                await upgrade.Receive(channel, request, reply, ct);
                lock (gate) upgrading = true;
                return reply with { Upgrading = true, Busy = true };
            }
            if (request.Action is "apt-check" or "apt-configure" or "apt-repair-initrd")
            {
                var health = await packages.CheckApt(request.Action switch
                {
                    "apt-configure" => AptAction.Configure,
                    "apt-repair-initrd" => AptAction.RepairInitrd,
                    _ => AptAction.Check
                }, Diagnostic, ct);
                log.Write(health.Report);
                return reply with { Health = health };
            }
            if (request.Action == "preview")
            {
                var preview = await packages.Run(request.Updates, Diagnostic, Diagnostic, ct, request.Policy, preview: true);
                return reply with { Result = preview, RepositoryIssues = warnings.Snapshot() };
            }
            if (request.Action == "scan")
            {
                var result = await Scan();
                log.Write($"{result.Provider} | scan complete | offered={result.Offers.Length} | reboot={result.Reboot}");
                return reply with { Result = result, RepositoryIssues = warnings.Snapshot() };
            }
            if (request.Boot != reply.Boot) return reply with { Error = "Linux boot ID changed. Rescan." };
            if (!request.Always && !(await Scan()).Reboot)
                return reply with { Error = "Linux no longer reports a required restart." };
            await packages.Restart(ct);
            log.Write("Restart scheduled");
            lock (gate)
            {
                scheduledBoot = reply.Boot;
                scheduledUntil = DateTime.UtcNow.AddMinutes(5);
            }
            return reply with { Scheduled = true };
        }
        catch (Exception ex)
        {
            log.Write($"{request.Action} failed | {Error(ex)}");
            if (ex is not OperationCanceledException && warnings.Snapshot() is { Length: > 0 } issues)
                return reply with { Error = Error(ex), RepositoryIssues = issues };
            throw;
        }
        finally
        {
            lock (gate) { lease.Dispose(); busy = upgrading; }
        }
    }

    // Called after the acknowledgement attempt. A lost connection cannot cancel
    // an accepted upgrade. Keep the reservation until restart or helper failure.
    internal void ApplyUpgrade()
    {
        try { upgrade!.Apply(); }
        catch (Exception ex) { Console.Error.WriteLine("Linux RDA upgrade failed. " + ex.Message); }
        finally { lock (gate) busy = upgrading = false; }
    }

    private async Task Install(LinuxReceipt receipt, FileStream lease, LinuxPolicy policy, string[]? approved)
    {
        var warnings = new RepositoryWarnings();
        void Log(string line) { warnings.Record(line); log.Write(line, receipt.Operation); }
        try
        {
            // No client cancellation or arbitrary timeout may kill dpkg or rpm.
            Log($"Starting install | selected={receipt.Updates.Length}");
            var result = await packages.Run(receipt.Updates, line => { progress = line; Log(line); }, Log, CancellationToken.None, policy, approved: approved);
            receipt = receipt with { Result = result };
            Log(result.Error == null ? $"Install complete | reboot={result.Reboot}" : $"Install failed | {result.Error}");
        }
        catch (Exception ex)
        {
            receipt = receipt with { Error = Error(ex) };
            Log($"Install failed | {receipt.Error}");
        }
        lock (gate)
        {
            try { Save(receipt with { RepositoryIssues = warnings.Snapshot() }); }
            catch (Exception) { Log("Failed to persist Linux installation result."); Console.Error.WriteLine("Failed to persist Linux installation result."); }
            finally { active = Guid.Empty; busy = false; lease.Dispose(); }
        }
    }

    internal static string Error(Exception ex) => ex is InvalidDataException or InvalidOperationException
        ? ex.Message : "Linux RDA operation failed. Check service and package logs.";
}
