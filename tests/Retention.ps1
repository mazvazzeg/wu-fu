# Run the real cleanup script against an isolated, synthetic repository.
$ErrorActionPreference = 'Stop'
$temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).ProviderPath.TrimEnd('\','/')
$testName = 'wu-fu-retention-' + [guid]::NewGuid().ToString('N')
$repo = Join-Path $temp $testName
$scripts = Join-Path $repo 'scripts'
$release = Join-Path $repo 'artifacts\release'
$stage = Join-Path $repo 'artifacts\stage'
$github = Join-Path $repo 'artifacts\github\v0.1.0'
$cleanup = Join-Path $scripts 'cleanup-builds.ps1'
$scriptSource = Join-Path $PSScriptRoot '..\scripts\cleanup-builds.ps1'
New-Item -ItemType Directory -Path $repo | Out-Null
try {
    New-Item -ItemType Directory -Path $scripts,$release,$stage,$github -Force | Out-Null
    Copy-Item -LiteralPath $scriptSource -Destination $cleanup
    $names = @{}
    foreach ($n in 14..7) {
        $id = if ($n -lt 12) { "wu-fu-0.1.0+20261231.$n" } else { "wu-fu-0.2.0+20270101.$n" }
        $names[$n] = $id
        $base = "$id-win-x64-portable"
        $dir = Join-Path $stage $base
        New-Item -ItemType Directory -Path (Join-Path $dir 'wu-fu.Native') -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $dir 'wu-fu.Native\wu-fu.exe') -Value 'test'
        New-Item -ItemType Directory -Path (Join-Path $dir 'dotnet') | Out-Null
        Set-Content -LiteralPath (Join-Path $dir 'dotnet\SSH-NOTICES.txt') -Value 'test'
        New-Item -ItemType Directory -Path (Join-Path $dir 'wu-fu.LinuxRda') | Out-Null
        Set-Content -LiteralPath (Join-Path $dir 'wu-fu.LinuxRda\wu-fu-rda-linux-x64') -Value 'test'
        Set-Content -LiteralPath (Join-Path $dir 'dotnet\LINUX-THIRD-PARTY-NOTICES.TXT') -Value 'test'
        foreach ($file in 'wu-fu-sha256sums.txt','wu-fu-sha256sums.txt.sig') {
            Set-Content -LiteralPath (Join-Path $dir $file) -Value 'test'
            Set-Content -LiteralPath (Join-Path $dir "wu-fu.Native\$file") -Value 'test'
        }
        foreach ($suffix in 'win-x64-portable.zip','win-x64-portable.zip.sha256','source.zip','source.zip.sha256') {
            Set-Content -LiteralPath (Join-Path $release "$id-$suffix") -Value 'test'
        }
    }
    $archive = "$($names[7])-win-x64-portable.zip"
    $published = Join-Path $github $archive
    Set-Content -LiteralPath $published -Value 'published'
    Set-Content -LiteralPath (Join-Path $release 'unrelated.zip') -Value 'keep'
    Set-Content -LiteralPath (Join-Path $stage 'notes.txt') -Value 'keep'
    & $cleanup -WhatIf
    if (!(Test-Path -LiteralPath (Join-Path $release $archive))) { throw 'Preview removed a file.' }
    & $cleanup
    & $cleanup
    foreach ($n in 7..14) {
        $base = "$($names[$n])-win-x64-portable"
        $exists = Test-Path -LiteralPath (Join-Path $stage $base)
        $assets = @(Get-ChildItem -LiteralPath $release -Filter "$($names[$n])-*")
        $expected = if ($n -ge 10) { 4 } else { 0 }
        if ($exists -ne ($n -ge 10) -or $assets.Count -ne $expected) {
            throw "Incorrect retention for build $n"
        }
    }
    if ((Get-Content -LiteralPath $published) -ne 'published' -or
        !(Test-Path -LiteralPath (Join-Path $release 'unrelated.zip')) -or
        !(Test-Path -LiteralPath (Join-Path $stage 'notes.txt'))) { throw 'Changed unrelated artifacts.' }
    Write-Host 'PASS Numeric retention across versions, bundled source and checksums, preview, repeat runs and GitHub isolation'

    $extra = Join-Path $stage "$($names[7])-win-x64-portable"
    New-Item -ItemType Directory -Path $extra | Out-Null
    $private = Join-Path $extra 'wu-fu.conf'
    Set-Content -LiteralPath $private -Value 'keep'
    & $cleanup -WarningAction SilentlyContinue
    if (!(Test-Path -LiteralPath $private)) { throw 'Unexpected stage contents were removed.' }
    Write-Host 'PASS Unexpected stage contents are preserved'
} finally {
    $target = (Resolve-Path -LiteralPath $repo).ProviderPath
    if ((Split-Path -Parent $target) -ne $temp -or (Split-Path -Leaf $target) -ne $testName -or
        ((Get-Item -LiteralPath $target -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected test directory.'
    }
    Remove-Item -LiteralPath $target -Recurse -Force
}
