# Run enrollment checks and simulated setup against synthetic service inventory.
$ErrorActionPreference = 'Stop'
$text = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '..\wu-fu.Native\Modules\Ad\Bootstrap.ps1')
$setup = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '..\Shared\AgentSetup.ps1')
$text = $text.Replace('# AGENT SETUP', $setup)
$text = (($text -split "\n").Trim() -join "$([char]10)")
foreach ($omit in 'INSTALL','UNINSTALL') {
    $start = $text.IndexOf("# BEGIN $omit")
    $source = $text.Remove($start, $text.IndexOf("# END $omit") - $start)
    $null = [scriptblock]::Create($source)
    if ([Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($source)).Length -gt 32000) {
        throw 'Embedded script exceeds Windows command-line limit.'
    }
}
$ast = [scriptblock]::Create($text).Ast
$assignment = $ast.Find({param($node)
    $node -is [Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -eq '$enrollment'
}, $true)
$code = $assignment.Right.Extent.Text
$check = [scriptblock]::Create($code.Substring(1, $code.Length - 2))

$owner = 'A' * 64
$pin = 'B' * 64
$other = 'C' * 64
$version = '0.1.0.1'
$inventory = @{Owner=$owner; Agent=$pin; Port=54322; Address='192.0.2.1'}
$request = @{Owner=$owner; Agent=$pin; Port=54322; Address='192.0.2.1'; Version='0.1.0.2'}
$present = $true

function Get-CimInstance {
    if ($present) {
        @{StartName='LocalSystem'; PathName=('"'+$env:ProgramFiles+'\wu-fu-rda\wu-fu-rda.exe" --service'); State='Running'}
    }
}
function Test-Path { $present }
function Get-Item { @{Attributes=0; VersionInfo=@{FileVersion=$version}} }
function Get-Content { $inventory | ConvertTo-Json }
function Test-Decision([string]$action, [string]$expected = '') {
    $request.Action = $action
    $failure = ''
    try { $null = & $check $request $null }
    catch { $failure = $_.Exception.Message }
    if (($expected -and !$failure.StartsWith($expected)) -or (!$expected -and $failure)) {
        throw "$action expected '$expected', received '$failure'"
    }
    Write-Output "PASS $action $expected"
}

Test-Decision Inspect
Test-Decision Assess
Test-Decision Pair
Test-Decision Deploy 'Existing RDA'
Test-Decision Upgrade
Test-Decision Repair
$request.Owner = $other
Test-Decision Assess 'Another controller'
Test-Decision Pair 'Another controller'
Test-Decision Upgrade 'Another controller'
Test-Decision Repair 'Another controller'
Test-Decision Uninstall 'Another controller'
$request.Previous = $other
Test-Decision Reset 'Owner mismatch'
$request.Previous = $owner
Test-Decision Reset
$request.Owner = $owner
$request.Agent = $other
Test-Decision Repair 'Agent pin changed'
Test-Decision Uninstall 'Agent pin changed'
$request.Agent = $pin
$version = '0.1.0.3'
Test-Decision Upgrade 'Refusing RDA downgrade'
Test-Decision Reset 'Refusing RDA downgrade'
$present = $false
if ((& $check (@{ Action='Assess' }) $null) -ne 'Absent') { throw 'Expected missing agent assessment' }
Test-Decision Pair 'No enrolled agent'
Test-Decision Deploy
Test-Decision Repair 'No verifiable enrollment'

# Fresh local installation runs the same target block with a release folder.
# Stub every system mutation, including the native rollback operations.
& {
    $scriptText = $check.ToString().Replace('[IO.Directory]::Delete($dir)', '$null')
    $scriptText = $scriptText.Replace('& "$env:SystemRoot\System32\sc.exe" delete $name', '$null')
    $install = [scriptblock]::Create($scriptText)
    $observed = @{}
    function Get-FileHash { @{Hash='expected'} }
    function Get-NetFirewallRule {}
    function Find-NetRoute {
        param($RemoteIPAddress)
        if ($RemoteIPAddress -ne '192.0.2.10' -or !$detect) { throw 'Unexpected route lookup' }
        foreach ($index in $interfaces) { [pscustomobject]@{InterfaceIndex=$index} }
    }
    function Get-NetConnectionProfile {
        param($InterfaceIndex)
        if ($InterfaceIndex -ne 7) { throw 'Unexpected interface' }
        foreach ($category in $categories) { [pscustomobject]@{NetworkCategory=$category} }
    }
    $detect = $false
    function New-Item { $observed.created = $true }
    function New-SelfSignedCertificate {
        param($KeyExportPolicy,$NotAfter)
        $observed.expires = $NotAfter
        $observed.policy = $KeyExportPolicy
        @{RawData=[byte[]](1,2,3)}
    }
    function Set-Content { process { $observed.config = $_ | ConvertFrom-Json } }
    function Copy-Item { param($LiteralPath,$Destination); $observed.copy = $Destination }
    function New-Service { param($BinaryPathName); $observed.service = $BinaryPathName }
    function New-NetFirewallRule {
        param($Profile,$RemoteAddress,$LocalPort,$Program)
        $observed.rule = "$Profile $RemoteAddress $LocalPort $Program"
    }
    function Start-Service { param($Name); $observed.start = $Name }
    function Remove-NetFirewallRule {}
    function Remove-Item {}
    $fresh = @{Action='Deploy';Owner=$owner;Port=45123;Address='192.0.2.10';Hash='wrong';Months=18}
    try { & $install $fresh 'C:\release'; throw 'Bad checksum accepted' }
    catch { if ($_.Exception.Message -notlike 'Transfer checksum mismatch*' -or $observed.Count) { throw } }
    $fresh.Hash = 'expected'
    $result = & $install $fresh 'C:\release'
    $binary = "$env:ProgramFiles\wu-fu-rda\wu-fu-rda.exe"
    if ($result -notmatch '^[A-F0-9]{64}$' -or $observed.config.Agent -ne $result -or
        [Math]::Abs(($observed.expires - (Get-Date).AddMonths(18)).TotalSeconds) -gt 30 -or
        $observed.config.Owner -ne $owner -or $observed.config.Port -ne $fresh.Port -or
        $observed.config.Address -ne $fresh.Address -or $observed.policy -ne 'NonExportable' -or
        $observed.copy -ne $binary -or $observed.service -ne ('"' + $binary + '" --service') -or
        $observed.start -ne 'wu-fu-rda' -or $observed.rule -ne "Domain 192.0.2.10 45123 $binary") {
        throw 'Incorrect installation, certificate, pairing or firewall scope'
    }
    Write-Output 'PASS simulated fresh install, checksum, controller pin, service and restricted firewall'
    $fresh.Local = $true
    function Test-WuFuProfile($expected) {
        $observed.Clear()
        $null = & $install $fresh 'C:\release'
        if ($observed.config.FirewallProfile -ne $expected -or $observed.rule -ne "$expected 192.0.2.10 45123 $binary") {
            throw "Incorrect manual firewall scope for $expected"
        }
    }
    foreach ($profileName in 'Private','Public','Domain','Domain,Private','Any') {
        $fresh.FirewallProfile = $profileName
        Test-WuFuProfile $profileName
    }
    $fresh.FirewallProfile = $null
    $detect = $true
    # Find-NetRoute returns the local address and the route on the same interface.
    $interfaces = 7,7
    foreach ($categories in 'DomainAuthenticated','Private','Public') {
        Test-WuFuProfile ($categories -replace 'DomainAuthenticated','Domain')
    }
    foreach ($case in @(@{nic=@();net='Private'},@{nic=7,9;net='Public'},@{nic=7;net=@()},
        @{nic=7;net='Unknown'},@{nic=7;net='Public','Private'})) {
        $interfaces = $case.nic
        $categories = $case.net
        $observed.Clear()
        try { & $install $fresh 'C:\release'; throw 'Ambiguous detection accepted' }
        catch { if ($_.Exception.Message -notlike '*--firewall-profile*' -or $observed.Count) { throw } }
    }
    Write-Output 'PASS route-based and explicit local firewall profiles, controller scope and safe detection failures'
}

# Exercise the full upgrade path with a real sharing lock on a temporary file.
# All system changes are mocked, including native rollback commands.
$guardFile = [IO.Path]::GetTempFileName()
try {
    & {
        $present = $true
        $version = '0.1.0.1'
        $scriptText = $check.ToString().Replace('[IO.Directory]::Delete($dir)', '$null')
        $scriptText = $scriptText.Replace('& "$env:SystemRoot\System32\sc.exe" delete $name', '$null')
        $scriptText = $scriptText.Replace('[IO.File]::Open($settings,', '[IO.File]::Open($guardFile,')
        $upgrade = [scriptblock]::Create($scriptText)
        $cert = @{RawData=[byte[]](1,2,3);HasPrivateKey=$true;NotAfter=(Get-Date).AddDays(10)}
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $agentPin = [BitConverter]::ToString($sha.ComputeHash($cert.RawData)).Replace('-','') }
        finally { $sha.Dispose() }
        $inventory = @{Owner=$owner; Agent=$agentPin; Port=45123; Address='192.0.2.10'}
        $update = $inventory.Clone()
        $update.Local = $true
        $update.Action = 'Upgrade'
        $update.Hash = 'expected'
        $update.Version = '0.1.0.2'
        $calls = [Collections.Generic.List[string]]::new()
        $proofCopies = [Collections.Generic.List[string]]::new()
        $failStart = $false
        $binary = "$env:ProgramFiles\wu-fu-rda\wu-fu-rda.exe"
        function Get-ChildItem { $cert }
        function Get-FileHash { @{Hash='expected'} }
        function Get-NetFirewallRule { @{DisplayName='wu-fu RDA'} }
        function Get-NetFirewallApplicationFilter { process { @{Program=$binary} } }
        function New-SelfSignedCertificate { throw 'Unexpected replacement key' }
        function New-NetFirewallRule { throw 'Unexpected firewall change' }
        function Set-Content { throw 'Unexpected settings write' }
        function Remove-Item { throw 'Unexpected deletion' }
        function Copy-Item {
            param($LiteralPath,$Destination)
            if ($Destination -eq $binary) { $calls.Add([IO.Path]::GetFileName($LiteralPath)) }
            elseif ($Destination -like '*\wu-fu-sha256sums.txt*') { $proofCopies.Add([IO.Path]::GetFileName($LiteralPath)) }
            elseif ($Destination -notin 'C:\stage\previous.exe','C:\stage\previous.json') { throw 'Unexpected target' }
        }
        function Stop-Service { $calls.Add('stop') }
        function Start-Service {
            $calls.Add('start')
            if ($failStart -and $calls.Count -eq 3) { throw 'Simulated startup failure' }
        }
        $lock = [IO.File]::OpenRead($guardFile)
        try {
            try { & $upgrade $update 'C:\stage'; throw 'Busy RDA was stopped' }
            catch { if ($_.Exception.Message -notlike 'RDA busy*' -or $calls.Count) { throw } }
        } finally { $lock.Dispose() }
        $proofCopies.Clear()
        $result = & $upgrade $update 'C:\stage'
        if ($result -ne $agentPin -or ($calls -join ',') -ne 'stop,wu-fu-rda.exe,start') { throw "Unexpected upgrade $result $calls" }
        if (($proofCopies -join ',') -ne 'wu-fu-sha256sums.txt,wu-fu-sha256sums.txt.sig,wu-fu-sha256sums.txt,wu-fu-sha256sums.txt.sig') { throw 'Missing release proofs' }
        $proofCopies.Clear()
        $calls.Clear()
        $failStart = $true
        try { & $upgrade $update 'C:\stage'; throw 'Expected upgrade failure' }
        catch {
            if (($proofCopies | Select-Object -Last 2) -join ',' -ne 'wu-fu-sha256sums.txt.old,wu-fu-sha256sums.txt.sig.old' -or $_.Exception.Message -ne 'Simulated startup failure' -or
                ($calls -join ',') -ne 'stop,wu-fu-rda.exe,start,previous.exe,start') { throw }
        }
        $calls.Clear()
        $version = $update.Version
        if ((& $upgrade $update 'C:\stage') -ne 'Current' -or $calls.Count) { throw 'Current build was replaced' }
        Write-Output 'PASS simulated local upgrade, active job protection, preserved pairing, rollback and repeat'

        # A domain 0.1.5 installation has no signed manifest or signature to back up.
        function Test-Path { param($LiteralPath); $LiteralPath -notlike '*\wu-fu-sha256sums.txt*' }
        $version = '0.1.5.85'
        $update.Version = '0.2.0.91'
        $update.Local = $false
        $failStart = $false
        $proofCopies.Clear()
        $null = & $upgrade $update $null
        if ($calls.Count -or $proofCopies.Count) { throw 'Upgrade preflight changed the legacy service' }
        $result = & $upgrade $update 'C:\stage'
        if ($result -ne $agentPin -or ($calls -join ',') -ne 'stop,wu-fu-rda.exe,start' -or
            ($proofCopies -join ',') -ne 'wu-fu-sha256sums.txt,wu-fu-sha256sums.txt.sig') {
            throw 'Legacy domain upgrade did not retain the pairing and install the new signed files'
        }
        Write-Output 'PASS simulated domain upgrade from 0.1.5 without installed signature files'

        # A missing rule is recreated from saved settings, even if the network has changed.
        function Get-NetFirewallRule {}
        function Find-NetRoute { throw 'Upgrade should never reselect a profile' }
        function New-NetFirewallRule {
            param($Profile,$RemoteAddress,$LocalPort,$Program)
            $calls.Add("$Profile $RemoteAddress $LocalPort $Program")
        }
        $update.Local = $true
        foreach ($expected in 'Domain','Private','Domain,Private','Public','Any') {
            if ($expected -eq 'Private') { $inventory.PrivateFirewall = $true }
            elseif ($expected -ne 'Domain') { $inventory.FirewallProfile = $expected }
            $calls.Clear()
            $null = & $upgrade $update 'C:\stage'
            if ($calls.Count -ne 4 -or $calls[2] -ne "$expected 192.0.2.10 45123 $binary") {
                throw "Incorrect restored firewall rule for $expected"
            }
        }
        Write-Output 'PASS upgrade restores missing rules with saved and legacy firewall profiles'
    }
} finally { [IO.File]::Delete($guardFile) }

