param([Parameter(Mandatory)][string]$Stage)

$ErrorActionPreference = 'Stop'
$destination = 'C:\utils'
$controller = Join-Path $Stage 'wu-fu.Native\wu-fu.exe'
$agent = Join-Path $Stage 'wu-fu.Rda\wu-fu-rda.exe'
$sample = Join-Path $Stage 'wu-fu.conf.SAMPLE'
$checksums = Join-Path $Stage 'wu-fu-sha256sums.txt'
$signature = "$checksums.sig"
$linuxAgent = Join-Path $Stage 'wu-fu.LinuxRda\wu-fu-rda-linux-x64'
$files = Get-FileHash -LiteralPath $controller, $agent, $linuxAgent -Algorithm SHA256
$expected = @($files | ForEach-Object { "$($_.Hash)  $([IO.Path]::GetFileName($_.Path))" })
if (Compare-Object $expected (Get-Content -LiteralPath $checksums | Where-Object { !$_.StartsWith('#') }) -CaseSensitive) {
    throw 'Staged executables do not match the release checksums.'
}
foreach ($binary in $controller, $agent) {
    foreach ($file in $checksums,$signature) {
        $sidecar = Join-Path (Split-Path $binary) (Split-Path -Leaf $file)
        if ((Get-FileHash -LiteralPath $file).Hash -ne (Get-FileHash -LiteralPath $sidecar).Hash) {
            throw 'Test copy sidecars differ from verified release.'
        }
    }
    & $binary --verify-release
    if ($LASTEXITCODE) { throw 'Release verification failed.' }
}
New-Item -ItemType Directory -Force -Path $destination | Out-Null
$files += Get-FileHash -LiteralPath $sample, $checksums, $signature -Algorithm SHA256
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
