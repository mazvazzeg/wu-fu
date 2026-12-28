using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace WuFu;

internal static class AgentSetup
{
    internal static string Encode(string wrapper, string omit)
    {
        using var reader = new StreamReader(typeof(AgentSetup).Assembly.GetManifestResourceStream("AgentSetup.ps1")!);
        string script = wrapper.Replace("# AGENT SETUP", reader.ReadToEnd(), StringComparison.Ordinal);
        // Stay within the Windows command line limit after UTF-16/base64 encoding.
        var source = string.Join("\n", script.Split('\n').Select(line => line.Trim()));
        int start = source.IndexOf("# BEGIN " + omit, StringComparison.Ordinal);
        int end = source.IndexOf("# END " + omit, StringComparison.Ordinal);
        source = source.Remove(start, end - start);
        return Convert.ToBase64String(Encoding.Unicode.GetBytes(source));
    }

    internal static ProcessStartInfo PowerShell(string encoded) => new()
    {
        FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded }
    };

    internal static async Task<string> Run(ProcessStartInfo start, CancellationToken timeout, CancellationToken ct)
    {
        using var process = Process.Start(start) ?? throw new IOException("Cannot start Windows PowerShell.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(timeout); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException("Deployment timed out. Check the target before retrying.");
        }
        var result = (await output).Trim();
        if (process.ExitCode != 0)
            throw new IOException(result.Length != 0 ? result : (await errors).Trim());
        return result;
    }

    internal static async Task<(string Path, string Hash)> VerifyPackage(CancellationToken ct)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "wu-fu-rda.exe");
        if (!File.Exists(path) || FileVersionInfo.GetVersionInfo(path).FileVersion != Build.FileVersion)
            throw new InvalidDataException("Matching wu-fu-rda.exe required in the release directory.");
        using var stream = File.OpenRead(path);
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        var manifest = Path.Combine(AppContext.BaseDirectory, "SHA256SUMS.txt");
        if (!File.ReadLines(manifest).Contains(hash + "  wu-fu-rda.exe"))
            throw new InvalidDataException("RDA checksum mismatch. Restore the release package.");
        return (path, hash);
    }
}
