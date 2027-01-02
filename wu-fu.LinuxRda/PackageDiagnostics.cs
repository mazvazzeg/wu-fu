using System.Text.RegularExpressions;

namespace WuFu.Linux;

// Receipts contain fixed descriptions. Selected, sanitized diagnostics are
// written to the agent log, also readable by its paired controller.
internal sealed class PackageDiagnostics(Action<string>? log, bool refresh = false, Action<string>? issue = null)
{
    internal const string Prefix = "Repository warning | ";
    private string? pendingSource;
    private static readonly Regex RepoId = new(
        @"\b(?:repo(?:sitory)?|metadata for repo(?:sitory)?)\s+['""]([a-z0-9._:-]{1,128})['""]", Options);
    private static readonly Regex HttpStatus = new(@"\bstatus code:\s*([45][0-9]{2})\b", Options);
    private int lines;
    private int priority;
    private string? reason;
    internal string Hint => reason ?? (lines == 0 ? "No recognized package manager diagnostic." : "Review the package manager messages.");
    internal bool DependencyConflict => reason == "Dependency conflict.";

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Url = new(@"[a-z][a-z0-9+.-]*://[^\s]+", Options);
    private static readonly Regex UserInfo = new(@"\S+@\S*", Options);
    private static readonly Regex Secret = new(
        @"\b(?:(?:proxy-)?authorization\b|(?:set-)?cookie\b|bearer\b|basic\s+[a-z0-9+/]+=*|[\w-]*(?:password|passwd|token|secret|api[-_]?key|credential|access[-_]?key)[\w-]*(?:\s|[:=])|signature\s*=)", Options);
    private static readonly Regex Spaces = new(@"\s+", Options);
    private static readonly Regex Distribution = new(
        @"^/(?:[a-z0-9._+-]+/)*dists/([a-z0-9._+-]{1,48})/(InRelease|Release|Release\.gpg)$", Options);

