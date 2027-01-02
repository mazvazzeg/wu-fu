using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace WuFu.Native;

internal static partial class SshProvider
{
    internal const string NoAgent = "SSH hosts do not use a Windows agent.";
    internal const string WaitingForTrust = "SSH | Waiting for host key confirmation";
    // All operations are fixed. No host configuration or credentials are interpolated into commands.
    internal const string Inventory = LinuxCommands.Inventory;
    internal const string SudoCheck = "sudo -n -- /usr/bin/id -u";
    internal const string SudoPassword = "sudo -S -p '' -- /usr/bin/id -u";
    internal const string SuCheck = "su - root -c '/usr/bin/id -u'";

    internal static async Task<Assessment> Assess(Target host, Action<string, string?> report, CancellationToken ct,
        SshPinStore? store = null, ConfirmHostKey? confirmKey = null)
    {
        var result = await Run(host, report, ct, store, confirmKey, false);
        return new(result.ReadyFor, result.Message, "SSH");
    }

    internal static async Task<ScanResult?> Scan(Target host, Action<string, string?> report, CancellationToken ct,
        SshPinStore? store = null, ConfirmHostKey? confirmKey = null, LinuxPolicy policy = default)
    {
        var result = await Run(host, report, ct, store, confirmKey, true, policy: policy);
        if (result.ReadyFor == Readiness.Skipped) return null;
        return result.Packages ?? throw new InvalidOperationException(result.Message);
    }

    private sealed record SessionResult(Readiness ReadyFor, string Message, PackageScan? Packages = null);

