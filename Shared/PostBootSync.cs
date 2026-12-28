using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace WuFu;

internal sealed record RepadminOutput(string Status, string Stdout, string Stderr);

// One sync per agent instance. Repeated health polls (including a reconnect)
// observe the same attempt. An assessment never receives a PostBootSync.
internal sealed class PostBootSync(Func<string, Task<int>>? execute = null)
{
    private readonly object gate = new();
    private Task<string>? attempt;
    private readonly Capture stdout = new(), stderr = new();
    internal bool Completed { get { lock (gate) return attempt?.IsCompleted == true; } }
    internal RepadminOutput? Output
    {
        get
        {
            lock (gate)
                return attempt is { IsCompletedSuccessfully: true } ?
                    new(attempt.Result, stdout.Text, stderr.Text) : null;
        }
    }

    // Keep both the start and the final error summary of a large forest.
    // Continue draining both pipes even after reaching the reporting limit.
    internal sealed class Capture
    {
        internal const int Limit = 128 * 1024;
        private readonly StringBuilder text = new();
        private bool truncated;
        internal string Text
        {
            get
            {
                lock (text) return truncated ? text.ToString().Insert(Limit / 2, "\n[repadmin output truncated]\n") :
                    text.ToString();
            }
        }

        internal async Task Drain(TextReader reader, CancellationToken ct)
        {
            var buffer = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                lock (text)
                {
                    text.Append(buffer, 0, count);
                    if (text.Length <= Limit) continue;
                    text.Remove(Limit / 2, text.Length - Limit);
                    truncated = true;
                }
            }
        }
    }

    internal (bool Ready, string Text) Observe(string host, bool adReady, bool dnsReady, bool hasPartners,
        bool completedBeforeProbe, (bool Ready, string Text) inbound)
    {
        lock (gate)
        {
            if (attempt == null)
            {
                if (!adReady || !dnsReady || !hasPartners) return inbound;
                attempt = Run(host);
            }
            // Never use a neighbor snapshot taken before or during sync to
            // release the reboot queue, even when repadmin returns immediately.
            if (!completedBeforeProbe || !attempt.IsCompleted)
                return (false, "repadmin /syncall requested. Waiting for completion and a fresh inbound check.");
            return (inbound.Ready, $"{inbound.Text}. {attempt.GetAwaiter().GetResult()}");
        }
    }

    private async Task<string> Run(string host)
    {
        try
        {
            int code = await (execute ?? SyncAsync)(host).ConfigureAwait(false);
            return code == 0 ? "repadmin /syncall completed" :
                $"repadmin /syncall failed (exit {code}). Checking inbound replication independently";
        }
        catch (Exception ex)
        {
            return $"repadmin /syncall failed ({Protocol.Error(ex)}). Checking inbound replication independently";
        }
    }

    internal static ProcessStartInfo Command(string host)
    {
        // Only the locally verified RootDSE host is used. /P pushes outward
        // and /p pauses for input. This check needs inbound domain replication.
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage)
            ?? Encoding.UTF8;
        return new(Path.Combine(Environment.SystemDirectory, "repadmin.exe"))
        {
            ArgumentList = { "/syncall", host, "/A", "/d", "/e" },
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = encoding, StandardErrorEncoding = encoding,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
    }

    private async Task<int> SyncAsync(string host)
    {
        using var process = Process.Start(Command(host)) ?? throw new IOException("Cannot start repadmin.");
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var drains = Task.WhenAll(stdout.Drain(process.StandardOutput, timeout.Token),
            stderr.Drain(process.StandardError, timeout.Token));
        try
        {
            await Task.WhenAll(drains, process.WaitForExitAsync(timeout.Token)).WaitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!process.HasExited) process.Kill();
            throw new TimeoutException("Timed out after 2 minutes");
        }
    }
}
