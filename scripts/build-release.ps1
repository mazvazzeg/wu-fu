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
# Publish all three payloads before creating the signed release inventory.
$linuxOut = Join-Path $stage 'wu-fu.LinuxRda'
$linuxAgent = Join-Path $linuxOut 'wu-fu-rda-linux-x64'
$linuxArgs = @('publish', (Join-Path $root 'wu-fu.LinuxRda\wu-fu.LinuxRda.csproj'),
    '-c', 'Release', '-r', 'linux-x64', '--self-contained', 'true', '-o', $linuxOut,
    "-p:Version=$version", "-p:BuildDate=$date", "-p:BuildNumber=$number", "-p:ReleaseTrustFile=$trust")
if ($NoRestore) { $linuxArgs += '--no-restore' }
& dotnet @linuxArgs
if ($LASTEXITCODE -ne 0) { throw 'Linux RDA publish failed.' }
if (@(Get-ChildItem -LiteralPath $linuxOut -File).Count -ne 1) { throw 'Expected a single-file Linux agent.' }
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
try {
    # Older agents authenticate exactly these three lines. Carry their detached
    # signature in a comment covered by the unified manifest's own signature.
    $windows = [Text.Encoding]::ASCII.GetBytes(($lines -join [char]10) + [char]10)
    $legacy = $signer.SignData($windows, [HashAlgorithmName]::SHA256, [DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
    $lines += "$((Get-FileHash -LiteralPath $linuxAgent -Algorithm SHA256).Hash)  wu-fu-rda-linux-x64"
    $lines += "# Windows-upgrade-signature $([Convert]::ToBase64String($legacy))"
    $manifest = [Text.Encoding]::ASCII.GetBytes(($lines -join [char]10) + [char]10)
    [IO.File]::WriteAllBytes($checksums, $manifest)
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

# Check the actual self-contained runtime selected for each executable.
function Get-WuFuRuntime($assets, $rid = 'win-x64') {
    $runtime = $assets.project.frameworks.PSObject.Properties.Value.downloadDependencies |
        Where-Object { $_.name -eq "Microsoft.NETCore.App.Runtime.$rid" } | Select-Object -First 1
    if (!$runtime -or $runtime.version -notmatch '^\[(10\.0\.\d+),') { throw "Expected a .NET 10 $rid runtime package." }
    "Microsoft.NETCore.App.Runtime.$rid/$($Matches[1])"
}
$assets = Get-Content -Raw -LiteralPath (Join-Path $root 'wu-fu.Rda\obj\project.assets.json') | ConvertFrom-Json
$controllerAssets = Get-Content -Raw -LiteralPath (Join-Path $root 'wu-fu.Native\obj\project.assets.json') | ConvertFrom-Json
$runtime = Get-WuFuRuntime $assets
if ($runtime -ne (Get-WuFuRuntime $controllerAssets)) { throw 'Controller and RDA runtime versions differ.' }
$packages = @($runtime) + @($assets, $controllerAssets | ForEach-Object { $_.libraries.PSObject.Properties.Name } |
    Where-Object { $_ -match '^(System\.|Microsoft\.Extensions\.)' } | Sort-Object -Unique)
$notices = Join-Path $stage 'dotnet'
New-Item -ItemType Directory -Force -Path $notices | Out-Null
# The runtime ships the MIT text. Other .NET 10 packages declare MIT in their nuspec.
$hash = $null
foreach ($package in $packages) {
    $folder = $assets.packageFolders.PSObject.Properties.Name |
        ForEach-Object { Join-Path $_ $package } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
    if (!$folder) { throw "Missing package $package" }
    $id = $package.Split('/')[0]
    [xml]$spec = Get-Content -Raw -LiteralPath (Join-Path $folder "$id.nuspec")
    if ($spec.package.metadata.license.InnerText -ne 'MIT') { throw "Review the license for $package." }
    $notice = Join-Path $folder 'THIRD-PARTY-NOTICES.TXT'
    $actual = (Get-FileHash -LiteralPath $notice -Algorithm SHA256).Hash
    if ($package -eq $runtime) {
        Copy-Item -LiteralPath (Join-Path $folder 'LICENSE.TXT'), $notice -Destination $notices -Force
        $hash = $actual
    } elseif ($hash -ne $actual) {
        throw "Review changed third-party notice in $package before packaging."
    }
}
function Get-WuFuPackageFile([string]$id, [string]$file) {
    $package = $controllerAssets.libraries.PSObject.Properties.Name | Where-Object { $_ -like "$id/*" }
    if (!$package) { throw "Missing $id package" }
    $path = $controllerAssets.packageFolders.PSObject.Properties.Name |
        ForEach-Object { Join-Path $_ "$package/$file" } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (!$path) { throw "Missing $file for $package" }
    Get-Content -Raw -LiteralPath $path
}
[xml]$ssh = Get-WuFuPackageFile 'SSH.NET' 'ssh.net.nuspec'
if ($ssh.package.metadata.license.InnerText -ne 'MIT') { throw 'Review the SSH.NET license.' }
$bcLicense = Get-WuFuPackageFile 'BouncyCastle.Cryptography' 'LICENSE.md'
$packages += @($controllerAssets.libraries.PSObject.Properties.Name | Where-Object { $_ -match '^(SSH\.NET|BouncyCastle\.Cryptography)/' })
$linuxAssets = Get-Content -Raw -LiteralPath (Join-Path $root 'wu-fu.LinuxRda\obj\project.assets.json') | ConvertFrom-Json
$linuxRuntime = Get-WuFuRuntime $linuxAssets 'linux-x64'
if ($linuxRuntime -ne $runtime.Replace('win-x64','linux-x64')) { throw 'Linux and Windows runtime versions differ.' }
$linuxPackage = $linuxAssets.packageFolders.PSObject.Properties.Name |
    ForEach-Object { Join-Path $_ $linuxRuntime } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
foreach ($file in 'LICENSE.TXT','THIRD-PARTY-NOTICES.TXT') {
    Copy-Item -LiteralPath (Join-Path $linuxPackage $file) -Destination (Join-Path $notices "LINUX-$file") -Force
}
($packages + $linuxRuntime) | Set-Content -LiteralPath (Join-Path $notices 'components.txt') -Encoding ascii
@('SSH.NET (MIT)', $ssh.package.metadata.copyright, '',
    (Get-Content -LiteralPath (Join-Path $notices 'LICENSE.TXT') | Select-Object -Skip 6),
    '', 'BouncyCastle.Cryptography', $bcLicense) | Set-Content -LiteralPath (Join-Path $notices 'SSH-NOTICES.txt') -Encoding utf8
$docs = 'README.md','CHANGELOG.md','LICENSE','SECURITY.md','CONTRIBUTING.md','ROADMAP.md','docs' |
    ForEach-Object { Join-Path $root $_ }
$payload = @($controller, $agent, $linuxAgent, $checksums, $signature, $sample, $notices) + $docs
Compress-Archive -LiteralPath $payload -DestinationPath $archive -Force
$digest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
"$digest  $baseName.zip" | Set-Content -LiteralPath "$archive.sha256" -Encoding ascii
& (Join-Path $root 'tests\Release.ps1') -Archive $archive -Stamp "$version+$date.$number" -TrustFile $trust
if (!$Rebuild) { $document.Save($versionPath) }
Write-Host "Created $archive"
foreach ($item in Get-Item -LiteralPath $controller, $agent, $linuxAgent, $archive) {
    Write-Host ('{0}  {1:N2} MiB' -f $item.Name, ($item.Length / 1MB))
}
if ($TestSigning) { return }
if (!$SkipTestCopy) { & (Join-Path $PSScriptRoot 'copy-test-build.ps1') -Stage $stage }
try {
    & (Join-Path $PSScriptRoot 'cleanup-builds.ps1')
} catch {
    Write-Warning "Build succeeded, but artifact cleanup was incomplete. $($_.Exception.Message)"
}
