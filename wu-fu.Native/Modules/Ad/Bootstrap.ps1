# Windows PowerShell 5.1. Domain DNS names use Kerberos.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$session = $null
$stage = $null
try {
    $request = @{
        Action = $env:WF_ACTION
        Owner = $env:WF_OWNER
        Previous = $env:WF_PREVIOUS
        Agent = $env:WF_AGENT
        Port = [int]$env:WF_PORT
        Months = [int]$env:WF_MONTHS
        Address = $env:WF_ADDRESS
        Version = $env:WF_VERSION
        Hash = $env:WF_HASH
    }
    $connection = @{ ComputerName=$env:WF_HOST; Authentication='Kerberos'; ErrorAction='Stop' }
    if ($env:WF_CREDREF) {
        # Read only this application's named Generic Credential, inside the WinRM client.
        Add-Type -TypeDefinition $env:WF_VAULT_SOURCE
        $userName = ''
        $secret = [WuFuVault]::Read($env:WF_CREDREF, [ref]$userName)
        $connection.Credential = [pscredential]::new($userName,$secret)
    }
    $session = New-PSSession @connection
# AGENT SETUP
    $response = Invoke-Command -Session $session -ArgumentList $request -ScriptBlock $enrollment
    if ($request.Action -notin 'Inspect','Pair','Assess','Uninstall') {
        $stage = Invoke-Command -Session $session -ScriptBlock {
            $ErrorActionPreference = 'Stop'
            $path = Join-Path $env:ProgramFiles ('wu-fu-stage-' + [guid]::NewGuid().ToString('N'))
            (New-Item -ItemType Directory -Path $path).FullName
        }
        foreach ($f in 'wu-fu-rda.exe','wu-fu-sha256sums.txt','wu-fu-sha256sums.txt.sig') {
            Copy-Item -LiteralPath (Join-Path (Split-Path $env:WF_EXE) $f) -Destination "$stage\$f" -ToSession $session
        }
        $response = Invoke-Command -Session $session -ArgumentList $request,$stage -ScriptBlock $enrollment
    }
    [Console]::WriteLine([string]$response)
} catch {
    [Console]::WriteLine($_.Exception.Message)
    exit 1
} finally {
    if ($secret) { $secret.Dispose() }
    if ($session -and $stage) {
        Invoke-Command -Session $session -ArgumentList $stage -ErrorAction SilentlyContinue -ScriptBlock {
            param($path)
            if ((Split-Path -Parent $path) -eq $env:ProgramFiles -and (Split-Path -Leaf $path) -match '^wu-fu-stage-[a-f0-9]{32}$') {
                foreach ($file in 'wu-fu-rda.exe','previous.exe','previous.json','wu-fu-sha256sums.txt','wu-fu-sha256sums.txt.sig','wu-fu-sha256sums.txt.old','wu-fu-sha256sums.txt.sig.old') {
                    Remove-Item -LiteralPath (Join-Path $path $file) -Force -ErrorAction SilentlyContinue
                }
                [IO.Directory]::Delete($path)
            }
        }
    }
    if ($session) { Remove-PSSession $session }
}
