namespace WuFu.Native;

internal sealed class ReviewEntry(string label, Target[] members, string key, ReviewEntry? parent, bool group)
{
    public string Label => label;
    public Target[] Members => members;
    public bool IsGroup => group;
    public string Key => key;
    public ReviewEntry? Parent => parent;
    public int Depth { get; } = parent == null ? 0 : parent.Depth + 1;
    public List<ReviewEntry> Children { get; } = [];
    public bool Collapsed { get; set; }
}

internal sealed class ReviewSelection
{
    private readonly IReadOnlyList<Target> targets;
    private readonly HashSet<string> marked = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ReviewEntry> roots = [];
    private readonly Dictionary<string, ReviewEntry> branches = new(StringComparer.OrdinalIgnoreCase);
    public List<ReviewEntry> Entries { get; } = [];
    public int Count => marked.Count;
    public int Total => targets.Count;
    private readonly Dictionary<string, Row> assessments = new(StringComparer.OrdinalIgnoreCase);
    public bool HasResults => assessments.Count > 0;
    public Row? Status(Target host) => assessments.GetValueOrDefault(host.Name);

    public void Update(Row row) => assessments[row.Host.Name] = row;

    public void Update(Target host, Assessment outcome) =>
        Update(Row.FromAssessment(host, outcome));

    public Target[] DeploymentTargets() => targets.Where(t => marked.Contains(t.Name) &&
        !t.Local && t.SkipReason == null).ToArray();

    public int MarkReady(Readiness readiness)
    {
        var matches = targets.Where(t => t.SkipReason == null &&
            Status(t) is { Done: true, Failed: false } row &&
            (row.ReadyFor == readiness || (readiness == Readiness.Deploy && row.ReadyFor == Readiness.Upgrade))).ToArray();
        // Keep existing marks if there are no matches.
        if (matches.Length == 0) return 0;
        marked.Clear();
        foreach (var target in matches) marked.Add(target.Name);
        return marked.Count;
    }

    public (int Done, int Deploy, int Scan, int Pair, int Upgrade, int Issues) Summary(IEnumerable<Target>? scope = null)
    {
        int done = 0, deploy = 0, scan = 0, pair = 0, upgrade = 0, issues = 0;
        foreach (var target in scope ?? targets)
        {
            if (Status(target) is not { Done: true } row) continue;
            done++;
            if (row.Failed || target.SkipReason != null) issues++;
            else if (row.ReadyFor == Readiness.Deploy) deploy++;
            else if (row.ReadyFor == Readiness.Scan) scan++;
            else if (row.ReadyFor == Readiness.Pair) pair++;
            else if (row.ReadyFor == Readiness.Upgrade) upgrade++;
            if (!row.Failed && target.SkipReason == null && row.Check?.Health is { Ready: false }) issues++;
        }
        return (done, deploy, scan, pair, upgrade, issues);
    }

    public (int Scanned, int Pending, int Reboots) UpdateSummary(IEnumerable<Target> scope)
    {
        int scanned = 0, pending = 0, reboots = 0;
        foreach (var target in scope)
        {
            if (Status(target)?.Result is not { } result || result.Error != null && !result.RebootRequired) continue;
            scanned++;
            pending += result.Remaining?.Length ?? result.Updates.Length;
            if (result.RebootRequired) reboots++;
        }
        return (scanned, pending, reboots);
    }

