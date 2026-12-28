param([Parameter(Mandatory)][string]$Stage)

$ErrorActionPreference = 'Stop'
$destination = 'C:\utils'
$controller = Join-Path $Stage 'wu-fu.Native\wu-fu.exe'
$agent = Join-Path $Stage 'wu-fu.Rda\wu-fu-rda.exe'
$sample = Join-Path $Stage 'wu-fu.conf.SAMPLE'
$checksums = Join-Path $Stage 'SHA256SUMS.txt'
$existing = Join-Path $destination 'SHA256SUMS.txt'

# The deployment client expects this exact filename. Other tools may use it too.
if (Test-Path -LiteralPath $existing) {
    $lines = @(Get-Content -LiteralPath $existing)
    if ($lines.Count -ne 2 -or $lines[0] -notmatch '^[0-9a-f]{64}  wu-fu\.exe$' -or
        $lines[1] -notmatch '^[0-9a-f]{64}  wu-fu-rda\.exe$') {
        throw "Refusing to overwrite an unrelated checksum file at $existing"
    }
}

$files = Get-FileHash -LiteralPath $controller, $agent -Algorithm SHA256
$expected = @($files | ForEach-Object { "$($_.Hash)  $([IO.Path]::GetFileName($_.Path))" })
if (Compare-Object $expected (Get-Content -LiteralPath $checksums)) {
    throw 'Staged executables do not match the release checksums.'
}
New-Item -ItemType Directory -Force -Path $destination | Out-Null
$files += Get-FileHash -LiteralPath $sample, $checksums -Algorithm SHA256
foreach ($file in $files) {
    $path = Join-Path $destination ([IO.Path]::GetFileName($file.Path))
    try {
        Copy-Item -LiteralPath $file.Path -Destination $path -Force
    } catch [IO.IOException] {
        # A running Windows executable can be renamed while its image is still mapped.
        if (($PSItem.Exception.HResult -band 0xffff) -ne 32 -or !$path.EndsWith('.exe')) { throw }
        $previous = "$path.$([guid]::NewGuid().ToString('N')).old"
        Move-Item -LiteralPath $path -Destination $previous
        try {
            Copy-Item -LiteralPath $file.Path -Destination $path
        } catch {
            Move-Item -LiteralPath $previous -Destination $path -Force
            throw
        }
        Write-Host "Running copy retained at $previous until it can be removed."
    }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $file.Hash) {
        throw "Copy verification failed for $path"
    }
    Write-Host "Verified $path"
}
