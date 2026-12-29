# Validate the actual ZIP rather than trusting its staging directory.
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][string]$Stamp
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
    'wu-fu.exe', 'wu-fu-rda.exe', 'SHA256SUMS.txt', 'wu-fu.conf.SAMPLE',
    'README.md', 'LICENSE', 'CHANGELOG.md', 'CONTRIBUTING.md', 'SECURITY.md', 'ROADMAP.md',
    'dotnet/LICENSE.TXT', 'dotnet/THIRD-PARTY-NOTICES.TXT', 'dotnet/components.txt',
    'docs/getting-started.md', 'docs/active-directory.md', 'docs/New-WuFuGPO.ps1', 'docs/automation.md',
    'docs/configuration.md', 'docs/operations.md', 'docs/queues.md', 'docs/restarts.md'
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
    $manifest = (Read-WuFuEntry 'SHA256SUMS.txt').Trim() -split '\r?\n'
    if ($manifest.Count -ne 2) { throw 'Malformed deployment manifest.' }
    foreach ($binary in 'wu-fu.exe','wu-fu-rda.exe') {
        $stream = $entries[$binary].Open()
        try { $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
        finally { $stream.Dispose() }
        if ($manifest -notcontains "$hash  $binary") { throw "Checksum mismatch for $binary" }
    }
    $sample = Read-WuFuEntry 'wu-fu.conf.SAMPLE'
    if ($sample -match '(?im)^\s*\[(domain|host|group):' -or
        $sample -notmatch '(?im)^default_action=none\s*$' -or
        $sample -notmatch '(?im)^auto_uninstall_rda=no\s*$') { throw 'The packaged sample must start idle and local.' }
    Write-Host "Verified $name, $($entries.Count) entries, both executable hashes and safe sample defaults."
}
finally { $zip.Dispose() }
