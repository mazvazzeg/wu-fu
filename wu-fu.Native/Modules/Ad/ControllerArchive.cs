using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace WuFu.Native;

// The portable file is independent of the source Windows profile. The PFX
// password is random and travels only inside the authenticated envelope.
internal sealed class ControllerArchive : IDisposable
{
    private sealed record Payload(DateTimeOffset Created, byte[] Certificate, AgentPin[] Pairings,
        byte[] Pfx, byte[] Secret, ControllerRotation.Journal? Rotation, byte[]? OtherPfx, LinuxPairing.Entry[]? Linux = null);

    private static ReadOnlySpan<byte> Magic => "WUFU-CTRL-1"u8;
    private const int SaltSize = 16, NonceSize = 12, TagSize = 16, Iterations = 600_000;
    private const int MaxBytes = 16 * 1024 * 1024;
    private readonly Payload data;
    internal string Fingerprint { get; }
    internal DateTimeOffset Created => data.Created;
    private LinuxPairing.Entry[] Linux => data.Linux ?? [];
    internal int Count => data.Pairings.Length + Linux.Length;
    internal ControllerRotation.Journal? Rotation => data.Rotation;
    private string? OtherPin => Rotation == null ? null : Rotation.Next == Fingerprint ? Rotation.Previous : Rotation.Next;
    internal DateTime Expires { get; }

