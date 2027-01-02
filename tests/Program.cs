using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Runtime.InteropServices;
using WuFu;
using WuFu.Native;
using WuFu.Rda;

if (args is ["--test-tree"] or ["--test-recovery"] or ["--test-concurrent"] or ["--test-reopen"])
{
    await TreeTests.Preview(args[0] == "--test-recovery", args[0] is "--test-concurrent" or "--test-reopen",
        args[0] == "--test-reopen");
    return;
}

if (args is ["--test-repository-scripts"])
{
    await RepositoryScripts.Run(Check);
    return;
}
if (args is ["--test-prompt"])
{
    await VaultTest.Prompt();
    return;
}
if (args is ["--test-ssh", var sshPort, var sshFingerprint])
{
    await SshTests.Loopback(int.Parse(sshPort), sshFingerprint);
    return;
}
if (args is ["--test-credential"])
{
    await VaultTest.Run();
    return;
}
if (args is ["--test-usage"])
{
    // Exercise both decisions with a synthetic inventory, without opening the vault.
    string path = Path.GetTempFileName();
    try
    {
        File.WriteAllText(path, "[domain:lab.test]\ncredential=updates");
        var fixture = Parse(["--config", path], _ => Enumerable.Range(1, 100).Select(i =>
            new DomainComputer(Guid.NewGuid(), $"pc{i:D3}", $"pc{i:D3}.lab.test", false)));
        var index = new CredentialUsage.Index(fixture);
        var item = new CredentialInfo("updates", CredentialKind.Windows, @"LAB\fixture", 0);
        if (await CredentialManager.ReviewUsage(index, item, false, default) ||
            await CredentialManager.ReviewUsage(index, item, true, default) ||
            !await CredentialManager.ReviewUsage(index, item, true, default))
            throw new Exception("Expected back, cancel and confirm.");
        Console.Clear();
        Console.WriteLine("PASS  usage, cancel and confirm");
    }
    finally { File.Delete(path); }
    return;
}

static void Check(bool success, string name)
{
    if (!success) throw new Exception("Failed: " + name);
    Console.WriteLine("PASS  " + name);
}

static Options Parse(string[] args, Func<DomainScope, IEnumerable<DomainComputer>>? read = null)
{
    return Options.LoadAsync(args, default, name =>
        name.Equals("ad", StringComparison.OrdinalIgnoreCase)
            ? new AdModule(read ?? (_ => throw new Exception("Unexpected live directory read")))
            : Modules.Create(name)).GetAwaiter().GetResult();
}

static bool Invalid(params string[] args)
{
    try { Parse(args); return false; }
    catch (ArgumentException) { return true; }
}

static X509Certificate2 Create(string role)
{
    using var rsa = RSA.Create(2048);
    var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(role) }, true));
    using var cert = request.CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-2), DateTimeOffset.Now.AddHours(1));
    return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
}

if (args is ["--test-upgrade-package"])
{
    using var testServer = Create(Protocol.Server);
    using var testOwner = Create(Protocol.Client);
    await SignedUpgradeTests.Package(testServer, testOwner, Check);
    await LinuxRdaTests.UpgradePackage(testOwner, Check);
    return;
}

ExclusiveUpdateTests.Run(Check);
MenuTests.Run(Parse(["--no-config"]), Check);
SelectionTests.Run(Check);
PairingTests.Run(Check);
ProgressTests.Run(Check);
await WorkPoolTests.Run(Check);
await QueueStateTests.Run(Check);
await NamedPlanTests.Run(Parse(["--no-config"]), Check);

using (var entry = new CredentialEntry())
{
    ConsoleKeyInfo Key(char ch, ConsoleKey key = ConsoleKey.A) => new(ch, key, false, false, false);
    entry.Accept(Key('u'));
    entry.Accept(Key('x'));
    entry.Accept(Key('\b', ConsoleKey.Backspace));
    entry.Accept(Key('\r', ConsoleKey.Enter));
    Check(entry.Secret && entry.User == "u" && !entry.Accept(Key('\r', ConsoleKey.Enter)), "username edit and blank secret");
    entry.Accept(Key('µ'));
    entry.Accept(Key('!'));
    Check(entry.Mask == "**" && entry.User == "u", "mask echoes only stars");
    entry.Accept(Key('\b', ConsoleKey.Backspace));
    Check(entry.Mask == "*" && entry.Accept(Key('\r', ConsoleKey.Enter)), "masked backspace and submit");
    for (int i = 0; i < 1280; i++) entry.Accept(Key('x'));
    Check(entry.Overflow && !entry.Accept(Key('\r', ConsoleKey.Enter)), "overlong passwords cannot be silently truncated");
    entry.Accept(new('\u0015', ConsoleKey.U, false, false, true));
    Check(!entry.Overflow && entry.Mask.Length == 0, "Ctrl+U clears masked input after overflow");
}
Check(Parse([]).Targets.Single().Local, "local default");
Check(WindowsCredential.Metadata("wu-fu/existing", 1, @"LAB\user", 5)?.Kind == CredentialKind.Windows &&
    WindowsCredential.Metadata("wu-fu/smtp/mailer", 1, "service", 5)?.Kind == CredentialKind.Smtp &&
    WindowsCredential.Metadata("wu-fu/ssh-private/node", 1, "ops", 5)?.Kind == CredentialKind.SshPrivateKey &&
    WindowsCredential.Metadata("other/existing", 1, "", 5) == null &&
    WindowsCredential.Metadata("wu-fu/bad/name", 1, "", 5) == null &&
    WindowsCredential.Metadata("wu-fu/something", 2, "", 5) == null,
    "catalog accepts only WU-FU generic credential names");
Check(Enum.GetValues<CredentialKind>().Length == 4 &&
    WindowsCredential.Metadata("wu-fu/ssh-public/unmanaged", 1, "ops", 5) == null,
    "catalog lists only the four supported credential types");
