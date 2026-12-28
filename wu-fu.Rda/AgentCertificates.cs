using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace WuFu.Rda;

// The service creates its key in the machine store. Tests use an isolated
// user key and exercise the same Windows store and TLS paths.
internal sealed class AgentCertificates(StoreLocation location)
{
    internal X509Certificate2 Create(int months)
    {
        CertificateLifetime.Validate(months);
        using var key = CngKey.Create(CngAlgorithm.Rsa, "wu-fu-rda-" + Guid.NewGuid().ToString("N"),
            new CngKeyCreationParameters
            {
                Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
                KeyCreationOptions = location == StoreLocation.LocalMachine ? CngKeyCreationOptions.MachineKey : CngKeyCreationOptions.None,
                ExportPolicy = CngExportPolicies.None,
                Parameters = { new CngProperty("Length", BitConverter.GetBytes(3072), CngPropertyOptions.None) }
            });
        try
        {
            using var rsa = new RSACng(key);
            var request = new CertificateRequest($"CN={Environment.MachineName}", rsa,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(Protocol.Server) }, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(Environment.MachineName);
            request.CertificateExtensions.Add(names.Build());
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMonths(months));
            cert.FriendlyName = "wu-fu RDA";
            using var store = new X509Store(StoreName.My, location);
            store.Open(OpenFlags.ReadWrite);
            store.Add(cert);
            try
            {
                var saved = Protocol.Find(location, Protocol.Pin(cert));
                if (saved == null) throw new CryptographicException("Cannot reopen new RDA certificate.");
                return saved;
            }
            catch { store.Remove(cert); throw; }
        }
        catch { key.Delete(); throw; }
    }

    internal void Retire(X509Certificate2 certificate)
    {
        using var store = new X509Store(StoreName.My, location);
        store.Open(OpenFlags.ReadWrite);
        using var saved = store.Certificates.FirstOrDefault(c => Protocol.Pin(c) == Protocol.Pin(certificate));
        if (saved == null || saved.FriendlyName != "wu-fu RDA") return;
        using var rsa = saved.GetRSAPrivateKey();
        store.Remove(saved);
        if (rsa is RSACng cng && !cng.Key.IsEphemeral) cng.Key.Delete();
    }
}
