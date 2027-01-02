using WuFu;
using WuFu.Native;

if (args is ["--version"] or ["--help"] or ["-h"])
{
    Console.WriteLine(Build.Banner);
    if (args[0] != "--version") Console.WriteLine(Options.Help);
    return 0;
}
try
{
    var manifest = await ReleaseProof.VerifySelf(false);
    if (args is ["--verify-release"])
    {
        Bootstrap.VerifyResources();
        string windows = Path.Combine(AppContext.BaseDirectory, "wu-fu-rda.exe");
        if (File.Exists(windows)) await manifest.CheckFile(windows, true, default);
        string linux = Path.Combine(AppContext.BaseDirectory, LinuxDeployment.Binary);
        if (File.Exists(linux))
        {
            using var file = File.OpenRead(linux);
            await LinuxDeployment.VerifyPayload(file, manifest, default);
        }
        return 0;
    }
    if (args is ["--init-controller"] or ["--init-controller", "--no-config"] or ["--init-controller", "--config", _])
    {
        using var controller = Identity.Controller(true, Options.InitialLifetime(args));
        Console.WriteLine(Protocol.Pin(controller));
        return 0;
    }
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    if (args is ["--rotate-controller"] or ["--rotate-controller", "--no-config"] or ["--rotate-controller", "--config", _])
    {
        var inventory = await Options.LoadAsync(["--review", .. args[1..]], cancellation.Token);
        var result = await ControllerRotation.Show(inventory, cancellation.Token);
        if (result == null) return 130;
        Console.WriteLine(result);
        Console.WriteLine(Identity.ControllerPin);
        return 0;
    }
    if (args is [ControllerBackupView.Backup or ControllerBackupView.Verify or ControllerBackupView.Restore, _])
    {
        var result = await ControllerBackupView.Run(args[0], args[1], cancellation.Token);
        if (result == null) return 130;
        Console.WriteLine(result);
        return 0;
    }
    if (args is ["--credentials"] or ["--credentials", "--config", _] or ["--config", _, "--credentials"])
    {
        string? path = args.Length == 1 ? null : args[0] == "--config" ? args[1] : args[2];
        await CredentialManager.ShowAsync(cancellation.Token, config: path);
        return 0;
    }
    if (args is ["--resume-local", var token] && Guid.TryParseExact(token, "D", out var id))
        return await LocalResume.Run(id, cancellation.Token);
    if (args is ["--set-credential" or "--set-smtp-credential", var reference])
    {
        if (!Options.IsCredential(reference) || Console.IsInputRedirected || Console.IsOutputRedirected)
            throw new ArgumentException($"Use {args[0]} NAME in an interactive console.");
        var kind = args[0] == "--set-credential" ? CredentialKind.Windows : CredentialKind.Smtp;
        var target = WindowsCredential.TargetName(reference, kind);
        if (!await CredentialPrompt.EditAsync(target, cancellation.Token)) return 130;
        Console.WriteLine($"\nSaved {target} in Windows Credential Manager.");
        return 0;
    }
    var options = await Options.LoadAsync(args, cancellation.Token);
    if (options.Mode == Mode.ForgetAgent)
    {
        var host = options.Targets.Single();
        if (host.Ssh != null)
        {
            var pair = LinuxPairing.Stored(host);
            if (pair == null || pair.Agent != options.AgentPin) throw new InvalidOperationException("Linux RDA fingerprint mismatch.");
            Remote.CheckPairingRemoval([host.Name], options);
            pair.Forget(host);
        }
        else
        {
            Remote.CheckRemoval(host, options);
            Identity.Forget(host.Name, options.AgentPin!);
        }
        Console.WriteLine($"Removed the saved RDA fingerprint for {host.Name} from this controller profile.");
        return 0;
    }
    if (options.Mode == Mode.Enroll)
    {
        var host = options.Targets.Single();
        var version = host.Ssh != null
            ? await LinuxCertificates.Register(host, options.Port, options.AgentPin!, cancellation.Token)
            : (await Remote.EnrollManual(host, options.Port, options.AgentPin!, cancellation.Token)).Version;
        Console.WriteLine($"Paired {host.Name} with RDA {version} on {host.Address}:{options.Port} via mutual TLS.");
        return 0;
    }
    return await Dashboard.Run(options, cancellation);
}
catch (OperationCanceledException) { return 130; }
catch (Exception e)
{
    Console.Error.WriteLine(Dashboard.Clean(e.Message));
    return 2;
}