VaultTest.KeyFormats(Check);
Check(Parse(["--host","test.invalid","--host","Test.invalid","--local"]).Targets.Count == 2, "mixed targets deduplicated");
var inventory = Path.GetTempFileName();
try
{
    File.WriteAllText(inventory, "[global]\nsource=online\nproxy=proxy.example.test:8080");
    var routing = Parse(["--config", inventory]);
    Check(!routing.StrictRotation && routing.RenewalDays == 90, "gradual rotation and 90 day window by default");
    Check(routing.LifetimeMonths == 24 && Options.InitialLifetime(["--init-controller", "--no-config"]) == 24,
        "certificate lifetime defaults to 24 months");
    File.WriteAllText(inventory, "[global]\ncertificate_lifetime_months=1\ncertificate_renewal_days=14");
    Check(Options.InitialLifetime(["--init-controller", "--config", inventory]) == 1,
        "controller initialization reads short lifetime without inventory discovery");
    foreach (string field in new[] { "certificate_rotation=unknown", "certificate_renewal_days=0", "certificate_renewal_days=366",
        "certificate_lifetime_months=0", "certificate_lifetime_months=121", "certificate_lifetime_months=2",
        "certificate_renewal_days=365\ncertificate_lifetime_months=12" })
    {
        File.WriteAllText(inventory, "[global]\n" + field);
        Check(Invalid("--config", inventory), "bad certificate setting rejected " + field);
    }
    File.WriteAllText(inventory, "[global]\nsource=online\nproxy=proxy.example.test:8080");
    Check(routing.Route == new UpdateRoute(true, "proxy.example.test:8080") && !routing.StartImmediately,
        "online custom proxy configuration stays idle");
    Check(Parse(["--config", inventory, "--proxy", "system"]).Route == new UpdateRoute(true), "proxy override");
    Check(Parse(["--no-config", "--online"]).Route == new UpdateRoute(true), "online for one invocation");
    Check(Parse(["--no-config"]).Route == new UpdateRoute(), "default source and proxy");
    const string inventoryTail = "[host:files]\r\naddress=files.example.test\r\ncredential=ref\r\n[group:Test]\r\nhosts=files";
    File.WriteAllText(inventory, "# Header\r\n[global]\r\n source = default\r\n# Custom comment\r\nparallel=3\r\n" + inventoryTail, Encoding.UTF8);
    var save = Parse(["--config", inventory, "--online", "--proxy", "custom.invalid:8080", "--port", "5050", "--no-upgrade"]);
    save.Edit("certificate_rotation", "");
    save.Edit("certificate_renewal_days", "44");
    save.Edit("certificate_lifetime_months", "6");
    try { save.Edit("certificate_renewal_days", "190"); throw new Exception("immediate renewal allowed"); }
    catch (ArgumentException) { Check(save.RenewalDays == 44, "invalid window edit preserves certificate settings"); }
    save.SaveSettings();
    string saved = File.ReadAllText(inventory);
    var restored = Parse(["--config", inventory]);
    Check(restored.StrictRotation && restored.RenewalDays == 44, "strict rotation and renewal window save and reload");
    Check(restored.LifetimeMonths == 6, "lifetime saved and reloaded");
    Check(saved.Contains(" source = online\r\n# Custom comment") && saved.EndsWith(inventoryTail) &&
        saved.StartsWith("# Header") && restored.Route == save.Route && restored.Parallel == 3 && restored.Port == 5050 &&
        restored.NoUpgrade && restored.Targets.Single().Credential == "ref" &&
        File.ReadAllBytes(inventory).Take(3).SequenceEqual(Encoding.UTF8.GetPreamble()), "save settings preserves BOM, comments, inventory and credential references");
    save.SaveSettings();
    Check(File.ReadAllText(inventory) == saved, "repeat save is stable");
    File.AppendAllText(inventory, "\r\n# External change");
    try { save.SaveSettings(); throw new Exception("overwrote external edit"); }
    catch (IOException) { Check(File.ReadAllText(inventory).EndsWith("# External change"), "protect external edits"); }
    var empty = Parse(["--no-config"]);
    try { empty.SaveSettings(inventory); throw new Exception("overwrote ignored config"); }
    catch (IOException) { Check(true, "no-config does not overwrite unrelated file"); }
    File.Delete(inventory);
    empty.SaveSettings(inventory);
    Check(Parse(["--config", inventory]).DefaultAction == "none", "create loadable idle settings without config");
    foreach (string value in new[] { "host:0", "host:65536", "user:secret@host:80", "http://host:80", "host:80/path" })
        Check(Invalid("--no-config", "--proxy", value), "invalid or credential-bearing proxy refused");
    Check(UpdateInfo.Endpoint("https://user:secret@wsus.invalid:8531/?key=value") == "configured" &&
          UpdateInfo.Endpoint("https://wsus.invalid:8531/path?q=secret") == "wsus.invalid:8531", "endpoint redaction");
    Check(UpdateInfo.Service("other", false, "Vendor").StartsWith("Other") &&
          UpdateInfo.Service("other", true, "Vendor").Contains("WSUS") &&
          UpdateInfo.Service("9482f4b4-e343-43b6-b170-9a65bc822c77", false, "WU").Contains("Online"), "service classification");
    var callback = new UpdateCallback();
    foreach (var contract in new[] { typeof(IDownloadCompletedCallback), typeof(IDownloadProgressChangedCallback),
        typeof(IInstallationCompletedCallback), typeof(IInstallationProgressChangedCallback), typeof(IUpdateCallback) })
    {
        var pointer = Marshal.GetComInterfaceForObject(callback, contract);
        try { Check(pointer != IntPtr.Zero, "WUA COM callback " + contract.Name); }
        finally { Marshal.Release(pointer); }
    }
    var info = WindowsUpdate.Inspect(new());
    Check(info.Route == new UpdateRoute(), "WUA session inspection without searching");
    var custom = WindowsUpdate.Inspect(new(!info.OnlineBlocked, "proxy.example.test:8080"));
    Check(custom.SessionProxy.Contains("proxy.example.test:8080") && WindowsUpdate.Inspect(new()).SessionProxy == info.SessionProxy,
        "real COM session override and isolation without network search");
    File.WriteAllText(inventory, """
        [group:Servers]
        hosts=a.invalid,b.invalid
        [group:Clients]
        hosts=B.invalid,c.invalid
        """);
    var review = new ReviewSelection(Parse(["--config", inventory, "--local"]).Targets);
    int Find(string label) => review.Entries.FindIndex(e => e.Label == label);
    string Scope() => string.Join(",", review.ScanTargets().Select(t => t.Name));
    Check(review.Count == 0 && review.ScanTargets().Length == 0, "unmarked inventory has no assessment or scan targets");
    review.Toggle(Find("a.invalid"));
    Check(Scope() == "a.invalid" && review.MarkedIn(review.Entries[Find("Servers")]) == 1, "individual toggle and partial group");
    review.Toggle(Find("Servers"));
    Check(Scope() == "a.invalid,b.invalid" && review.MarkedIn(review.Entries[Find("Clients")]) == 1, "partial group selects remaining hosts");
    review.Toggle(Find("Clients"));
    Check(Scope() == "a.invalid,b.invalid,c.invalid", "overlapping groups scan once and exclude local");
    review.Toggle(Find("Servers"));
    Check(Scope() == "c.invalid", "deselecting a group preserves unrelated marks");
    review.Toggle(Find("c.invalid"));
    Check(review.Count == 0 && review.ScanTargets().Length == 0, "clearing the last mark leaves no scan targets");
    review.Toggle(Find(Environment.MachineName));
    Check(review.ScanTargets().Single().Local, "local only");
    File.WriteAllText(inventory, """
        [host:DC01]
        address=dc01.example.test
        credential=dc-admin
        [group:VM]
        hosts=DC01,DC02
        [host:DC02]
        credential=dc-admin
        address=dc02.example.test
        [group:Mixed]
        hosts=dc01,files.example.test,misc.example.test
        [host:unused]
        address=unused.example.test
        """);
    var mapped = Parse(["--config", inventory]);
    Check(mapped.Targets.Count == 5 && mapped.Targets[4] is { Name: "unused", Custom: true } &&
          mapped.Targets[0].Label == "DC01 (dc01.example.test)" &&
          mapped.Targets[0].Groups.Length == 2 && mapped.Targets[1].Address == "dc02.example.test",
          "host tokens, forward references and group overlap include ungrouped custom hosts");
    Check(mapped.Targets.Take(2).All(t => t.CredentialTarget == "wu-fu/dc-admin") &&
          mapped.Targets[2].CredentialTarget == null, "named credentials only on configured hosts");
    var vm = new ReviewSelection(mapped.Targets);
    vm.Toggle(vm.Entries.FindIndex(e => e.IsGroup && e.Label == "VM"));
    Check(vm.ScanTargets().Select(t => t.Address).SequenceEqual(["dc01.example.test", "dc02.example.test"]), "selected VM addresses");
    foreach (string action in new[] { "--review", "--deploy", "--inspect", "--repair" })
    {
        var target = Parse(["--config", inventory, "--host", "dc02", action]).Targets.Single();
        Check(target.Address == "dc02.example.test" && target.Credential == "dc-admin", $"single token for {action}");
    }
    File.WriteAllText(inventory, "[host:files]\naddress=files.example.test");
    Check(Parse(["--config", inventory]).Targets.Single().Address == "files.example.test", "standalone definition");
    File.WriteAllText(inventory, """
        [global]
        module=AD
        deploy_missing=yes
        default_action=assess
        [host:server1]
        address=server1.example.test
        """);
    var config = Parse(["--config", inventory]);
    Check(config.DeployMissing && config.AssessFirst && config.Module is AdModule, "AD module and startup assessment");
    Check(!Parse(["--config", inventory, "--review"]).StartImmediately &&
          !Parse(["--config", inventory, "--scan"]).AssessFirst, "explicit startup overrides");
    Check(config.Route.Linux == default, "APT removals and partial repositories default off");
    File.WriteAllText(inventory, "[global]\napt_allow_removals=yes\nallow_partial_repositories=yes\n[host:test]\naddress=test.invalid\n");
    var linuxSettings = Parse(["--config", inventory]);
    Check(linuxSettings.Route.Linux == new LinuxPolicy(true, true) &&
        linuxSettings.GlobalValues()["apt_allow_removals"] == "yes" &&
        linuxSettings.GlobalValues()["allow_partial_repositories"] == "yes", "Linux repository and removal policies load and serialize");
    linuxSettings.Edit("apt_allow_removals", "");
    Check(linuxSettings.Route.Linux == new LinuxPolicy(false, true), "APT removal toggle is independent of repository fallback");
    linuxSettings.Edit("allow_partial_repositories", "");
    Check(linuxSettings.Route.Linux == default, "Linux settings toggles restore strict behavior");
    Check(Invalid("--hosts-apply") && Invalid("--hosts-remove") && Invalid("--host", "192.0.2.1"),
        "retired modes unavailable");
    foreach (string field in new[] { "module=not-a-module", "module=ad\nmodule=ad", "deployment=winrm",
        "deployment=admin-scm", "deployment=preinstalled", "force_replication=maybe" })
    {
        File.WriteAllText(inventory, "[global]\n" + field);
        Check(Invalid("--config", inventory), "unsupported or invalid global settings rejected");
    }
    File.WriteAllText(inventory, "[global]\nrestart_policy=sometimes");
    Check(Invalid("--config", inventory), "invalid restart policy rejected");
    foreach (string value in new[] { "apt_allow_removals=maybe", "allow_partial_repositories=maybe",
        "auto_uninstall_rda=maybe", "auto_rescan=maybe", "max_passes=0", "max_passes=21", "max_passes=lots",
        "restart_failure_action=skip", "restart_failure_threshold=0", "restart_failure_threshold=two" })
    {
        File.WriteAllText(inventory, "[global]\n" + value);
        Check(Invalid("--config", inventory), "invalid follow-up settings rejected");
    }
    Check(Invalid("--assess", "--deploy"), "assessment cannot enroll");
    File.WriteAllText(inventory, """
        [domain:EXAMPLE.TEST]
        credential=example.test
        dn="ou=workstations,dc=example,dc=test"
        """);
    DomainComputer[] computers = [
        new(Guid.NewGuid(), "pc02", "pc02.example.test", false),
        new(Guid.NewGuid(), "pc01", "pc01.example.test", false),
        new(Guid.NewGuid(), "off", "off.example.test", true),
        new(Guid.NewGuid(), "nodns", null, false),
        new(Guid.NewGuid(), "outside", "outside.other.test", false),
        new(Guid.NewGuid(), Environment.MachineName, Environment.MachineName + ".example.test", false)
    ];
    await TreeTests.Run(inventory, Check);
    int prompts = 0, lookups = 0;
    var startup = await Options.LoadAsync(["--config", inventory, "--review"], default, _ =>
        new AdModule(d =>
        {
            Check(prompts == 1, "credential handled before directory read");
            lookups++;
            return computers;
        }, (reference, _) =>
        {
            Check(reference == "example.test", "named credential preflight");
            prompts++;
            return Task.CompletedTask;
        }));
    Check(prompts == 1 && lookups == 1 && startup.Targets.Count == 6, "continue after one prompt for shared credential");
    try
    {
        await Options.LoadAsync(["--config", inventory], default, _ =>
            new AdModule(d => throw new Exception("unexpected lookup"), (_, _) => throw new OperationCanceledException()));
        throw new Exception("Expected prompt cancellation");
    }
    catch (OperationCanceledException) { Check(true, "cancel stops before AD lookup"); }
    await Options.LoadAsync(["--config", inventory, "--assess"], default, _ =>
        new AdModule(d => computers, (_, _) => throw new Exception("noninteractive prompt")));
    var ad = Parse(["--config", inventory], d =>
    {
        Check(d.Name == "EXAMPLE.TEST" && d.BaseDn == "ou=workstations,dc=example,dc=test" &&
            d.Credential == "example.test", "AD quoted subtree and credential reference");
        return computers;
    });
    Check(!ad.StartImmediately && !ad.DeployMissing && ad.Targets.Count == 6 &&
        ad.Targets.Count(t => t.SkipReason == null) == 2 &&
        ad.Targets.All(t => t.CredentialTarget == "wu-fu/example.test"),
        "domain inventory idle, Kerberos default and unmanageable objects visible");
    var adSelection = new ReviewSelection(ad.Targets);
    adSelection.Toggle(0);
    Check(adSelection.Count == 6 && adSelection.Entries[0].Label == "Domain EXAMPLE.TEST", "domain group review");
    foreach (var blocked in ad.Targets.Where(t => t.SkipReason != null))
    {
        try { await Remote.Assess(blocked, ad, (_, _) => throw new Exception(), default); throw new Exception("unexpected assessment"); }
        catch (InvalidOperationException e) when (e.Message == blocked.SkipReason) { }
        try { await Remote.Scan(blocked, ad, (_, _) => throw new Exception(), default); throw new Exception("unexpected scan"); }
        catch (InvalidOperationException e) when (e.Message == blocked.SkipReason) { }
    }
    Check(true, "excluded AD targets cannot initiate assessment or scan");
    var pilot = Parse(["--config", inventory, "--host", "PC01.example.TEST", "--assess"], _ => computers);
    Check(pilot.AssessFirst && pilot.Targets.Single().Name == "pc01.example.test", "single discovered FQDN assessment");
    try { Parse(["--config", inventory, "--host", "outside.invalid"], _ => computers); throw new Exception(); }
    catch (ArgumentException) { Check(true, "out-of-scope AD selector rejected"); }
    try { Parse(["--config", inventory, "--scan"], _ => []); throw new Exception(); }
    catch (InvalidOperationException) { Check(true, "empty OU cannot fall back to local scan"); }
    try { Parse(["--config", inventory], _ => [computers[0], computers[0]]); throw new Exception(); }
    catch (InvalidDataException) { Check(true, "duplicate AD DNS name rejected"); }
    File.WriteAllText(inventory, """
        [domain:example.test]
        [host:pilot]
        address=PC01.EXAMPLE.TEST
        credential=override
        [group:lab]
        hosts=pilot
        """);
    var combined = Parse(["--config", inventory], d =>
    {
        Check(d.BaseDn == "DC=example,DC=test" && d.Credential == null, "whole domain, current account");
        return computers;
    });
    Check(combined.Targets.Count == 6 && combined.Targets[0].Groups.Single() == "lab" &&
        combined.Targets[0].GroupPath!.Single() == "Domain example.test" &&
        combined.Targets[0].Credential == "override", "static and domain membership share one target");
    File.WriteAllText(inventory, "[global]\ncredential=lookup\n[domain:example.test]\ncredential=scoped\n" +
        "[host:pilot]\naddress=pc01.example.test\ncredential=override\n");
    var explicitAd = Parse(["--config", inventory], d =>
    {
        Check(d.Credential == "scoped", "domain credential overrides default AD credential");
        return computers;
    });
    Check(explicitAd.Targets[0].Credential == "override" &&
        explicitAd.Targets.Single(t => t.Address == "pc02.example.test").Credential == "scoped",
        "explicit host credential overrides only that host");
    var usage = new CredentialUsage.Index(explicitAd);
    Check(usage.For("LOOKUP").DefaultAd && usage.For("lookup").Domains.Count == 0 &&
        usage.For("lookup").Hosts.Count == 0 && usage.Heading("lookup", true).Contains("IN USE"),
        "AD default is referenced even when all configured domains override it");
    Check(usage.For("Scoped").Domains.SetEquals(["example.test"]) && usage.For("scoped").Hosts.Count == 5 &&
        usage.For("scoped").Hosts["pc02.example.test"].Contains("via example.test") &&
        usage.For("scoped").Hosts["off.example.test"].Contains("[excluded]") &&
        !usage.For("scoped").Hosts.ContainsKey("pilot"), "AD credential usage respects inheritance, exclusions and overrides");
    Check(usage.For("override").Hosts.Single().Value == "pilot (pc01.example.test)" &&
        usage.For("override").Domains.Count == 0 && usage.Heading("override", true).Contains("IN USE"),
        "one reference for an explicit host shared with AD");
    Check(!usage.For("unused").Referenced && usage.Heading("unused", true) == "DELETE CREDENTIAL?",
        "unreferenced credential still needs confirmation");
    File.WriteAllText(inventory, """
        [global]
        credential=common
        smtp_credential=MAILER
        [domain:lab.test]
        [domain:alt.test]
        credential=custom
        [host:one]
        address=one.lab.test
        credential=Common
        [host:two]
        address=two.lab.test
        credential=common
        [group:lab]
        hosts=one
        """);
    var offlineUsage = new CredentialUsage.Index(null, inventory);
    Check(offlineUsage.For("common").Domains.SetEquals(["lab.test"]) &&
        offlineUsage.For("custom").Domains.SetEquals(["alt.test"]) &&
        offlineUsage.For("common").Hosts.Keys.SequenceEqual(["one", "two"]) &&
        offlineUsage.Details("common").Any(l => l.Contains("Config only")),
        "offline usage includes AD defaults, domain credentials and hosts outside groups");
    Check(offlineUsage.For("mailer").Smtp && offlineUsage.Heading("mailer", true).Contains("IN USE"),
        "SMTP-only references warn before deletion");
    var revised = new CredentialUsage.Index(explicitAd);
    Check(!usage.Details("common").SequenceEqual(revised.Details("common")) &&
        revised.For("scoped").Referenced && revised.For("common").Referenced,
        "deletion recheck captures changed on-disk references and retains the loaded inventory");
    File.WriteAllText(inventory, "invalid config");
    var brokenUsage = new CredentialUsage.Index(null, inventory);
    Check(brokenUsage.Warning != null && brokenUsage.Heading("unknown", true).Contains("UNKNOWN") &&
        !brokenUsage.Details("unknown").Any(l => l.Contains("No references")),
        "unreadable configuration never reports an unused credential");
    File.WriteAllText(inventory, "[global]\ncredential=lookup\n");
    var joined = new AdModule(d =>
    {
        Check(d.Credential == "lookup", "D uses named default AD credential");
        return computers;
    }, joinedDomain: () => "example.test");
    var joinedOptions = await Options.LoadAsync(["--config", inventory], default, _ => joined);
    Check((await joined.DiscoverAsync(default)).Any(t => t.Credential == "lookup") &&
        joinedOptions.Targets.Single().Credential == null, "joined discovery inherits reference without changing local credentials");
    joinedOptions.Targets.AddRange(await joined.DiscoverAsync(default));
    joinedOptions.Mail.Set("smtp_credential", "unsaved");
    var discovered = new CredentialUsage.Index(joinedOptions);
    Check(discovered.For("lookup").Domains.SetEquals(["example.test"]) && discovered.For("lookup").Hosts.Count == 6 &&
        discovered.For("unsaved").Smtp, "live joined domain and unsaved mail settings appear in credential usage");
    joinedOptions.Mail.Set("smtp_credential", "");
    joinedOptions.SaveSettings();
    Check(File.ReadAllText(inventory).Contains("credential=lookup"), "save preserves AD credential reference");
    string pubFile = inventory + ".pub";
    try
    {
        File.WriteAllText(pubFile, VaultTest.PublicSample + "\n");
        try { SshPrivateKey.Load(pubFile, new byte[2561]); throw new Exception("Public path accepted"); }
        catch (ArgumentException) { Check(true, "reject .pub for private key import"); }
    }
    finally { File.Delete(pubFile); }
    foreach (string bad in new[] { "[domain:192.0.2.1]", "[domain:bad/domain]", "[domain:example.test]\npassword=oops",
        "[domain:example.test]\ndn=dc=elsewhere,dc=test", "[domain:example.test]\ndn=\"dc=example,dc=test",
        "[domain:example.test]\ncredential=../bad", "[domain:example.test]\ncredential=one\ncredential=two",
        "[domain:example.test]\ncredentials=unused",
        "[domain:example.test]\n[domain:EXAMPLE.TEST]" })
    {
        File.WriteAllText(inventory, bad);
        try { Parse(["--config", inventory], _ => throw new Exception("unexpected lookup")); throw new Exception(); }
        catch (ArgumentException) { Check(true, "invalid domain inventory rejected before discovery"); }
    }
    foreach (string bad in new[] { "[host:dup]\naddress=srv.example.test\n[host:DUP]\naddress=other.example.test",
        "[host:bad]\naddress=300.1.1.1", "[host:missing]", "[host:bad]\naddress=127.0.0.1",
        "[host:bad]\naddress=srv.example.test\naddress=192.0.2.2", "[host:bad]\naddress=1.2.3.4:54322",
        "[host:bad]\naddress=srv.example.test\ncredential=abc\ncredential=test",
        "[host:bad]\naddress=srv.example.test\ncredential=../unrelated",
        "[host:bad]\naddress=srv.example.test\npassword=invalid" })
    {
        File.WriteAllText(inventory, bad);
        Check(Invalid("--config", inventory), "invalid host definition rejected");
    }
}
finally { File.Delete(inventory); }
Check(Invalid("--host","bad;host") && Invalid("--host","127.0.0.1"), "invalid host");
Check(Invalid("--deploy") && Invalid("--repair","--host","a","--host","b"), "no bulk repair");
Check(Invalid("--reset-agent","yes","--host","a") &&
      Invalid("--reset-agent",new string('A',64),"--config","hosts"), "reset requires explicit host and fingerprint");
