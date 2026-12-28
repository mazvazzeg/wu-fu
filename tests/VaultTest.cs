using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using WuFu.Native;

// Explicit opt-in only. Exercise the real writer and PowerShell reader with disposable test data.
internal static class VaultTest
{
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    // Interactive only. Use dummy data with a synthetic directory and a temporary vault reference.
    public static async Task Prompt()
    {
        string reference = "test-" + Guid.NewGuid().ToString("N");
        if (WindowsCredential.Exists(reference)) throw new Exception("Test reference already exists.");
        string path = Path.GetTempFileName();
        int reads = 0;
        try
        {
            File.WriteAllText(path, $"[global]\nmodule=ad\n[domain:example.test]\ncredential={reference}");
            for (int i = 0; i < 2; i++)
            {
                var options = await Options.LoadAsync(["--review", "--config", path], default,
                    _ => new AdModule(domain =>
                    {
                        var saved = WindowsCredential.Read(domain.Credential!);
                        if (saved.Domain != "LAB" || saved.UserName != "sample" || saved.Password != "example")
                            throw new Exception("Unexpected test credential.");
                        reads++;
                        return [new DomainComputer(Guid.NewGuid(), "pc", "pc.example.test", false)];
                    }, CredentialPrompt.EnsureAsync));
                if (options.Targets.Single().Credential != reference) throw new Exception("Wrong credential.");
            }
        }
        finally
        {
            File.Delete(path);
            if (WindowsCredential.Exists(reference) && !CredDeleteW("wu-fu/" + reference, 1, 0))
                throw new Exception("Temporary credential cleanup failed.");
        }
        if (reads != 2 || WindowsCredential.Exists(reference)) throw new Exception("Prompt test failed.");
        Console.WriteLine("PASS  prompt, save, simulated AD lookup, reuse and cleanup");
    }

