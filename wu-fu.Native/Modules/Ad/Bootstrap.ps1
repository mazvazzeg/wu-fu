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
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Security;
public static class WuFuVault {
    [StructLayout(LayoutKind.Sequential)]
    public struct Entry {
        public uint Flags, Type;
        public IntPtr Target, Comment;
        public long Written;
        public int Size;
        public IntPtr Blob;
        public uint Persist, Count;
        public IntPtr Attributes, Alias, User;
    }
    [DllImport("advapi32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern bool CredReadW(string target, uint type, uint flags, out IntPtr entry);
    [DllImport("advapi32.dll")]
    static extern void CredFree(IntPtr entry);
    public static SecureString Read(string name, out string user) {
        IntPtr p;
        if (!CredReadW("wu-fu/" + name, 1, 0, out p))
            throw new InvalidOperationException("Cannot read Generic Credential wu-fu/" + name + ". Save it with K in the host menu. Windows error " + Marshal.GetLastWin32Error());
        try {
            Entry c = (Entry)Marshal.PtrToStructure(p, typeof(Entry));
            user = Marshal.PtrToStringUni(c.User);
            if (String.IsNullOrWhiteSpace(user) || c.Size < 2 || c.Size > 2560 || c.Size % 2 != 0)
                throw new InvalidOperationException("Invalid Windows credential.");
            var password = new SecureString();
            for (int i=0; i<c.Size; i+=2) {
                char ch = (char)Marshal.ReadInt16(c.Blob, i);
                if (ch == 0 && i == c.Size - 2) break;
                if (ch == 0) throw new InvalidOperationException("Invalid Windows credential format.");
                password.AppendChar(ch);
            }
            if (password.Length == 0) throw new InvalidOperationException("Empty Windows credential.");
            password.MakeReadOnly();
            return password;
        } finally { CredFree(p); }
    }
}
'@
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
        Copy-Item -LiteralPath $env:WF_EXE -Destination "$stage\wu-fu-rda.exe" -ToSession $session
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
                foreach ($file in 'wu-fu-rda.exe','previous.exe','previous.json') {
                    Remove-Item -LiteralPath (Join-Path $path $file) -Force -ErrorAction SilentlyContinue
                }
                [IO.Directory]::Delete($path)
            }
        }
    }
    if ($session) { Remove-PSSession $session }
}
