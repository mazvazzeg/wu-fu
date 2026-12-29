#Requires -Version 5.1
<#
.SYNOPSIS
Creates an unlinked workstation GPO for WU-FU in the current AD domain.
.DESCRIPTION
Run from Windows PowerShell with GroupPolicy, ActiveDirectory and NetSecurity.
Review the new GPO in Group Policy Management before linking it to a pilot OU.
No existing GPO is updated. No workstation is contacted or restarted.
.PARAMETER ControllerIP
The single, fixed IPv4 address that workstations see for this controller.
.PARAMETER RdaPort
The TCP port configured in wu-fu.conf.
.EXAMPLE
.\New-WuFuGPO.ps1 -ControllerIP 192.168.1.10 -WhatIf
.EXAMPLE
.\New-WuFuGPO.ps1 -ControllerIP 192.168.1.10
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$ControllerIP,

    [ValidateRange(1, 65535)]
    [int]$RdaPort = 54322,

    [ValidatePattern('^[\p{L}\p{N}][\p{L}\p{N} ._()-]{0,99}$')]
    [string]$Name = 'WU-FU - Workstation Management'
)

$ErrorActionPreference = 'Stop'
$ip = $null
if (![Net.IPAddress]::TryParse($ControllerIP, [ref]$ip) -or
    $ip.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or
    $ip.ToString() -ne $ControllerIP -or [Net.IPAddress]::IsLoopback($ip) -or
    $ip.GetAddressBytes()[0] -eq 0 -or $ip.GetAddressBytes()[0] -ge 224) {
    throw 'ControllerIP must be a single unicast IPv4 address, for example 192.168.1.10.'
}
if ($RdaPort -eq 5985) { throw 'Choose an RDA port other than the WinRM port (5985).' }
$Name = $Name.Trim()
$action = "Create an unlinked GPO for automatic WinRM startup, IPv4 listener and Domain inbound TCP 5985 and $RdaPort from $ControllerIP only"
if (!$PSCmdlet.ShouldProcess($Name, $action)) { return }

# Check every dependency before creating a policy. Use the same writable DC
# for the AD, registry and firewall operations to avoid replication delays.
foreach ($command in 'Get-ADDomain','Get-GPO','New-GPO','Set-GPPrefRegistryValue','Set-GPRegistryValue',
    'Open-NetGPO','New-NetFirewallRule','Save-NetGPO') {
    if (!(Get-Command $command -ErrorAction SilentlyContinue)) {
        throw "Missing $command. Install the RSAT Group Policy and AD DS tools and check NetSecurity."
    }
}
$domain = Get-ADDomain -Current LoggedOnUser
$dc = @{ Domain = $domain.DNSRoot; Server = $domain.PDCEmulator }
if (!$dc.Domain -or !$dc.Server) { throw 'Cannot determine the domain and its PDC emulator.' }
if (Get-GPO -All @dc | Where-Object { $_.DisplayName -eq $Name }) {
    throw "GPO '$Name' already exists. Review it in Group Policy Management or choose a different -Name."
}

$gpo = New-GPO @dc -Name $Name -Comment "WU-FU workstation access from $ControllerIP. Review before linking."
try {
    # Start=2 selects automatic startup at the next boot.
    Set-GPPrefRegistryValue @dc -Guid $gpo.Id -Context Computer -Action Update -Type DWord -Value 2 `
        -Key 'HKLM\SYSTEM\CurrentControlSet\Services\WinRM' -ValueName Start | Out-Null
    $listener = 'HKLM\Software\Policies\Microsoft\Windows\WinRM\Service'
    Set-GPRegistryValue @dc -Guid $gpo.Id -Key $listener -ValueName AllowAutoConfig -Type DWord -Value 1 | Out-Null
    Set-GPRegistryValue @dc -Guid $gpo.Id -Key $listener -ValueName IPv4Filter -Type String -Value '*' | Out-Null
    Set-GPRegistryValue @dc -Guid $gpo.Id -Key $listener -ValueName IPv6Filter -Type String -Value '' | Out-Null

    $session = Open-NetGPO -PolicyStore "$($dc.Domain)\$Name" -DomainController $dc.Server
    if (!$session) { throw 'Cannot open the firewall policy session.' }
    $rule = @{
        GPOSession = $session
        Direction = 'Inbound'
        Profile = 'Domain'
        Protocol = 'TCP'
        RemoteAddress = $ControllerIP
        Action = 'Allow'
        Enabled = 'True'
    }
    New-NetFirewallRule @rule -Name 'WU-FU-GPO-WinRM' -DisplayName 'WU-FU - WinRM' -LocalPort 5985 | Out-Null
    New-NetFirewallRule @rule -Name 'WU-FU-GPO-RDA' -DisplayName 'WU-FU - RDA' -LocalPort $RdaPort `
        -Program '%ProgramFiles%\wu-fu-rda\wu-fu-rda.exe' | Out-Null
    Save-NetGPO -GPOSession $session
}
catch {
    throw "GPO '$Name' ($($gpo.Id)) is incomplete. Leave it unlinked and inspect it in Group Policy Management. $($_.Exception.Message)"
}
Write-Host "Created '$Name' in $($dc.Domain). Review it before linking to a workstation OU."
$gpo
