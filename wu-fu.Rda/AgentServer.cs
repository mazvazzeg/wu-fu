using System.Threading.Channels;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace WuFu.Rda;

internal sealed class AgentServer(X509Certificate2 certificate, string owner, Func<Request, Action<string>?, ScanResult> execute,
    Action scheduleRestart, Func<MachineRole>? readRole = null, Func<DcHealth>? readHealth = null,
    Func<bool>? pendingRestart = null, ReceiptStore? receipts = null, Func<string>? bootTime = null,
    Func<PostBootSync, DcHealth>? readPostBootHealth = null, string? settingsPath = null, AgentCertificates? agentKeys = null,
    AgentUpgrade? upgrades = null, AgentLog? log = null)
{
    private X509Certificate2 currentCertificate = certificate;
    private readonly X509Certificate2 initialCertificate = certificate;
    private X509Certificate2? proposedAgent;
    private int proposedMonths;
    private readonly SemaphoreSlim slots = new(8);
    private readonly Guid instance = Guid.NewGuid();
    private readonly object gate = new();
    private string currentOwner = owner.ToUpperInvariant();
    private string? candidate;
    private long proposedAt;
    private int activeCalls;
    private bool receiving;
    private Task? maintenance;
    private bool Upgrading => receiving || maintenance is { IsCompleted: false };
    private Task<ScanResult>? running;
    private (Guid Id, Task<ScanResult> Job)? lastInstall;
    private Task<DcHealth>? health;
    private Task<DcHealth>? postBootHealth;
    private readonly PostBootSync sync = new();
    private Request? active;
    private Guid? restartTicket;
    private DateTimeOffset issued;
    private InstallReceipt? receipt;
    private BootMarker Boot() => new((bootTime ?? WindowsUpdate.BootTime)(), instance);

    private bool TicketValid()
    {
        var age = DateTimeOffset.UtcNow - issued;
        return restartTicket != null && age >= TimeSpan.Zero && age <= ReceiptStore.Lifetime;
    }

    private void Restore()
    {
        if (receipts == null) return;
        try { receipt = receipts.Load(currentOwner, Protocol.Pin(currentCertificate), DateTimeOffset.UtcNow); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or System.Text.Json.JsonException) { return; } // Never authorize from an unreadable receipt.
        if (receipt == null) return;
        var result = receipt.Result ?? new ScanResult([], false,
            Error: "RDA stopped before installation completed. Inspect Windows Update and rescan.");
        lastInstall = (receipt.Operation, Task.FromResult(result));
        if (!receipt.Consumed && result.RestartTicket != null && result.InstallBoot != null)
        {
            issued = receipt.Written;
            restartTicket = result.RestartTicket;
        }
    }

    private void Consume()
    {
        if (receipt is { Consumed: false })
        {
            var consumed = receipt with { Consumed = true };
            receipts!.Save(consumed);
            receipt = consumed;
        }
        restartTicket = null;
    }

    // Local maintenance must acquire write access before stopping the service.
    // Hold a shared read handle across the job, including receipt writes.
    private FileStream? BeginActivity() => settingsPath == null ? null : File.OpenRead(settingsPath);

    private ScanResult Execute(Request request, ChannelWriter<string>? events)
    {
        void Log(string message) => log?.Write(message, request.Operation);
        try
        {
            using var activity = BeginActivity();
            Log($"Starting {request.Action} | selected={request.Updates?.Length ?? 0}");
            if (request.Installing && receipts != null)
            {
                // Invalidate the previous operation before touching Windows Update.
                var started = new InstallReceipt(currentOwner, Protocol.Pin(currentCertificate), request.Operation ?? Guid.Empty,
                    DateTimeOffset.UtcNow, null);
                receipts.Save(started);
                lock (gate) receipt = started;
            }
            var before = request is { Action: "install-stream", Restart: true } && receipts != null ? Boot() : null;
            var result = execute(request, events == null ? null : message => { Log(message); events.TryWrite(message); });
            Log($"{request.Action} | offered={result.Updates.Length} | installed={result.Installed} | reboot={result.RebootRequired}" +
                (result.Warning == null ? "" : $" | Warning: {result.Warning}") +
                (result.Error == null ? "" : $" | Error: {result.Error}"));
            if (!request.Installing) return result;
            if (request is { Action: "install-stream", Restart: true } &&
                result.SuccessfulPass(request.Updates!))
                result = result with { RestartTicket = Guid.NewGuid(), InstallBoot = before };
            lock (gate)
            {
                issued = DateTimeOffset.UtcNow;
                if (receipt != null)
                {
                    var completed = receipt with { Result = result, Written = issued };
                    receipts!.Save(completed);
                    receipt = completed;
                }
                restartTicket = result.RestartTicket;
            }
            return result;
        }
        catch (Exception ex) { Log($"{request.Action} failed | {ex.GetType().Name} 0x{ex.HResult:X8}"); throw; }
        finally { events?.TryComplete(); }
    }

    // Shift+I can finish without a reboot. Only retire the matching unused
    // authorization after a clean final pass. Retain the receipt for recovery.
    private void ReleaseInstall(Guid ticket)
    {
        using var activity = BeginActivity();
        lock (gate)
        {
            if (ticket != restartTicket || running is { IsCompleted: false } || !TicketValid() ||
                receipt is not { Consumed: false, Result: { Installed: true, Error: null, Warning: null,
                    RebootRequired: false, RestartScheduled: false, Remaining: null } result } ||
                result.RestartTicket != ticket)
                throw new InvalidOperationException("No matching completed installation without a pending reboot.");
            Consume();
        }
    }

    private void CompleteInstallation(Guid ticket)
    {
        using var activity = BeginActivity();
        lock (gate)
        {
            if (ticket != restartTicket || running is { IsCompleted: false } || !TicketValid() ||
                receipt?.Result?.InstallBoot is { } before && Boot().Time != before.Time)
                throw new InvalidOperationException("No matching completed install awaiting restart.");
            Consume();
            scheduleRestart();
            log?.Write("Scheduled restart after installation", receipt?.Operation);
        }
    }

    private void RestartPending(Guid agent)
    {
        using var activity = BeginActivity();
        lock (gate)
        {
            if (agent != instance || running is { IsCompleted: false })
                throw new InvalidOperationException("Agent changed or update operation still running.");
            if (!(pendingRestart ?? WindowsUpdate.PendingRestart)())
                throw new InvalidOperationException("Windows Update no longer reports a pending restart. Rescan.");
            Consume();
            scheduleRestart();
            log?.Write("Scheduled pending restart");
        }
    }
    public int Port { get; private set; }

    public Task Start(IPAddress address, int port, CancellationToken ct)
    {
        Restore();
        var listener = new TcpListener(address, port);
        listener.Start(16);
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return Listen(listener, ct);
    }

    private async Task Listen(TcpListener listener, CancellationToken ct)
    {
        using (listener)
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await slots.WaitAsync(ct);
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = Handle(client, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            lock (gate)
            {
                if (proposedAgent != null)
                {
                    try { agentKeys!.Retire(proposedAgent); }
                    finally { proposedAgent.Dispose(); proposedAgent = null; }
                }
                if (!ReferenceEquals(currentCertificate, initialCertificate)) currentCertificate.Dispose();
            }
        }
    }

    private bool CandidateValid() => candidate != null && Environment.TickCount64 - proposedAt < 120_000;

    private bool Authenticate(X509Certificate? peer)
    {
        lock (gate) return Protocol.Matches(peer, currentOwner, Protocol.Client) ||
            CandidateValid() && Protocol.Matches(peer, candidate!, Protocol.Client);
    }

    private bool UpdateBusy() => running is { IsCompleted: false } || TicketValid();
    private bool Busy() => Upgrading || UpdateBusy() ||
        health is { IsCompleted: false } || postBootHealth is { IsCompleted: false };

    // Called under gate. Only the current owner can nominate a successor.
    // The nominee has no management rights until it proves key possession
    // in a second TLS handshake and the updated settings are durable.
    private Reply Rotate(Request request, string peer)
    {
        if (settingsPath == null || !Protocol.IsPin(request.RotationPin) ||
            request != new Request(request.Action, RotationPin: request.RotationPin))
            throw new InvalidOperationException("Invalid rotation request.");
        if (Busy() || activeCalls != 0) throw new InvalidOperationException("Finish active work before rotation.");
        string pin = request.RotationPin!.ToUpperInvariant();
        if (request.Action == "prepare-rotation" && peer == currentOwner && pin != currentOwner)
        {
            if (CandidateValid() && candidate != pin) throw new InvalidOperationException("Another rotation is pending.");
            candidate = pin;
            proposedAt = Environment.TickCount64;
        }
        else if (request.Action == "activate-rotation" && peer == candidate && pin == currentOwner && CandidateValid())
        {
            SaveIdentity(peer, Protocol.Pin(currentCertificate));
            currentOwner = peer;
            candidate = null;
        }
        else throw new InvalidOperationException("Rotation authorization missing or expired.");
        return new(Build.FileVersion, RotationPin: candidate ?? currentOwner);
    }

    private void SaveIdentity(string ownerPin, string agentPin)
    {
        var settings = JsonSerializer.Deserialize(File.ReadAllText(settingsPath!), Wire.Default.Settings);
        if (settings == null || !currentOwner.Equals(settings.Owner, StringComparison.OrdinalIgnoreCase) ||
            settings.Agent != Protocol.Pin(currentCertificate) || settings.Port != Port)
            throw new InvalidOperationException("Agent settings changed. Inspect the installation.");
        var temp = settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, settings with { Owner = ownerPin, Agent = agentPin }, Wire.Default.Settings);
                stream.Flush(true);
            }
            File.Replace(temp, settingsPath!, null);
            receipt = null;
            lastInstall = null;
            restartTicket = null;
        }
        finally { File.Delete(temp); }
    }

    private Reply Renew(Request request, string peer)
    {
        if (settingsPath == null || agentKeys == null || peer != currentOwner || CandidateValid() ||
            !Protocol.IsPin(request.RotationPin) || request != new Request(request.Action, RotationPin: request.RotationPin,
                LifetimeMonths: request.Action == "prepare-rda" ? request.LifetimeMonths : null))
            throw new InvalidOperationException("Invalid RDA renewal request.");
        if (Busy() || activeCalls != 0) throw new InvalidOperationException("Finish active work before renewal.");
        if (request.Action == "prepare-rda" && request.RotationPin == Protocol.Pin(currentCertificate))
        {
            int months = request.LifetimeMonths ?? CertificateLifetime.Default;
            CertificateLifetime.Validate(months);
            if (proposedAgent != null && proposedMonths != months)
            {
                agentKeys.Retire(proposedAgent);
                proposedAgent.Dispose();
                proposedAgent = null;
            }
            proposedAgent ??= agentKeys.Create(months);
            proposedMonths = months;
            return new(Build.FileVersion, RotationPin: Protocol.Pin(proposedAgent));
        }
        if (request.Action != "activate-rda" || proposedAgent == null || request.RotationPin != Protocol.Pin(proposedAgent))
            throw new InvalidOperationException("Prepare the RDA key again.");
        SaveIdentity(currentOwner, request.RotationPin!);
        var previous = currentCertificate;
        currentCertificate = proposedAgent;
        proposedAgent = null;
        try { agentKeys.Retire(previous); }
        catch (System.Security.Cryptography.CryptographicException) { /* The new key is already active. */ }
        if (!ReferenceEquals(previous, initialCertificate)) previous.Dispose();
        return new(Build.FileVersion, RotationPin: Protocol.Pin(currentCertificate));
    }

    private async Task Handle(TcpClient client, CancellationToken ct)
    {
        bool admitted = false;
        using (client)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        using (var tls = new SslStream(client.GetStream(), false,
                   (_, peer, _, _) => Authenticate(peer)))
        try
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            X509Certificate2 presented;
            lock (gate) presented = currentCertificate;
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = presented, ClientCertificateRequired = true,
                EnabledSslProtocols = Protocol.Tls, AllowTlsResume = false, AllowRenegotiation = false
            }, deadline.Token);
            if (!tls.IsMutuallyAuthenticated) return;
            var request = await Protocol.Read(tls, Wire.Default.Request, 128 * 1024, deadline.Token);
            var reply = new Reply(Build.FileVersion);
            string peer = Protocol.Pin(tls.RemoteCertificate!);
            lock (gate)
            {
                if (!ReferenceEquals(presented, currentCertificate)) return;
                if (request.Action is "prepare-rda" or "activate-rda")
                {
                    try { reply = Renew(request, peer); }
                    catch (Exception ex) { reply = reply with { Error = Protocol.Error(ex) }; }
                }
                else if (request.Action is "prepare-rotation" or "activate-rotation")
                {
                    try { reply = Rotate(request, peer); }
                    catch (Exception ex) { reply = reply with { Error = Protocol.Error(ex) }; }
                }
                else
                {
                    // Recheck after reading: an old TLS connection can outlive a rotation.
                    if (peer != currentOwner) return;
                    if (request == new Request("upgrade-rda") && upgrades != null)
                    {
                        if (Busy() || activeCalls != 0 || CandidateValid() || proposedAgent != null)
                            reply = reply with { Error = "RDA busy. Finish updates, restarts or key rotation before upgrading." };
                        else
                        {
                            receiving = true;
                            admitted = true;
                        }
                    }
                    else if (Upgrading && request != new Request("status"))
                        reply = reply with { Error = "RDA upgrade in progress." };
                    else admitted = true;
                    if (admitted) activeCalls++;
                }
            }
            if (!admitted)
            {
                await Protocol.Send(tls, reply, Wire.Default.Reply, deadline.Token);
                return;
            }
            if (request == new Request("upgrade-rda") && upgrades != null)
            {
                deadline.CancelAfter(TimeSpan.FromMinutes(5));
                try
                {
                    var launched = await upgrades.Receive(tls, peer, Protocol.Pin(presented), deadline.Token);
                    lock (gate) maintenance = launched.Completion;
                    reply = reply with { Upgrading = true };
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    reply = reply with { Error = Protocol.Error(ex) };
                }
                finally { lock (gate) receiving = false; }
            }
            else if (request == new Request(AgentLog.Current) || request == new Request(AgentLog.Previous))
            {
                try
                {
                    reply = log == null ? reply with { Error = "RDA logging unavailable." } :
                        reply with { Log = await log.Read(request.Action == AgentLog.Previous, deadline.Token) };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                { reply = reply with { Error = "Cannot read the Windows RDA log." }; }
            }
            else if (request.ValidOperation)
            {
                deadline.CancelAfter(TimeSpan.FromMinutes(request.Installing ? 180 : 30));
                Task<ScanResult>? job;
                var events = request.Action == "install-stream" ? Channel.CreateUnbounded<string>() : null;
                lock (gate)
                {
                    if ((running is null || running.IsCompleted) &&
                        (request.Operation == null || request.Operation != lastInstall?.Id))
                    {
                        active = request;
                        if (request.Installing) restartTicket = null;
                        running = Task.Run(() => Execute(request, events?.Writer));
                        if (request.Installing)
                            lastInstall = request.Operation is { } id ? (id, running) : null;
                        job = running;
                    }
                    else job = !request.Installing && active == request ? running : null;
                }
                try
                {
                    if (job == null) throw new InvalidOperationException("Another update operation is running.");
                    if (events != null)
                        await foreach (var progress in events.Reader.ReadAllAsync(deadline.Token))
                            await Protocol.Send(tls, reply with { Progress = progress }, Wire.Default.Reply, deadline.Token);
                    var result = await job.WaitAsync(deadline.Token);
                    reply = request.Action == "scan" && result.Error != null
                        ? reply with { Error = result.Error } : reply with { Result = result };
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    reply = reply with { Error = Protocol.Error(e) };
                }
            }
            else if (request.Ticket is { } operation && request == new Request("install-result", Ticket: operation))
            {
                // Reattach to the original task, even if the progress socket was lost.
                // Never start work in response to a recovery query.
                Task<ScanResult>? job;
                lock (gate) job = lastInstall is { } saved && saved.Id == operation &&
                    (receipt == null || !saved.Job.IsCompleted || DateTimeOffset.UtcNow - receipt.Written <= ReceiptStore.Lifetime)
                    ? saved.Job : null;
                if (job == null) reply = reply with { Error = "No matching installation receipt. Inspect and rescan before retrying." };
                else
                {
                    deadline.CancelAfter(TimeSpan.FromMinutes(180));
                    try
                    {
                        var result = await job.WaitAsync(deadline.Token);
                        reply = result is { Error: not null, Info: null }
                            ? reply with { Error = result.Error } : reply with { Result = result };
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    { reply = reply with { Error = Protocol.Error(e) }; }
                }
            }
            else if (request.Ticket is { } unused && request == new Request("release-install", Ticket: unused))
            {
                try { ReleaseInstall(unused); }
                catch (Exception e) { reply = reply with { Error = Protocol.Error(e) }; }
            }
            else if (request.Ticket is { } ticket && request == new Request("complete-install", Ticket: ticket))
            {
                try { CompleteInstallation(ticket); reply = reply with { Scheduled = true }; }
                catch (Exception e) { reply = reply with { Error = Protocol.Error(e) }; }
            }
            else if (request.Ticket is { } agent && request == new Request("restart-pending", Ticket: agent))
            {
                try { RestartPending(agent); reply = reply with { Scheduled = true }; }
                catch (Exception e) { reply = reply with { Error = Protocol.Error(e) }; }
            }
            else if (request == new Request("boot"))
            {
                try { reply = reply with { Boot = Boot() }; }
                catch (Exception e) { reply = reply with { Error = Protocol.Error(e) }; }
            }
            else if (request == new Request("status") || request == new Request("dc-health") ||
                     request == new Request("dc-post-boot", Ticket: instance))
            {
                try
                {
                    var role = readRole?.Invoke() ?? MachineRole.Local();
                    lock (gate)
                    {
                        if (TicketValid() && receipt?.Result?.InstallBoot is { } before && before.Agent != instance)
                        {
                            // During startup WMI can lag behind the service. Until
                            // it responds, keep the agent busy and deny removal.
                            try { if (before.Time != Boot().Time) restartTicket = null; }
                            catch (Exception e) when (e is System.Reflection.TargetInvocationException or
                                System.Runtime.InteropServices.COMException or InvalidDataException) { }
                        }
                        bool status = request.Action == "status";
                        reply = reply with
                        {
                            Role = role, Busy = status ? Busy() : UpdateBusy(),
                            CanUpgrade = status && upgrades != null, Upgrading = status && Upgrading,
                            UnifiedManifest = status && upgrades != null,
                            CanRotate = status && settingsPath != null,
                            CanRenew = status && settingsPath != null && agentKeys != null
                        };
                    }
                    if (request.Action is "dc-health" or "dc-post-boot")
                    {
                        if (!role.IsDc) throw new InvalidOperationException("This machine is not a DC.");
                        deadline.CancelAfter(TimeSpan.FromSeconds(55));
                        Task<DcHealth> check;
                        lock (gate)
                        {
                            if (request.Action == "dc-post-boot")
                            {
                                if (reply.Busy) throw new InvalidOperationException("Agent busy. Waiting for DC check.");
                                if (postBootHealth == null || postBootHealth.IsCompleted)
                                    postBootHealth = Task.Run(() => readPostBootHealth?.Invoke(sync) ?? DomainHealth.Check(sync));
                                check = postBootHealth;
                            }
                            else
                            {
                                if (health == null || health.IsCompleted) health = Task.Run(readHealth ?? DomainHealth.Check);
                                check = health;
                            }
                        }
                        reply = reply with { Health = await check.WaitAsync(deadline.Token) };
                    }
                }
                catch (Exception e) { reply = reply with { Error = Protocol.Error(e) }; }
            }
            else reply = reply with { Error = "Unsupported action" };
            if (request.Action == "status" || reply.Result != null)
            {
                var windows = WindowsBuild.Local();
                reply = reply with { WindowsVersion = windows.Number.ToString(), WindowsRelease = windows.Release };
            }
            await Protocol.Send(tls, reply, Wire.Default.Reply, deadline.Token);
        }
        catch (Exception e) when (e is IOException or AuthenticationException or OperationCanceledException
                                     or System.Text.Json.JsonException or InvalidDataException or SocketException) { }
        finally
        {
            if (admitted) lock (gate) activeCalls--;
            slots.Release();
        }
    }
}
