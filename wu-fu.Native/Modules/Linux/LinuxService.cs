namespace WuFu.Native;

// Only these bounded exit statuses cross the SSH setup boundary. Remote
// stderr can contain terminal controls, credential prompts or other secrets.
internal enum LinuxEnrollmentFailure
{
    Privilege = 30, Arguments, Existing, Certificate, FirewallDetection, FirewallRule, IdentityFile
}

internal static class LinuxService
{
    // Keep both the service and its systemd-run upgrade helper in the executable
    // tree. The private directory also keeps staging away from other tools.
    internal const string DirectoryPath = "/usr/local/bin/wu-fu";
    internal const string Executable = DirectoryPath + "/" + ReleaseProof.LinuxX64;

    internal static bool ValidAddress(string address) => System.Net.IPAddress.TryParse(address, out var ip) && ip.ToString() == address &&
        ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(ip) &&
        ip.GetAddressBytes()[0] is > 0 and < 224;

    internal const string Service = $"""
        [Unit]
        Description=WU-FU Linux Remote Data Agent
        After=network.target

        [Service]
        Type=notify
        TimeoutStartSec=45
        User=root
        ExecStart={Executable} --serve
        Restart=on-failure
        RestartSec=5
        TimeoutStopSec=90
        Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1

        [Install]
        WantedBy=multi-user.target
        """;
}