Check(Remote.NeedsUpgrade(new("0.0.0.1")) && !Remote.NeedsUpgrade(new(Build.FileVersion))
      && !Remote.NeedsUpgrade(new("99.0.0.0")), "older only, never downgrade");
try { Remote.NeedsUpgrade(new(Build.FileVersion, 2)); throw new Exception("protocol accepted"); }
catch (InvalidDataException) { Check(true, "incompatible protocol"); }
int upgrades = 0;
Task<Reply> Upgrade()
{
    upgrades++;
    return Task.FromResult(new Reply(Build.FileVersion));
}
await Remote.EnsureVersion(new(Build.FileVersion), false, Upgrade);
await Remote.EnsureVersion(new("99.0.0.0"), false, Upgrade);
Check(upgrades == 0, "current and newer agents are left alone");
try { await Remote.EnsureVersion(new("0.0.0.1"), true, Upgrade); throw new Exception("ignored --no-upgrade"); }
catch (InvalidOperationException) { Check(upgrades == 0, "no-upgrade blocks changes"); }
var upgraded = await Remote.EnsureVersion(new("0.0.0.1"), false, Upgrade);
Check(upgrades == 1 && upgraded.Version == Build.FileVersion, "upgrade old agent and verify release");
foreach (var unexpected in new[] { new Reply("0.0.0.1"), new Reply("99.0.0.0"), new Reply(Build.FileVersion, 2) })
{
    try
    {
        await Remote.EnsureVersion(new("0.0.0.1"), false, () => Task.FromResult(unexpected));
        throw new Exception("unverified agent accepted");
    }
    catch (InvalidDataException) { Check(true, "unexpected version or protocol after upgrade rejected"); }
}
using var server = Create(Protocol.Server);
using var owner = Create(Protocol.Client);
using var other = Create(Protocol.Client);
await SignedUpgradeTests.Run(server, owner, Check);
await LinuxRdaTests.Run(server, owner, Check);
await DcAssessmentTests.Run(server, owner, Check);
await PostBootSyncTests.Run(Check);
await RestartFlowTests.Run(server, owner, Check);
await RecoveryTests.Run(server, owner, Check);
await ControllerArchiveTests.Run(server, Check);
using (var secondServer = Create(Protocol.Server))
{
    await ControllerRotationTests.Run(server, secondServer, other, Check);
    await CertificateRenewalTests.Run(server, secondServer, Check);
}
await ReceiptTests.Run(server, owner, Check);
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var calls = 0;
var id = new PatchId(Guid.NewGuid(), 7);
var route = new UpdateRoute(true, "test.invalid:3128");
int scheduled = 0;
await CustomHostTests.Run(Check);
await SshTests.Run(Check);
var manualPin = new string('a', 64);
var manualArgs = new[] { "--install", "--controller-pin", manualPin, "--controller-ip", "192.0.2.10" };
Check(LocalInstall.Parse([.. manualArgs, "--certificate-lifetime-months", "60"]).LifetimeMonths == 60 &&
    RejectInstall([.. manualArgs, "--certificate-lifetime-months", "121"]), "manual RDA install validates certificate lifetime");
