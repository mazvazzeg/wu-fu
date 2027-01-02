using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace WuFu.Native;

internal sealed class LinuxClient(Target host, int port, string pin, X509Certificate2 controller,
    CertificateRenewal? renewals = null)
{
    // Older agents start the helper from /usr/local/lib. The new helper can
    // only replace an installation in the executable tree.
    private static readonly Version FirstBinLayout = new(0, 2, 7, 111);
    internal const string Redeploy = "RDA requires redeployment. U uninstall, then P deploy over SSH.";

    internal async Task<LinuxResponse> Call(LinuxRequest request, CancellationToken ct, Stream? payload = null)
    {
        if ((request.Action == "upgrade-rda") != (payload != null) || !request.Valid)
            throw new InvalidDataException("Invalid Linux operation.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        using var client = new TcpClient();
        host.LinuxRdaPort = port;
        try
        {
            await client.ConnectAsync(host.Address, port, limit.Token);
            using var channel = new SslStream(client.GetStream(), false,
                (_, certificate, _, _) => Protocol.Matches(certificate, pin, Protocol.Server));
            await channel.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host.Address, ClientCertificates = [controller], EnabledSslProtocols = Protocol.Tls,
                AllowRenegotiation = false, AllowTlsResume = false
            }, limit.Token);
            if (!channel.IsMutuallyAuthenticated) throw new AuthenticationException("Linux RDA mutual TLS failed.");
            await Protocol.Send(channel, request, LinuxWire.Default.LinuxRequest, limit.Token);
            if (payload != null)
            {
                var ready = await Protocol.Read(channel, LinuxWire.Default.LinuxResponse, 16384, limit.Token);
                if (ready.Error != null) throw new InvalidOperationException(ready.Error);
                if (ready.Progress != "send-rda" || ready.Boot == Guid.Empty || ready.Operation != Guid.Empty)
                    throw new InvalidDataException("Unexpected Linux upgrade reply.");
                limit.CancelAfter(TimeSpan.FromMinutes(10));
                await payload.CopyToAsync(channel, limit.Token);
            }
            limit.CancelAfter(request.Action is "apt-configure" or "apt-repair-initrd" ? TimeSpan.FromMinutes(105) :
                request.Action is "scan" or "restart" or "preview" or "apt-check" ? TimeSpan.FromMinutes(12) : TimeSpan.FromSeconds(30));
            var response = await Protocol.Read(channel, LinuxWire.Default.LinuxResponse, 16 * 1024 * 1024, limit.Token);
            if (response.Operation != request.Operation || !Version.TryParse(response.Version, out var version) || version.Revision < 0)
                throw new InvalidDataException("Invalid Linux RDA reply.");
            host.ReportedAgent = version;
            if (response.RepositoryIssues is { } issues)
            {
                var warnings = new RepositoryWarnings();
                foreach (var issue in issues.Take(48)) if (issue != null) warnings.Record(issue);
                host.RepositoryIssues = warnings.Snapshot();
            }
            if (response.Error != null) throw new InvalidOperationException(response.Error);
            if (response.Boot == Guid.Empty) throw new InvalidDataException("Missing Linux boot ID.");
            if (response.Inventory != null) host.Linux = response.Inventory;
            response = response with { PeerExpiryUtc = ((X509Certificate2)channel.RemoteCertificate!).NotAfter.ToUniversalTime() };
            renewals?.Observe(host, response);
            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Linux RDA timed out on TCP {port}. Check systemd and the firewall.");
        }
    }

    internal async Task<LinuxResponse> EnsureCurrent(LinuxResponse status, bool disabled,
        Action<string, string?> report, CancellationToken ct)
    {
        var installed = Version.Parse(status.Version);
        if (installed >= Build.AgentVersion) return status;
        if (disabled) throw new InvalidOperationException("Linux RDA upgrade required but disabled by --no-upgrade.");
        if (status.Busy || status.Scheduled || status.Upgrading)
            throw new InvalidOperationException("Linux RDA busy or restarting. Upgrade deferred.");
        if (installed < FirstBinLayout) throw new InvalidOperationException(Redeploy);

        var proof = ReleaseProof.Read(AppContext.BaseDirectory);
        var manifest = proof.Verify();
        if (manifest.Version != Build.AgentVersion || manifest.LinuxHash == null)
            throw new InvalidDataException("Matching signed Linux RDA release required.");
        string path = Path.Combine(AppContext.BaseDirectory, ReleaseProof.LinuxX64);
        if (!File.Exists(path)) throw new InvalidOperationException("Missing Linux RDA. Use the complete portable release.");
        using var file = File.OpenRead(path);
        await LinuxDeployment.VerifyPayload(file, manifest, ct);
        report($"Sending signed Linux RDA {Build.FileVersion} over mutual TLS", status.Version);
        var request = new LinuxRequest("upgrade-rda", Proof: proof, Length: checked((int)file.Length));
        try
        {
            var accepted = await Call(request, ct, file);
            if (!accepted.Upgrading) throw new InvalidDataException("Linux RDA did not accept the upgrade.");
        }
        catch (Exception ex) when (file.Position == file.Length && ex is IOException or SocketException or TimeoutException)
        {
            // The acknowledgement may be lost as systemd stops the previous service.
            // Reconcile by querying the original pairing. Never retransmit automatically.
            report("Linux RDA | Checking unconfirmed upgrade", status.Version);
        }
        report("Linux RDA | Waiting for the paired service to restart", status.Version);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            while (true)
            {
                await Task.Delay(1000, limit.Token);
                LinuxResponse current;
                try { current = await Call(new("hello"), limit.Token); }
                catch (Exception ex) when (ex is IOException or SocketException or TimeoutException) { continue; }
                if (current.Upgrading) continue;
                if (current.Version != Build.FileVersion || current.Inventory == null)
                    throw new InvalidDataException("Expected Linux RDA did not start. Check journalctl -u wu-fu-rda-upgrade.");
                report($"Linux RDA {current.Version} verified over mutual TLS", current.Version);
                return current;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Linux RDA upgrade not confirmed. Reassess before retrying."); }
    }

    internal static async Task<Assessment> Assess(Target host, Options options, LinuxPairing pairing,
        Action<string, string?> report, CancellationToken ct, bool upgrade = false)
    {
        pairing = await LinuxCertificates.BeforeWork(host, options.Port, pairing, ct);
        host.OfferedKey = pairing.HostKey;
        report($"Linux RDA | Authenticating on TCP {options.Port}", null);
        using var cert = Identity.Controller(false);
        var client = new LinuxClient(host, options.Port, pairing.Agent, cert);
        var hello = await client.Call(new("hello"), ct);
        if (upgrade) hello = await client.EnsureCurrent(hello, options.NoUpgrade, report, ct);
        if (hello.Inventory == null) throw new InvalidDataException("Missing Linux RDA inventory.");
        options.Renewals.Observe(host, hello);
        if (host.Outdated() && Version.Parse(hello.Version) < FirstBinLayout)
            return new(Readiness.Upgrade, Redeploy, hello.Version);
        // A scan performs its own audit on the agent. Do not query dpkg
        // from hello, which also runs during upgrades and live installs.
        if (!upgrade && PackageProviders.Detect(hello.Inventory.Packages) is AptProvider)
        {
            if (!hello.AptSafety)
                return new(Readiness.Upgrade, "APT health check unavailable. Press P to upgrade the RDA.", hello.Version);
            if (hello.Busy || hello.Scheduled)
                return new(Readiness.Issue, "APT CHECK DEFERRED | RDA busy or restarting. Reassess when idle.", hello.Version);
            var health = await AptHealth.Inspect(() => client.CheckApt(AptAction.Check, ct), line => report(line, hello.Version));
            if (health.Problem != null)
                return new(Readiness.Issue, health.Report + (host.Outdated() ? " | P to upgrade" : ""), hello.Version);
        }
        return new(host.Outdated() ? Readiness.Upgrade : Readiness.Scan,
            $"Linux RDA OK | {hello.Inventory.Packages}" + (hello.Busy ? " | busy" : "") +
            (host.Outdated() ? " | P to upgrade" : ""), hello.Version);
    }

    internal static PackageScan ConvertResult(LinuxResponse reply, UpdateRoute route)
    {
        var data = reply.Result ?? throw new InvalidDataException("Missing Linux RDA result.");
        if (data.Provider is not ("APT" or "DNF" or "DNF5") || data.Offers == null)
            throw new InvalidDataException("Invalid Linux RDA package list.");
        var scan = new PackageScan(data.Provider, false, data.Offers, data.Reboot)
        {
            RebootKnown = data.Known, Packages = data.Packages, Error = data.Error, PartialRepositories = data.PartialRepositories,
            KeptUnknown = data.KeptUnknown,
            Installed = data.Error == null && AptPreview.Completed(data.Packages),
            InstallBoot = data.Packages != null ? new(reply.Boot.ToString("D"), Guid.Empty) : null
        };
        return scan.WithHealth(data.Health).WithRoute(route);
    }

    internal static async Task<ScanResult> Scan(Target host, Options options, LinuxPairing pairing,
        Action<string, string?> report, CancellationToken ct)
    {
        await Assess(host, options, pairing, report, ct, upgrade: true);
        if (pairing.Pending != null) pairing = LinuxPairing.Find(host) ?? throw new InvalidDataException("Missing Linux pairing.");
        report("Linux RDA | Checking package repositories", host.AgentLabel());
        using var cert = Identity.Controller(false);
        var reply = await new LinuxClient(host, options.Port, pairing.Agent, cert).Call(
            new("scan", Policy: options.Route.Linux with { AptAllowRemovals = false }), ct);
        if (reply.Result?.Health is { } health) report(health.Report, reply.Version);
        return ConvertResult(reply, options.Route);
    }

    internal static bool NeedsAudit(LinuxResponse hello)
    {
        var provider = PackageProviders.Detect(hello.Inventory?.Packages ?? "")
            ?? throw new InvalidDataException("Cannot verify Linux package manager.");
        if (provider is not AptProvider) return false;
        if (!hello.AptSafety) throw new InvalidOperationException("APT safety checks require Linux RDA 0.2.13 or newer. Press P to upgrade.");
        return true;
    }

    internal async Task<AptHealth> CheckApt(AptAction action, CancellationToken ct) =>
        (await Call(new(action switch
        {
            AptAction.Check => "apt-check",
            AptAction.Configure => "apt-configure",
            AptAction.RepairInitrd => "apt-repair-initrd",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        }), ct)).Health
            ?? throw new InvalidDataException(AptHealth.Unavailable);

    internal async Task<ScanResult> Install(UpdateRoute route, PatchId[] ids, Guid operation, bool reconnect,
        RetryOptions retry, Action<string> progress, CancellationToken ct)
    {
        if (!reconnect) NeedsAudit(await Call(new("hello"), ct));
        var request = new LinuxRequest(reconnect ? "result" : "install", operation, ids, Policy: reconnect ? default : route.Linux,
            ApprovedRemovals: reconnect ? null : route.ApprovedRemovals);
        string? last = null;
        DateTime? disconnected = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var response = await Call(request, ct);
                disconnected = null;
                if (!response.Busy)
                {
                    var pass = ConvertResult(response, route);
                    if (pass.Packages == null || !pass.Packages.Select(p => p.Identity).SequenceEqual(ids))
                        throw new InvalidDataException("Linux RDA receipt mismatch.");
                    foreach (var skipped in pass.Packages.Where(AptPreview.Deferred)) progress("Skipped | " + skipped.Error);
                    int count = pass.Packages.Count(p => p.Installed);
                    if (pass.Installed) progress($"Install {count}/{count} verified | {pass.Provider} | phase 100% | overall 100%");
                    return pass;
                }
                if (response.Progress is { } line && line != last) progress(last = line);
                await Task.Delay(1000, ct);
            }
            catch (Exception ex) when (ex is SocketException or IOException or TimeoutException)
            {
                disconnected ??= DateTime.UtcNow;
                if (DateTime.UtcNow - disconnected >= retry.Restart)
                    throw new TimeoutException("Lost contact with Linux RDA. Resume to check the original receipt.", ex);
                progress("Linux RDA | Reconnecting to installation");
                await Task.Delay(retry.Interval, ct);
            }
            // Even if the first response was lost, never resubmit a transaction.
            request = request with { Action = "result", Policy = default, ApprovedRemovals = null };
        }
    }

    internal async Task<ScanResult> Restart(RetryOptions retry, ScanResult pass, bool pendingOnly, bool always,
        Action<string> progress, CancellationToken ct, BootMarker? previous, Action<BootMarker>? record, Action<bool> probe)
    {
        var route = pass.Info?.Route ?? throw new InvalidDataException("Missing package source.");
        var policy = route.Linux with { AptAllowRemovals = false };
        if (!pass.RebootRequired && (pendingOnly || !always)) throw new InvalidOperationException("No restart authorized.");
        Guid before;
        if (previous == null)
        {
            var hello = await Call(new("hello"), ct);
            before = hello.Boot;
            if (NeedsAudit(hello)) (await CheckApt(AptAction.Check, ct)).RequireSafe();
            if (!pendingOnly && before.ToString("D") != pass.InstallBoot?.Time)
                throw new InvalidOperationException("Linux boot ID changed after installation. Rescan.");
            record?.Invoke(new(before.ToString("D"), Guid.Empty));
            var reply = await Call(new("restart", Boot: before, Always: always && !pendingOnly, Policy: policy), ct);
            if (!reply.Scheduled) throw new InvalidOperationException("Linux RDA did not schedule a restart.");
        }
        else before = Guid.Parse(previous.Time);
        progress("Linux RDA | Waiting for a different boot ID");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(retry.Restart);
        try
        {
            while (true)
            {
                await Task.Delay(retry.Interval, limit.Token);
                try
                {
                    var hello = await Call(new("hello"), limit.Token);
                    probe(true);
                    if (hello.Boot == before) continue;
                    progress("Linux RDA | New boot verified. Checking packages");
                    var scan = await Call(new("scan", Policy: policy), limit.Token);
                    if (scan.Boot != hello.Boot) continue;
                    return ConvertResult(scan, route) with { RestartVerified = true };
                }
                catch (Exception ex) when (ex is IOException or SocketException or TimeoutException)
                {
                    probe(false);
                }
                catch (InvalidOperationException ex) { progress("Linux RDA | Waiting for packages. " + ex.Message); }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out verifying Linux RDA restart.");
        }
    }
}
