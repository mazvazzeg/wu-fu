namespace WuFu.Native;

// A repository can generate a heading, several mirror errors and a summary.
// Prefer its specific reason to a later generic failure.
internal sealed class RepositoryWarnings
{
    private readonly Dictionary<string, string> sources = new(StringComparer.Ordinal);
    internal void Record(string line)
    {
        const string prefix = WuFu.Linux.PackageDiagnostics.Prefix;
        if (!line.StartsWith(prefix, StringComparison.Ordinal) || line.Length > 512 || line.Any(char.IsControl)) return;
        int split = line.IndexOf(" - ", StringComparison.Ordinal);
        if (split <= prefix.Length) return;
        string id = line[..split];
        lock (sources)
        {
            if (sources.TryGetValue(id, out var previous))
            {
                if (!previous.EndsWith("refresh failed.") && !previous.EndsWith("download failed.") &&
                    !previous.EndsWith("skipped.") && !previous.EndsWith("signature check failed.")) return;
            }
            else if (sources.Count >= 48) return;
            sources[id] = line;
        }
    }

    internal string[] Snapshot()
    {
        lock (sources) return sources.Values.ToArray();
    }
}