Check(LocalInstall.Parse(manualArgs) == new LocalInstall(manualPin.ToUpperInvariant(), "192.0.2.10", 54322)
    && LocalInstall.Parse([.. manualArgs, "--port", "4545"]).Port == 4545, "manual RDA install requires a pin and controller address");
Check(LocalInstall.Parse(manualArgs).FirewallProfile == null, "manual firewall profile defaults to route detection");
foreach (var (value, expectedProfile) in new[] { ("domain", "Domain"), ("Private", "Private"), ("PUBLIC", "Public"),
    ("private,domain", "Domain,Private"), ("domain,private,public", "Domain,Private,Public"), ("all", "Any") })
{
    var install = LocalInstall.Parse([.. manualArgs, "--firewall-profile", value]);
    var config = new Settings(install.Owner, "", install.Port, install.Address, FirewallProfile: install.FirewallProfile);
    Check(install.FirewallProfile == expectedProfile &&
        LocalInstall.SetupProcess("Deploy", config, "", "").Environment["WF_FIREWALL_PROFILE"] == expectedProfile,
        $"manual firewall profile {value} reaches the local installer");
}
Check(new[] { "", "any", "all,private", "private,", "private,PRIVATE", "work", "0", "*" }
    .All(p => RejectInstall([.. manualArgs, "--firewall-profile", p])) &&
    RejectInstall([.. manualArgs, "--firewall-profile", "private", "--firewall-profile", "domain"]),
    "manual firewall profile rejects unknown, ambiguous and duplicate settings");
