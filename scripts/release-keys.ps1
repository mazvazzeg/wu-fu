#requires -Version 7.5
using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates

# The certificate is a container for the release key in CurrentUser\My.
# RDA trust is always anchored in the embedded public keys, never certificate names.
function Get-WuFuReleaseCertificate {
    param([Parameter(Mandatory)][string]$Name)
    $found = @(Get-ChildItem -LiteralPath Cert:\CurrentUser\My |
        Where-Object { $_.Subject -eq "CN=$Name" })
    if ($found.Count -gt 1) { throw "Ambiguous release certificate: $Name" }
    if ($found.Count -eq 1) { return $found[0] }
}

function Get-WuFuReleasePublicKey {
    param([X509Certificate2]$Certificate)
    $public = [ECDsaCertificateExtensions]::GetECDsaPublicKey($Certificate)
    if (!$public -or $public.KeySize -ne 256) { throw 'Expected an ECDSA P-256 release key.' }
    try { [Convert]::ToBase64String($public.ExportSubjectPublicKeyInfo()) }
    finally { $public.Dispose() }
}

function Test-WuFuReleaseCertificate {
    param([X509Certificate2]$Certificate, [string[]]$Trusted)
    $public = Get-WuFuReleasePublicKey $Certificate
    if ($public -cnotin $Trusted) { throw "Untrusted release key for $($Certificate.Subject)." }
    $signer = [ECDsaCertificateExtensions]::GetECDsaPrivateKey($Certificate)
    if (!$signer) { throw "Missing private key for $($Certificate.Subject)." }
    $verifier = [ECDsaCertificateExtensions]::GetECDsaPublicKey($Certificate)
    try {
        $challenge = [RandomNumberGenerator]::GetBytes(32)
        $signature = $signer.SignData($challenge, [HashAlgorithmName]::SHA256)
        if (!$verifier.VerifyData($challenge, $signature, [HashAlgorithmName]::SHA256)) {
            throw "Key pair mismatch for $($Certificate.Subject)."
        }
    } finally { $signer.Dispose(); $verifier.Dispose() }
}

function Add-WuFuReleaseCertificate {
    param([X509Certificate2]$Certificate)
    $name = $Certificate.Subject.Substring(3)
    if (Get-WuFuReleaseCertificate $name) { throw "Release certificate already exists: $name" }
    # Import one verified key at a time, with a fresh Windows key-container name.
    $temporary = [Convert]::ToBase64String([RandomNumberGenerator]::GetBytes(32))
    $bytes = $Certificate.ExportPkcs12([Pkcs12ExportPbeParameters]::Pbes2Aes256Sha256, $temporary)
    $flags = [X509KeyStorageFlags]'UserKeySet, PersistKeySet, Exportable'
    $saved = [X509CertificateLoader]::LoadPkcs12($bytes, $temporary, $flags, $null)
    $store = [X509Store]::new('My', 'CurrentUser')
    try {
        $store.Open([OpenFlags]::ReadWrite)
        $store.Add($saved)
    } finally { $store.Dispose(); $saved.Dispose() }
}

function Open-WuFuReleaseSigner {
    param([string]$Name)
    $certificate = Get-WuFuReleaseCertificate $Name
    if (!$certificate -or !$certificate.HasPrivateKey) {
        throw "Missing release key $Name. Restore the signing backup or use -Rebuild -SkipTestCopy -TestSigning for a development build."
    }
    try { return [ECDsaCertificateExtensions]::GetECDsaPrivateKey($certificate) }
    finally { $certificate.Dispose() }
}
