using Microsoft.Win32;
using System.Text.RegularExpressions;

namespace WuFu;

internal sealed record WindowsBuild(Version Number, string? Release)
{
    // Client and server releases share some builds. Resolve the product family
    // first, then use the running build (ProductName can still say Windows 10).
    internal static string? ShortName(int build, string? product, string? display = null, string? type = null)
    {
        bool server = type?.StartsWith("Server", StringComparison.OrdinalIgnoreCase) == true ||
            product?.Contains("Windows Server", StringComparison.OrdinalIgnoreCase) == true;
        if (server)
        {
            if (product != null && Regex.Match(product, @"\b20[0-9]{2}(?: R2)?\b") is { Success: true } year)
                return year.Value.Replace(" ", "");
            return build switch
            {
                14393 => "2016", 17763 => "2019", 20348 => "2022", 26100 => "2025", _ => "Server"
            };
        }
        if (type != "Client" && (product == null || !Regex.IsMatch(product, @"\bWindows (10|11)\b", RegexOptions.IgnoreCase)))
            return null;
        if (build < 10240) return null;
        var family = build >= 22000 ? "W11" : "W10";
        string? feature = display != null && Regex.IsMatch(display, @"\A[0-9]{2}(H[12]|[0-9]{2})\z")
            ? display : build switch
            {
                14393 => "1607", 17763 => "1809", 19041 => "2004", 19042 => "20H2", 19043 => "21H1",
                19044 or 22000 => "21H2", 19045 or 22621 => "22H2", 22631 => "23H2",
                26100 => "24H2", 26200 => "25H2", 28000 => "26H1", 26300 => "26H2", _ => null
            };
        return feature == null ? family : $"{family} {feature}";
    }

    internal static string? ValidRelease(string? value) =>
        value is { Length: <= 8 } && Regex.IsMatch(value, @"\A(Server|20[0-9]{2}(R2)?|W1[01]( [0-9]{2}(H[12]|[0-9]{2}))?)\z")
            ? value : null;

    // Use the running OS for the base build. Only combine it with the
    // servicing revision if both sources describe the same build.
    internal static WindowsBuild Local()
    {
        var os = Environment.OSVersion.Version;
        var running = new Version(os.Major, os.Minor, os.Build);
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            bool matches = int.TryParse(key?.GetValue("CurrentBuildNumber") as string, out var build) && build == os.Build;
            if (matches && key?.GetValue("UBR") is int revision && revision >= 0)
                running = new Version(os.Major, os.Minor, build, revision);
            return new(running, ShortName(os.Build, matches ? key?.GetValue("ProductName") as string : null,
                matches ? key?.GetValue("DisplayVersion") as string : null, key?.GetValue("InstallationType") as string));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Missing build metadata must not interrupt update operations.
        }
        return new(running, null);
    }
}