bool RejectInstall(params string[] input)
{
    try { LocalInstall.Parse(input); return false; }
    catch (ArgumentException) { return true; }
}
Check(RejectInstall("--install") && RejectInstall("--install", "--controller-pin", "bad", "--controller-ip", "192.0.2.1")
    && RejectInstall([.. manualArgs, "--port", "0"]) && RejectInstall([.. manualArgs, "--port", "65536"])
    && RejectInstall([.. manualArgs, "--controller-pin", manualPin]) && RejectInstall([.. manualArgs, "--reset"])
    && new[] { "*", "0.0.0.0", "127.0.0.1", "::1", "192.0.2.0/24", "192.0.2.1,192.0.2.2", "224.1.1.1", "1.1" }
        .All(a => RejectInstall("--install", "--controller-pin", manualPin, "--controller-ip", a)),
    "manual installer rejects invalid, duplicate, broad or ambiguous settings");
var manualOptions = Parse(["--no-config", "--host", "pc.example.test", "--enroll", manualPin, "--port", "4545"]);
Check(manualOptions.Mode == Mode.Enroll && manualOptions.Targets.Single().Name == "pc.example.test"
    && manualOptions.Port == 4545 && manualOptions.AgentPin == manualPin.ToUpperInvariant(), "manual pairing selects one host");
Check(Invalid("--enroll", manualPin) && Invalid("--host", "pc.example.test", "--enroll", "xyz")
    && Invalid("--enroll", manualPin, "--host", "a.example.test", "--host", "b.example.test")
    && new[] { "--local", "--scan", "--deploy", "--review", "--assess", "--repair" }
        .All(a => Invalid("--host", "pc.example.test", "--enroll", manualPin, a)), "manual enrollment excludes unrelated actions");
Check(LocalInstall.ActionFor(["--upgrade"]) == "Upgrade" && LocalInstall.ActionFor(["--uninstall"]) == "Uninstall"
    && LocalInstall.ActionFor(manualArgs) == "Deploy", "local maintenance actions use fixed commands");
foreach (string[] bad in new string[][] { ["--upgrade", "--uninstall"], ["--uninstall", "--force"], ["--upgrade", "--controller-pin", manualPin] })
{
    try { LocalInstall.ActionFor(bad); throw new Exception("extra maintenance argument accepted"); }
    catch (ArgumentException) { Check(true, "local maintenance cannot override enrollment or combine actions"); }
}
var forgetOptions = Parse(["--no-config", "--host", "pc.example.test", "--forget-agent", manualPin]);
Check(forgetOptions.Mode == Mode.ForgetAgent && forgetOptions.AgentPin == manualPin.ToUpperInvariant()
    && Invalid("--forget-agent", manualPin) && Invalid("--host", "pc.example.test", "--forget-agent", "bad")
    && Invalid("--host", "pc.example.test", "--forget-agent", manualPin, "--scan")
    && Invalid("--host", "a.example.test", "--host", "b.example.test", "--forget-agent", manualPin),
    "forgetting a pin requires an exact fingerprint and one explicit host");
var fixtureDirectory = Directory.CreateTempSubdirectory("wu-fu-local-test-");
try
{
    var configPath = Path.Combine(fixtureDirectory.FullName, "agent.json");
    var saved = new Settings(Protocol.Pin(owner), Protocol.Pin(server), 45321, "192.0.2.10");
    void WriteSettings(Settings settings) => File.WriteAllText(configPath, System.Text.Json.JsonSerializer.Serialize(settings));
    WriteSettings(saved);
    Check(LocalInstall.ReadInstalled(fixtureDirectory.FullName) == saved, "local maintenance reads installed custom port, address and both pins");
    var previous = Path.Combine(fixtureDirectory.FullName, "previous.exe");
    Check(!LocalInstall.BackupNeeded(previous, configPath), "no backup before upgrade starts");
    File.Copy(configPath, previous);
    Check(!LocalInstall.BackupNeeded(previous, configPath), "verified rollback allows cleanup");
    File.WriteAllText(previous, "other build");
    Check(LocalInstall.BackupNeeded(previous, configPath), "keep the backup when rollback cannot be verified");
    foreach (var bad in new[] { saved with { Agent = "" }, saved with { Owner = "bad" }, saved with { Address = "*" }, saved with { Port = 0 } })
    {
        WriteSettings(bad);
        try { LocalInstall.ReadInstalled(fixtureDirectory.FullName); throw new Exception("bad settings accepted"); }
        catch (InvalidDataException) { Check(true, "damaged local settings refused"); }
    }
}
finally { fixtureDirectory.Delete(true); }
Bootstrap.VerifyResources();
foreach (string action in new[] { "Upgrade", "Uninstall" })
{
    var currentUser = Bootstrap.Prepare(action, null);
    var named = Bootstrap.Prepare(action, "test-credential");
    var script = Encoding.Unicode.GetString(Convert.FromBase64String(named.ArgumentList[^1]));
    Check(!currentUser.Environment.ContainsKey("WF_VAULT_SOURCE") && currentUser.Environment["WF_CREDREF"] == "",
        $"Kerberos {action} with the current account skips the vault helper");
    Check(named.Environment["WF_VAULT_SOURCE"]?.Contains("class WuFuVault") == true &&
        named.Environment["WF_CREDREF"] == "test-credential" && named.Environment["WF_ACTION"] == action &&
        script.Contains("Authentication='Kerberos'") && script.Contains("$enrollment = {"),
        $"Kerberos {action} with a named credential loads the embedded helpers");
    Check(Bootstrap.RequiresPackage(action) == (action == "Upgrade") &&
        script.Contains("Transfer checksum mismatch") == (action == "Upgrade") &&
        script.Contains("Invoke-CimMethod") == (action == "Uninstall"),
        $"Kerberos {action} includes only the appropriate service operation");
}
var localScript = Encoding.Unicode.GetString(Convert.FromBase64String(AgentSetup.Encode(LocalInstall.Wrapper, "UNINSTALL")));
Check(localScript.Contains("$enrollment = {") && localScript.Contains("Action = $env:WF_ACTION") &&
    !localScript.Contains("New-PSSession") && !localScript.Contains("Invoke-Command") && !localScript.Contains("Invoke-CimMethod"),
    "local installer embeds target setup without remoting or removal");
