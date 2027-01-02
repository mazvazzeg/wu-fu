using System.Globalization;
using System.Text.RegularExpressions;

namespace WuFu.Native;

// One parser per transaction. Only emit recognized fields, never raw SSH output
// (repository URLs, prompts and package script output can contain secrets).
internal sealed partial class PackageProgress(string provider, Action<string> report, bool diagnostics = false)
{
    private bool downloading;
    private bool installing;
    private int overall;
    private string? last;

    internal void Read(string line)
    {
        line = line.Trim();
        if (line.Length is 0 or > 2048) return;
        if (provider == "APT")
        {
            if (diagnostics && AptDiagnostics.Explain(line) is { } detail) report(detail);
            else Apt(line);
        }
        else Dnf(line);
    }

    private void Emit(bool download, string status, int percent)
    {
        if (download && installing) return;
        if (download) downloading = true;
        else installing = true;

        string phase = download ? "Download" : "Install";
        // Package managers can reset counters between steps. Keep the last
        // point for verification of the actual installed versions.
        int weighted = downloading ? ((download ? 0 : 100) + percent) / 2 : percent;
        overall = Math.Clamp(weighted, overall, 99);
        string message = $"{phase} {status} | {provider} | phase {percent}% | overall {overall}%";
        if (message == last) return;
        last = message;
        report(message);
    }

    private void Apt(string line)
    {
        if (!line.StartsWith("pmstatus:", StringComparison.Ordinal) &&
            !line.StartsWith("dlstatus:", StringComparison.Ordinal)) return;
        var fields = line.Split(':', 4);
        if (fields.Length != 4 || !decimal.TryParse(fields[2], NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var value) || value is < 0 or > 100) return;
        if (fields[0] == "dlstatus")
        {
            if (!int.TryParse(fields[1], out int file) || file < 0) return;
            var count = AptFiles().Match(fields[3]);
            Emit(true, count.Success ? $"{count.Groups[1].Value}/{count.Groups[2].Value}" :
                file == 0 ? "packages" : $"file {file}", (int)value);
            return;
        }
        var name = fields[1];
        if (!PackageName().IsMatch(name)) return;
        var step = fields[3].Split(' ', 2)[0] switch
        {
            "Preparing" => "Preparing", "Unpacking" => "Unpacking", "Installing" => "Installing",
            "Configuring" => "Configuring", "Installed" => "Installed",
            "Removing" => "Removing", "Removed" => "Removed",
            "Running" when name == "dpkg-exec" => "Running", _ => "Processing"
        };
        Emit(false, $"{step} {(name == "dpkg-exec" ? "dpkg" : name)}", (int)value);
    }

    private void Dnf(string line)
    {
        if (line.StartsWith("Downloading Packages", StringComparison.OrdinalIgnoreCase))
        {
            if (!installing) downloading = true;
            return;
        }
        if (line.StartsWith("Running transaction", StringComparison.OrdinalIgnoreCase))
        {
            installing = true;
            return;
        }

        // DNF 4 prints completed transaction steps with a trailing counter.
        // Preparation and scriptlet counters are independent of the transaction.
        var step = DnfStep().Match(line);
        if (step.Success)
        {
            Count(step, false, step.Groups["action"].Value + " " + step.Groups["pkg"].Value, 100);
            return;
        }
        if (downloading && !installing && DnfDownload().Match(line) is { Success: true } file)
        {
            Count(file, true, file.Groups["pkg"].Value, 100);
            return;
        }

        // DNF 5 prints [current/total] followed by the step and its own percent.
        var bar = DnfBar().Match(line);
        if (!bar.Success || !int.TryParse(bar.Groups["pct"].Value, out int fraction) || fraction > 100) return;
        var label = bar.Groups["label"].Value.Trim();
        if (label is "Verify package files" or "Prepare transaction" or "Preparing transaction")
            Count(bar, false, label, fraction);
        else if (DnfAction().IsMatch(label))
            Count(bar, false, label, fraction);
        else if (downloading && !installing && PackageName().IsMatch(label))
            Count(bar, true, label, fraction);
    }

    private void Count(Match match, bool download, string text, int fraction)
    {
        int n = int.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture);
        int total = int.Parse(match.Groups["total"].Value, CultureInfo.InvariantCulture);
        if (n < 1 || n > total) return;
        int percent = ((n - 1) * 100 + fraction) / total;
        Emit(download, $"{n}/{total} {text}", percent);
    }

    private const string Package = @"[A-Za-z0-9][A-Za-z0-9+_.:~^-]{0,255}";
    private const string Actions = @"Installing|Updating|Upgrading|Downgrading|Reinstalling|Removing|Erasing|Replacing|Cleanup|Obsoleting|Verifying";
    private const string Counter = @"\s*(?<n>[0-9]{1,6})/\s*(?<total>[0-9]{1,6})";

    [GeneratedRegex(@"^Retrieving file ([0-9]{1,6}) of ([0-9]{1,6})\b")]
    private static partial Regex AptFiles();
    [GeneratedRegex("^" + Package + "$")]
    private static partial Regex PackageName();
    [GeneratedRegex("^(?<action>" + Actions + @")\s*:\s*(?<pkg>" + Package + @") " + Counter + "$")]
    private static partial Regex DnfStep();
    [GeneratedRegex(@"^\(" + Counter + @"\):\s*(?<pkg>" + Package + @"\.rpm)(?:\s|$)")]
    private static partial Regex DnfDownload();
    [GeneratedRegex(@"^\[" + Counter + @"\]\s+(?<label>[^%|]{1,300}?)\s+(?<pct>[0-9]{1,3})%\s*(?:\||$)")]
    private static partial Regex DnfBar();
    [GeneratedRegex("^(?:" + Actions + @")\s+" + Package + "$")]
    private static partial Regex DnfAction();
}
