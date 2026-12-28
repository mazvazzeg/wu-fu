using System.Text.Json;

namespace WuFu.Rda;

internal sealed record InstallReceipt(string Owner, string Agent, Guid Operation, DateTimeOffset Written,
    ScanResult? Result, bool Consumed = false);

internal sealed class ReceiptStore(string path)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    internal InstallReceipt? Load(string owner, string agent, DateTimeOffset now)
    {
        if (!File.Exists(path)) return null;
        var data = UserProtection.Transform(File.ReadAllBytes(path), false);
        var receipt = JsonSerializer.Deserialize<InstallReceipt>(data);
        return receipt != null && receipt.Operation != Guid.Empty && receipt.Owner == owner &&
            receipt.Agent == agent && now >= receipt.Written && now - receipt.Written <= Lifetime ? receipt : null;
    }

    public void Save(InstallReceipt receipt)
    {
        var data = UserProtection.Transform(JsonSerializer.SerializeToUtf8Bytes(receipt), true);
        string temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(data);
            stream.Flush(true);
        }
        File.Move(temp, path, true);
    }
}