    public ReviewSelection(IReadOnlyList<Target> targets, ReviewSelection? previous = null)
    {
        this.targets = targets;
        foreach (var target in targets)
        {
            if (previous?.marked.Contains(target.Name) == true) marked.Add(target.Name);
            if (previous?.Status(target) is { Done: true } old &&
                old.Host.Address.Equals(target.Address, StringComparison.OrdinalIgnoreCase) &&
                old.Host.Credential == target.Credential && old.Host.SkipReason == target.SkipReason &&
                old.Host.Local == target.Local && old.Host.DirectoryRole == target.DirectoryRole)
            {
                target.ReportedRole ??= old.Host.ReportedRole;
                target.ReportedAgent ??= old.Host.ReportedAgent;
                if (old.Host.DirectoryWindows == target.DirectoryWindows)
                    target.ReportedWindows ??= old.Host.ReportedWindows;
                target.Health = old.Host.Health;
                target.Baseline = old.Host.Baseline;
                Update(old with { Host = target });
            }
            if (target.Groups.Length == 0 && target.GroupPath == null) roots.Add(Leaf(target, null));
        }

        // Static memberships and the directory tree share marks but use separate namespaces.
        var groups = targets.SelectMany(t => t.Groups.Select(group => (group, t)))
            .GroupBy(pair => pair.group, pair => pair.t, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var branch = Branch(group.Key, group.ToArray(), null, "group");
            foreach (var host in branch.Members) branch.Children.Add(Leaf(host, branch));
            roots.Add(branch);
        }
        AddPaths(targets.Where(t => t.GroupPath != null), null, 0);
        Rebuild();

        ReviewEntry Branch(string label, Target[] members, ReviewEntry? parent, string prefix)
        {
            string key = $"{prefix}/{label.Length}:{label}";
            var entry = new ReviewEntry(label, members, key, parent, true);
            entry.Collapsed = previous != null && previous.branches.TryGetValue(key, out var prior)
                ? prior.Collapsed : parent != null;
            branches.Add(key, entry);
            return entry;
        }

        void AddPaths(IEnumerable<Target> hosts, ReviewEntry? parent, int level)
        {
            var children = parent?.Children ?? roots;
            var nested = hosts.Where(t => t.GroupPath!.Length > level)
                .GroupBy(t => t.GroupPath![level], StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var group in nested)
            {
                var branch = Branch(group.Key, group.ToArray(), parent, parent?.Key ?? "tree");
                children.Add(branch);
                AddPaths(branch.Members, branch, level + 1);
            }
            foreach (var target in hosts.Where(t => t.GroupPath!.Length == level))
                children.Add(Leaf(target, parent));
        }
    }

    private static ReviewEntry Leaf(Target host, ReviewEntry? parent) =>
        new(host.Name, [host], $"{parent?.Key}/host:{host.Name}", parent, false);

    private void Rebuild()
    {
        Entries.Clear();
        foreach (var root in roots) Append(root);
        void Append(ReviewEntry entry)
        {
            Entries.Add(entry);
            if (!entry.Collapsed)
                foreach (var child in entry.Children) Append(child);
        }
    }

    public int Navigate(int index, ConsoleKey key)
    {
        var entry = Entries[index];
        if (key == ConsoleKey.LeftArrow && (!entry.IsGroup || entry.Collapsed))
            return entry.Parent == null ? index : Entries.IndexOf(entry.Parent);
        if (!entry.IsGroup) return index;
        if (key == ConsoleKey.RightArrow && !entry.Collapsed)
            return entry.Children.Count == 0 ? index : index + 1;
        if (key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow or ConsoleKey.Enter)
        {
            entry.Collapsed = !entry.Collapsed;
            Rebuild();
        }
        return index;
    }

    public int MarkedIn(ReviewEntry entry) => entry.Members.Count(t => marked.Contains(t.Name));

    public bool ApplySelectionKey(ConsoleKey key) => SelectionKeys.Apply(key, marked, targets.Select(t => t.Name));

    internal int Restore(HostSelection selection)
    {
        var saved = selection.Hosts.ToHashSet();
        var matches = targets.Where(t => saved.Contains(SelectionHost.From(t))).Select(t => t.Name).ToArray();
        if (matches.Length == 0) return 0;
        marked.Clear();
        marked.UnionWith(matches);
        return marked.Count;
    }

    public int Toggle(int index)
    {
        var entry = Entries[index];
        bool clear = MarkedIn(entry) == entry.Members.Length;
        foreach (var target in entry.Members)
        {
            if (clear) marked.Remove(target.Name);
            else marked.Add(target.Name);
        }
        return Math.Min(index + 1, Entries.Count - 1);
    }

    // Filter the unique inventory, since the same host can appear in several groups.
    public Target[] ScanTargets() => targets.Where(t => marked.Contains(t.Name)).ToArray();
}
