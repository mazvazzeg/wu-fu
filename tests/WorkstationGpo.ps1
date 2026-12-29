# Windows PowerShell 5.1. All directory, GPO and firewall operations are simulated.
$ErrorActionPreference = 'Stop'
$helper = Join-Path $PSScriptRoot '..\docs\New-WuFuGPO.ps1'
$seen = @{ Created = 0; Saved = 0; Policy = @{}; Rules = @{} }
$id = [guid]::NewGuid()
function Get-ADDomain {
    param($Current)
    if ($Current -ne 'LoggedOnUser') { throw 'Unexpected domain selection' }
    return @{ DNSRoot = 'example.test'; PDCEmulator = 'dc.example.test' }
}
function Get-GPO {
    param([switch]$All, $Domain, $Server)
    if (!$All -or $Domain -ne 'example.test' -or $Server -ne 'dc.example.test') { throw 'Unexpected lookup' }
    if ($seen.Existing) { @{ DisplayName = 'WU-FU - Workstation Management' } }
}
function New-GPO {
    param($Name, $Comment, $Domain, $Server)
    $seen.Created++
    $seen.Name = $Name
    [pscustomobject]@{ Id = $id; DisplayName = $Name }
}
function Set-GPPrefRegistryValue {
    param($Guid, $Context, $Key, $ValueName, $Type, $Action, $Value, $Domain, $Server)
    if ($Guid -ne $id -or $Context -ne 'Computer' -or $Key -ne 'HKLM\SYSTEM\CurrentControlSet\Services\WinRM' -or
        $ValueName -ne 'Start' -or $Type -ne 'DWord' -or $Action -ne 'Update' -or $Value -ne 2) {
        throw 'Incorrect WinRM startup preference'
    }
    $seen.Startup = $true
}
function Set-GPRegistryValue {
    param($Guid, $Key, $ValueName, $Type, $Value, $Domain, $Server)
    if ($Guid -ne $id -or $Key -ne 'HKLM\Software\Policies\Microsoft\Windows\WinRM\Service') {
        throw 'Wrong listener policy'
    }
    $seen.Policy[$ValueName] = "$Type/$Value"
}
function Open-NetGPO {
    param($PolicyStore, $DomainController)
    if ($PolicyStore -ne "example.test\$($seen.Name)" -or $DomainController -ne 'dc.example.test') {
        throw 'Wrong firewall store'
    }
    'test-session'
}
function New-NetFirewallRule {
    param($GPOSession, $Name, $DisplayName, $Profile, $RemoteAddress, $Protocol, $LocalPort,
        $Enabled, $Direction, $Action, $Program)
    if ($GPOSession -ne 'test-session' -or $Profile -ne 'Domain' -or $Protocol -ne 'TCP' -or
        $RemoteAddress -ne '192.0.2.10' -or $Enabled -ne 'True' -or $Direction -ne 'Inbound' -or $Action -ne 'Allow') {
        throw 'Incorrect firewall scope'
    }
    $seen.Rules[[string]$LocalPort] = $Program
}
function Save-NetGPO {
    param($GPOSession)
    if ($GPOSession -ne 'test-session') { throw 'Unexpected firewall session' }
    if ($seen.Fail) { throw 'Simulated firewall failure' }
    $seen.Saved++
}
function New-GPLink { throw 'The helper must never link a GPO' }
function Remove-GPO { throw 'The helper must never remove a GPO' }

& $helper -ControllerIP 192.0.2.10 -WhatIf
foreach ($bad in '*','192.0.2.0/24','127.0.0.1','0.0.0.0','::1','192.0.2.1,192.0.2.2','224.0.0.1') {
    try { & $helper -ControllerIP $bad; throw "Accepted $bad" }
    catch { if ($_.Exception.Message -notlike 'ControllerIP must*') { throw } }
}
$seen.Existing = $true
try { & $helper -ControllerIP 192.0.2.10; throw 'Existing GPO accepted' }
catch { if ($_.Exception.Message -notlike '*already exists*') { throw } }
if ($seen.Created) { throw 'Preview, bad addresses and name conflicts must never create a GPO' }
$seen.Existing = $false
$result = & $helper -ControllerIP 192.0.2.10
if ($result.Id -ne $id -or $seen.Created -ne 1 -or $seen.Saved -ne 1 -or !$seen.Startup -or
    $seen.Policy.Count -ne 3 -or $seen.Policy.AllowAutoConfig -ne 'DWord/1' -or
    $seen.Policy.IPv4Filter -ne 'String/*' -or $seen.Policy.IPv6Filter -ne 'String/' -or
    $seen.Rules.Count -ne 2 -or !$seen.Rules.ContainsKey('5985') -or
    $seen.Rules['54322'] -ne '%ProgramFiles%\wu-fu-rda\wu-fu-rda.exe') { throw 'Unexpected workstation policy' }
$seen.Rules.Clear()
$null = & $helper -ControllerIP 192.0.2.10 -Name 'WU-FU Pilot' -RdaPort 55110
if ($seen.Name -ne 'WU-FU Pilot' -or !$seen.Rules.ContainsKey('55110')) { throw 'Custom options ignored' }
$seen.Fail = $true
try { & $helper -ControllerIP 192.0.2.10; throw 'Firewall failure ignored' }
catch { if ($_.Exception.Message -notlike '*incomplete*unlinked*Simulated firewall failure*') { throw } }
Write-Host 'PASS simulated workstation GPO, controller scope, conflict handling and failure reporting'
