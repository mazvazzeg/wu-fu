using Renci.SshNet;
using static WuFu.Native.LinuxCommands;

namespace WuFu.Native;

// Operations are selected by built-in providers. Only index refresh needs root on APT.
// No package names, repository data, user input or secrets enter the command text.
internal static class SshPackageQueries
{
    internal static string Quote(string text) => "'" + text.Replace("'", "'\\''") + "'";
    internal static string Elevate(string command, string elevation, string? password) => elevation switch
    {
        "root" => command,
        "sudo" => (password == null ? "sudo -n -- " : "sudo -S -p '' -- ") + command,
        "su" => "su - root -c " + Quote(command),
        _ => throw new InvalidOperationException("Linux updates require root, sudo or su. Configure elevation with F4.")
    };

    internal static async Task<string> Run(SshClient client, PackageQuery query, string elevation,
        string? password, CancellationToken ct, Action<string>? issue = null)
    {
        string operation = query switch
        {
            PackageQuery.RefreshApt => Elevate(Refresh, elevation, password),
            PackageQuery.PartialApt => Elevate("/bin/sh -c " + Quote(PartialApt.Replace("\r", "")), elevation, password),
            _ => LinuxCommands.QueryFor(query)
        };
        var diagnostics = new WuFu.Linux.PackageDiagnostics(null, query is PackageQuery.RefreshApt or PackageQuery.PartialApt, issue);
        var response = await SshTransport.Execute(client, operation,
            query is PackageQuery.RefreshApt or PackageQuery.PartialApt ? password : null, ct, packageQuery: true,
            diagnostics: diagnostics.Read);
        if (!response.Success)
            throw new InvalidOperationException(query switch
            {
                PackageQuery.RefreshApt => "APT refresh failed. Check elevation, locks and repository access.",
                PackageQuery.PartialApt => "No usable fresh APT indexes or isolated refresh failed.",
                PackageQuery.ListApt => "APT query failed. Check package indexes and apt-mark. Use elevation to refresh.",
                _ => "DNF query failed. Check rpm, repoquery and repository access."
            });
        return response.Text;
    }
}
