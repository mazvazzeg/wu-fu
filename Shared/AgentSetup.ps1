$enrollment = {
    param($r,$stage)
    $ErrorActionPreference = 'Stop'
    $name = 'wu-fu-rda'
    $dir = Join-Path $env:ProgramFiles $name
    $exe = Join-Path $dir 'wu-fu-rda.exe'
    $settings = Join-Path $dir 'agent.json'
    $proof = 'wu-fu-sha256sums.txt','wu-fu-sha256sums.txt.sig'
    $command = '"' + $exe + '" --service'
    $mutex = [Threading.Mutex]::new($false,'Global\wu-fu-rda-enroll')
    if (!$mutex.WaitOne(0)) { throw 'Another enrollment is in progress.' }
    try {
        $svc = Get-CimInstance Win32_Service -Filter "Name='wu-fu-rda'"
        $exists = Test-Path -LiteralPath $dir
        if ($svc -and ($svc.PathName -ne $command -or $svc.StartName -ne 'LocalSystem')) {
            throw 'Unrecognized service path or account. Inspect manually.'
        }
        foreach ($path in @($dir,$settings,$exe,"$dir\$($proof[0])","$dir\$($proof[1])")) {
            if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Refusing redirected agent paths.'
            }
        }
        $old = $null
        $installed = $null
        if (Test-Path -LiteralPath $settings) {
            $old = Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json
            if ($old.Owner -isnot [string] -or $old.Owner -notmatch '^[A-F0-9]{64}$') { throw 'Unverifiable agent owner. Inspect manually.' }
        }
        if (Test-Path -LiteralPath $exe) { $installed = (Get-Item -LiteralPath $exe).VersionInfo.FileVersion }
        if ($r.Action -eq 'Inspect') {
            if (!$exists -and !$svc) { return 'RDA absent' }
            return "Service=$($svc.State) Version=$installed Owner=$($old.Owner) Agent=$($old.Agent) Port=$($old.Port) Address=$($old.Address)"
        }
        if ($r.Action -eq 'Assess' -and !$exists -and !$svc) { return 'Absent' }
        if ($r.Action -in 'Pair','Assess') {
            if (!$svc -or !$old) { throw 'No enrolled agent. Inspect before deployment.' }
            if ($old.Owner -ne $r.Owner) { throw 'Another controller owns this agent. Skipped.' }
            if ($old.Port -ne $r.Port) { throw 'Agent port differs. Check configuration.' }
            if ($old.Agent -isnot [string] -or $old.Agent -notmatch '^[A-F0-9]{64}$') { throw 'Invalid agent pin.' }
            if ($r.Action -eq 'Assess' -and $svc.State -ne 'Running') { throw 'Service is not running. Inspect before repair.' }
            return $old.Agent
        }
        function Get-WuFuPin($cert) {
            $sha = [Security.Cryptography.SHA256]::Create()
            try { [BitConverter]::ToString($sha.ComputeHash($cert.RawData)).Replace('-','') }
            finally { $sha.Dispose() }
        }
        function Stop-WuFuService {
            $guard = $null
            if ($r.Local) {
                try { $guard = [IO.File]::Open($settings,'Open','ReadWrite','Read') }
                catch { throw 'RDA busy or settings locked. Finish update jobs before maintenance.' }
            }
            try { Stop-Service -Name $name -ErrorAction Stop }
            finally { if ($guard) { $guard.Dispose() } }
        }
        # BEGIN UNINSTALL
        if ($r.Action -eq 'Uninstall') {
            if (!$old -or $r.Owner -ne $old.Owner) { throw 'Another controller owns this agent or ownership is unknown.' }
            if ($r.Agent -notmatch '^[A-F0-9]{64}$' -or $r.Agent -ne $old.Agent) { throw 'Agent pin changed. Inspect manually.' }
            if ($old.Port -ne $r.Port) { throw 'Configured port differs. Inspect manually.' }
            $rule = Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue
            if ($rule -and ($rule.DisplayName -ne 'wu-fu RDA' -or [Environment]::ExpandEnvironmentVariables(($rule | Get-NetFirewallApplicationFilter).Program) -ne $exe)) {
                throw 'Firewall rule name collision. Inspect manually.'
            }
            $key = Get-ChildItem Cert:\LocalMachine\My | Where-Object { (Get-WuFuPin $_) -eq $r.Agent }
            if ($key -and $key.FriendlyName -ne 'wu-fu RDA') { throw 'Unexpected certificate name. Inspect manually.' }
            if ($svc) {
                if ($svc.State -ne 'Stopped') { Stop-WuFuService }
                $deleted = Invoke-CimMethod -InputObject $svc -MethodName Delete
                if ($deleted.ReturnValue -ne 0) { throw "Cannot delete RDA service. Windows error $($deleted.ReturnValue)." }
                if (Get-CimInstance Win32_Service -Filter "Name='wu-fu-rda'") { throw 'Service deletion is pending. Inspect before retry.' }
            }
            if ($rule) { Remove-NetFirewallRule -Name $name }
            if ($key) { Remove-Item -LiteralPath "Cert:\LocalMachine\My\$($key.Thumbprint)" -DeleteKey }
            if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe -Force }
            foreach ($file in ($proof + 'install.receipt' + 'install.receipt.tmp' + 'rda.log' + 'rda.log.1')) {
                $receipt = Join-Path $dir $file
                if (Test-Path -LiteralPath $receipt) { Remove-Item -LiteralPath $receipt -Force }
            }
            Remove-Item -LiteralPath $settings -Force
            if (!(Get-ChildItem -LiteralPath $dir -Force)) { [IO.Directory]::Delete($dir) }
            return 'Removed'
        }
        # END UNINSTALL
        # BEGIN INSTALL
        if ($r.Owner -notmatch '^[A-F0-9]{64}$' -or $r.Address -notmatch '^[0-9.]+$') { throw 'Invalid controller.' }
        if ($r.Action -eq 'Deploy') {
            if ($exists -or $svc) { throw 'Existing RDA left untouched. Use --inspect before recovery.' }
        } elseif ($r.Action -in 'Repair','Reset','Upgrade') {
            if (!$old) { throw 'No verifiable enrollment. Inspect manually.' }
            if ($r.Action -eq 'Reset') {
                if ($old.Owner -ne $r.Previous) { throw 'Owner mismatch. Inspect again before reset.' }
            } else {
                if ($old.Owner -ne $r.Owner) { throw 'Another controller owns this agent. Skipped.' }
                if ($r.Agent -and $old.Agent -ne $r.Agent) { throw 'Agent pin changed. Inspect before explicit reset.' }
                if ($old.Port -ne $r.Port) { throw 'Configured port differs. Specify the installed port.' }
                if ($old.Address -ne $r.Address) { throw 'Controller address changed. Inspect before reset.' }
            }
            if ($installed -and [version]$installed -gt [version]$r.Version) { throw 'Refusing RDA downgrade.' }
            if ($r.Local -and $r.Action -eq 'Upgrade' -and $svc -and $installed -and [version]$installed -eq [version]$r.Version) {
                if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ne $r.Hash) { throw 'Installed build has a different checksum. Inspect manually.' }
                return 'Current'
            }
            if ($r.Action -eq 'Upgrade' -and (!$svc -or !$r.Agent -or !$installed -or [version]$installed -ge [version]$r.Version)) {
                throw 'Agent state changed. Retry inspection.'
            }
        } else { throw 'Invalid enrollment action.' }
        # First pass is read-only. Recheck under the mutex after transferring the file.
        if (!$stage) { return }
        $incoming = Join-Path $stage 'wu-fu-rda.exe'
        if ((Get-FileHash -LiteralPath $incoming -Algorithm SHA256).Hash -ne $r.Hash) { throw 'Transfer checksum mismatch.' }
        $newKey = $null
        $rule = $null
        $created = $false
        $wasRunning = $svc.State -eq 'Running'
        $replace = $r.Action -in 'Deploy','Reset'
        function Get-WuFuProfile($saved) {
            if ($saved.FirewallProfile) { return $saved.FirewallProfile }
            if ($saved.PrivateFirewall) { return 'Private' }
            'Domain'
        }
        $ruleProfile = if ($replace) { 'Domain' } else { Get-WuFuProfile $old }
        if ($r.Local -and $r.Action -eq 'Deploy') {
            $ruleProfile = $r.FirewallProfile
            if (!$ruleProfile) {
                try {
                    $indices = @(Find-NetRoute -RemoteIPAddress $r.Address | Select-Object -ExpandProperty InterfaceIndex -Unique)
                    if ($indices.Count -ne 1) { throw 'No unique route.' }
                    $profiles = @(Get-NetConnectionProfile -InterfaceIndex $indices[0])
                    if ($profiles.Count -ne 1) { throw 'No unique network profile.' }
                    $ruleProfile = [string]$profiles[0].NetworkCategory
                    if ($ruleProfile -eq 'DomainAuthenticated') { $ruleProfile = 'Domain' }
                    if ($ruleProfile -notin 'Domain','Private','Public') { throw 'Unknown network category.' }
                } catch {
                    throw "Cannot detect the firewall profile for $($r.Address). Specify --firewall-profile. $($_.Exception.Message)"
                }
            }
        }
        if (!$replace) {
            $valid = Get-ChildItem Cert:\LocalMachine\My | Where-Object {
                $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) -and (Get-WuFuPin $_) -eq $old.Agent
            }
            if (!$valid -and $r.Action -ne 'Repair') { throw 'RDA key missing or expired. Use --repair.' }
        }
        $firewall = Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue
        if ($firewall -and (!$old -or $firewall.DisplayName -ne 'wu-fu RDA' -or
            [Environment]::ExpandEnvironmentVariables(($firewall | Get-NetFirewallApplicationFilter).Program) -ne $exe)) { throw 'Firewall rule name collision.' }
        if (!$exists) { New-Item -ItemType Directory -Path $dir | Out-Null }
        $hadExe = Test-Path -LiteralPath $exe
        foreach ($f in $proof) {
            if (Test-Path -LiteralPath "$dir\$f") { Copy-Item -LiteralPath "$dir\$f" -Destination "$stage\$f.old" }
        }
        if ($hadExe) { Copy-Item -LiteralPath $exe -Destination "$stage\previous.exe" }
        if ($old -and $r.Action -ne 'Upgrade') { Copy-Item -LiteralPath $settings -Destination "$stage\previous.json" }
        if ($wasRunning -and $r.Action -eq 'Upgrade') { Stop-WuFuService }
        try {
            if ($replace -or !$valid) {
                $months = [int]$r.Months
                if ($months -lt 1 -or $months -gt 120) { throw 'Invalid certificate lifetime.' }
                $newKey = New-SelfSignedCertificate -DnsName $env:COMPUTERNAME -FriendlyName 'wu-fu RDA' -Type SSLServerAuthentication -KeyAlgorithm RSA -KeyLength 3072 -KeyExportPolicy NonExportable -HashAlgorithm SHA256 -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddMonths($months)
            }
            if ($wasRunning -and $r.Action -ne 'Upgrade') { Stop-WuFuService }
            if ($replace) {
                $config = [pscustomobject]@{ Owner=$r.Owner; Agent=(Get-WuFuPin $newKey); Port=$r.Port; Address=$r.Address; FirewallProfile=$ruleProfile }
            } else {
                $config = $old
                if ($newKey) { $config.Agent = Get-WuFuPin $newKey }
            }
            if ($newKey) { $config | ConvertTo-Json | Set-Content -LiteralPath $settings -Encoding UTF8 }
            foreach ($f in $proof) { Copy-Item -LiteralPath "$stage\$f" -Destination "$dir\$f" -Force }
            Copy-Item -LiteralPath $incoming -Destination $exe -Force
            if (!$svc) {
                New-Service -Name $name -DisplayName 'wu-fu Remote Deployment Agent' -BinaryPathName $command -StartupType Automatic | Out-Null
                $created = $true
            }
            if (!$firewall -or $replace) {
                if ($firewall) { Remove-NetFirewallRule -Name $name }
                $rule = New-NetFirewallRule -Name $name -DisplayName 'wu-fu RDA' -Direction Inbound -Action Allow -Profile $ruleProfile -Protocol TCP -LocalPort $r.Port -RemoteAddress $r.Address -Program $exe
            }
            Start-Service -Name $name
            return $config.Agent
        } catch {
            $failure = $_
            $ErrorActionPreference = 'SilentlyContinue'
            if ($created) { & "$env:SystemRoot\System32\sc.exe" delete $name | Out-Null }
            if ($rule) { Remove-NetFirewallRule -Name $name }
            if ($firewall -and $replace -and $old) {
                $ruleProfile = Get-WuFuProfile $old
                New-NetFirewallRule -Name $name -DisplayName 'wu-fu RDA' -Direction Inbound -Action Allow -Profile $ruleProfile -Protocol TCP -LocalPort $old.Port -RemoteAddress $old.Address -Program $exe | Out-Null
            }
            if ($hadExe) { Copy-Item -LiteralPath "$stage\previous.exe" -Destination $exe -Force }
            else { Remove-Item -LiteralPath $exe -Force }
            foreach ($f in $proof) {
                if (Test-Path -LiteralPath "$stage\$f.old") { Copy-Item -LiteralPath "$stage\$f.old" -Destination "$dir\$f" -Force }
                else { Remove-Item -LiteralPath "$dir\$f" -Force }
            }
            if (!$old) { Remove-Item -LiteralPath $settings -Force }
            elseif ($newKey) { Copy-Item -LiteralPath "$stage\previous.json" -Destination $settings -Force }
            if ($newKey) { Remove-Item -LiteralPath "Cert:\LocalMachine\My\$($newKey.Thumbprint)" -DeleteKey }
            if (!$exists) { [IO.Directory]::Delete($dir) }
            if ($wasRunning) { Start-Service -Name $name }
            throw $failure
        }
        # END INSTALL
    } finally { $mutex.ReleaseMutex(); $mutex.Dispose() }
}
