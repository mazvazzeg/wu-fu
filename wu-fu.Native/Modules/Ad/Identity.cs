using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace WuFu.Native;

internal static class Identity
{
    internal static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wu-fu");
    private static readonly object Gate = new();
    internal static readonly AgentPinStore Pins = new(Root);
    public static string ControllerPin
    {
        get
        {
            string path = Path.Combine(Root, "controller.sha256");
            return File.Exists(path) ? File.ReadAllText(path).Trim() : "not enrolled";
        }
    }
    public static string? Known(string host) => Pins.Known(host);

    internal static void Save(string path, string value, bool overwrite = true)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(value));
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite);
        }
        finally { File.Delete(temp); }
    }
    // Manual pairing may confirm an existing pin but must never rotate it, even
    // if another process finishes pairing during our network round trip.
    public static void RememberManual(string host, string pin)
    {
        if (!Protocol.IsPin(pin)) throw new InvalidDataException("Invalid RDA fingerprint.");
        lock (Gate)
        {
            using var exclusive = LockProfile();
            if (string.Equals(Known(host), pin, StringComparison.OrdinalIgnoreCase)) return;
            Save(Pins.PathFor(host), pin, overwrite: false);
        }
    }
    public static void Remember(string host, string pin)
    {
        if (!Protocol.IsPin(pin)) throw new InvalidDataException("Invalid enrollment response.");
        lock (Gate)
        {
            using var exclusive = LockProfile();
            Save(Pins.PathFor(host), pin);
            // A verified repair or explicit reset paired this host with the current key.
            ControllerRotation.Forget(Root, host);
        }
    }

    public static void Forget(string host, string expected) => Forget([new(host, expected)]);

    internal static void Forget(IReadOnlyList<AgentPin> pins, Action<string>? removed = null)
    {
        lock (Gate)
        {
            using var exclusive = LockProfile();
            var linux = pins.Where(pin => LinuxPairing.ValidEndpoint(pin.Host)).ToArray();
            foreach (var item in linux)
            {
                var current = LinuxPairing.Read(Root, item.Host);
                if (current == null || current.Agent != item.Fingerprint || current.Pending != item.Pending)
                    throw new InvalidOperationException("Linux pairing changed. Review it again.");
            }
            Pins.Forget(pins.Except(linux).ToArray(), name =>
            {
                ControllerRotation.Forget(Root, name);
                removed?.Invoke(name);
            });
            foreach (var item in linux)
            {
                ControllerRotation.Forget(Root, item.Host);
                File.Delete(LinuxPairing.PathFor(Root, item.Host));
                removed?.Invoke(item.Host);
            }
        }
    }

    internal static bool RotationPending => File.Exists(ControllerRotation.PathFor(Root));

    private static void CheckRotation()
    {
        if (ControllerRotation.Pending(Root) is { } journal && (journal.Strict || ControllerPin != journal.Next))
            throw new InvalidOperationException("Resume certificate rotation in Controller options with C first.");
    }

    internal static void WithProfile(string root, Action action, bool rotating = true)
    {
        lock (Gate)
        {
            using var exclusive = LockProfile(rotating, root);
            action();
        }
    }

    internal static FileStream LockProfile(bool rotating = false, string? root = null)
    {
        root ??= Root;
        Directory.CreateDirectory(root);
        var file = File.Open(Path.Combine(root, "identity.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (!rotating) CheckRotation();
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static ControllerArchive Backup()
    {
        lock (Gate)
        {
            using var exclusive = LockProfile(rotating: true);
            using var cert = Open(ControllerPin);
            return ControllerArchive.Capture(cert, Pins.List(), ControllerRotation.Pending(Root), LinuxPairing.List(Root));
        }
    }

    internal static int Restore(ControllerArchive backup)
    {
        lock (Gate)
        {
            using var exclusive = LockProfile();
            return backup.Restore(Root);
        }
    }

    public static X509Certificate2 Controller(bool enroll, int months = CertificateLifetime.Default)
    {
        lock (Gate)
        {
            if (!enroll)
            {
                CheckRotation();
                string saved = ControllerPin;
                if (!Protocol.IsPin(saved)) throw new InvalidOperationException("Controller not enrolled. Use --init-controller.");
                return Open(saved);
            }
            string path = Path.Combine(Root, "controller.sha256");
            using var exclusive = LockProfile();
            if (File.Exists(path)) return Open(File.ReadAllText(path).Trim());
            if (Pins.List().Length != 0 || LinuxPairing.List(Root).Length != 0)
                throw new InvalidOperationException("This profile already contains agent pins. Restore the controller before creating a new identity.");
            var stored = CreateStored(months);
            Save(path, Protocol.Pin(stored));
            return stored;
        }
    }

    internal static X509Certificate2 CreateStored(int months = CertificateLifetime.Default)
    {
        using var created = CreateCertificate(months: months);
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(created);
        return Open(Protocol.Pin(created));
    }

    internal static X509Certificate2 CreateCertificate(DateTimeOffset? issued = null, int months = CertificateLifetime.Default)
    {
        CertificateLifetime.Validate(months);
        using var key = CngKey.Create(CngAlgorithm.Rsa, "wu-fu-" + Guid.NewGuid().ToString("N"),
            new CngKeyCreationParameters
            {
                Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
                ExportPolicy = CngExportPolicies.AllowExport,
                Parameters = { new CngProperty("Length", BitConverter.GetBytes(3072), CngPropertyOptions.None) }
            });
        using var rsa = new RSACng(key);
        var request = new CertificateRequest("CN=wu-fu controller", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(Protocol.Client) }, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var start = issued ?? DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(start.AddMinutes(-5), start.AddMonths(months));
    }

    internal static X509Certificate2 Open(string pin)
    {
        var cert = Protocol.Find(StoreLocation.CurrentUser, pin);
        if (!Protocol.Matches(cert, pin, Protocol.Client))
            throw new InvalidDataException("Controller key missing or expired. Restore identity or re-enroll under a new profile.");
        return cert!;
    }
}
