using System.Text.Json;

namespace WuFu.Native;

// Persist computer identities only. Names can be reassigned to other addresses,
// and the members of a marked OU can change between discovery runs.
internal sealed record SelectionHost(string Name, string Address, bool Local)
{
    internal static SelectionHost From(Target host) =>
        new(host.Name.ToUpperInvariant(), host.Address.TrimEnd('.').ToUpperInvariant(), host.Local);
}

internal sealed record HostSelection(string Name, SelectionHost[] Hosts);

internal sealed class SelectionStore(string path)
{
    private static ReadOnlySpan<byte> Magic => "WU-FU-SELECTIONS-1\n"u8;
    internal static string PathFor(string libraryPath) =>
        Path.Combine(Path.GetDirectoryName(libraryPath) ?? "", "selections.dat");

    internal HostSelection[] Read()
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return []; }
        if (!bytes.AsSpan().StartsWith(Magic)) throw new InvalidDataException("Invalid selection file.");
        var saved = JsonSerializer.Deserialize<HostSelection[]>(UserProtection.Transform(bytes[Magic.Length..], false));
        if (saved == null || saved.Any(s => s == null || string.IsNullOrWhiteSpace(s.Name) ||
            s.Hosts is not { Length: > 0 } || s.Hosts.Any(h => h == null || string.IsNullOrEmpty(h.Name) || h.Address == null)))
            throw new InvalidDataException("Cannot read saved selections.");
        return saved;
    }

    internal bool Save(string name, ReviewSelection review, bool replace = false, ReviewEntry? focus = null)
    {
        var hosts = review.ScanTargets(focus).Select(SelectionHost.From).ToArray();
        if (hosts.Length == 0) throw new InvalidOperationException("Mark at least one computer first.");
        using var lease = PlanStore.Lock(path);
        var saved = Read();
        var remaining = saved.Where(s => !s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!replace && remaining.Count != saved.Length) return false;
        remaining.Add(new(name, hosts));
        Write(remaining, saved.Length > 0);
        return true;
    }

    private void Write(List<HostSelection> selections, bool replace)
    {
        selections.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        PlanStore.WriteProtected(path, Magic, JsonSerializer.SerializeToUtf8Bytes(selections), replace);
    }

    // Recheck the highlighted entry under the lock after a rename or delete prompt.
    private List<HostSelection> Others(HostSelection original)
    {
        var saved = Read().ToList();
        int index = saved.FindIndex(s => s.Name == original.Name && s.Hosts.SequenceEqual(original.Hosts));
        if (index < 0) throw new IOException("Selection changed. Reopen the list and try again.");
        saved.RemoveAt(index);
        return saved;
    }

    internal bool Rename(HostSelection original, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var lease = PlanStore.Lock(path);
        var saved = Others(original);
        if (saved.Any(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return false;
        saved.Add(original with { Name = name });
        Write(saved, true);
        return true;
    }

    internal void Delete(HostSelection original)
    {
        using var lease = PlanStore.Lock(path);
        var saved = Others(original);
        if (saved.Count == 0) File.Delete(path);
        else Write(saved, true);
    }

    internal async Task<string?> ShowAsync(SelectionCommand command, ReviewSelection review, Action background,
        CancellationToken ct, Func<MenuOrigin>? parent = null, ReviewEntry? focus = null)
    {
        if (command == SelectionCommand.Save)
        {
            string scope = review.Count > 0 ? $"{review.Count} marked computers" : focus?.Label ?? "no hosts";
            string? name = await ConsoleForm.Field("Save selection", "Selection name",
                $"Save {scope}. No jobs will start.", "", 48, ct, "hosts");
            if (name == null) return null;
            if (!Save(name, review, focus: focus))
            {
                background();
                bool visible = false;
                var input = await ConsoleForm.Read(() => visible = Prompt.Box("REPLACE SELECTION?",
                    $"Replace \"{name}\" with {scope}?",
                    "[Y] Replace   [Esc] Cancel", true), ct);
                if (!visible || input.Key != ConsoleKey.Y) return "Save cancelled.";
                Save(name, review, replace: true, focus: focus);
            }
            return $"Saved {scope} as \"{name}\".";
        }

        return await LoadAsync(review, background, ct, parent, focus);
    }

    private async Task<string?> RenameAsync(HostSelection selection, CancellationToken ct)
    {
        string hint = "Enter a new name. The saved computers stay the same.";
        string value = selection.Name;
        while (true)
        {
            var name = await ConsoleForm.Field("Rename selection", "Selection name", hint, value, 48, ct, "hosts");
            if (name == null || name == selection.Name) return null;
            if (Rename(selection, name)) return name;
            value = name;
            hint = "That name is already in use. Choose another name.";
        }
    }

    private async Task<string?> LoadAsync(ReviewSelection review, Action background, CancellationToken ct, Func<MenuOrigin>? parent, ReviewEntry? focus)
    {
        int index = 0;
        var saved = Read();
        while (saved.Length > 0)
        {
            var items = saved.Select(s => new MenuItem(s.Name, 0,
                Shortcut: s.Hosts.Length == 1 ? "1 host" : $"{s.Hosts.Length} hosts")).ToArray();
            if (await ActionMenu.PickRowAsync("LOAD SELECTION   Replace marks", items, background, ct,
                index, editable: true, parent: parent, insert: review.Count > 0 || focus?.IsGroup == false) is not { } choice) return null;
            index = choice.Index;
            if (choice.Key == ConsoleKey.Insert)
            {
                if (await ShowAsync(SelectionCommand.Save, review, background, ct, focus: focus) is { } result) return result;
                background();
                continue;
            }
            var selection = saved[index];
            if (choice.Key == ConsoleKey.Enter)
            {
                int matched = review.Restore(selection);
                return matched == 0 ? "No matching computers. Current marks kept. Check discovery." :
                    $"Marked {matched}/{selection.Hosts.Length} computers from \"{selection.Name}\"." +
                    (matched == selection.Hosts.Length ? "" : " Missing or changed hosts skipped.");
            }
            if (choice.Key == ConsoleKey.Delete)
            {
                bool visible = false;
                var input = await ConsoleForm.Read(() => visible = Prompt.Box("DELETE SAVED SELECTION?",
                    $"\"{selection.Name}\" ({selection.Hosts.Length} marked)\nCurrent marks and queued jobs stay unchanged.",
                    "[Y] Delete   [Esc] Cancel", true), ct);
                if (visible && input.Key == ConsoleKey.Y)
                {
                    Delete(selection);
                    saved = Read();
                    if (saved.Length == 0) return "Last saved selection deleted. Current marks unchanged.";
                    index = Math.Min(index, saved.Length - 1);
                }
            }
            else if (choice.Key == ConsoleKey.F2 && await RenameAsync(selection, ct) is { } renamed)
            {
                saved = Read();
                index = Math.Max(0, Array.FindIndex(saved, s => s.Name == renamed));
            }
            background();
        }
        return "No saved selections.";
    }
}
