param([Parameter(Mandatory)][string]$Controller)

# Exercise the published single-file executable without modifying its live inventory.
$ErrorActionPreference = 'Stop'
$directory = Join-Path ([IO.Path]::GetTempPath()) ("wu-fu-test-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory | Out-Null
$exe = Join-Path $directory 'wu-fu.exe'
$config = Join-Path $directory 'wu-fu.conf'
$alternate = Join-Path $directory 'alternate.conf'
$proof = @('wu-fu-sha256sums.txt','wu-fu-sha256sums.txt.sig') | ForEach-Object { Join-Path $directory $_ }
try {
    foreach ($file in $proof) {
        Copy-Item -LiteralPath (Join-Path (Split-Path $Controller) (Split-Path -Leaf $file)) -Destination $file
    }
    Copy-Item -LiteralPath $Controller -Destination $exe
    $signature = [IO.File]::ReadAllBytes($proof[1])
    try {
        $damaged = $signature.Clone()
        $damaged[0] = $damaged[0] -bxor 1
        [IO.File]::WriteAllBytes($proof[1], $damaged)
        $message = (& $exe --no-config --review 2>&1) -join ' '
        if ($LASTEXITCODE -ne 2 -or $message -notlike '*Invalid WU-FU release signature*') {
            throw "Startup should reject a modified signature. $message"
        }
        Write-Host 'PASS invalid signature rejected before inventory'
    } finally { [IO.File]::WriteAllBytes($proof[1], $signature) }
    foreach ($agentName in 'wu-fu-rda.exe','wu-fu-rda-linux-x64') {
        $agent = Join-Path $directory $agentName
        try {
            [IO.File]::WriteAllText($agent, 'wrong payload')
            $message = (& $exe --verify-release 2>&1) -join ' '
            if ($LASTEXITCODE -ne 2 -or $message -notlike '*checksum mismatch*') {
                throw "Release check should reject a modified $agentName. $message"
            }
            Write-Host "PASS invalid $agentName rejected by signed manifest"
        } finally { Remove-Item -LiteralPath $agent -ErrorAction SilentlyContinue }
    }
    "[group:test]`nhosts=inventory.invalid" | Set-Content -LiteralPath $config -Encoding ascii
    "[group:test]`nhosts=alternate.invalid" | Set-Content -LiteralPath $alternate -Encoding ascii
    function Test-WuFuInventory([string]$Expected, [string[]]$Options) {
        $output = & $exe --scan --no-upgrade @Options
        $rows = @($output | Select-Object -Skip 1)
        if ($LASTEXITCODE -ne 1 -or $rows.Count -ne 1 -or !$rows[0].Contains("  $Expected  Skipped: No trusted agent pin.")) {
            throw "Unexpected inventory for $Options - $output"
        }
        Write-Host "PASS $Options -> $Expected"
    }
    Test-WuFuInventory 'inventory.invalid' @()
    Test-WuFuInventory 'alternate.invalid' @('--config', $alternate)
    Test-WuFuInventory 'single.invalid' @('--host', 'single.invalid')
    function Test-WuFuReview([string[]]$Options) {
        $output = (& $exe @Options) -join "`n"
        if ($LASTEXITCODE -ne 0 -or $output -notmatch 'No scan started' -or
            $output -notmatch 'inventory\.invalid\s+Remote\s+test' -or $output -match 'Skipped:|Scanning') {
            throw "Expected an idle plan for $Options - $output"
        }
        Write-Host "PASS idle plan $Options"
    }
    Test-WuFuReview @()
    Add-Content -LiteralPath $config -Value "[global]`ndefault_action=none" -Encoding ascii
    Test-WuFuReview @()
    Test-WuFuInventory 'inventory.invalid' @()
    $auto = "[global]`ndefault_action=scan`n[group:test]`nhosts=inventory.invalid"
    Set-Content -LiteralPath $config -Value $auto -Encoding ascii
    Test-WuFuReview @('--review')
    $output = & $exe
    if ($LASTEXITCODE -ne 1 -or $output[-1] -notmatch 'inventory\.invalid  Skipped: No trusted agent pin') {
        throw "Expected automatic scan - $output"
    }
    Write-Host 'PASS configured scan'
    Set-Content -LiteralPath $config -Value '[global]', 'default_action=deploy' -Encoding ascii
    $output = & $exe 2>&1
    if ($LASTEXITCODE -ne 2 -or "$output" -notmatch 'default_action must be none, assess or scan') {
        throw "Expected invalid default action rejection - $output"
    }
    Write-Host 'PASS unsafe default action rejected'
    # No DC is contacted. A fresh, missing reference must stop before discovery.
    $reference = 'unconfigured-' + [guid]::NewGuid().ToString('N')
    Set-Content -LiteralPath $config -Encoding ascii -Value @(
        '[domain:example.invalid]', "credential=$reference", 'dn="OU=Lab,DC=example,DC=invalid"'
    )
    $output = & $exe --review 2>&1
    if ($LASTEXITCODE -ne 2 -or "$output" -notlike "*--set-credential $reference*" -or "$output" -like '*Scanning*') {
        throw "Expected missing directory credential rejection - $output"
    }
    Write-Host 'PASS AD review fails closed before DC lookup with missing credential'
    $hostToken = 'test-' + [guid]::NewGuid().ToString('N')
    Set-Content -LiteralPath $config -Encoding ascii -Value @(
        '[global]', 'deploy_missing=yes', "[host:$hostToken]", 'address=192.0.2.52', "credential=$reference"
    )
    $output = (& $exe --host 192.0.2.52 --assess) -join ' '
    if ($LASTEXITCODE -ne 0 -or $output -notlike "*No saved pin for $hostToken*" -or $output -match 'Kerberos|WinRM') {
        throw "Expected agent-only enrollment advice without WinRM - $output"
    }
    Write-Host 'PASS standalone IPv4 assessment uses the host token and requires manual enrollment'
    "[host:linux-lab]`naddress=192.0.2.99`nmanagement=ssh`nport=2200`ncredential=test-ssh`nelevation=sudo" |
        Set-Content -LiteralPath $config -Encoding ascii
    $output = (& $exe --review) -join " "
    if ($LASTEXITCODE -ne 0 -or $output -notmatch 'SSH port 2200' -or $output -notmatch 'No scan started') {
        throw "Unexpected SSH inventory - $output"
    }
    Write-Host 'PASS SSH inventory opens idle'
    $output = (& $exe --host linux-lab --deploy) -join " "
    if ($LASTEXITCODE -eq 0 -or $output -notmatch 'Assess the SSH host before deploying') {
        throw "Untrusted Linux deployment should stop before connecting - $output"
    }
    Write-Host 'PASS Linux deployment requires a previously verified SSH key'
    'invalid setting' | Set-Content -LiteralPath $config -Encoding ascii
    Test-WuFuInventory 'single.invalid' @('--no-config', '--host', 'single.invalid')
    # Finish with a successful process. The preceding negative test intentionally
    # returns 1, which PowerShell CI runners would otherwise propagate.
    $sample = Join-Path $PSScriptRoot '..\wu-fu.conf.SAMPLE'
    if (Select-String -LiteralPath $sample -Pattern '^\s*\[(domain|host|group):' -Quiet) {
        throw 'Public sample must not contain a live inventory.'
    }
    $output = (& $exe --config $sample) -join " "
    if ($LASTEXITCODE -ne 0 -or $output -notmatch 'No scan started' -or $output -match 'Scanning') {
        throw "Expected idle sample configuration - $output"
    }
    Write-Host 'PASS sample opens idle'
} finally {
    Remove-Item -LiteralPath $proof -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $exe, $config, $alternate -ErrorAction SilentlyContinue
    [IO.Directory]::Delete($directory)
}