    private static async Task<SessionResult> Run(Target host, Action<string, string?> report, CancellationToken ct,
        SshPinStore? store, ConfirmHostKey? confirmKey, bool scan,
        Func<PackageSession, CancellationToken, Task<PackageScan>>? operation = null, Options? deploy = null,
        LinuxPolicy policy = default, LinuxRemoval? removal = null)
    {
        host.Linux = null;
        host.LinuxRdaPort = 0;
        host.OfferedKey = null;
        var ssh = host.Ssh!;
        var endpoint = ssh.Endpoint(host);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            store ??= SshPinStore.Default;
            var trusted = store.Read(endpoint);
            if (deploy != null && (trusted == null || trusted != host.RequiredKey))
                return new(Readiness.Issue, "Assess this host and verify its SSH fingerprint before deploying.");
            if ((operation != null || host.RequiredKey != null) && (trusted == null || trusted != host.RequiredKey))
                return new(Readiness.Issue, "SSH trust changed. Verify the host and rebuild this job.");
            report($"SSH {endpoint} | Checking host key", "SSH");
            if (trusted == null)
            {
                var offered = await SshTransport.Probe(host, limit.Token);
                if (confirmKey == null)
                    return new(Readiness.Issue, "Untrusted SSH key. Verify in the TUI | " + offered);

                // The unauthenticated probe is already closed. Human review must
                // neither time out nor leave an SSH connection open.
                limit.CancelAfter(Timeout.InfiniteTimeSpan);
                limit.Token.ThrowIfCancellationRequested();
                report(WaitingForTrust, "SSH");
                bool approved = await confirmKey(host.Name, endpoint, offered, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!approved) return new(Readiness.Skipped, "SSH key declined. Host skipped.");
                try { store.Trust(endpoint, offered); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new(Readiness.Issue, "Could not save SSH fingerprint. Check the pin in F4 and reassess.");
                }
                trusted = offered;
                limit.CancelAfter(TimeSpan.FromSeconds(45));
                report("SSH | Fingerprint saved. Reconnecting", "SSH");
            }
            if (host.Credential == null || WindowsCredential.Find(host.Credential) is not
                { Kind: CredentialKind.SshPassword or CredentialKind.SshPrivateKey } login)
                return new(Readiness.Issue, "Assign an SSH password or private key with F2.");
            var password = login.Kind == CredentialKind.SshPassword ? WindowsCredential.SshPassword(login.Name) : null;
            using var key = password == null ? WindowsCredential.SshKey(login, ssh.KeyPassphrase == null
                ? null : WindowsCredential.SshPassword(ssh.KeyPassphrase).Password) : null;
            using AuthenticationMethod auth = key != null ? new PrivateKeyAuthenticationMethod(login.User, key)
                : new PasswordAuthenticationMethod(password!.UserName, password.Password);
            using var client = SshTransport.Client(host, auth, trusted);
            report("SSH | Verifying server and authenticating", "SSH");
            try { await client.ConnectAsync(limit.Token).ConfigureAwait(false); }
            catch when (host.OfferedKey != null && host.OfferedKey != trusted)
            {
                return new(Readiness.Issue, "SSH HOST KEY CHANGED. Connection blocked. Review in F4.");
            }
            report("SSH | Reading Linux inventory", "SSH");
            var data = await SshTransport.Execute(client, Inventory, null, limit.Token);
            if (!data.Success) throw new InvalidDataException("Linux assessment failed. Check shell access and Linux tools.");
            var info = LinuxAssessment.Parse(data.Text);
            host.Linux = info;
            bool root = info.Privilege == "Root";
            string? elevationPassword = null;
            if (ssh.Elevation != "none" && !root)
            {
                report("SSH | Checking " + ssh.Elevation + " privileges", "SSH");
                bool sudo = ssh.Elevation == "sudo";
                bool elevated = sudo && await CheckRoot(client, SudoCheck, null, limit.Token);
                if (!elevated)
                {
                    if (ssh.ElevationCredential == null && (!sudo || password == null))
                        throw new InvalidOperationException($"Set elevation_credential to an SSH password for {ssh.Elevation}.");
                    elevationPassword = ssh.ElevationCredential == null ? password!.Password :
                        WindowsCredential.SshPassword(ssh.ElevationCredential).Password;
                    if (!await CheckRoot(client, sudo ? SudoPassword : SuCheck, elevationPassword, limit.Token))
                        throw new InvalidOperationException($"{ssh.Elevation} failed. Check password, privileges and non-interactive policy.");
                }
                host.Linux = info = info with { Privilege = $"Root via {ssh.Elevation}" };
            }
            var provider = PackageProviders.Detect(info.Packages);
            if (removal != null)
            {
                if (!root && ssh.Elevation == "none")
                    return new(Readiness.Issue, "Removing the Linux RDA requires root. Configure sudo or su in F4.");
                limit.CancelAfter(TimeSpan.FromMinutes(5));
                report("SSH | Checking ownership and removing Linux RDA", "SSH");
                await removal.Execute(client, root ? "root" : ssh.Elevation, elevationPassword, limit.Token);
                return new(Readiness.Deploy, "Linux RDA removed. Press P to redeploy.");
            }
            if (deploy != null)
            {
                if (!info.Deployable || provider == null)
                    return new(Readiness.Issue, "Linux RDA requires root, systemd, x86_64 glibc and APT or DNF.");
                limit.CancelAfter(TimeSpan.FromMinutes(6));
                await LinuxDeployment.Install(host, deploy, client, root ? "root" : ssh.Elevation,
                    elevationPassword, trusted, report, limit.Token);
                return new(Readiness.Scan, "Linux RDA installed");
            }
            if (provider == null) return scan ? new(Readiness.Issue, "No supported package manager. Expected APT or DNF.")
                : new(Readiness.Assessed, $"SSH OK | No APT or DNF | {info.Privilege}");
            var session = new PackageSession(client, provider, root ? "root" : ssh.Elevation,
                elevationPassword, message => report(message, "SSH"), policy, host);
            limit.CancelAfter(operation == null ? TimeSpan.FromMinutes(policy.PartialRepositories ? 12 : 6) : TimeSpan.FromHours(2));
            if (!scan)
            {
                var health = provider is AptProvider ? await session.Inspect(limit.Token) : null;
                if (health?.Problem != null) return new(Readiness.Issue, health.Report);
                return new(Readiness.Scan, $"SSH OK | {provider.Name} | {info.Privilege}" +
                    (info.Deployable ? " | P Linux RDA" : ""));
            }
            var packages = operation == null ? await session.Scan(limit.Token, inspect: true) : await operation(session, limit.Token);
            return new(Readiness.Scan, packages.Summary, packages);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            string reason = limit.IsCancellationRequested ? "SSH operation timed out." : ex switch
            {
                SshAuthenticationException => "SSH authentication failed. Check login and server policy.",
                SshOperationTimeoutException or TimeoutException => "SSH timed out.",
                System.Net.Sockets.SocketException => "SSH connection failed. Check DNS, address, port and firewall.",
                InvalidDataException or InvalidOperationException when ex.Source == typeof(SshProvider).Assembly.GetName().Name => ex.Message,
                _ => "SSH session failed. Check service, host key, credentials and network."
            };
            return new(Readiness.Issue, reason);
        }
    }

    private static async Task<bool> CheckRoot(SshClient client, string command, string? password, CancellationToken ct)
    {
        var result = await SshTransport.Execute(client, command, password, ct);
        return result.Success && result.Text.Trim() == "0";
    }
}

