using System.Text.Json;

namespace WuFu.Native;

// Independent of transient plan state. Only a host and an exact update revision
// are retained. The shared write lock prevents parallel installs losing holds.
internal sealed class HoldStore(string path)
{
    internal static readonly HoldStore Default = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wu-fu", "holds.dat"));
    private static readonly object Gate = new();
    private static ReadOnlySpan<byte> Magic => "WU-FU-HOLDS-1\n"u8;
    private sealed record Held(string Host, PatchId Update);
    private static string Key(Target host) =>
        (host.Local ? "local:" : "remote:") + host.Address.TrimEnd('.').ToUpperInvariant();

    private HashSet<Held> Read()
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return []; }
        if (!bytes.AsSpan().StartsWith(Magic)) throw new InvalidDataException("Invalid WU-FU hold file.");
        var records = JsonSerializer.Deserialize<HashSet<Held>>(UserProtection.Transform(bytes[Magic.Length..], false));
        if (records == null || records.Any(h => h == null || string.IsNullOrEmpty(h.Host) || !Request.ValidId(h.Update)))
            throw new InvalidDataException("Invalid saved update hold.");
        return records;
    }

    private void Save(HashSet<Held> records) =>
        PlanStore.WriteProtected(path, Magic, JsonSerializer.SerializeToUtf8Bytes(records), File.Exists(path));

    private HashSet<PatchId> ForHost(Target host, PatchId[]? add = null)
    {
        string key = Key(host);
        lock (Gate)
        {
            using var lease = add is { Length: > 0 } ? PlanStore.Lock(path) : null;
            var records = Read();
            if (lease != null)
            {
                int count = records.Count;
                foreach (var id in add!) records.Add(new(key, id));
                if (records.Count != count) Save(records);
            }
            return records.Where(h => h.Host == key).Select(h => h.Update).ToHashSet();
        }
    }

    internal ScanResult Apply(Target host, ScanResult scan, IEnumerable<PatchId>? newlyHeld = null)
    {
        var ids = ForHost(host, newlyHeld?.ToArray());
        if (ids.Count == 0) return scan;
        return scan with { Updates = scan.Updates.Select(p =>
            p.Identity != null && ids.Contains(p.Identity) ? p with { Reoffered = true } : p).ToArray() };
    }

    internal void CheckSelection(Target host, PatchId[] selection)
    {
        if (ForHost(host).Overlaps(selection))
            throw new InvalidOperationException("Selection includes a held revision. Rescan and review before installing.");
    }

    internal void Release(Target host, PatchId id)
    {
        lock (Gate)
        {
            using var lease = PlanStore.Lock(path);
            var records = Read();
            if (records.Remove(new(Key(host), id))) Save(records);
        }
    }
}
