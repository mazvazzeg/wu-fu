#requires -Version 7.5
using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates
[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('^wu-fu-release-[A-Za-z0-9._-]+$')][string]$Name)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'release-keys.ps1')
if ([CngKey]::Exists($Name) -or (Get-WuFuReleaseCertificate $Name)) {
    throw "Release key already exists: $Name"
}

$key = [ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    $request = [CertificateRequest]::new("CN=$Name", $key, [HashAlgorithmName]::SHA256)
    $request.CertificateExtensions.Add([X509KeyUsageExtension]::new([X509KeyUsageFlags]::DigitalSignature, $true))
    $purposes = [OidCollection]::new()
    $null = $purposes.Add([Oid]::new('1.3.6.1.5.5.7.3.3'))
    $request.CertificateExtensions.Add([X509EnhancedKeyUsageExtension]::new($purposes, $false))
    $cert = $request.CreateSelfSigned([DateTimeOffset]::Now.AddMinutes(-5), [DateTimeOffset]::Now.AddYears(10))
    try {
        Add-WuFuReleaseCertificate $cert
        $public = Get-WuFuReleasePublicKey $cert
        Test-WuFuReleaseCertificate (Get-WuFuReleaseCertificate $Name) @($public)
        $public
    } finally { $cert.Dispose() }
} finally { $key.Dispose() }
