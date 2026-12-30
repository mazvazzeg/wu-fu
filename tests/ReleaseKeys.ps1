#requires -Version 7.5
using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates
# Use a synthetic trust file and only disposable, uniquely named certificates.
$ErrorActionPreference = 'Stop'
$root = [IO.Directory]::CreateTempSubdirectory('wu-fu-signing-')
$tools = $root.CreateSubdirectory('scripts')
$trust = Join-Path $root.CreateSubdirectory('Shared').FullName 'ReleaseKeys.txt'
$backup = Join-Path $root.FullName 'keys.pfx'
$names = 1..2 | ForEach-Object { 'wu-fu-release-test-' + [guid]::NewGuid().ToString('N') }
$pass = ConvertTo-SecureString ([Convert]::ToBase64String([RandomNumberGenerator]::GetBytes(32))) -AsPlainText -Force
$owned = @{}
function Remove-WuFuTestCertificates {
    foreach ($name in $owned.Keys) {
        $cert = Get-WuFuReleaseCertificate $name
        if (!$cert) { continue }
        if ($cert.Thumbprint -ne $owned[$name] -or $name -notmatch '^wu-fu-release-test-[a-f0-9]{32}$') {
            throw 'Unexpected certificate. Refusing cleanup.'
        }
        Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($cert.Thumbprint)" -DeleteKey -Force
    }
}
function Assert-WuFuRejection([scriptblock]$Operation, [string]$Label) {
    try { & $Operation } catch { Write-Host "PASS refused $Label"; return }
    throw "Accepted $Label"
}
try {
    foreach ($file in 'release-keys.ps1','new-release-key.ps1','release-key-backup.ps1') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "..\scripts\$file") -Destination $tools.FullName
    }
    . (Join-Path $tools.FullName 'release-keys.ps1')
    $new = Join-Path $tools.FullName 'new-release-key.ps1'
    $tool = Join-Path $tools.FullName 'release-key-backup.ps1'
    $public = foreach ($name in $names) {
        & $new -Name $name
        $owned[$name] = (Get-WuFuReleaseCertificate $name).Thumbprint
    }
    Set-Content -LiteralPath $trust -Value $public -Encoding ascii
    $argsForTest = @{ Names=$names; Path=$backup; Password=$pass }
    & $tool Backup @argsForTest
    Assert-WuFuRejection { & $tool Backup @argsForTest } 'overwrite of backup'
    Assert-WuFuRejection { & $tool Verify $backup -Names $names -Password (ConvertTo-SecureString 'intentionally wrong' -AsPlainText -Force) } 'incorrect passphrase'
    $damaged = Join-Path $root.FullName 'broken.pfx'
    $bytes = [IO.File]::ReadAllBytes($backup)
    $bytes[30] = $bytes[30] -bxor 1
    [IO.File]::WriteAllBytes($damaged, $bytes)
    Assert-WuFuRejection { & $tool Restore $damaged -Names $names -Password $pass } 'damaged PFX'
    Remove-WuFuTestCertificates
    & $tool Verify @argsForTest
    Set-Content -LiteralPath $trust -Value $public[0] -Encoding ascii
    Assert-WuFuRejection { & $tool Restore @argsForTest } 'untrusted key in archive'
    foreach ($name in $names) { if (Get-WuFuReleaseCertificate $name) { throw 'Unexpected partial import' } }
    Set-Content -LiteralPath $trust -Value $public -Encoding ascii
    # A conflict on the last key must leave even the first one uninstalled.
    $last = $names[-1]
    $original = $owned[$last]
    $null = & $new -Name $last
    $owned[$last] = (Get-WuFuReleaseCertificate $last).Thumbprint
    Assert-WuFuRejection { & $tool Restore @argsForTest } 'replacement of an existing different key'
    if ((Get-WuFuReleaseCertificate $names[0]) -or
        (Get-WuFuReleaseCertificate $last).Thumbprint -ne $owned[$last]) { throw 'Conflict changed the store.' }
    Remove-WuFuTestCertificates
    $owned[$last] = $original
    & $tool Restore @argsForTest
    & $tool Restore @argsForTest
    foreach ($name in $names) {
        $signer = Open-WuFuReleaseSigner $name
        try {
            if ([Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo()) -cnotin $public) { throw 'Unexpected key' }
        } finally { $signer.Dispose() }
    }
    & $tool Backup (Join-Path $root.FullName 'again.pfx') -Names $names -Password $pass
    Write-Host 'PASS signing keys restored, repeat restore safe, restored keys usable and exportable'
} finally {
    $pass.Dispose()
    Remove-WuFuTestCertificates
    if ($root.Parent.FullName.TrimEnd('\') -ne [IO.Path]::GetTempPath().TrimEnd('\') -or
        $root.Name -notlike 'wu-fu-signing-*' -or ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected signing test directory.'
    }
    $root.Delete($true)
}
