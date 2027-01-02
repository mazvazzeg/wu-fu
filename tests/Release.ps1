# Validate the actual ZIP rather than trusting its staging directory.
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][string]$Stamp,
    [string]$TrustFile = (Join-Path $PSScriptRoot '..\Shared\ReleaseKeys.txt')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$path = (Resolve-Path -LiteralPath $Archive).Path
$name = [IO.Path]::GetFileName($path)
if ($name -cne "wu-fu-$Stamp-win-x64-portable.zip") { throw "Unexpected archive name $name" }
$checksum = (Get-Content -Raw -LiteralPath "$path.sha256").Trim()
if ($checksum -ne "$((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash)  $name") {
    throw 'Archive checksum mismatch.'
}
$expected = @(
    'wu-fu-rda-linux-x64', 'dotnet/LINUX-LICENSE.TXT', 'dotnet/LINUX-THIRD-PARTY-NOTICES.TXT',
    'wu-fu.exe', 'wu-fu-rda.exe', 'wu-fu-sha256sums.txt', 'wu-fu-sha256sums.txt.sig', 'wu-fu.conf.SAMPLE',
    'README.md', 'LICENSE', 'CHANGELOG.md', 'CONTRIBUTING.md', 'SECURITY.md', 'ROADMAP.md',
    'dotnet/LICENSE.TXT', 'dotnet/THIRD-PARTY-NOTICES.TXT', 'dotnet/components.txt', 'dotnet/SSH-NOTICES.txt',
    'docs/getting-started.md', 'docs/active-directory.md', 'docs/New-WuFuGPO.ps1', 'docs/automation.md',
    'docs/configuration.md', 'docs/operations.md', 'docs/queues.md', 'docs/restarts.md',
    'docs/architecture.md', 'docs/ssh.md'
)
$zip = [IO.Compression.ZipFile]::OpenRead($path)
try {
    $entries = @{}
    foreach ($entry in $zip.Entries) {
        $key = $entry.FullName.Replace('\','/')
        if (!$entry.Name -and $key -in 'dotnet/','docs/') { continue }
        if ($entry.Length -eq 0 -or $entries.ContainsKey($key)) { throw "Empty or duplicate entry $key" }
        $entries[$key] = $entry
    }
    $difference = Compare-Object -ReferenceObject $expected -DifferenceObject @($entries.Keys) -CaseSensitive
    if ($difference) { throw "Unexpected release contents: $($difference.InputObject -join ', ')" }
    function Read-WuFuEntry([string]$FileName) {
        $reader = [IO.StreamReader]::new($entries[$FileName].Open())
        try { $reader.ReadToEnd() } finally { $reader.Dispose() }
    }
    $entry = $entries['wu-fu-sha256sums.txt']
    if ($entry.Length -gt 8192) { throw 'Excessive manifest length' }
    $stream = $entry.Open()
    try {
        $data = [byte[]]::new($entry.Length)
        $stream.ReadExactly($data, 0, $data.Length)
    } finally { $stream.Dispose() }
    $stream = $entries['wu-fu-sha256sums.txt.sig'].Open()
    try {
        $signature = [byte[]]::new(64)
        $stream.ReadExactly($signature, 0, 64)
        if ($stream.ReadByte() -ne -1) { throw 'Invalid signature length' }
    } finally { $stream.Dispose() }
    $manifest = [Text.Encoding]::ASCII.GetString($data) -split '\n'
    $fileVersion = $Stamp -replace '\+\d{8}\.', '.'
    if ($manifest.Count -ne 6 -or $manifest[5] -ne '' -or
        $manifest[0] -cne "# WU-FU $fileVersion win-x64 $($entries['wu-fu-rda.exe'].Length)" -or
        $manifest[4] -cnotmatch '^# Windows-upgrade-signature ([A-Za-z0-9+/]{86}==)$') {
        throw 'Malformed deployment manifest.'
    }
    $legacySignature = [Convert]::FromBase64String($Matches[1])
    $windows = [Text.Encoding]::ASCII.GetBytes(($manifest[0..2] -join [char]10) + [char]10)
    $valid = $false
    foreach ($line in Get-Content -LiteralPath $TrustFile) {
        $key = [Security.Cryptography.ECDsa]::Create()
        try {
            $read = 0
            $key.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($line), [ref]$read)
            if ($key.VerifyData($data, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256) -and
                $key.VerifyData($windows, $legacySignature, [Security.Cryptography.HashAlgorithmName]::SHA256)) { $valid = $true }
        } finally { $key.Dispose() }
    }
    if (!$valid) { throw 'Invalid release signature.' }
    $index = 1
    foreach ($binary in 'wu-fu.exe','wu-fu-rda.exe','wu-fu-rda-linux-x64') {
        $stream = $entries[$binary].Open()
        try { $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
        finally { $stream.Dispose() }
        if ($manifest[$index++] -cne "$hash  $binary") { throw "Checksum mismatch for $binary" }
    }
    $sample = Read-WuFuEntry 'wu-fu.conf.SAMPLE'
    $stream = $entries['wu-fu-rda-linux-x64'].Open()
    try {
        $header = [byte[]]::new(20)
        $stream.ReadExactly($header, 0, 20)
        if ([Convert]::ToHexString($header,0,6) -ne '7F454C460201' -or [BitConverter]::ToUInt16($header,18) -ne 62) {
            throw 'Expected a Linux x64 ELF executable.'
        }
    } finally { $stream.Dispose() }
    $components = Read-WuFuEntry 'dotnet/components.txt'
    if ($components -notmatch '(?m)^Microsoft\.NETCore\.App\.Runtime\.win-x64/10\.0\.\d+\r?$') {
        throw 'Missing .NET 10 Windows runtime in package inventory.'
    }
    $sshNotices = Read-WuFuEntry 'dotnet/SSH-NOTICES.txt'
    if ($sshNotices -notmatch 'Renci' -or $sshNotices -notmatch 'Permission is hereby granted' -or
        $sshNotices -notmatch 'Bouncy Castle') { throw 'Incomplete SSH notices.' }
    if ($sample -match '(?im)^\s*\[(domain|host|group):' -or
        $sample -notmatch '(?im)^default_action=none\s*$' -or
        $sample -notmatch '(?im)^auto_uninstall_rda=no\s*$') { throw 'The packaged sample must start idle and local.' }
    Write-Host "Verified $name, $($entries.Count) entries, both signatures, all three executable hashes and safe sample defaults."
}
finally { $zip.Dispose() }
