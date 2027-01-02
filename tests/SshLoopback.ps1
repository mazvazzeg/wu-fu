# Local SSH fixture only. No arguments or remote targets.
$ErrorActionPreference = 'Stop'
$previous = $env:PYTHONPATH
try {
    $env:PYTHONPATH = (Resolve-Path -LiteralPath "$PSScriptRoot\..\artifacts\ssh-lab\lib").Path
    $python = "$HOME\.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe"
    if (!(Test-Path -LiteralPath $python)) { $python = (Get-Command python.exe).Source }
    & $python "$PSScriptRoot\ssh-loopback.py"
    if ($LASTEXITCODE) { throw "SSH loopback tests failed ($LASTEXITCODE)." }
} finally {
    $env:PYTHONPATH = $previous
}