internal static class SshTransport
{
    internal static async Task<SshPin> Probe(Target host, CancellationToken ct)
    {
        host.OfferedKey = null;
        using var method = new NoneAuthenticationMethod("wu-fu-probe");
        using var client = Client(host, method, null);
        try { await client.ConnectAsync(ct).ConfigureAwait(false); }
        catch (Exception) when (host.OfferedKey != null && !ct.IsCancellationRequested) { return host.OfferedKey; }
        throw new InvalidDataException("Unable to verify the SSH server key.");
    }

    internal static SshClient Client(Target host, AuthenticationMethod method, SshPin? trusted)
    {
        var connection = new ConnectionInfo(host.Address, host.Ssh!.Port, method.Username, method)
            { Timeout = TimeSpan.FromSeconds(12) };
        var client = new SshClient(connection);
        client.HostKeyReceived += (_, args) =>
        {
            args.CanTrust = false;
            string hash = Convert.ToBase64String(SHA256.HashData(args.HostKey)).TrimEnd('=');
            var offered = new SshPin(args.HostKeyName, "SHA256:" + hash);
            host.OfferedKey = offered;
            args.CanTrust = trusted == offered;
        };
        return client;
    }

    internal static async Task<(bool Success, string Text)> Execute(SshClient client, string operation,
        string? password, CancellationToken ct, bool packageQuery = false, PackageProgress? progress = null,
        Action<string>? diagnostics = null, TimeSpan? timeout = null)
    {
        if (password?.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new InvalidOperationException("Elevation passwords must be a single line.");
        using var command = client.CreateCommand(operation.Replace("\r", ""));
        command.CommandTimeout = timeout ?? (progress != null ? TimeSpan.FromMinutes(100) :
            packageQuery ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(10));
        var running = command.ExecuteAsync(ct);
        if (password != null)
        {
            using var input = command.CreateInputStream();
            byte[] data = new byte[Encoding.UTF8.GetByteCount(password) + 1];
            Encoding.UTF8.GetBytes(password, data);
            data[^1] = (byte)'\n';
            try { await input.WriteAsync(data, ct); }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        long max = packageQuery ? 16 * 1024 * 1024 : 4096;
        if (progress != null)
        {
            var stdout = new SshProgressStream(command.OutputStream, progress);
            var stderr = new SshProgressStream(command.ExtendedOutputStream, progress);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(150));
            try
            {
                while (!running.IsCompleted && await Task.WhenAny(running, timer.WaitForNextTickAsync(ct).AsTask()) != running)
                {
                    ct.ThrowIfCancellationRequested();
                    stdout.Drain();
                    stderr.Drain();
                }
                await running.ConfigureAwait(false);
            }
            finally
            {
                stdout.Drain(final: true);
                stderr.Drain(final: true);
            }
            return (command.ExitStatus == 0, "");
        }
        if (packageQuery)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(150));
            while (!running.IsCompleted && await Task.WhenAny(running, timer.WaitForNextTickAsync(ct).AsTask()) != running)
            {
                ct.ThrowIfCancellationRequested();
                if (command.OutputStream.Length + command.ExtendedOutputStream.Length <= max) continue;
                command.CancelAsync();
                break;
            }
        }
        await running.ConfigureAwait(false);
        if (command.OutputStream.Length + command.ExtendedOutputStream.Length > max)
            throw new InvalidDataException("Unexpected SSH response size.");
        if (diagnostics != null)
            foreach (var line in command.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries)) diagnostics(line);
        if (command.ExitStatus != 0) return (false, "");
        return (true, command.Result);
    }
}
