namespace WuFu.Native;

internal sealed record AgentPin(string Host, string? Fingerprint, string? Pending = null);

internal sealed class AgentPinStore(string directory)
{
    internal string PathFor(string host)
    {
        if (!AdModule.IsName(host)) throw new ArgumentException("Invalid agent host name.");
        return Path.Combine(directory, "rda-" + host + ".sha256");
    }

    internal string? Known(string host) => Read(host)?.Fingerprint;

    // Both pins are written atomically before an RDA can switch its TLS certificate.
    internal void Write(AgentPin pin, bool overwrite = true) =>
        Identity.Save(PathFor(pin.Host), pin.Fingerprint! + (pin.Pending == null ? "" : "\n" + pin.Pending), overwrite);

    internal AgentPin? Read(string host)
    {
        try
        {
            string path = PathFor(host);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Refusing redirected agent pin.");
            var pins = File.ReadAllLines(path);
            if (pins.Length is < 1 or > 2 || pins.Any(p => !Protocol.IsPin(p)))
                throw new InvalidDataException("Invalid local RDA pin. Inspect agent before repair.");
            return new(host, pins[0], pins.ElementAtOrDefault(1));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal AgentPin[] List()
    {
        var entries = new List<AgentPin>();
        if (!Directory.Exists(directory)) return [];
        foreach (var path in Directory.EnumerateFiles(directory, "rda-*.sha256"))
        {
            string name = Path.GetFileName(path);
            if (!name.StartsWith("rda-", StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) || name.Length <= 11) continue;
            string host = name[4..^7];
            if (!AdModule.IsName(host)) continue;
            try
            {
                if (Read(host) is { } pin) entries.Add(pin);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                entries.Add(new(host, null)); // Show unreadable assignments, never offer them for deletion.
            }
        }
        return entries.OrderBy(p => p.Host, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal void Forget(IReadOnlyList<AgentPin> pins, Action<string>? removed = null)
    {
        void Verify(AgentPin pin)
        {
            if (!Protocol.IsPin(pin.Fingerprint) ||
                !string.Equals(Known(pin.Host), pin.Fingerprint, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{pin.Host} has a missing or changed pin. Refresh and review it.");
        }

        // Check the entire confirmation snapshot before touching any assignment.
        foreach (var pin in pins) Verify(pin);
        foreach (var pin in pins)
        {
            Verify(pin);
            File.Delete(PathFor(pin.Host));
            removed?.Invoke(pin.Host);
        }
    }
}
