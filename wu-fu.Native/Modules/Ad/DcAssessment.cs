namespace WuFu.Native;

// A point-in-time check, kept separate from the most recent restart verification.
internal sealed record DcAssessment(DateTimeOffset CheckedAt, DcHealth? Health, string? Error)
{
    internal bool Ready => Health?.Ready == true;

    internal static DcAssessment Unavailable(string reason) => new(DateTimeOffset.Now, null, Dashboard.Clean(reason));

    internal string Summary => Health is { } h
        ? $"AD {Short(h.Directory)} | DNS {Short(h.Dns)} | Repl {Short(h.Replication)}"
        : "DC health unverified";

    private static string Short(string value) => value switch
    {
        "Not checked" or "Unknown" => "?",
        _ when value.StartsWith("OK", StringComparison.Ordinal) => "OK",
        _ when value.StartsWith("N/A", StringComparison.Ordinal) => "N/A",
        _ => "FAIL"
    };

    internal string Details => $"Assessment {CheckedAt:yyyy-MM-dd HH:mm:ss zzz} | " +
        (Health == null ? $"AD, DNS and replication not checked. {Error}" :
            Dashboard.Clean(Health.Details.Replace("Waiting. ", "", StringComparison.Ordinal)));

    internal static async Task<DcAssessment> Run(Func<CancellationToken, Task<DcHealth>> probe,
        CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var health = await probe(limit.Token).WaitAsync(limit.Token);
            return new(DateTimeOffset.Now, health, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return Unavailable("DC health check timed out."); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return Unavailable(ex.Message); }
    }

    internal Assessment Apply(Assessment readiness)
    {
        // Keep agent maintenance available. A failed DC must not appear in the scan-ready shortcut.
        if (!Ready && readiness.ReadyFor == Readiness.Scan)
            return readiness with { Check = this, ReadyFor = Readiness.Issue, Message = Health == null ? "DC health unavailable." : "DC health check failed." };
        return readiness with { Check = this };
    }
}