# Successful uninstall must touch only the verified agent and named resources.
# Replace every external operation in this synthetic session.
$present = $true
$request.Action = 'Uninstall'
$script:removed = [Collections.Generic.List[string]]::new()
function Get-NetFirewallRule { @{DisplayName='wu-fu RDA'} }
function Get-NetFirewallApplicationFilter { process { @{Program="$env:ProgramFiles\wu-fu-rda\wu-fu-rda.exe"} } }
function Get-ChildItem { param($LiteralPath,[switch]$Force); if ($LiteralPath -eq "$env:ProgramFiles\wu-fu-rda") { 'keep.txt' } }
function Test-Path { $true }
function Stop-Service { $script:removed.Add('stop') }
function Invoke-CimMethod { $script:present = $false; $script:removed.Add('service'); @{ReturnValue=0} }
function Remove-NetFirewallRule { $script:removed.Add('rule') }
function Remove-Item { param($LiteralPath,[switch]$Force); $script:removed.Add([IO.Path]::GetFileName($LiteralPath)) }
$mock = [scriptblock]::Create($check.ToString().Replace('[IO.Directory]::Delete($dir)', 'throw "Unexpected directory deletion"'))
$result = & $mock $request $null
if ($result -ne 'Removed' -or ($removed -join ',') -ne 'stop,service,rule,wu-fu-rda.exe,wu-fu-sha256sums.txt,wu-fu-sha256sums.txt.sig,install.receipt,install.receipt.tmp,rda.log,rda.log.1,agent.json') {
    throw "Unexpected uninstall $result $removed"
}
Write-Output 'PASS simulated paired removal preserves other files'

