# Invoked only after packaging, verification and the optional test copy succeed.
[CmdletBinding(SupportsShouldProcess)]
param()

$ErrorActionPreference = 'Stop'
$artifacts = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts'
$keep = 5
$stamp = 'wu-fu-\d+\.\d+\.\d+\+(?<date>\d{8})\.(?<build>\d+)'
$portable = '-win-x64-portable'
$reparse = [IO.FileAttributes]::ReparsePoint

# Do not follow junctions, including links inside an otherwise normal stage.
# Refuse the whole stage if it contains anything other than known build outputs.
function Test-WuFuStage([string]$Path) {
    $outputs = @{
        'wu-fu.Native' = @('wu-fu.exe', 'wu-fu-sha256sums.txt', 'wu-fu-sha256sums.txt.sig')
        'wu-fu.Rda'    = @('wu-fu-rda.exe', 'wu-fu-sha256sums.txt', 'wu-fu-sha256sums.txt.sig')
        'wu-fu.LinuxRda' = @('wu-fu-rda-linux-x64')
        'dotnet'       = @('components.txt', 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT', 'SSH-NOTICES.txt',
                           'LINUX-LICENSE.TXT', 'LINUX-THIRD-PARTY-NOTICES.TXT')
    }
    foreach ($item in Get-ChildItem -LiteralPath $Path -Force) {
        if ($item.Attributes -band $reparse) { return $false }
        if (!$item.PSIsContainer) {
            if ($item.Name -notin 'SHA256SUMS.txt', 'wu-fu-sha256sums.txt', 'wu-fu-sha256sums.txt.sig', 'wu-fu.conf.SAMPLE', 'wu-fu-prepare-rda.ps1') { return $false }
            continue
        }
        if (!$outputs.ContainsKey($item.Name)) { return $false }
        foreach ($child in Get-ChildItem -LiteralPath $item.FullName -Force) {
            if ($child.PSIsContainer -or ($child.Attributes -band $reparse) -or
                $child.Name -notin $outputs[$item.Name]) { return $false }
        }
    }
    return $true
}

if (!(Test-Path -LiteralPath $artifacts -PathType Container)) { return }
if ((Get-Item -LiteralPath $artifacts -Force).Attributes -band $reparse) {
    throw 'Refusing to clean a linked artifacts directory.'
}

# Only these two direct children are disposable. Never enumerate artifacts/github.
foreach ($section in 'release', 'stage') {
    $root = Join-Path $artifacts $section
    if (!(Test-Path -LiteralPath $root -PathType Container)) { continue }
    if ((Get-Item -LiteralPath $root -Force).Attributes -band $reparse) {
        Write-Warning "Skipping linked build directory $root"
        continue
    }

    $isStage = $section -eq 'stage'
    $suffix = if ($isStage) { '' } else { '\.zip' }
    $builds = foreach ($item in Get-ChildItem -LiteralPath $root -Force) {
        if ($item.PSIsContainer -ne $isStage -or ($item.Attributes -band $reparse)) { continue }
        if ($item.Name -cmatch "^($stamp)$portable$suffix$") {
            [pscustomobject]@{
                Stamp = $Matches[1]
                Number = [long]$Matches.build
                Date = $Matches.date
                Item = $item
            }
        }
    }

    # The number is global across dates and versions. Copies and rebuilds can
    # change timestamps, and a ZIP plus its checksums still counts as one build.
    $expired = $builds | Sort-Object Number, Date, Stamp -Descending | Select-Object -Skip $keep
    foreach ($build in $expired) {
        $path = (Resolve-Path -LiteralPath $build.Item.FullName).ProviderPath
        if ((Split-Path -Parent $path) -ne $root -or $path -ne $build.Item.FullName) {
            throw "Unexpected build path $path"
        }
        if ($isStage) {
            if (!(Test-WuFuStage $path)) {
                Write-Warning "Preserving unexpected files or links in $path"
                continue
            }
            if ($PSCmdlet.ShouldProcess($path, 'Remove expired build stage')) {
                Remove-Item -LiteralPath $path -Recurse -Force
            }
        } else {
            foreach ($extension in '-source.zip.sha256', '-source.zip', "$portable.zip.sha256", "$portable.zip") {
                $file = Join-Path $root ($build.Stamp + $extension)
                if (!(Test-Path -LiteralPath $file -PathType Leaf)) { continue }
                if ((Get-Item -LiteralPath $file -Force).Attributes -band $reparse) { continue }
                if ($PSCmdlet.ShouldProcess($file, 'Remove expired release file')) {
                    Remove-Item -LiteralPath $file -Force
                }
            }
        }
    }
}