    public static async Task Run()
    {
        Catalog();
        PrivateKeyRoundTrip();
        var host = new Target("sample", "host.example.test", false, [], "test-" + Guid.NewGuid().ToString("N"));
        var script = string.Join("\n", File.ReadAllLines(@"wu-fu.Native\Modules\Ad\Bootstrap.ps1").Select(line => line.Trim()));
        // Run only the credential and transport setup, stopping before any network operation.
        int begin = script.IndexOf("$connection = ", StringComparison.Ordinal);
        int end = script.IndexOf("$session = New-PSSession", StringComparison.Ordinal);
        var check = "$ErrorActionPreference = 'Stop'\n" + script[begin..end] + """

            if ($connection.Credential.UserName -ne 'example\test') { throw 'Wrong username' }
            if ($connection.Credential.GetNetworkCredential().Password -cne 'dummy-µ-42') { throw 'Wrong test value' }
            if ($connection.Authentication -ne 'Kerberos' -or $connection.UseSSL) { throw 'Expected Kerberos' }
            """;
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(check)) }
        };
        start.Environment["WF_HOST"] = host.Address;
        start.Environment["WF_CREDREF"] = host.Credential;
        using var sample = new SecureString();
        foreach (var ch in "dummy-µ-42") sample.AppendChar(ch);
        if (WindowsCredential.Exists(host.Credential!)) throw new Exception("Test reference already exists.");
        WindowsCredential.Save(host, @"example\test", sample);
        try
        {
            if (!WindowsCredential.Exists(host.Credential!)) throw new Exception("Saved reference not detected.");
            var account = WindowsCredential.Read(host.Credential!);
            if (account.Domain != "example" || account.UserName != "test" || account.Password != "dummy-µ-42")
                throw new Exception("Directory credential round trip failed.");
            using var child = Process.Start(start)!;
            await child.WaitForExitAsync();
            if (child.ExitCode != 0) throw new Exception("Vault round trip failed.");
        }
        finally
        {
            if (!CredDeleteW(host.CredentialTarget!, 1, 0))
                throw new Exception($"Could not remove temporary credential {host.CredentialTarget}.");
        }
        Console.WriteLine("PASS  Windows Generic Credential round trip and cleanup");
    }

    internal static void KeyFormats(Action<bool, string> check)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportPkcs8PrivateKeyPem();
        SshPrivateKey.Validate(Encoding.ASCII.GetBytes(pem));
        SshPrivateKey.Validate(Encoding.ASCII.GetBytes(key.ExportECPrivateKeyPem()));
        SshPrivateKey.Validate(Encoding.ASCII.GetBytes(key.ExportEncryptedPkcs8PrivateKeyPem("example",
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000))));
        check(true, "EC, PKCS8 and encrypted PKCS8 private key containers");
        foreach (var invalid in new[] { "", PublicSample, key.ExportSubjectPublicKeyInfoPem(), pem + "\n" + pem,
            "-----BEGIN OPENSSH PRIVATE KEY-----\nAQID\n-----END OPENSSH PRIVATE KEY-----",
            "-----BEGIN PRIVATE KEY-----\nAQID\n-----END PRIVATE KEY-----", pem[..^12], pem.PadRight(2561) })
        {
            try { SshPrivateKey.Validate(Encoding.ASCII.GetBytes(invalid)); throw new Exception("Invalid key accepted"); }
            catch (InvalidDataException) { check(true, "reject non-key, malformed, multiple or oversized private key input"); }
        }
    }

    private static void PrivateKeyRoundTrip()
    {
        string name = "test-" + Guid.NewGuid().ToString("N");
        if (WindowsCredential.Find(name) != null) throw new Exception("Test name exists.");
        var folder = Directory.CreateTempSubdirectory("wu-fu-private-");
        string path = Path.Combine(folder.FullName, "fixture");
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            byte[] expected = Encoding.ASCII.GetBytes(key.ExportECPrivateKeyPem().PadRight(2560));
            File.WriteAllBytes(path, expected);
            WindowsCredential.ImportPrivateKey(name, "fixture", path, null);
            var item = WindowsCredential.List().Single(e => e.Name == name);
            if (item.Kind != CredentialKind.SshPrivateKey || item.User != "fixture" ||
                !WindowsCredential.MatchesTestKey(item, expected)) throw new Exception("Private key bytes changed.");
            try { WindowsCredential.Read(name); throw new Exception("Private key read as Windows password"); }
            catch (InvalidOperationException) { }
            try { WindowsCredential.ReadSmtp(name); throw new Exception("Private key read as SMTP password"); }
            catch (InvalidOperationException) { }
            foreach (var bad in new[] { expected.Append((byte)10).ToArray(), Encoding.ASCII.GetBytes(PublicSample) })
            {
                File.WriteAllBytes(path, bad);
                try { WindowsCredential.ImportPrivateKey(name, "other", path, item); throw new Exception("Invalid replacement"); }
                catch (InvalidDataException) { }
                if (WindowsCredential.Find(name) != item || !WindowsCredential.MatchesTestKey(item, expected))
                    throw new Exception("Bad import overwrote existing credential.");
            }
            File.Delete(path);
            var generator = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");
            if (File.Exists(generator))
            {
                foreach (string passphrase in new[] { "", "test-only" })
                {
                    using var child = Process.Start(new ProcessStartInfo(generator)
                    {
                        UseShellExecute = false, CreateNoWindow = true,
                        ArgumentList = { "-q", "-t", "ed25519", "-N", passphrase, "-f", path }
                    })!;
                    child.WaitForExit();
                    if (child.ExitCode != 0) throw new Exception("Could not generate test identity.");
                    WindowsCredential.ImportPrivateKey(name, "replacement", path, item);
                    item = WindowsCredential.Find(name)!;
                    if (item.User != "replacement" || !WindowsCredential.MatchesTestKey(item, File.ReadAllBytes(path)))
                        throw new Exception("OpenSSH import changed the key.");
                    File.Delete(path);
                    File.Delete(path + ".pub");
                }
                Console.WriteLine("PASS  OpenSSH Ed25519 plain and passphrase-protected byte round trips");
            }
            WindowsCredential.Delete(item);
            if (WindowsCredential.Find(name) != null) throw new Exception("Private key deletion failed.");
        }
        finally
        {
            if (WindowsCredential.Find(name) is { } leftover) WindowsCredential.Delete(leftover);
            folder.Delete(true);
        }
        Console.WriteLine("PASS  2560-byte private key storage, invalid replacement protection and cleanup");
    }

    private static void Catalog()
    {
        string prefix = "test-" + Guid.NewGuid().ToString("N");
        using var sample = new SecureString();
        foreach (char c in "dummy-test-value") sample.AppendChar(c);
        foreach (var kind in Enum.GetValues<CredentialKind>())
        {
            if (kind == CredentialKind.SshPrivateKey) continue;
            string name = prefix + "-" + kind;
            if (WindowsCredential.Find(name) != null) throw new Exception("Test name exists.");
            WindowsCredential.Write(name, kind, "fixture", sample, null);
            try
            {
                var saved = WindowsCredential.List().Single(e => e.Name == name);
                if (saved.Kind != kind || saved.User != "fixture" || saved != WindowsCredential.Find(name))
                    throw new Exception("Catalog entry did not match.");
                if (kind != CredentialKind.Windows)
                {
                    try { WindowsCredential.Read(name); throw new Exception("Wrong category used as Windows password"); }
                    catch (InvalidOperationException) { }
                    try { WindowsCredential.Save("wu-fu/" + name, "other", sample); throw new Exception("Other entry overwritten"); }
                    catch (InvalidOperationException) { }
                }
                if (kind != CredentialKind.Smtp)
                {
                    try { WindowsCredential.ReadSmtp(name); throw new Exception("Wrong category used as SMTP"); }
                    catch (InvalidOperationException) { }
                    try { WindowsCredential.Exists(name, CredentialKind.Smtp); throw new Exception("Unexpected SMTP match"); }
                    catch (InvalidOperationException) { }
                }
                string replacement = kind == CredentialKind.Smtp ? @"literal\mailer" : "replacement";
                WindowsCredential.Write(name, kind, replacement, sample, saved);
                if (kind == CredentialKind.Smtp)
                {
                    var account = WindowsCredential.ReadSmtp(name);
                    if (account.Domain != "" || account.UserName != replacement || account.Password != "dummy-test-value")
                        throw new Exception("SMTP login was parsed as a domain login.");
                }
                try { WindowsCredential.Delete(saved); throw new Exception("Stale delete succeeded"); }
                catch (IOException) { }
                var current = WindowsCredential.Find(name)!;
                if (current.User != replacement) throw new Exception("Edit failed.");
                WindowsCredential.Delete(current);
                if (WindowsCredential.Find(name) != null) throw new Exception("Deletion failed.");
            }
            finally
            {
                if (WindowsCredential.Find(name) is { } leftover) WindowsCredential.Delete(leftover);
            }
        }
        Console.WriteLine("PASS  Windows, SMTP and SSH password isolation, edit, deletion and cleanup");
    }

    // Synthetic public-format data, never used for authentication.
    internal static string PublicSample => "ssh-ed25519 " +
        Convert.ToBase64String([0, 0, 0, 11, .. "ssh-ed25519"u8, 0, 0, 0, 32, .. new byte[32]]) + " fixture";
}

namespace WuFu.Native
{
    internal static partial class WindowsCredential
    {
        // Test assembly only. Compare the disposable fixture without returning vault data.
        internal static bool MatchesTestKey(CredentialInfo item, byte[] expected)
        {
            if (item.Kind != CredentialKind.SshPrivateKey || !item.Name.StartsWith("test-", StringComparison.Ordinal) ||
                !CredReadW(item.Target, 1, 0, out var pointer)) return false;
            try
            {
                var entry = Marshal.PtrToStructure<Entry>(pointer);
                return entry.BlobSize == expected.Length &&
                    expected.Select((b, i) => Marshal.ReadByte(entry.Blob, i) == b).All(equal => equal);
            }
            finally { CredFree(pointer); }
        }
    }
}
