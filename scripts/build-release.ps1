#requires -Version 7.5
using namespace System.Security.Cryptography
[CmdletBinding(DefaultParameterSetName = 'Next')]
param(
    [Parameter(ParameterSetName = 'Next')]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    [Parameter(ParameterSetName = 'Rebuild', Mandatory)]
    [switch]$Rebuild,
    [switch]$NoRestore,
    [switch]$SkipTestCopy,
    [string]$SigningKey = 'wu-fu-release-3',
    [switch]$TestSigning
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

$trust = Join-Path $root 'Shared\ReleaseKeys.txt'
if ($TestSigning) {
    if (!$SkipTestCopy -or !$Rebuild) { throw 'TestSigning requires -Rebuild -SkipTestCopy.' }
    $stage = Join-Path $root "artifacts\test-signing\$baseName"
    $release = Join-Path $root 'artifacts\test-signing'
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    $signer = [ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    $trust = Join-Path $stage 'test-public.txt'
    [Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo()) | Set-Content -LiteralPath $trust -Encoding ascii
} else {
    . (Join-Path $PSScriptRoot 'release-keys.ps1')
    $signer = Open-WuFuReleaseSigner $SigningKey
    if ([Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo()) -cnotin @(Get-Content -LiteralPath $trust)) {
        throw 'Signing key is not in Shared\ReleaseKeys.txt.'
    }
}

New-Item -ItemType Directory -Force -Path $release, $stage | Out-Null
function Publish-WuFuExecutable {
    param([string]$Project, [string]$Name, [string]$Suffix)

    $projectPath = Join-Path $root "$Project\$Project.csproj"
    $output = Join-Path $stage $Project
    $publishArgs = @(
        'publish', $projectPath, '-c', 'Release', '-r', 'win-x64',
        '--self-contained', 'true', '-o', $output,
        "-p:ReleaseTrustFile=$trust", "-p:Version=$version", "-p:BuildDate=$date", "-p:BuildNumber=$number"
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
$checksums = Join-Path $stage 'wu-fu-sha256sums.txt'
$signature = "$checksums.sig"
$lines = @("# WU-FU $version.$number win-x64 $((Get-Item -LiteralPath $agent).Length)")
$lines += Get-FileHash -LiteralPath $controller, $agent -Algorithm SHA256 |
    ForEach-Object { "$($_.Hash)  $([IO.Path]::GetFileName($_.Path))" }
$manifest = [Text.Encoding]::ASCII.GetBytes(($lines -join [char]10) + [char]10)
[IO.File]::WriteAllBytes($checksums, $manifest)
try {
    $signed = $signer.SignData($manifest, [HashAlgorithmName]::SHA256, [DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
    [IO.File]::WriteAllBytes($signature, $signed)
} finally { $signer.Dispose() }
foreach ($binary in $controller, $agent) {
    Copy-Item -LiteralPath $checksums, $signature -Destination (Split-Path -Parent $binary) -Force
    & $binary --verify-release
    if ($LASTEXITCODE) { throw "Embedded release verification failed for $binary" }
}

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
$payload = @($controller, $agent, $checksums, $signature, $sample, $notices) + $docs
Compress-Archive -LiteralPath $payload -DestinationPath $archive -Force
$digest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
"$digest  $baseName.zip" | Set-Content -LiteralPath "$archive.sha256" -Encoding ascii
& (Join-Path $root 'tests\Release.ps1') -Archive $archive -Stamp "$version+$date.$number" -TrustFile $trust
if (!$Rebuild) { $document.Save($versionPath) }
Write-Host "Created $archive"
if ($TestSigning) { return }
if (!$SkipTestCopy) { & (Join-Path $PSScriptRoot 'copy-test-build.ps1') -Stage $stage }
try {
    & (Join-Path $PSScriptRoot 'cleanup-builds.ps1')
} catch {
    Write-Warning "Build succeeded, but artifact cleanup was incomplete. $($_.Exception.Message)"
}