var removalScript = Encoding.Unicode.GetString(Convert.FromBase64String(AgentSetup.Encode(LocalInstall.Wrapper, "INSTALL")));
Check(removalScript.Contains("Invoke-CimMethod") && !removalScript.Contains("New-Service")
    && !removalScript.Contains("New-PSSession"), "local uninstall embeds removal without remoting or installation");
var activityFolder = Directory.CreateTempSubdirectory("wu-fu-windows-rda-log-");
var activityPath = Path.Combine(activityFolder.FullName, "activity");
File.WriteAllText(activityPath, "");
var agent = new AgentServer(server, Protocol.Pin(owner), (request, progress) =>
{
    try
    {
        using var guard = File.Open(activityPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        throw new Exception("maintenance could interrupt active work");
    }
    catch (IOException) { }
    Interlocked.Increment(ref calls);
    if (request.Action == "install-stream")
    {
        progress!(WindowsUpdate.PackageProgress("Install", ["KB123 Test", "KB456 Test"], 0, 40, 20));
        progress("Install 1/2 OK KB123 Test");
        return new([], true, Info: new(request.Route!, "WU", "none", "auto", "auto", false),
            Installed: request.Updates!.Length == 2, Warning: request.Updates.Length != 2 ? "partial" : null);
    }
    if (request.Action == "install-batch")
        return new([], false, Info: new(request.Route!, "WU", "none", "auto", "auto", false),
            Installed: request.Updates!.Length == 25, RestartScheduled: request.Restart);
    if (request.Action == "scan") return new([new("Test update", "KB123", "Critical", true)], true);
    if (request.Route != route || request.Update != (request.Action == "install" ? id : null)) throw new Exception("request mismatch");
    return new([new("Test update", "KB456", "Critical", false, id)], false,
        Info: new(route, "Managed (WSUS)", "wsus.invalid", "no static proxy", "test.invalid:3128", false),
        Installed: request.Action == "install");
}, () => Interlocked.Increment(ref scheduled), settingsPath: activityPath, log: new AgentLog(activityFolder.FullName));
var listening = agent.Start(IPAddress.Loopback, 0, stop.Token);
Task<Reply> Send(X509Certificate2 client, string pin, string action) =>
    Remote.Request("127.0.0.1", agent.Port, client, pin, action, stop.Token);
string expected = Protocol.Pin(server);
async Task Rejected(X509Certificate2 client, string pin, string description)
{
    try { await Send(client, pin, "scan"); throw new Exception(description + " accepted"); }
    catch (Exception e) when (e is IOException or AuthenticationException or System.Net.Sockets.SocketException)
    { Check(calls == 0, description); }
}
try
{
    var status = await Send(owner, expected, "status");
    Check(status.Version == Build.FileVersion && status.Result == null, "mutual TLS status");
    Task<Reply> Pair(X509Certificate2 client, string presented, string? known = null) =>
        Remote.VerifyManual("127.0.0.1", agent.Port, client, presented, known, stop.Token);
    Check((await Pair(owner, expected.ToLowerInvariant())).Version == Build.FileVersion &&
        (await Pair(owner, expected, expected)).Version == Build.FileVersion && calls == 0,
        "manual enrollment verifies both pins and repeats without a scan");
    try { await Pair(owner, expected, Protocol.Pin(other)); throw new Exception("changed local pin accepted"); }
    catch (InvalidOperationException) { Check(calls == 0, "manual enrollment refuses conflicting saved pin"); }
    foreach (var (client, offered) in new[] { (other, expected), (owner, Protocol.Pin(other)) })
    {
        try { await Pair(client, offered); throw new Exception("mismatched enrollment accepted"); }
        catch (Exception e) when (e is IOException or AuthenticationException or System.Net.Sockets.SocketException)
        { Check(calls == 0, "manual enrollment rejects a mismatched peer"); }
    }
    var localWindows = WindowsBuild.Local();
    Check(status.WindowsVersion == localWindows.Number.ToString() && status.WindowsRelease == localWindows.Release &&
        Version.Parse(status.WindowsVersion).Build == Environment.OSVersion.Version.Build,
        "authenticated status reports the running Windows build");
    await Rejected(other, expected, "foreign owner rejected before scan");
    await Rejected(owner, Protocol.Pin(other), "changed agent rejected before scan");
    Check((await Send(owner, expected, "install")).Error != null && calls == 0, "unsupported commands refused");
    using (File.Open(activityPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        Check((await Send(owner, expected, "scan")).Error != null && calls == 0, "maintenance blocks new update jobs");
    var reply = await Send(owner, expected, "scan");
    Check(reply.Result?.Updates.Single().Kb == "KB123" && reply.Result.RebootRequired && calls == 1, "TLS scan round trip");
    Task<Reply> Operation(string action, UpdateRoute requested, PatchId? patch = null) =>
        Remote.Request("127.0.0.1", agent.Port, owner, expected, action, stop.Token, requested, patch);
    Check((await Operation("search", new(true, "bad@proxy:90"))).Error != null &&
          (await Operation("install", route, new(Guid.Empty, 1))).Error != null &&
          (await Operation("scan", route)).Error != null && calls == 1, "invalid options never reach WUA");
    var search = await Operation("search", route);
    Check(search.Result?.Info?.Route == route && search.Result.Updates.Single().Identity == id, "TLS search with source and proxy");
    var target = new Target("pc.invalid", "pc.invalid", false, []);
    target.RecordVersions(search);
    Check(target.WindowsLabel() == status.WindowsVersion && target.AgentLabel() == Build.FileVersion,
        "authenticated search reports Windows and RDA versions separately");
    var row = new Row(target, "OK", Result: search.Result, Done: true);
    string log = UpdateLog.Entry(row, null);
    Check(log.Contains("Windows " + status.WindowsVersion), "update log contains reported Windows build");
    Check(log.Contains("Online") && log.Contains("wsus.invalid") && log.Contains("test.invalid:3128"), "source and proxy log");
    Check(Dashboard.HostStatus(target, row).Text.Contains("1 pending | reboot no") &&
        Dashboard.HostStatus(target, row with { Result = reply.Result }).Text.Contains("reboot YES"), "tree count and reboot");
    var tree = new ReviewSelection([target]);
    tree.Update(row);
    Check(tree.UpdateSummary([target]) == (1, 1, 0), "OU pending summary");
    var directory = Directory.CreateTempSubdirectory("wu-fu-log-");
    try
    {
        Check(UpdateLog.Append(directory.FullName, row, null) &&
            File.ReadAllText(directory.GetFiles().Single().FullName).Contains("test.invalid:3128"), "daily log persisted");
        var hostLogs = new DirectoryInfo(Path.Combine(directory.FullName, "hosts"));
        var copy = hostLogs.GetFiles("updates-pc.invalid-*.log").Single();
        Check(File.ReadAllText(copy.FullName) == File.ReadAllText(directory.GetFiles().Single().FullName),
            "controller writes identical aggregate and per-host entries");
        Check(UpdateLog.Append(directory.FullName, row with { Host = target with { Name = "../other" }, State = "other event" }, null) &&
            hostLogs.GetFiles().Length == 2 && !File.ReadAllText(copy.FullName).Contains("other event"),
            "controller isolates host logs and keeps unsafe names inside the log directory");
    }
    finally { directory.Delete(true); }
    var view = new UpdateReview(row);
    Check(view.Input(ConsoleKey.I, true) == null && view.ShowingInfo &&
        view.Input(ConsoleKey.F3, true) == null && !view.ShowingInfo &&
        view.Input(ConsoleKey.I, true, shift: true) == null && view.ShowingInfo &&
        view.Input(ConsoleKey.Escape, true) == null && !view.Closed && !view.ShowingInfo,
        "I, Shift+I and F3 show update information without submitting work");
    var single = view.SelectionForQueue(highlighted: true)!;
    Check(!single.Input(ConsoleKey.Escape) && single.Closed && !single.Input(ConsoleKey.Y) &&
        !view.Closed && view.Input(ConsoleKey.Escape, true) == null && view.Closed, "Esc cancels install and returns to tree");
    var focus = single.Choices.Single();
    Check(focus.Ids.Single() == id && focus.Route == route, "confirmation binds scanned route and revision");
    Check((await Operation("install", route, id)).Result?.Installed == true && calls == 3, "mock single update via TLS");
    var batch = Enumerable.Range(0, 25).Select(n => new PatchId(Guid.NewGuid(), n + 1)).ToArray();
    Task<Reply> Batch(PatchId[] ids, bool restart = false) => Remote.Request("127.0.0.1", agent.Port, owner,
        expected, "install-batch", stop.Token, route, updates: ids, restart: restart);
    Check((await Batch([])).Error != null && (await Batch([id, id])).Error != null &&
        (await Batch([id, null!])).Error != null && (await Batch([new(Guid.Empty, 0)])).Error != null &&
        !new Request("search", route, Restart: true).ValidOperation && calls == 3, "reject malformed batches and standalone restart");
    Check((await Batch(batch, true)).Result is { Installed: true, RestartScheduled: true } && calls == 4,
        "mock batch and restart intent via TLS");
    var messages = new List<string>();
    Task<Reply> StreamBatch(int size, bool restart) => Remote.Request("127.0.0.1", agent.Port, owner,
        expected, "install-stream", stop.Token, route, updates: batch[..size], restart: restart, progress: messages.Add);
    Task<Reply> Finish(Guid ticket) => Remote.Request("127.0.0.1", agent.Port, owner, expected,
        "complete-install", stop.Token, ticket: ticket);
    var staged = await StreamBatch(2, true);
    Check(messages.SequenceEqual(["Install 1/2 40% KB123 Test | phase 20% | overall 60%", "Install 1/2 OK KB123 Test"]) &&
        staged.Result is { Installed: true, RestartScheduled: false, RestartTicket: not null } && scheduled == 0,
        "per-package live TLS progress before final response without scheduling restart");
    var ticket = staged.Result!.RestartTicket!.Value;
    var windowsLog = File.ReadAllText(Path.Combine(activityFolder.FullName, "rda.log"));
    Check(windowsLog.Contains("Starting install-stream") && windowsLog.Contains("40% KB123 Test") &&
        windowsLog.Contains("installed=True") && !windowsLog.Contains(ticket.ToString()), "Windows RDA logs progress without restart tickets");
    int callsBeforeLog = calls;
    Check(AgentLogView.Decode((await Send(owner, expected, AgentLog.Current)).Log!) == windowsLog.Replace("\r\n", "\n") &&
        (await Send(owner, expected, AgentLog.Previous)).Log is { Length: 0 } &&
        (await Operation(AgentLog.Current, route)).Error != null &&
        (await Send(owner, expected, "read-log/agent.json")).Error != null && calls == callsBeforeLog,
        "Windows RDA reads only its logs over pinned TLS without executing updates or consuming a restart ticket");
    Check(!(await Finish(Guid.NewGuid())).Scheduled && (await Finish(ticket)).Scheduled &&
        !(await Finish(ticket)).Scheduled && scheduled == 1, "only matching successful install can release one simulated restart");
    var next = await StreamBatch(2, true);
    Check((await StreamBatch(1, true)).Result?.RestartTicket == null &&
        !(await Finish(next.Result!.RestartTicket!.Value)).Scheduled &&
        (await StreamBatch(2, false)).Result?.RestartTicket == null && scheduled == 1,
        "partial install invalidates prior receipt and install-only yields none");
    Check(UpdateLog.Entry(row with { State = messages[0], Done = false }, focus).Contains("40% KB123 Test"),
        "log includes package, phase and percent");
    var boot = await Send(owner, expected, "boot");
    Check(boot.Boot?.Time == WindowsUpdate.BootTime() && boot.Boot.Agent != Guid.Empty, "verified Windows boot time via RDA");
    Check(status.Role == MachineRole.Local(), "RDA reports actual Windows role over mutual TLS");
    if (status.Role is { IsDc: false })
        Check((await Send(owner, expected, "dc-health")).Error != null, "non-DC health request cannot succeed");
    var dc = target with { DirectoryRole = MachineRole.FromAccount("example.test", 8192) };
    Check(UpdateLog.Entry(row with { Host = dc }, null).Contains("AD DC") &&
        Dashboard.HostDetails(dc, null).Contains("Active Directory"), "DC details and log");
    try { Remote.RequireRole(dc, new(false, "example.test", "Member")); throw new Exception("role mismatch accepted"); }
    catch (InvalidDataException) { Check(true, "DC role mismatch stops restarts"); }
    var now = DateTime.UtcNow;
    var partner = new DomainHealth.Link("DC=example", "dc02", 0, 0, now.AddMinutes(-1));
    bool Ready(DomainHealth.Link[] neighbors, int count = 2, bool alone = false) =>
        DomainHealth.Evaluate(neighbors, "DC=example", count, alone, now.AddMinutes(-5), now).Ready;
    Check(Ready([partner]) && !Ready([partner with { Success = now.AddHours(-1) }]) &&
        !Ready([partner with { Partition = "CN=Schema" }]) && !Ready([partner with { Result = 1722 }]) &&
        !Ready([partner, partner with { Failures = 1 }]) && !Ready([partner, partner with { Success = now.AddDays(-2) }]),
        "requires post-boot domain replication and healthy inbound links");
    Check(Ready([], 1, true) && !Ready([], 1) && !Ready([], 2, true), "only confirmed sole DC can have no peers");
    dc.Health = new(false, "OK (LDAP)", "OK (host)", "Waiting for inbound replication");
    var waiting = row with { Host = dc, State = "AD DC waiting. " + dc.Health.Details, Done = false };
    Check(Dashboard.HostStatus(dc, waiting).Text == "AD OK | DNS OK | Repl wait" &&
        Dashboard.HostDetails(dc, waiting).Split("Waiting for inbound replication").Length == 2 &&
        UpdateLog.Entry(waiting, focus).Contains("Replication: Waiting for inbound replication"),
        "compact health status and detailed log");
    var probes = new Queue<DcHealth>([new(false, "Starting", "Unknown", "Unknown"),
        new(false, "OK", "Waiting", "OK"), new(false, "OK", "OK", "Waiting"), new(true, "OK", "OK", "OK")]);
    var logs = new List<string>();
    await Remote.WaitForDirectory(_ => Task.FromResult(probes.Dequeue()), h => logs.Add(h.Details),
        TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(1), default);
    Check(probes.Count == 0 && logs.Count == 4 && logs.Last().Contains("Replication: OK"), "wait for AD, DNS and replication together");
    try
    {
        await Remote.WaitForDirectory(_ => Task.FromResult(new DcHealth(false, "OK", "OK", "offline")), _ => { },
            TimeSpan.FromMilliseconds(65), TimeSpan.FromMilliseconds(5), default);
        throw new Exception("failed replication accepted");
    }
    catch (TimeoutException ex) { Check(ex.Message.Contains("offline"), "DC timeout blocks the queue and reports the failed check"); }
    int attempts = 0;
    var before = new BootMarker("before", Guid.NewGuid());
    await Remote.WaitForRestart(before, _ => ++attempts switch
    {
        1 => Task.FromResult(before), 2 => throw new IOException(),
        3 => Task.FromResult(before with { Agent = Guid.NewGuid() }),
        4 => Task.FromResult(before with { Time = "after" }),
        _ => Task.FromResult(new BootMarker("after", Guid.NewGuid()))
    }, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1), default);
    Check(attempts == 5, "restart requires both new RDA instance and new Windows boot");
    try
    {
        await Remote.WaitForRestart(before, _ => Task.FromResult(before), TimeSpan.FromMilliseconds(60),
            TimeSpan.FromMilliseconds(5), default);
        throw new Exception("unchanged boot accepted");
    }
    catch (TimeoutException) { Check(true, "restart deadline"); }
    var order = new List<int>();
    int completed = await Dashboard.RunSequential(4, i => { order.Add(i); return Task.FromResult(i == 0); }, default);
    Check(completed == 2 && order.SequenceEqual([0, 1]), "halt restart batch at first failure");
    await QueueTests.Run(Check);
    await CycleTests.Run(Check);
    await HoldTests.Run(Check);
    await HistoryTests.Run(Check);
    var many = row with { Result = search.Result! with
    {
        Updates = batch.Take(3).Select(p => new Patch("Test", "KB", "-", false, p)).ToArray()
    }};
    view = new UpdateReview(many);
    view.Input(ConsoleKey.Spacebar, true);
    view.Input(ConsoleKey.DownArrow, true);
    view.Input(ConsoleKey.DownArrow, true);
    view.Input(ConsoleKey.Spacebar, true);
    var pair = new UpdateReview(many);
    pair.Input(ConsoleKey.Spacebar, true);
    pair.Input(ConsoleKey.Spacebar, true);
    Check(pair.SelectionForQueue(highlighted: true)!.Choices.Single().Ids.SequenceEqual(batch.Take(2)), "Space advances in update review");
    var insert = new UpdateReview(many);
    insert.Input(ConsoleKey.Insert, true);
    insert.Input(ConsoleKey.Spacebar, true);
    Check(insert.SelectionForQueue(highlighted: true)!.Choices.Single().Ids.SequenceEqual([batch[0]]),
        "Insert leaves packages and cursor untouched before Space marks an update");
    var bulkUpdates = new UpdateReview(many with { Result = many.Result with
    {
        Updates = many.Result.Updates.Select((p, i) => p with { Reoffered = i == 1 }).ToArray()
    }});
    bulkUpdates.Input(ConsoleKey.DownArrow, true);
    Check(bulkUpdates.Input(ConsoleKey.Add, false) == null &&
        bulkUpdates.SelectionForQueue(highlighted: true)!.Choices.Single().Ids.SequenceEqual([batch[0], batch[2]]),
        "keypad plus marks only unheld updates without starting work");
    bulkUpdates.Input(ConsoleKey.Multiply, true);
    Check(!bulkUpdates.CanQueue,
        "keypad invert leaves the held update unmarked and keeps the cursor on it");
    bulkUpdates.Input(ConsoleKey.Home, true);
    bulkUpdates.Input(ConsoleKey.Enter, true);
    bulkUpdates.Input(ConsoleKey.Multiply, true);
    Check(bulkUpdates.SelectionForQueue(highlighted: true)!.Choices.Single().Ids.SequenceEqual([batch[2]]),
        "keypad invert selects the remaining eligible revisions");
    bulkUpdates.Input(ConsoleKey.Subtract, true);
    Check(bulkUpdates.SelectionForQueue(highlighted: true)!.Choices.Single().Ids.SequenceEqual([batch[0]]),
        "keypad minus restores highlighted update fallback");
    ConsoleKey ReviewSymbol(char symbol, ConsoleKey key, bool shift = false) =>
        SelectionKeys.Resolve(new(symbol, key, shift, false, false)) ?? throw new Exception("Missing selection key");
    Check(bulkUpdates.Input(ReviewSymbol('+', ConsoleKey.OemPlus, true), true, shift: true) == null &&
        bulkUpdates.SelectionForQueue(highlighted: true)!.Choices.Single().Ids.SequenceEqual([batch[0], batch[2]]),
        "main plus marks every eligible update and skips held revisions");
    bulkUpdates.Input(ConsoleKey.Enter, true);
    Check(bulkUpdates.Input(ReviewSymbol('*', ConsoleKey.D8, true), true, shift: true) == null &&
        bulkUpdates.SelectionForQueue(highlighted: true)!.Choices.Single().Ids.SequenceEqual([batch[0]]) && bulkUpdates.HasMarks,
        "main asterisk inverts eligible revisions without moving the cursor");
    Check(bulkUpdates.Input(ReviewSymbol('-', ConsoleKey.OemMinus), true) == null && !bulkUpdates.HasMarks,
        "main minus clears all update marks without starting an install");
    var subset = view.SelectionForQueue(highlighted: true)!;
    Check(subset.Choices.Single().Ids.SequenceEqual([batch[0], batch[2]]) && !subset.Restart, "Space marks noncontiguous updates");
    subset.Input(ConsoleKey.Escape);
    var restartPlan = view.SelectionForQueue(restart: true, highlighted: true)!;
    Check(restartPlan.Choices.Single().Ids.Length == 2 && restartPlan.Restart && restartPlan.Input(ConsoleKey.Y),
        "cancel preserves marks and Shift+F5 confirms restart");
    Check(view.Input(ConsoleKey.U, true) == null && view.Input(ConsoleKey.R, true) == null,
        "retired install shortcuts do not start an update");
    var local = new Target("local", "local", true, []);
    var inventoryTree = new ReviewSelection([local, target, target with { Name = "unscanned" },
        target with { Name = "reboot" }]);
    inventoryTree.Update(many);
    inventoryTree.Update(many with { Host = local });
    inventoryTree.Update(many with { Host = target with { Name = "reboot" }, Result = many.Result with { RebootRequired = true } });
    Check(InstallPlan.MarkedHosts(inventoryTree, false).Choices.Count == 0, "tree install never defaults to all hosts");
    for (int i = 0; i < inventoryTree.Entries.Count; i++)
        if (!inventoryTree.Entries[i].IsGroup && inventoryTree.MarkedIn(inventoryTree.Entries[i]) == 0)
            inventoryTree.Toggle(i);
    var all = InstallPlan.MarkedHosts(inventoryTree, true);
    Check(all.Excluded == 2 && all.Choices.Count == 2 && all.Choices.All(c => c.Ids.Length == 3 && c.Restart)
        && all.Choices.Last().Row.Host.Local, "marked hosts only, all updates, skip unsafe hosts, controller last");
}
finally { stop.Cancel(); await listening; activityFolder.Delete(true); }