    private static void ValidateKey(X509Certificate2 certificate, string fingerprint)
    {
        if (!Protocol.Matches(certificate, fingerprint, Protocol.Client) ||
            certificate.Subject != "CN=wu-fu controller" || !certificate.HasPrivateKey)
            throw new InvalidDataException("A valid WU-FU controller certificate and matching private key are required.");
        using var key = certificate.GetRSAPrivateKey();
        using var pub = certificate.GetRSAPublicKey();
        var challenge = RandomNumberGenerator.GetBytes(32);
        if (key == null || pub == null || key.KeySize < 3072 ||
            !pub.VerifyData(challenge, key.SignData(challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new CryptographicException("The private key does not match the controller certificate.");
    }

    private ControllerArchive(Payload payload)
    {
        data = payload;
        if (payload.Certificate is not { Length: > 0 and <= 65536 } || payload.Pairings == null ||
            payload.Created == default || payload.Secret?.Length != 32 || payload.Pfx is not { Length: > 0 and <= 131072 } ||
            X509Certificate2.GetCertContentType(payload.Certificate) != X509ContentType.Cert)
            throw new InvalidDataException("Invalid controller backup.");
        using var cert = X509CertificateLoader.LoadCertificate(payload.Certificate);
        Fingerprint = Protocol.Pin(cert);
        Expires = cert.NotAfter;
        if (!Protocol.Matches(cert, Fingerprint, Protocol.Client) || cert.Subject != "CN=wu-fu controller")
            throw new InvalidDataException("The controller certificate is expired, not yet valid or has the wrong role.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pin in data.Pairings)
        {
            if (pin?.Host == null || !AdModule.IsName(pin.Host) || !names.Add(pin.Host) || !Protocol.IsPin(pin.Fingerprint) ||
                pin.Pending != null && (!Protocol.IsPin(pin.Pending) || pin.Pending == pin.Fingerprint))
                throw new InvalidDataException("An agent pairing is invalid, unreadable or duplicated. Inspect controller options.");
        }
        foreach (var item in Linux)
        {
            if (item?.Endpoint == null || !LinuxPairing.ValidEndpoint(item.Endpoint) || !names.Add(item.Endpoint) || item.Pair == null)
                throw new InvalidDataException("Invalid or duplicate Linux pairing.");
            item.Pair.Validate();
        }
        // Validate in memory before writing a backup or offering to import it.
        using var test = Import(X509KeyStorageFlags.EphemeralKeySet);
        ValidateKey(test, Fingerprint);
        if (Rotation != null)
        {
            ControllerRotation.Validate(Rotation);
            if (Fingerprint != Rotation.Previous && Fingerprint != Rotation.Next ||
                data.OtherPfx is not { Length: > 0 and <= 131072 } ||
                Rotation.Targets.Any(t => t.Linux ? !Linux.Any(p => p.Endpoint == t.Host && p.Pair.Agent == t.Agent) : !data.Pairings.Any(p =>
                    p.Host.Equals(t.Host, StringComparison.OrdinalIgnoreCase) && p.Fingerprint == t.Agent)))
                throw new InvalidDataException("Rotation does not match the saved controller and pairings.");
            using var other = Import(X509KeyStorageFlags.EphemeralKeySet, data.OtherPfx);
            ValidateKey(other, OtherPin!);
        }
        else if (data.OtherPfx != null) throw new InvalidDataException("Unexpected secondary controller key.");
    }

    private X509Certificate2 Import(X509KeyStorageFlags flags, byte[]? pfx = null)
    {
        var certificates = X509CertificateLoader.LoadPkcs12Collection(
            pfx ?? data.Pfx, Convert.ToHexString(data.Secret), flags);
        if (certificates.Count == 1) return certificates[0];
        foreach (var cert in certificates) cert.Dispose();
        throw new InvalidDataException("Expected one controller identity.");
    }

    internal static ControllerArchive Capture(X509Certificate2 cert, AgentPin[] pins, ControllerRotation.Journal? rotation = null,
        LinuxPairing.Entry[]? linux = null)
    {
        ValidateKey(cert, Protocol.Pin(cert));
        var secret = RandomNumberGenerator.GetBytes(32);
        byte[]? pfx = null, other = null;
        try
        {
            pfx = cert.Export(X509ContentType.Pfx, Convert.ToHexString(secret));
            if (rotation != null)
            {
                using var second = Identity.Open(rotation.Next == Protocol.Pin(cert) ? rotation.Previous : rotation.Next);
                other = second.Export(X509ContentType.Pfx, Convert.ToHexString(secret));
            }
            return new(new(DateTimeOffset.UtcNow, cert.RawData, pins.ToArray(), pfx, secret, rotation, other, linux?.ToArray()));
        }
        catch
        {
            Clear(pfx, secret, other);
            throw;
        }
    }

    private static string FilePath(string path)
    {
        if (!path.EndsWith(".wufubak", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a separate file ending in .wufubak.");
        return Path.GetFullPath(path);
    }

    private static void Crypt(bool encrypt, ReadOnlySpan<char> password, Span<byte> file, Span<byte> plain)
    {
        var salt = file.Slice(Magic.Length, SaltSize);
        var nonce = file.Slice(Magic.Length + SaltSize, NonceSize);
        var tag = file.Slice(Magic.Length + SaltSize + NonceSize, TagSize);
        var cipher = file[^plain.Length..];
        Span<byte> key = stackalloc byte[32];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(password, salt, key, Iterations, HashAlgorithmName.SHA256);
            using var aes = new AesGcm(key, TagSize);
            if (encrypt) aes.Encrypt(nonce, plain, cipher, tag, Magic);
            else aes.Decrypt(nonce, cipher, tag, plain, Magic);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal void Write(string path, ReadOnlySpan<char> password)
    {
        path = FilePath(path);
        if (password.Length < 12 || password.Trim().IsEmpty)
            throw new ArgumentException("Use a strong passphrase of at least 12 characters.");
        var plain = JsonSerializer.SerializeToUtf8Bytes(data);
        try
        {
            int length = Magic.Length + SaltSize + NonceSize + TagSize + plain.Length;
            if (length > MaxBytes) throw new InvalidDataException("Backup exceeds 16 MiB.");
            var file = new byte[length];
            Magic.CopyTo(file);
            RandomNumberGenerator.Fill(file.AsSpan(Magic.Length, SaltSize + NonceSize));
            Crypt(true, password, file, plain);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(file);
                    stream.Flush(true);
                }
                File.Move(temp, path, overwrite: false);
            }
            finally { File.Delete(temp); }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static ControllerArchive Read(string path, ReadOnlySpan<char> password)
    {
        using var stream = File.OpenRead(FilePath(path));
        int header = Magic.Length + SaltSize + NonceSize + TagSize;
        if (stream.Length <= header || stream.Length > MaxBytes) throw new InvalidDataException("Invalid backup size.");
        var file = new byte[(int)stream.Length];
        stream.ReadExactly(file);
        if (!file.AsSpan().StartsWith(Magic)) throw new InvalidDataException("Unknown controller backup format.");
        var plain = new byte[file.Length - header];
        try
        {
            Crypt(false, password, file, plain);
            var payload = JsonSerializer.Deserialize<Payload>(plain) ?? throw new InvalidDataException("Empty controller backup.");
            try { return new(payload); }
            catch { Clear(payload.Pfx, payload.Secret, payload.OtherPfx); throw; }
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new InvalidDataException("Incorrect passphrase or damaged controller backup.");
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static void Clear(byte[]? pfx, byte[]? secret, byte[]? other)
    {
        if (other != null) CryptographicOperations.ZeroMemory(other);
        if (pfx != null) CryptographicOperations.ZeroMemory(pfx);
        if (secret != null) CryptographicOperations.ZeroMemory(secret);
    }

    public void Dispose() => Clear(data.Pfx, data.Secret, data.OtherPfx);

    internal int Restore(string root)
    {
        string path = Path.Combine(root, "controller.sha256");
        bool configured = File.Exists(path);
        string journal = ControllerRotation.PathFor(root);
        if (File.Exists(journal) || Rotation != null && configured)
            throw new InvalidOperationException("Restore a rotation backup into an empty controller profile.");
        if (configured && !File.ReadAllText(path).Trim().Equals(Fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A different controller is configured. Restore into an empty Windows profile.");
        var pins = new AgentPinStore(root);
        var existing = pins.List().ToDictionary(p => p.Host, StringComparer.OrdinalIgnoreCase);
        if (!configured && existing.Keys.Except(data.Pairings.Select(p => p.Host), StringComparer.OrdinalIgnoreCase).Any())
            throw new InvalidOperationException("Unassigned fingerprints already exist in this profile. Inspect controller options.");
        foreach (var item in data.Pairings)
            if (existing.TryGetValue(item.Host, out var saved) &&
                (!string.Equals(saved.Fingerprint, item.Fingerprint, StringComparison.OrdinalIgnoreCase) || saved.Pending != item.Pending))
                throw new InvalidOperationException($"Conflicting fingerprint for {item.Host}. Nothing restored.");

        var linux = LinuxPairing.List(root).ToDictionary(e => e.Endpoint, e => e.Pair);
        var ssh = LinuxPairing.Pins(root);
        if (!configured && linux.Keys.Except(Linux.Select(e => e.Endpoint)).Any())
            throw new InvalidOperationException("Unassigned Linux pairings already exist in this profile.");
        foreach (var item in Linux)
            if (linux.TryGetValue(item.Endpoint, out var savedLinux) && savedLinux != item.Pair ||
                item.Pair.HostKey != null && ssh.Read(item.Endpoint) is { } known && known != item.Pair.HostKey)
                throw new InvalidOperationException($"Conflicting Linux or SSH fingerprint for {item.Endpoint}. Nothing restored.");

        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        var added = new List<string>();
        var imports = new List<X509Certificate2>();
        void RestoreKey(string fingerprint, byte[] pfx)
        {
            using var known = store.Certificates.FirstOrDefault(c => Protocol.Pin(c) == fingerprint);
            if (known != null) { ValidateKey(known, fingerprint); return; }
            var imported = Import(X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable, pfx);
            imports.Add(imported);
            ValidateKey(imported, fingerprint);
            store.Add(imported);
            using var check = Protocol.Find(StoreLocation.CurrentUser, fingerprint)
                ?? throw new CryptographicException("Could not save controller identity.");
            ValidateKey(check, fingerprint);
        }
        try
        {
            RestoreKey(Fingerprint, data.Pfx);
            if (OtherPin != null) RestoreKey(OtherPin, data.OtherPfx!);
            foreach (var pin in data.Pairings)
            {
                if (existing.ContainsKey(pin.Host)) continue;
                string file = pins.PathFor(pin.Host);
                pins.Write(pin, overwrite: false);
                added.Add(file);
            }
            foreach (var item in Linux)
            {
                if (linux.ContainsKey(item.Endpoint)) continue;
                if (item.Pair.HostKey is { } key && ssh.Read(item.Endpoint) == null)
                {
                    ssh.Trust(item.Endpoint, key);
                    added.Add(ssh.FileFor(item.Endpoint));
                }
                item.Pair.Save(root, item.Endpoint, overwrite: false);
                added.Add(LinuxPairing.PathFor(root, item.Endpoint));
            }
            if (Rotation != null)
            {
                ControllerRotation.Save(journal, Rotation);
                added.Add(journal);
            }
            if (!configured) Identity.Save(path, Fingerprint, overwrite: false);
            return data.Pairings.Count(pin => !existing.ContainsKey(pin.Host)) + Linux.Count(e => !linux.ContainsKey(e.Endpoint));
        }
        catch
        {
            foreach (string file in added) File.Delete(file);
            foreach (var imported in imports)
            {
                store.Remove(imported);
                DeleteImportedKey(imported);
            }
            throw;
        }
        finally { foreach (var imported in imports) imported.Dispose(); }
    }

    internal static void DeleteImportedKey(X509Certificate2 cert)
    {
        using var rsa = cert.GetRSAPrivateKey();
        if (rsa is RSACng cng && !cng.Key.IsEphemeral) cng.Key.Delete();
        if (rsa is RSACryptoServiceProvider csp) csp.PersistKeyInCsp = false;
    }
}