    // Repository paths can contain access tokens too. Rebuild the public
    // origin and recognizable APT layout instead of copying URL substrings.
    private static string Repository(Match match)
    {
        string value = match.Value.TrimEnd('\'', '"', ')', ',', ';');
        string suffix = match.Value[value.Length..];
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "ftp") || uri.Host.Length == 0)
            return "[repository]" + suffix;
        string origin = uri.Scheme + "://" + uri.Host + (uri.IsDefaultPort ? "" : ":" + uri.Port);
        string path = uri.AbsolutePath;
        string first = path.Split('/', 3)[1];
        string root = first switch
        {
            "debian" or "debian-security" or "ubuntu" or "ubuntu-ports" => "/" + first,
            _ => ""
        };
        if (path.TrimEnd('/') == root) return origin + root + suffix;
        var dist = Distribution.Match(path);
        if (dist.Success)
        {
            int split = path.LastIndexOf("/dists/", StringComparison.OrdinalIgnoreCase);
            return origin + root + (split == root.Length ? "" : "/...") + path[split..] + suffix;
        }
        return origin + root + "/..." + suffix;
    }

    private static string Sanitize(string line)
    {
        string safe = Url.Replace(line, Repository);
        safe = UserInfo.Replace(safe, "[redacted]");
        var secret = Secret.Match(safe);
        if (secret.Success) safe = safe[..secret.Index] + "[redacted]";
        return safe;
    }

    internal void Read(string line)
    {
        bool continuation = refresh && line.StartsWith("  ", StringComparison.Ordinal);
        line = line.Trim().Replace('\t', ' ');
        if (line.Length is 0 or > 4096) return;
        if (line.Any(char.IsControl)) return;
        if (log != null && lines < 60 && WuFu.Native.AptDiagnostics.Explain(line) is { } detail)
        {
            lines++;
            log("Package manager | " + detail);
            if (!detail.Contains("Generating")) { reason = detail; priority = 4; }
            return;
        }
        if (!(continuation || issue != null && (line.StartsWith("- Curl error") || line.StartsWith("- Status code:") ||
            line.StartsWith("Errors during downloading metadata") || line.StartsWith("Failed to download metadata") ||
            line.StartsWith(">>> Curl error") || line.StartsWith(">>> Status code:") ||
            line.StartsWith("Ignoring repositories:")) || line is [ 'E' or 'W' or 'N', ':', ' ', .. ] ||
            line.StartsWith("Err:") || line.StartsWith("Error:") || line.StartsWith("Warning:") ||
            line.StartsWith("dpkg: error") || line.StartsWith("pmerror:") || line.StartsWith("Problem:") ||
            line.StartsWith("Depends:") || line.StartsWith("Conflicts:") || line.StartsWith("Breaks:") ||
            line.StartsWith("- nothing provides") || line.StartsWith("- package "))) return;
        // A URL or a credential must not determine the reason in a receipt.
        string message = Spaces.Replace(Url.Replace(line, ""), " ");
        var sensitive = Secret.Match(message);
        if (sensitive.Success) message = message[..sensitive.Index];
        bool Has(string value) => message.Contains(value, StringComparison.OrdinalIgnoreCase);
        string? hint = line switch
        {
            _ when HttpStatus.Match(message) is { Success: true } status => $"Repository returned HTTP {status.Groups[1].Value}.",
            _ when Has("Couldn't resolve host") || Has("Curl error (6)") => "Repository DNS lookup failed.",
            _ when Has("Curl error (28)") => "Repository connection timed out.",
            _ when Has("Curl error (7)") => "Repository connection failed.",
            _ when Has("Curl error (60)") => "Repository TLS certificate check failed.",
            _ when Has("401 Unauthorized") => "Repository authentication failed (HTTP 401).",
            _ when Has("403 Forbidden") => "Repository access denied (HTTP 403).",
            _ when Has("404 Not Found") => "Repository file missing (HTTP 404).",
            _ when Has("407 Proxy") => "Proxy authentication required (HTTP 407).",
            _ when Has("429 Too Many Requests") => "Repository rate limit (HTTP 429).",
            _ when Has("503 Service Unavailable") => "Repository unavailable (HTTP 503).",
            _ when Has("does not have a Release file") || Has("no longer has a Release file") => "Missing repository Release file.",
            _ when Has("Release file") && Has("not valid yet") => "Release file not valid yet. Check host time.",
            _ when Has("Release file") && Has("expired") => "Repository Release file expired.",
            _ when Has("NO_PUBKEY") || Has("Missing key") => "Missing repository signing key.",
            _ when Has("EXPKEYSIG") => "Repository signing key expired.",
            _ when Has("BADSIG") => "Invalid repository signature.",
            _ when Has("Hash Sum mismatch") => "Repository hash mismatch.",
            _ when Has("Certificate verification failed") || Has("SSL certificate") => "Repository TLS certificate check failed.",
            _ when Has("Could not handshake") => "Repository TLS handshake failed.",
            _ when Has("Connection refused") => "Repository connection refused.",
            _ when Has("Connection timed out") => "Repository connection timed out.",
            _ when Has("Network is unreachable") => "Repository network unreachable.",
            _ when Has("Conflicting values set for option Signed-By") => "Conflicting repository Signed-By settings.",
            _ when Has("Malformed entry") || Has("Malformed stanza") => "Malformed repository configuration.",
            _ when Has("changed its") && Has("value") => "Repository release information changed.",
            _ when Has("Could not get lock") || Has("Unable to acquire") && Has("lock") || Has("Unable to lock") => "Package database locked.",
            _ when Has("dpkg was interrupted") => "Interrupted dpkg transaction.",
            _ when Has("No space left") || Has("not enough free space") || Has("Disk Requirements") => "Insufficient disk space.",
            _ when Has("Packages need to be removed") || Has("removals are not allowed") => "Upgrade requires package removal.",
            _ when Has("held packages were changed") => "Held package change refused.",
            _ when Has("packages were downgraded") => "Package downgrade refused.",
            _ when Has("unmet dependencies") || Has("held broken packages") || Has("nothing provides") ||
                Has("Unable to satisfy dependencies") => "Dependency conflict.",
            _ when Has("cannot be authenticated") || Has("unauthenticated packages") || Has("GPG check FAILED") ||
                Has("not signed") || Has("GPG error") => "Repository or package signature check failed.",
            _ when Has("Could not resolve") || Has("failure resolving") => "Repository DNS lookup failed.",
            _ when Has("Unable to locate package") || Has("Version '") && Has("was not found") => "Requested package version unavailable.",
            _ when Has("Failed to fetch") || Has("Failed to download") => "Repository download failed.",
            _ when Has("dpkg returned an error") || Has("dpkg: error") => "dpkg failed.",
            _ => null
        };
        int rank = hint switch
        {
            null => 0,
            "Repository download failed." or "Repository or package signature check failed." => 1,
            _ when hint.Contains("(HTTP ") => 3,
            _ => 2
        };
        if (rank > priority) { reason = hint; priority = rank; }
        if (issue != null)
        {
            // Only emit a public origin / known APT distribution or a DNF ID
            // with a fixed reason. Never forward a raw package manager line.
            var repo = RepoId.Match(message);
            var url = Url.Match(line);
            if (repo.Success) pendingSource = repo.Groups[1].Value;
            if (refresh && line.StartsWith("Err:")) pendingSource = null;
            if (url.Success && (refresh || pendingSource == null || line.StartsWith("E:") || line.StartsWith("W:")))
                pendingSource = Repository(url).TrimEnd('\'', '"', ')', ',', ';');
            if (pendingSource != null && (hint != null && rank > 0 && !hint.StartsWith("Package database") ||
                line.StartsWith("Err:") || repo.Success))
                issue(Prefix + pendingSource + " - " + (hint ?? "Repository refresh failed."));
            if (line.StartsWith("Ignoring repositories:"))
                foreach (string id in line.Split(':', 2)[1].Split(',', StringSplitOptions.TrimEntries))
                    if (id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || "._:-".Contains(c)))
                        issue(Prefix + id + " - Repository skipped.");
        }
        if (log == null || lines >= 60) return;
        lines++;
        log("Package manager | " + Sanitize(line));
    }
}