& {
    $script:present = $true
    $removed.Clear()
    $version = '0.1.5.85'
    function Test-Path {
        param($LiteralPath)
        $LiteralPath -notlike '*\wu-fu-sha256sums.txt*' -and $LiteralPath -notlike '*\rda.log*'
    }
    function Copy-Item { throw 'Uninstall must not stage a package' }
    function Get-FileHash { throw 'Uninstall must not hash an update package' }
    $result = & $mock $request $null
    if ($result -ne 'Removed' -or ($removed -join ',') -ne 'stop,service,rule,wu-fu-rda.exe,install.receipt,install.receipt.tmp,agent.json') {
        throw "Unexpected legacy removal $result $removed"
    }
    Write-Output 'PASS simulated paired domain removal of 0.1.5 without a replacement package'
}

# The local path also removes the matching machine certificate and private key.
$guardFile = [IO.Path]::GetTempFileName()
try {
    $script:present = $true
    $removed.Clear()
    $cert = @{RawData=[byte[]](3,2,1); FriendlyName='wu-fu RDA'; Thumbprint='TESTKEY'}
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $inventory.Agent = [BitConverter]::ToString($sha.ComputeHash($cert.RawData)).Replace('-','') }
    finally { $sha.Dispose() }
    $request.Agent = $inventory.Agent
    $request.Local = $true
    function Get-ChildItem {
        param($LiteralPath,[switch]$Force)
        if ($LiteralPath -eq "$env:ProgramFiles\wu-fu-rda") { 'keep.txt' }
        else { $cert; @{RawData=[byte[]](9);FriendlyName='wu-fu RDA';Thumbprint='OTHER'} }
    }
    function Remove-Item {
        param($LiteralPath,[switch]$Force,[switch]$DeleteKey)
        if ($DeleteKey -and $LiteralPath -ne 'Cert:\LocalMachine\My\TESTKEY') { throw 'Unexpected certificate' }
        $script:removed.Add([IO.Path]::GetFileName($LiteralPath))
    }
    $localRemove = [scriptblock]::Create($mock.ToString().Replace('[IO.File]::Open($settings,', '[IO.File]::Open($guardFile,'))
    $result = & $localRemove $request $null
    if ($result -ne 'Removed' -or ($removed -join ',') -ne 'stop,service,rule,TESTKEY,wu-fu-rda.exe,wu-fu-sha256sums.txt,wu-fu-sha256sums.txt.sig,install.receipt,install.receipt.tmp,rda.log,rda.log.1,agent.json') {
        throw "Unexpected local uninstall $result $removed"
    }
    Write-Output 'PASS simulated local removal deletes only the paired certificate and agent resources'
} finally { [IO.File]::Delete($guardFile) }
