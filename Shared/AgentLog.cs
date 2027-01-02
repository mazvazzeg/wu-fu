namespace WuFu;

// Service-owned directory only. Diagnostics must never decide a transaction's outcome.
internal sealed class AgentLog(string directory)
{
    private readonly string path = Path.Combine(directory, "rda.log");
    private readonly object gate = new();
    internal const int Limit = 4 * 1024 * 1024;
    // Rotation happens before the next write. Allow one final UTF-8 entry.
    internal const int MaxSnapshot = Limit + 16 * 1024;
    internal const string Current = "read-log";
    internal const string Previous = "read-log-previous";

    internal async Task<byte[]> Read(bool previous, CancellationToken ct)
    {
        string source = previous ? path + ".1" : path;
        FileStream input;
        long length;
        try
        {
            // Capture the file handle and length between entries. Writers may
            // append or rotate while the controller is reading this snapshot.
            lock (gate)
            {
                if (new FileInfo(source).LinkTarget != null) throw new InvalidDataException("Redirected agent log.");
                input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                try { length = input.Length; }
                catch { input.Dispose(); throw; }
            }
        }
        catch (FileNotFoundException) { return []; }
        using (input)
        {
            if (length > MaxSnapshot) throw new InvalidDataException("Agent log exceeds the snapshot limit.");
            var data = new byte[(int)length];
            await input.ReadExactlyAsync(data, ct);
            return data;
        }
    }

    internal void Write(string message, Guid? operation = null)
    {
        string id = operation.HasValue ? $"op={operation:D} | " : "";
        var line = new string(message.Take(2048).Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c).ToArray());
        lock (gate)
        {
            try
            {
                var file = new FileInfo(path);
                if (file.LinkTarget != null) return;
                if (file.Exists && file.Length >= Limit) File.Move(path, path + ".1", true);
                var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var output = new StreamWriter(path, options);
                output.WriteLine($"{DateTimeOffset.UtcNow:O} | {id}{line}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
