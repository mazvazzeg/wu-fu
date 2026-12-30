#requires -Version 7.5
using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position=0)][ValidateSet('Backup','Verify','Restore')][string]$Action,
    [Parameter(Mandatory, Position=1)][string]$Path,
    [ValidatePattern('^wu-fu-release-[A-Za-z0-9._-]+$')][string[]]$Names = @('wu-fu-release-3','wu-fu-release-4'),
    [securestring]$Password
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'release-keys.ps1')
$trusted = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\Shared\ReleaseKeys.txt'))
if (!$Names.Count -or $Names.Count -gt 8 -or ($Names | Sort-Object -Unique).Count -ne $Names.Count) {
    throw 'Specify 1 to 8 distinct release key names.'
}
$file = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
if ([IO.Path]::GetExtension($file) -ne '.pfx') { throw 'Choose a .pfx file.' }
if ($Action -eq 'Backup' -and [IO.File]::Exists($file)) { throw 'Backup already exists. Choose a new filename.' }
if (!$Password) {
    $Password = Read-Host 'Signing backup passphrase' -AsSecureString
    if ($Action -eq 'Backup') {
        $repeat = Read-Host 'Repeat passphrase' -AsSecureString
        try {
            if ([Net.NetworkCredential]::new('', $Password).Password -cne [Net.NetworkCredential]::new('', $repeat).Password) {
                throw 'Passphrases differ.'
            }
        } finally { $repeat.Dispose() }
    }
}
if ($Password.Length -lt 16) { throw 'Use a unique passphrase of at least 16 characters.' }
$passphrase = [Net.NetworkCredential]::new('', $Password).Password
$source = [X509Certificate2Collection]::new()
$loaded = $null
try {
    if ($Action -eq 'Backup') {
        foreach ($name in $Names) {
            $cert = Get-WuFuReleaseCertificate $name
            if (!$cert) { throw "Missing release certificate: $name" }
            $null = $source.Add($cert)
            Test-WuFuReleaseCertificate $cert $trusted
        }
        $pbe = [PbeParameters]::new([PbeEncryptionAlgorithm]::Aes256Cbc, [HashAlgorithmName]::SHA256, 200000)
        $bytes = $source.ExportPkcs12($pbe, $passphrase)
    } else {
        $stream = [IO.File]::OpenRead($file)
        try {
            if ($stream.Length -gt 1MB) { throw 'Oversized signing backup.' }
            $bytes = [byte[]]::new($stream.Length)
            $stream.ReadExactly($bytes, 0, $bytes.Length)
        } finally { $stream.Dispose() }
    }

    # Validate the entire PFX in memory before changing the store or writing a backup.
    $limits = [Pkcs12LoaderLimits]::new()
    $limits.MaxKeys = $limits.MaxCertificates = $Names.Count
    $limits.TotalKdfIterationLimit = 200000 * ($Names.Count + 2)
    $flags = [X509KeyStorageFlags]'EphemeralKeySet, Exportable'
    $loaded = [X509CertificateLoader]::LoadPkcs12Collection($bytes, $passphrase, $flags, $limits)
    if ($loaded.Count -ne $Names.Count) { throw 'Wrong number of signing certificates.' }
    $missing = @()
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in $Names) {
        $matchesByName = @($loaded | Where-Object Subject -CEQ "CN=$name")
        if ($matchesByName.Count -ne 1) { throw "Expected one release certificate for $name." }
        $cert = $matchesByName[0]
        Test-WuFuReleaseCertificate $cert $trusted
        $public = Get-WuFuReleasePublicKey $cert
        if (!$seen.Add($public)) { throw 'Duplicate signing key.' }
        if ($Action -eq 'Restore') {
            $current = Get-WuFuReleaseCertificate $name
            if (!$current) { $missing += $cert }
            else {
                try { Test-WuFuReleaseCertificate $current @($public) }
                finally { $current.Dispose() }
            }
        }
        Write-Host "Verified $name against the trusted public keys."
    }
    if ($Action -eq 'Backup') {
        $output = [IO.File]::Open($file, 'CreateNew', 'Write', 'None')
        try { $output.Write($bytes, 0, $bytes.Length); $output.Flush($true) }
        finally { $output.Dispose() }
        Write-Host "Created encrypted backup $file"
    } elseif ($Action -eq 'Restore') {
        foreach ($cert in $missing) {
            Add-WuFuReleaseCertificate $cert
            $name = $cert.Subject.Substring(3)
            Test-WuFuReleaseCertificate (Get-WuFuReleaseCertificate $name) @((Get-WuFuReleasePublicKey $cert))
            Write-Host "Restored $name to CurrentUser\My."
        }
        if (!$missing.Count) { Write-Host 'All matching signing keys are already present.' }
    }
} finally {
    $passphrase = $null
    foreach ($cert in $source) { $cert.Dispose() }
    foreach ($cert in $loaded) { $cert.Dispose() }
}
