using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace WuFu.Native;

internal static class Remote
{
    internal const string ManualService = "Agent only. Install or remove locally. Use P to upgrade a paired 0.2+ RDA.";
    internal const string ManualUpgrade = "Upgrade locally with wu-fu-rda.exe --upgrade, then reassess.";
    internal static bool CanDeploy(Target host)
    {
        if (host.Local || host.SkipReason != null) return false;
        if (host.Ssh != null) return host.LinuxEnrolled || host.OfferedKey != null && host.Linux?.Deployable == true;
        if (!host.AgentOnly) return true;
        try { return Identity.Known(host.Name) != null; }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidDataException or UnauthorizedAccessException)
        { return false; } // Assessment reports unreadable pins.
    }

    private static string MissingPin(Target host) => $"No saved pin for {host.Name}. Use Manage host (F4) then Enroll (E) with the RDA fingerprint.";
    internal sealed class IdentityFailure() : AuthenticationException("RDA certificate rejected. Check the pin, validity and server role.");
    private static bool Transient(Exception ex) =>
        ex is IOException or SocketException or TimeoutException || ex is AuthenticationException and not IdentityFailure;

    internal static async Task<T> RetryRead<T>(Func<CancellationToken, Task<T>> read, RetryOptions options,
        Action<string> progress, CancellationToken ct, bool allowLongJob = false)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(options.Restart);
        string? last = null;
        try
        {
            while (true)
            {
                // A connected installer or WUA search keeps its own longer job
                // deadline. The reboot retry budget limits further connections.
                limit.Token.ThrowIfCancellationRequested();
                try { return await read(allowLongJob ? ct : limit.Token); }
                catch (Exception ex) when (Transient(ex))
                {
                    last = ex.GetBaseException().Message;
                    progress($"RDA unavailable. Retrying in {options.IntervalSeconds}s. {last}");
                }
                await Task.Delay(options.Interval, limit.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException($"RDA reconnect timed out after {options.RestartMinutes} min. {last}"); }
    }

    public static async Task<Reply> Request(string host, int port, X509Certificate2 controller, string pin,
        string action, CancellationToken ct, UpdateRoute? route = null, PatchId? update = null,
        PatchId[]? updates = null, bool restart = false, Action<string>? progress = null, Guid? ticket = null,
        Guid? operation = null, RestorePolicy restore = RestorePolicy.Off, string? rotationPin = null, int? lifetimeMonths = null,
        ReleaseProof? package = null, Stream? binary = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        bool rejected = false;
        try
        {
            using var socket = new TcpClient();
            await socket.ConnectAsync(host, port, timeout.Token);
            using var tls = new SslStream(socket.GetStream(), false, (_, peer, _, _) =>
            {
                bool trusted = Protocol.Matches(peer, pin, Protocol.Server);
                rejected = peer != null && !trusted;
                return trusted;
            });
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host, EnabledSslProtocols = Protocol.Tls, AllowTlsResume = false,
                LocalCertificateSelectionCallback = (_, _, _, _, _) => controller,
                ClientCertificates = new() { controller }, AllowRenegotiation = false
            }, timeout.Token);
            if (!tls.IsMutuallyAuthenticated) throw new InvalidDataException("RDA did not request controller authentication.");
            var request = new Request(action, route, update, updates, restart, ticket, operation, restore, rotationPin, lifetimeMonths);
            if (action == "install-result") timeout.CancelAfter(TimeSpan.FromMinutes(181));
            if (action is "dc-health" or "dc-post-boot") timeout.CancelAfter(TimeSpan.FromSeconds(60));
            if (request.ValidOperation)
                timeout.CancelAfter(TimeSpan.FromMinutes(request.Installing ? 181 : 31));
            await Protocol.Send(tls, request, Wire.Default.Request, timeout.Token);
            if (action == "upgrade-rda" && package != null && binary != null)
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(5));
                await Protocol.Send(tls, package, Wire.Default.ReleaseProof, timeout.Token);
                var ready = await Protocol.Read(tls, Wire.Default.Reply, 4096, timeout.Token);
                if (ready.Error != null) return ready;
                if (ready.Protocol != 1 || ready.Progress != "send-rda")
                    throw new InvalidDataException("Agent did not authorize a signed transfer.");
                await binary.CopyToAsync(tls, timeout.Token);
            }
            while (true)
            {
                var response = await Protocol.Read(tls, Wire.Default.Reply, 8 * 1024 * 1024, timeout.Token);
                if (response.Progress == null) return action == "status"
                    ? response with { PeerExpiryUtc = ((X509Certificate2)tls.RemoteCertificate!).NotAfter.ToUniversalTime() }
                    : response;
                if (action != "install-stream" || response.Result != null || response.Error != null || response.Progress.Length > 16384)
                    throw new InvalidDataException("Invalid RDA progress frame.");
                progress?.Invoke(response.Progress);
            }
        }
        catch (Exception) when (rejected) { throw new IdentityFailure(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"RDA {action} timed out.");
        }
    }

    internal static async Task<Reply> EnrollManual(Target host, int port, string pin, CancellationToken ct)
    {
        if (host.Local || host.SkipReason != null)
            throw new InvalidOperationException(host.SkipReason ?? "Select a remote computer for enrollment.");
        using var controller = Identity.Controller(false);
        var status = await VerifyManual(host.Address, port, controller, pin, Identity.Known(host.Name), ct);
        ct.ThrowIfCancellationRequested();
        Identity.RememberManual(host.Name, pin.ToUpperInvariant());
        host.RecordVersions(status);
        if (status.Role != null) host.ReportedRole = status.Role;
        return status;
    }

    internal static async Task<Reply> VerifyManual(string address, int port, X509Certificate2 controller,
        string pin, string? known, CancellationToken ct)
    {
        if (!Protocol.IsPin(pin)) throw new ArgumentException("Expected the full RDA SHA-256 fingerprint.");
        pin = pin.ToUpperInvariant();
        if (known != null && !string.Equals(known, pin, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The saved RDA fingerprint differs. Verify the host and existing pairing before recovery.");
        var status = await Request(address, port, controller, pin, "status", ct);
        if (NeedsUpgrade(status) && !status.CanUpgrade) throw new InvalidOperationException("RDA is older than this controller. " + ManualUpgrade);
        return status;
    }

    internal static bool NeedsUpgrade(Reply reply)
    {
        if (reply.Error != null) throw new InvalidDataException(reply.Error);
        if (!Version.TryParse(reply.Version, out var current) || current.Revision < 0)
            throw new InvalidDataException("Invalid RDA version.");
        if (reply.Protocol != 1) throw new InvalidDataException("Unsupported RDA protocol. Inspect manually.");
        return current < Build.AgentVersion;
    }

    public static async Task<ScanResult?> Scan(Target host, Options options,
        Action<string, string?> report, CancellationToken ct) =>
        (await Run(host, options, options.Mode == Mode.Scan && options.DeployMissing && !host.AgentOnly ? Mode.Deploy : options.Mode,
            true, report, ct)).Scan;

    public static async Task<ScanResult> Install(Target host, Options options, UpdateRoute route, PatchId[] ids,
        bool restart, Action<string> progress, CancellationToken ct, Guid? operation = null, bool reconnect = false,
        RestorePolicy restore = RestorePolicy.Off)
    {
        if (host.Local || host.SkipReason != null || Identity.Known(host.Name) is not { } pin)
            throw new InvalidOperationException("A verified, paired remote agent is required.");
        pin = await CertificateRenewal.BeforeWork(host, options, ct);
        using var controller = Identity.Controller(false);
        Task<Reply> Status(CancellationToken token) => Request(host.Address, options.Port, controller, pin, "status", token);
        var status = reconnect || restart ? await RetryRead(Status, options.Retry, progress, ct) : await Status(ct);
        if (NeedsUpgrade(status)) throw new InvalidOperationException("Upgrade RDA and scan again.");
        options.Renewals.Observe(host, status);
        host.RecordVersions(status);
        if (restart) RequireRole(host, status.Role);
        host.ReportedRole = status.Role;
        var reply = reconnect
            ? await RetryRead(token => Request(host.Address, options.Port, controller, pin, "install-result", token, ticket: operation),
                options.Retry, progress, ct, allowLongJob: true)
            : await Request(host.Address, options.Port, controller, pin, "install-stream", ct, route,
                updates: ids, restart: restart, progress: progress, operation: operation, restore: restore);
        return VerifyResult(host, reply, status, route);
    }

    public static async Task<ScanResult> Restart(Target host, Options options, ScanResult installed, bool pendingOnly,
        Action<string> progress, CancellationToken ct, BootMarker? previous = null, Action<BootMarker>? record = null,
        Action<bool>? observe = null)
    {
        if (host.Local || host.SkipReason != null || Identity.Known(host.Name) is not { } pin ||
            (!pendingOnly && installed.RestartTicket == null) || installed.Info == null)
            throw new InvalidOperationException("Missing restart authorization or paired agent.");
        var route = installed.Info.Route;
        pin = await CertificateRenewal.BeforeWork(host, options, ct);
        using var controller = Identity.Controller(false);
        var retry = options.Retry;
        Task<Reply> ReadStatus(CancellationToken cancellation, bool verifying = false) => RetryRead(async token =>
        {
            var reply = await Request(host.Address, options.Port, controller, pin, "status", token);
            if (WindowsRestart.InProgress(reply.Error))
            {
                if (verifying) throw new ShuttingDown();
                throw new IOException(reply.Error);
            }
            return reply;
        }, retry, progress, cancellation);
        BootMarker? verifiedBoot = null;
        bool monitoring = previous != null;
        async Task<Reply> BootProbe(CancellationToken token)
        {
            try
            {
                var response = await Request(host.Address, options.Port, controller, pin, "boot", token);
                if (monitoring) observe?.Invoke(true);
                return response;
            }
            catch (Exception ex) when (monitoring && Transient(ex))
            {
                observe?.Invoke(false);
                throw;
            }
        }
        if (previous != null)
        {
            progress("Checking previous restart. No second restart will be sent.");
            verifiedBoot = await WaitForRestart(previous, async token =>
            {
                var response = await BootProbe(token);
                if (response.Error != null) throw new IOException("Boot time unavailable. " + response.Error);
                if (NeedsUpgrade(response) || response.Boot == null || response.Boot.Agent == Guid.Empty ||
                    string.IsNullOrEmpty(response.Boot.Time)) throw new InvalidDataException("Cannot verify recovered boot.");
                return response.Boot;
            }, retry.Restart, retry.Interval, ct, progress);
        }
        var status = await ReadStatus(ct);
        if (NeedsUpgrade(status)) throw new InvalidOperationException("RDA changed before restart.");
        options.Renewals.Observe(host, status);
        host.RecordVersions(status);
        RequireRole(host, status.Role);
        host.ReportedRole = status.Role;
        host.Health = null;
        progress("Verified role: " + host.RoleDetails);
        async Task<BootMarker> Boot(CancellationToken token)
        {
            var response = await BootProbe(token);
            if (response.Error != null) throw new IOException("Boot time unavailable. " + response.Error);
            if (response.Version != status.Version || response.Protocol != status.Protocol ||
                string.IsNullOrEmpty(response.Boot?.Time) || response.Boot.Agent == Guid.Empty)
                throw new InvalidDataException(response.Error ?? "Cannot verify RDA and Windows boot time.");
            return response.Boot;
        }

        if (previous == null)
        {
            var before = await RetryRead(Boot, retry, progress, ct);
            if (!pendingOnly && installed.InstallBoot is { } original && original.Time != before.Time)
            {
                if (!ChangedBoot(original, before)) throw new InvalidDataException("Inconsistent installation boot marker.");
                verifiedBoot = before;
                progress("Windows already rebooted after installation. Verifying without another restart.");
                record?.Invoke(original);
            }
            else
            {
                record?.Invoke(before);
                monitoring = true;
                try
                {
                    var reply = await Request(host.Address, options.Port, controller, pin,
                        pendingOnly ? "restart-pending" : "complete-install", ct,
                        ticket: pendingOnly ? before.Agent : installed.RestartTicket);
                    if (reply.Version != status.Version || reply.Protocol != status.Protocol)
                        throw new InvalidDataException("Agent changed during restart.");
                    if (WindowsRestart.InProgress(reply.Error))
                        throw new IOException(reply.Error);
                    if (!reply.Scheduled || reply.Error != null)
                        throw new InvalidOperationException(reply.Error ?? "Restart scheduling unverified.");
                    progress($"Restart scheduled. Waiting up to {retry.RestartMinutes} min for RDA");
                }
                catch (Exception ex) when (Transient(ex))
                {
                    // The command may have reached Windows even if its acknowledgement
                    // never arrived. Only repeat the read-only boot check.
                    progress("Restart acknowledgement unavailable. Checking boot without resending. " +
                        ex.GetBaseException().Message);
                }
                verifiedBoot = await WaitForRestart(before, Boot, retry.Restart, retry.Interval, ct, progress);
            }
        }
        async Task<ScanResult> Verify(BootMarker current, CancellationToken token)
        {
            host.Health = null;
            var after = await ReadStatus(token, verifying: true);
            if (after.Version != status.Version || after.Protocol != status.Protocol || after.Error != null)
                throw new InvalidDataException("Agent changed after restart. Check role manually.");
            RequireRole(host, after.Role);
            host.RecordVersions(after);
            host.ReportedRole = after.Role;
            if (host.IsDc)
            {
                progress("AD DC restarted. Checking AD, DNS and replication. " +
                    (options.ForceReplication ? "Sync enabled." : "Passive checks only."));
                async Task<DcHealth> Probe(CancellationToken probeToken)
                {
                    var marker = await Boot(probeToken);
                    if (marker != current) throw new BootChanged(marker);
                    return await ReadHealth(host, options.Port, controller, pin, status, probeToken,
                        options.ForceReplication ? current.Agent : null, verifying: true);
                }
                await WaitForDirectory(Probe, check =>
                {
                    host.Health = check;
                    progress((check.Ready ? "AD DC ready. " : "AD DC waiting. ") + check.Details);
                }, retry.Health, retry.Interval, token, output =>
                {
                    if (!UpdateLog.Replication(host, output)) progress("Cannot write repadmin output to update log.");
                });
            }
            progress("Restart verified. Rescanning");
            var refreshed = await RetryRead(t => Request(host.Address, options.Port, controller, pin, "search", t, route),
                retry, progress, token, allowLongJob: true);
            if (refreshed.Version != status.Version || refreshed.Protocol != status.Protocol)
                throw new InvalidDataException("Agent changed during rescan.");
            if (WindowsRestart.InProgress(refreshed.Error) || WindowsRestart.InProgress(refreshed.Result?.Error))
                throw new ShuttingDown();
            return VerifyResult(host, refreshed, status, route) with { Installed = installed.Installed && !pendingOnly, RestartVerified = true };
        }
        return await VerifyStableBoot(verifiedBoot ?? throw new InvalidDataException("No verified restart."),
            Boot, Verify, retry.Restart, retry.Interval, progress, ct);
    }

    private sealed class BootChanged(BootMarker marker) : Exception
    {
        public BootMarker Current => marker;
    }
    private sealed class ShuttingDown : Exception { }

    // Windows can bring the RDA back briefly between CU restarts. Never issue
    // another shutdown here. Only accept health and scan results from one boot.
    internal static async Task<ScanResult> VerifyStableBoot(BootMarker current,
        Func<CancellationToken, Task<BootMarker>> boot, Func<BootMarker, CancellationToken, Task<ScanResult>> verify,
        TimeSpan limit, TimeSpan interval, Action<string> progress, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool continuing = false;
        void StartDeadline()
        {
            if (!continuing) deadline.CancelAfter(limit);
            continuing = true;
        }
        var token = deadline.Token;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                BootMarker next;
                try
                {
                    var scan = await verify(current, token);
                    if (WindowsRestart.InProgress(scan.Error)) throw new ShuttingDown();
                    while (true)
                    {
                        try { next = await boot(token); break; }
                        catch (Exception ex) when (Transient(ex))
                        {
                            StartDeadline();
                            progress("Rechecking boot after interrupted verification. " + ex.GetBaseException().Message);
                            await Task.Delay(interval, token);
                        }
                    }
                    if (next == current) return scan;
                }
                catch (BootChanged change) { next = change.Current; }
                catch (ShuttingDown)
                {
                    StartDeadline();
                    progress("Windows shutdown in progress (0x8007045B). Waiting for the next boot without resending restart.");
                    next = await WaitForRestart(current, boot, limit, interval, token, progress);
                }
                if (next.Time != current.Time && !ChangedBoot(current, next))
                    throw new InvalidDataException("Inconsistent Windows boot and agent markers.");
                StartDeadline();
                progress((next.Time == current.Time ? "RDA service restarted." : "Additional Windows reboot detected.") +
                    " Rechecking role, health and updates.");
                current = next;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Additional reboot verification timed out. Remaining restarts deferred.");
        }
    }

    internal static void RequireRole(Target host, MachineRole? role)
    {
        if (role == null) throw new InvalidDataException("Cannot verify Windows role.");
        if (host.IsDc && !role.IsDc)
            throw new InvalidDataException("DC role mismatch. Verify AD before proceeding.");
        string? expected = host.DirectoryRole?.Domain ?? host.ReportedRole?.Domain;
        if (role.IsDc && (string.IsNullOrEmpty(role.Domain) || expected != null &&
            !expected.Equals(role.Domain, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Unexpected DC domain. Verify AD before proceeding.");
    }

    internal static async Task AssessRole(Target host, int port, X509Certificate2 controller, string pin,
        Reply status, Action<string, string?> report, CancellationToken ct)
    {
        host.RecordVersions(status);
        if (status.Role != null)
        {
            if (host.IsDc) RequireRole(host, status.Role);
            host.ReportedRole = status.Role;
        }
        if (!host.IsDc) return;
        if (status.Role == null)
        {
            host.Baseline = DcAssessment.Unavailable("Agent does not report its role. Upgrade and reassess.");
            return;
        }
        report("Checking AD, DNS and replication", status.Version);
        host.Baseline = await DcAssessment.Run(
            token => ReadHealth(host, port, controller, pin, status, token), ct);
    }

    internal static async Task<DcHealth> ReadHealth(Target host, int port, X509Certificate2 controller, string pin,
        Reply status, CancellationToken token, Guid? restartedAgent = null, bool verifying = false)
    {
        var response = await Request(host.Address, port, controller, pin,
            restartedAgent == null ? "dc-health" : "dc-post-boot", token, ticket: restartedAgent);
        if (response.Version != status.Version || response.Protocol != status.Protocol)
            throw new InvalidDataException("RDA changed during AD health check.");
        if (verifying && WindowsRestart.InProgress(response.Error)) throw new ShuttingDown();
        if (response.Error != null) throw new IOException(response.Error);
        RequireRole(host, response.Role);
        return response.Health ?? throw new InvalidDataException("Missing DC diagnostics.");
    }

    internal static async Task WaitForDirectory(Func<CancellationToken, Task<DcHealth>> probe,
        Action<DcHealth> report, TimeSpan limit, TimeSpan interval, CancellationToken ct,
        Action<RepadminOutput>? logSync = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limit);
        DcHealth? last = null;
        RepadminOutput? logged = null;
        try
        {
            while (true)
            {
                DcHealth state;
                try { state = await probe(deadline.Token).WaitAsync(deadline.Token); }
                catch (Exception ex) when (Transient(ex))
                {
                    state = new(false, "Probe unavailable. " + ex.Message, "Unknown", "Unknown");
                }
                if (state.Output is { } output)
                {
                    if (output != logged) logSync?.Invoke(output);
                    logged = output;
                    state = state with { Output = null };
                }
                if (state != last) report(state);
                last = state;
                if (state.Ready) return;
                await Task.Delay(interval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("DC health deadline expired. Remaining restarts deferred. " + last?.Details);
        }
    }

    internal static bool ChangedBoot(BootMarker before, BootMarker now) =>
        now.Agent != before.Agent && now.Time != before.Time;

    internal static async Task<BootMarker> WaitForRestart(BootMarker before, Func<CancellationToken, Task<BootMarker>> boot,
        TimeSpan limit, TimeSpan interval, CancellationToken ct, Action<string>? progress = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limit);
        string last = "Boot time unchanged.";
        int attempt = 0;
        try
        {
            while (true)
            {
                try
                {
                    var now = await boot(deadline.Token).WaitAsync(deadline.Token);
                    if (ChangedBoot(before, now)) return now;
                    last = "Waiting for a new Windows boot and agent instance.";
                }
                catch (Exception e) when (Transient(e)) { last = e.GetBaseException().Message; }
                progress?.Invoke($"Restart check {++attempt}. Retry in {interval.TotalSeconds:g}s. {last}");
                await Task.Delay(interval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Restart unverified after {limit.TotalMinutes:g} min. {last}");
        }
    }

    private static ScanResult VerifyResult(Target host, Reply reply, Reply status, UpdateRoute route)
    {
        if (reply.Error != null) throw new InvalidOperationException(reply.Error);
        if (reply.Protocol != status.Protocol || reply.Version != status.Version || reply.Result?.Info?.Route != route)
            throw new InvalidDataException("Agent or update settings changed. Verify results before retrying.");
        host.RecordVersions(reply);
        return reply.Result;
    }

    internal static async Task<Assessment> Assess(Target host, Options options,
        Action<string, string?> report, CancellationToken ct)
    {
        if (host.SkipReason != null) throw new InvalidOperationException(host.SkipReason);
        host.Baseline = null;
        try
        {
            var result = await AssessCore(host, options, report, ct);
            return host.Baseline?.Apply(result) ?? result;
        }
        catch (ControllerRotation.UpgradeRequired ex)
        {
            return RotationAssessment(host, ex);
        }
        catch (Exception ex) when (host.IsDc && ex is not OperationCanceledException)
        {
            host.Baseline ??= DcAssessment.Unavailable(ex.Message);
            return new(Readiness.Issue, ex.Message, Check: host.Baseline);
        }
    }

    internal static Assessment RotationAssessment(Target host, ControllerRotation.UpgradeRequired required)
    {
        host.RecordVersions(required.Status);
        if (required.Status.Role != null) host.ReportedRole = required.Status.Role;
        if (host.IsDc) host.Baseline = DcAssessment.Unavailable("Reassess after RDA upgrade and rotation.");
        return new(Readiness.Upgrade, required.Message, required.Status.Version, Check: host.Baseline);
    }

    private static async Task<Assessment> AssessCore(Target host, Options options,
        Action<string, string?> report, CancellationToken ct)
    {
        if (host.Local)
        {
            host.ReportedWindows = WindowsBuild.Local();
            host.ReportedRole = MachineRole.Local();
            if (host.IsDc)
            {
                report("Checking local AD, DNS and replication", "local");
                host.Baseline = await DcAssessment.Run(token => Task.Run(DomainHealth.Check, token), ct);
            }
            return Type.GetTypeFromProgID("Microsoft.Update.Session") != null
                ? new(Readiness.Scan, "Local Windows Update Agent registered") : throw new InvalidOperationException("WUA unavailable.");
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            string? known = Identity.Known(host.Name);
            string? expected = known;
            if (known == null)
            {
                if (host.AgentOnly) return new(Readiness.Pair, MissingPin(host));
                report($"Checking Kerberos on {host.Address}", null);
                var result = await Bootstrap.Run(host, options, "Assess", Identity.ControllerPin, null, limit.Token);
                if (result == "Absent")
                {
                    host.ReportedAgent = null;
                    host.ReportedWindows = null;
                    if (host.IsDc)
                        host.Baseline = DcAssessment.Unavailable("Agent absent. Deploy and reassess.");
                    await Bootstrap.VerifyPackage(limit.Token);
                    return new(Readiness.Deploy, "Kerberos verified. Agent absent. Ready for deployment.");
                }
                if (!Protocol.IsPin(result)) throw new InvalidDataException("Invalid agent assessment.");
                expected = result;
            }
            if (known != null) expected = await CertificateRenewal.BeforeWork(host, options, limit.Token);
            using var controller = Identity.Controller(false);
            var status = await Request(host.Address, options.Port, controller, expected!, "status", limit.Token);
            if (known != null) options.Renewals.Observe(host, status);
            bool older = NeedsUpgrade(status);
            report($"Verified mutual TLS on port {options.Port}", status.Version);
            limit.CancelAfter(TimeSpan.FromSeconds(120));
            await AssessRole(host, options.Port, controller, expected!, status, report, limit.Token);
            if (older)
            {
                if (host.AgentOnly && !status.CanUpgrade) return new(Readiness.Upgrade, ManualUpgrade, status.Version);
                if (!status.CanUpgrade && Version.Parse(status.Version) >= new Version(0, 2, 0, 0))
                    throw new InvalidOperationException("Signed upgrade unavailable. Check the installed agent.");
                if (options.NoUpgrade) throw new InvalidOperationException("Verified. Agent upgrade required but disabled.");
                await Bootstrap.VerifyPackage(limit.Token);
                return new(Readiness.Upgrade, status.CanUpgrade ? "Signed upgrade available over paired RDA." : "Kerberos upgrade required.", status.Version);
            }
            return known == null ? new(Readiness.Pair, "Verified. Ready to pair.", status.Version)
                : new(Readiness.Scan, "Verified. Ready to scan.", status.Version);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Assessment timed out."); }
    }

    public static async Task<Assessment> Uninstall(Target host, Options options, Action<string, string?> report, CancellationToken ct,
        bool afterJob = false, Guid? unusedTicket = null)
    {
        if (host.AgentOnly) throw new InvalidOperationException(ManualService);
        if (host.Local || host.SkipReason != null || Identity.Known(host.Name) is not { } pin)
            throw new InvalidOperationException("Uninstall requires a paired remote host.");
        bool held = CheckRemoval(host, options);
        if (afterJob && held) return new(Readiness.Scan, "RDA retained for HOLD updates.");
        pin = await CertificateRenewal.BeforeWork(host, options, ct);
        using var controller = Identity.Controller(false);
        report("Checking agent identity and activity", null);
        var status = await Request(host.Address, options.Port, controller, pin, "status", ct);
        if (afterJob && unusedTicket != null && status is { Error: null, Protocol: 1, Busy: true })
        {
            report("Releasing unused restart authorization", status.Version);
            var released = await Request(host.Address, options.Port, controller, pin, "release-install", ct, ticket: unusedTicket);
            if (released.Error != null) throw new InvalidOperationException(released.Error);
            status = await Request(host.Address, options.Port, controller, pin, "status", ct);
        }
        if (status.Error != null || status.Protocol != 1 || status.Busy)
            throw new InvalidOperationException(status.Error ?? "Agent busy, awaiting restart or unsupported.");
        report("Removing paired RDA via Kerberos", status.Version);
        var result = await Bootstrap.Run(host, options, "Uninstall", Protocol.Pin(controller), pin, ct);
        if (result != "Removed") throw new InvalidDataException("Agent removal unverified. Inspect the host.");
        Identity.Forget(host.Name, pin);
        host.ReportedAgent = null;
        if (!afterJob)
        {
            host.ReportedWindows = null;
            host.Health = null;
            host.Baseline = null;
        }
        return new(Readiness.Deploy, "RDA uninstalled. Local pairing removed.");
    }

    internal static bool CheckRemoval(Target host, Options options)
    {
        if (host.Local) throw new InvalidOperationException("Select a remote host to remove its pairing.");
        return CheckPairingRemoval([host.Name], options)?.Queue?.Hold?.Contains(host) == true;
    }

    internal static RecoveryState? CheckPairingRemoval(IEnumerable<string> names, Options options)
    {
        if (options.StateFile is not { } path) return null;
        var state = PlanStore.ReadState(path);
        CheckUnfinished(names, state);
        return state;
    }

    internal static void CheckUnfinished(IEnumerable<string> names, RecoveryState state)
    {
        var hosts = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var blocked = state.Plans.SelectMany(p => p.Hosts).FirstOrDefault(h =>
            hosts.Contains(h.Name) && h.Phase != PlanPhase.Finished);
        if (blocked != null)
            throw new InvalidOperationException($"{blocked.Name} has an unfinished plan. Review recovery in F9 Plans first.");
    }

    public static async Task<Assessment?> Manage(Target host, Options options, Mode mode,
        Action<string, string?> report, CancellationToken ct)
    {
        if (host.Local || mode is not (Mode.Inspect or Mode.Connect or Mode.Deploy or Mode.Repair))
            throw new InvalidOperationException("Select one remote host and an administration action.");
        return (await Run(host, options, mode, false, report, ct)).Status;
    }

    internal static async Task<Reply> EnsureVersion(Reply status, bool noUpgrade, Func<Task<Reply>> upgrade)
    {
        if (!NeedsUpgrade(status)) return status;
        if (noUpgrade) throw new InvalidOperationException("RDA upgrade required but disabled by --no-upgrade.");
        var updated = await upgrade();
        if (NeedsUpgrade(updated) || updated.Version != Build.FileVersion)
            throw new InvalidDataException("RDA did not start the expected version.");
        return updated;
    }

    private static async Task<Reply> AgentStatus(Target host, int port, X509Certificate2 controller, string pin,
        bool starting, Action<string, string?> report, CancellationToken ct)
    {
        report("Authenticating RDA", null);
        for (int attempt = 0; ; attempt++)
        {
            try { return await Request(host.Address, port, controller, pin, "status", ct); }
            catch (SocketException e) when (starting && e.SocketErrorCode == SocketError.ConnectionRefused && attempt < 8)
            { await Task.Delay(750, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new IOException(host.AgentOnly ? $"Check RDA, address, firewall and saved pin. {e.Message}" :
                    $"Channel failed. Use --inspect. {e.Message}", e);
            }
        }
    }

    private static async Task<Reply> AfterUpgrade(Target host, int port, X509Certificate2 controller, string pin, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            while (true)
            {
                await Task.Delay(1000, limit.Token);
                Reply status;
                try { status = await Request(host.Address, port, controller, pin, "status", limit.Token); }
                catch (Exception ex) when (Transient(ex)) { continue; }
                if (status.Upgrading) continue;
                if (NeedsUpgrade(status))
                    throw new InvalidDataException("Previous RDA still active. Check the upgrade failure log in Program Files\\wu-fu-stage-*.");
                return status;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("RDA upgrade not confirmed. Reassess before retrying."); }
    }

    // Both ordinary upgrades and pre-rotation upgrades must verify the exact
    // build over the original pairing before any subsequent agent operation.
    internal static Task<Reply> UpgradeAgent(Target host, Options options, Reply status, X509Certificate2 controller,
        string agent, Func<string, string, Task<string>> apply, Action<string, string?> report, CancellationToken ct) =>
        EnsureVersion(status, options.NoUpgrade, async () =>
        {
            if (status.Busy) throw new InvalidOperationException("Agent busy or awaiting restart. Upgrade deferred.");
            if (status.CanUpgrade)
            {
                report($"Sending signed RDA {Build.FileVersion} over mutual TLS", status.Version);
                var proof = ReleaseProof.Read(AppContext.BaseDirectory);
                var manifest = proof.Verify();
                if (manifest.Version != Build.AgentVersion || manifest.WindowsProof == null)
                    throw new InvalidDataException("Matching unified signed release required.");
                // Choose by authenticated capability before sending anything. Never retry
                // a rejected upgrade with a different proof.
                if (!status.UnifiedManifest) proof = manifest.WindowsProof;
                string path = Path.Combine(AppContext.BaseDirectory, "wu-fu-rda.exe");
                using var binary = File.OpenRead(path);
                await manifest.CheckFile(path, true, ct);
                var accepted = await Request(host.Address, options.Port, controller, agent, "upgrade-rda", ct,
                    package: proof, binary: binary);
                if (accepted.Error != null || !accepted.Upgrading || accepted.Protocol != 1 || accepted.Version != status.Version)
                    throw new InvalidDataException(accepted.Error ?? "Unexpected upgrade response. Reassess the agent.");
                report("Package accepted. Waiting for the paired RDA to restart.", status.Version);
                return await AfterUpgrade(host, options.Port, controller, agent, ct);
            }
            if (host.AgentOnly) throw new InvalidOperationException(ManualUpgrade);
            if (Version.Parse(status.Version) >= new Version(0, 2, 0, 0))
                throw new InvalidOperationException("Signed upgrade unavailable. Check the installed agent.");
            report($"Upgrading legacy RDA {status.Version} to {Build.FileVersion} via Kerberos", status.Version);
            var verified = await apply(Protocol.Pin(controller), agent);
            if (!Protocol.IsPin(verified) || verified != agent)
                throw new InvalidDataException("Agent identity changed during upgrade.");
            return await AgentStatus(host, options.Port, controller, agent, true, report, ct);
        });

    private static async Task<(ScanResult? Scan, Assessment? Status)> Run(Target host, Options options, Mode mode, bool scan,
        Action<string, string?> report, CancellationToken ct)
    {
        if (host.SkipReason != null) throw new InvalidOperationException(host.SkipReason);
        if (host.AgentOnly && mode is Mode.Repair or Mode.Reset)
            throw new InvalidOperationException(ManualService);
        if (mode == Mode.Inspect && !host.AgentOnly)
        {
            report($"Local controller: {Identity.ControllerPin}", null);
            report("Inspecting installed service via Kerberos", null);
            report(await Bootstrap.Run(host, options, "Inspect", null, null, ct), null);
            return (null, null);
        }
        // A deployment may first need to pair a same-owner agent. Keep its original intent.
        bool deploying = mode == Mode.Deploy;
        // Keep trust bound to the logical computer across address changes.
        string? pin = mode == Mode.Reset ? null : Identity.Known(host.Name);
        if (host.AgentOnly && pin == null) throw new InvalidOperationException(MissingPin(host));
        bool upgradedForRotation = false;
        Task<string> ApplyUpgrade(string ownerPin, string agentPin) =>
            Bootstrap.Run(host, options, "Upgrade", ownerPin, agentPin, ct);
        async Task<Reply> UpgradeBeforeRotation(Reply old, X509Certificate2 previous, string agent)
        {
            host.RecordVersions(old);
            report("Controller rotation pending. Verifying existing pairing for upgrade.", old.Version);
            var updated = await UpgradeAgent(host, options, old, previous, agent, ApplyUpgrade, report, ct);
            host.RecordVersions(updated);
            upgradedForRotation = true;
            report($"RDA {updated.Version} verified. Completing controller rotation.", updated.Version);
            return updated;
        }
        if (pin != null && mode != Mode.Repair)
            pin = await CertificateRenewal.BeforeWork(host, options, ct, deploying || scan ? UpgradeBeforeRotation : null);
        bool changed = mode is Mode.Reset or Mode.Repair || pin == null;
        if (pin == null && mode == Mode.Scan)
            throw new InvalidOperationException("No trusted agent pin. Use --inspect, then --deploy or --repair.");
        if (mode == Mode.Connect && pin == null && !Protocol.IsPin(Identity.ControllerPin))
            throw new InvalidOperationException("No controller identity. Inspect the host and deploy only if absent.");
        if (mode == Mode.Deploy && pin == null)
        {
            report($"Assessing Kerberos on {host.Address}", null);
            var state = await Bootstrap.Run(host, options, "Assess", Identity.ControllerPin, null, ct);
            if (Protocol.IsPin(state)) mode = Mode.Connect;
            else if (state != "Absent") throw new InvalidDataException("Cannot verify enrollment state.");
        }
        using var controller = Identity.Controller(mode == Mode.Reset || (mode == Mode.Deploy && pin == null), options.LifetimeMonths);
        string owner = Protocol.Pin(controller);
        async Task<string> Enroll(string action)
        {
            report($"{action} via Kerberos | controller {owner}", null);
            var verified = await Bootstrap.Run(host, options, action, owner, pin, ct);
            if (!Protocol.IsPin(verified)) throw new InvalidDataException("Invalid enrollment response.");
            return verified;
        }
        if (changed) pin = await Enroll(mode == Mode.Connect ? "Pair" : mode.ToString());

        Reply status = await AgentStatus(host, options.Port, controller, pin!, changed && mode != Mode.Connect, report, ct);
        bool older = NeedsUpgrade(status);
        host.RecordVersions(status);
        if (changed) Identity.Remember(host.Name, pin!);
        if (older && (scan || deploying))
        {
            status = await UpgradeAgent(host, options, status, controller, pin!, ApplyUpgrade, report, ct);
            host.RecordVersions(status);
        }
        if (status.Role != null) host.ReportedRole = status.Role;
        if (!scan)
        {
            options.Renewals.Observe(host, status);
            bool pendingUpgrade = older && !deploying;
            string action = upgradedForRotation ? "Upgraded and rotated" : pendingUpgrade ? "RDA upgrade required" : older ? "Upgraded" :
                !changed ? "Already paired" : mode == Mode.Connect ? "Paired" :
                mode == Mode.Deploy ? "Installed" : "Verified";
            string message = $"{action}. RDA {status.Version} verified over mutual TLS.";
            report(message, status.Version);
            report($"Verified pin: {pin}", null);
            return (null, new Assessment(pendingUpgrade ? Readiness.Upgrade : Readiness.Scan, message, status.Version));
        }
        options.Renewals.Observe(host, status);
        report($"Scanning via RDA {status.Version}", status.Version);
        var reply = await Request(host.Address, options.Port, controller, pin!, "search", ct, options.Route);
        return (VerifyResult(host, reply, status, options.Route), null);
    }
}
