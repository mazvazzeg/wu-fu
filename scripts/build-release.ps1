[CmdletBinding(DefaultParameterSetName = 'Next')]
param(
    [Parameter(ParameterSetName = 'Next')]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    [Parameter(ParameterSetName = 'Rebuild', Mandatory)]
    [switch]$Rebuild,
    [switch]$NoRestore,
    [switch]$SkipTestCopy
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$versionPath = Join-Path $root 'Version.props'
[xml]$document = Get-Content -LiteralPath $versionPath -Raw
$stamp = $document.Project.PropertyGroup
if (!$Rebuild) {
    if ($Version) { $stamp.Version = $Version }
    $stamp.BuildDate = Get-Date -Format 'yyyyMMdd'
    $stamp.BuildNumber = [string]([int]$stamp.BuildNumber + 1)
}

$version = $stamp.Version
$number = $stamp.BuildNumber
$date = $stamp.BuildDate
$baseName = "wu-fu-$version+$date.$number-win-x64-portable"
$release = Join-Path $root 'artifacts\release'
$stage = Join-Path $root "artifacts\stage\$baseName"
New-Item -ItemType Directory -Force -Path $release, $stage | Out-Null

function Publish-WuFuExecutable {
    param([string]$Project, [string]$Name, [string]$Suffix)

    $projectPath = Join-Path $root "$Project\$Project.csproj"
    $output = Join-Path $stage $Project
    $publishArgs = @(
        'publish', $projectPath, '-c', 'Release', '-r', 'win-x64',
        '--self-contained', 'true', '-o', $output,
        "-p:Version=$version", "-p:BuildDate=$date", "-p:BuildNumber=$number"
    )
    if ($NoRestore) { $publishArgs += '--no-restore' }
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $Project" }

    $exe = Join-Path $output $Name
    $expected = "$version$suffix+$date.$number"
    $info = (Get-Item -LiteralPath $exe).VersionInfo
    if ($info.FileVersion -ne "$version.$number" -or $info.ProductVersion -ne $expected) {
        throw "Unexpected metadata for $Name ($($info.FileVersion), $($info.ProductVersion))"
    }
    $actual = & $exe --version
    if ($LASTEXITCODE -ne 0 -or $actual -ne "wu-fu-$expected") {
        throw "Version check failed for $Name ($actual)"
    }
    Write-Host "$Name  $actual"
}

Publish-WuFuExecutable 'wu-fu.Native' 'wu-fu.exe' ''
Publish-WuFuExecutable 'wu-fu.Rda' 'wu-fu-rda.exe' '-rda'

$controller = Join-Path $stage 'wu-fu.Native\wu-fu.exe'
$agent = Join-Path $stage 'wu-fu.Rda\wu-fu-rda.exe'
$checksums = Join-Path $stage 'SHA256SUMS.txt'
Get-FileHash -LiteralPath $controller, $agent -Algorithm SHA256 |
    ForEach-Object { "$($_.Hash)  $([IO.Path]::GetFileName($_.Path))" } |
    Set-Content -LiteralPath $checksums -Encoding ascii

$archive = Join-Path $release "$baseName.zip"
$sample = Join-Path $stage 'wu-fu.conf.SAMPLE'
Copy-Item -LiteralPath (Join-Path $root 'wu-fu.conf.SAMPLE') -Destination $sample -Force

# Read the runtime version selected by this SDK, including servicing updates.
# All of the shipped Microsoft packages currently share these two files.
$assets = Get-Content -Raw -LiteralPath (Join-Path $root 'wu-fu.Rda\obj\project.assets.json') | ConvertFrom-Json
$runtime = $assets.project.frameworks.PSObject.Properties.Value.downloadDependencies |
    Where-Object { $_.name -eq 'Microsoft.NETCore.App.Runtime.win-x64' } | Select-Object -First 1
if (!$runtime -or $runtime.version -notmatch '^\[([\d.]+),') { throw 'Cannot identify the Windows runtime package.' }
$packages = @("Microsoft.NETCore.App.Runtime.win-x64/$($Matches[1])") +
    @($assets.libraries.PSObject.Properties.Name | Where-Object { $_ -like 'System.*/*' })
$notices = Join-Path $stage 'dotnet'
New-Item -ItemType Directory -Force -Path $notices | Out-Null
foreach ($file in 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT') {
    $hash = $null
    foreach ($package in $packages) {
        $notice = $assets.packageFolders.PSObject.Properties.Name |
            ForEach-Object { Join-Path $_ "$package/$file" } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
        if (!$notice) { throw "Missing $file in $package" }
        $actual = (Get-FileHash -LiteralPath $notice -Algorithm SHA256).Hash
        if ($hash -and $hash -ne $actual) { throw "Review changed third-party notice in $package before packaging." }
        if (!$hash) { Copy-Item -LiteralPath $notice -Destination (Join-Path $notices $file) -Force }
        $hash = $actual
    }
}
$packages | Set-Content -LiteralPath (Join-Path $notices 'components.txt') -Encoding ascii
$docs = 'README.md','CHANGELOG.md','LICENSE','SECURITY.md','CONTRIBUTING.md','ROADMAP.md','docs' |
    ForEach-Object { Join-Path $root $_ }
$payload = @($controller, $agent, $checksums, $sample, $notices) + $docs
Compress-Archive -LiteralPath $payload -DestinationPath $archive -Force
$digest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
"$digest  $baseName.zip" | Set-Content -LiteralPath "$archive.sha256" -Encoding ascii
& (Join-Path $root 'tests\Release.ps1') -Archive $archive -Stamp "$version+$date.$number"
if (!$Rebuild) { $document.Save($versionPath) }
Write-Host "Created $archive"
if (!$SkipTestCopy) { & (Join-Path $PSScriptRoot 'copy-test-build.ps1') -Stage $stage }
try {
    & (Join-Path $PSScriptRoot 'cleanup-builds.ps1')
} catch {
    Write-Warning "Build succeeded, but artifact cleanup was incomplete. $($_.Exception.Message)"
}
