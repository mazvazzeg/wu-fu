using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WuFu;

internal sealed record UpdateRoute(bool Online = false, string? Proxy = null,
    bool AcceptEula = false, bool AbortInteractive = false, bool Exact = false, bool ForceInteractive = false)
{
    public LinuxPolicy Linux { get; init; }
    // Ephemeral confirmation for one pass. Never persisted with a job or reused after a reboot.
    internal string[]? ApprovedRemovals { get; init; }
    internal UpdateRoute ApproveAptRemovals(string[] names) => names.Length == 0
        ? throw new InvalidOperationException("No APT removals to approve.")
        : this with { Linux = Linux with { AptAllowRemovals = true }, ApprovedRemovals = names.ToArray() };
    internal string InteractiveAction => AbortInteractive ? "abort" : ForceInteractive ? "force" : "skip";
    internal UpdateRoute WithInteractiveAction(string action) => action.ToLowerInvariant() switch
    {
        "skip" => this with { AbortInteractive = false, ForceInteractive = false },
        "abort" => this with { AbortInteractive = true, ForceInteractive = false },
        "force" => this with { AbortInteractive = false, ForceInteractive = true },
        _ => throw new ArgumentException("interactive_updates must be skip, abort or force.")
    };
    [JsonIgnore] public string Source => Online ? "Online (Windows Update)" : "Default";
    [JsonIgnore] public bool Valid => !(AbortInteractive && ForceInteractive) && (Proxy == null || IsEndpoint(Proxy));

    private static bool IsEndpoint(string input)
    {
        int split = input.LastIndexOf(':');
        return split is > 0 and <= 253 && input.Length - split is > 1 and <= 6 &&
            input[(split + 1)..].All(char.IsAsciiDigit) && int.TryParse(input[(split + 1)..], out var port) &&
            port is >= 1 and <= 65535 && input[..split].Split('.').All(part =>
                Regex.IsMatch(part, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z"));
    }

    public static string? ParseProxy(string value) =>
        value.Equals("system", StringComparison.OrdinalIgnoreCase) ? null : IsEndpoint(value) ? value :
            throw new ArgumentException("proxy must be system or host:port without credentials.");
}

internal sealed record ScanTrace(string Computer, DateTimeOffset Checked, int? PriorCount, string PriorKbs,
    int FreshCount, int ResultCode, string Selector)
{
    [JsonIgnore] public bool LostOffers => PriorCount > 0 && FreshCount == 0;
    [JsonIgnore] public string Summary =>
        $"{Computer} {Checked:yyyy-MM-dd HH:mm:ss zzz} | WUA {Selector} | Prior cache {PriorCount?.ToString() ?? "unavailable"} | Fresh {FreshCount} (result {ResultCode})";
}

internal sealed record UpdateInfo(UpdateRoute Route, string DefaultService, string Wsus, string SystemProxy,
    string SessionProxy, bool OnlineBlocked, ScanTrace? Scan = null)
{
    [JsonIgnore] public string SourceLine =>
        $"Source: {Route.Source} | AU default: {DefaultService} | WSUS: {Wsus}" +
        (OnlineBlocked ? " | Internet updates blocked by policy" : "");
    [JsonIgnore] public string ProxyLine =>
        $"WinHTTP: {SystemProxy} | WUA session: {SessionProxy}" +
        (Route.Proxy == null ? "" : $" | Custom requested: {Route.Proxy}");

    internal static string Service(string id, bool managed, string name) =>
        managed ? "Managed (WSUS or corporate)" : id.ToLowerInvariant() switch
        {
            "9482f4b4-e343-43b6-b170-9a65bc822c77" => "Online (Windows Update)",
            "7971f918-a847-4430-9279-4a52d1efe18d" => "Online (Microsoft Update)",
            _ => "Other (" + (name.Length <= 100 && !name.Any(char.IsControl) &&
                name.IndexOfAny(['@','/','\\','?']) < 0 ? name : "unnamed") + ")"
        };

    // Log endpoints only. Discard paths, credentials, query strings and unfamiliar formats.
    internal static string Endpoint(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "none";
        if (input.Length > 512 || input.Any(char.IsControl)) return "configured";
        string value = input.Contains("://") ? input : "http://" + input;
        return Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" &&
            u.UserInfo.Length == 0 && !input.Contains('@') ? u.Authority : "configured";
    }

    public static UpdateInfo Read(UpdateRoute route, string service)
    {
        const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
        string wsus = "unknown";
        bool blocked = false;
        try
        {
            blocked = Registry.GetValue(key, "DoNotConnectToWindowsUpdateInternetLocations", null) is 1;
            var server = Registry.GetValue(key, "WUServer", null) as string;
            wsus = Endpoint(server);
            if (Registry.GetValue(key + @"\AU", "UseWUServer", null) is int enabled)
                wsus += enabled == 1 ? " (enabled)" : " (disabled)";
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            if (route.Online) throw new InvalidOperationException("Cannot verify online update policy.", e);
        }
        return new(route, service, wsus, WinHttp(), "unknown", blocked);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProxyInfo { public uint Type; public IntPtr Proxy, Bypass; }
    [DllImport("winhttp.dll")]
    private static extern bool WinHttpGetDefaultProxyConfiguration(out ProxyInfo info);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr pointer);

    internal static string WinHttp()
    {
        if (!WinHttpGetDefaultProxyConfiguration(out var info)) return "unknown";
        try
        {
            if (info.Type == 1) return "no static proxy";
            var value = Marshal.PtrToStringUni(info.Proxy);
            if (string.IsNullOrEmpty(value)) return "unknown";
            if (value.Contains('@') || value.Any(char.IsControl)) return "configured";
            return string.Join(" ", value.Split([';', ' '], StringSplitOptions.RemoveEmptyEntries).Take(4).Select(part =>
            {
                var fields = part.Split('=', 2);
                return fields.Length == 2 && fields[0] is "http" or "https"
                    ? fields[0] + "=" + Endpoint(fields[1]) : Endpoint(part);
            }));
        }
        finally
        {
            GlobalFree(info.Proxy);
            GlobalFree(info.Bypass);
        }
    }
}
