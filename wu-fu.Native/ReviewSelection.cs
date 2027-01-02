namespace WuFu.Native;

internal enum HostFilter { All, Text, Scan, Deploy, Upgrade, Updates, Reboot, Issues, Unassessed }

internal sealed class ReviewEntry(string label, Target[] members, string key, ReviewEntry? parent, bool group)
{
    public string Label => label;
    private Target[]? filtered;
    public Target[] Members => filtered ?? members;
    internal void Filter(HashSet<string>? matches) =>
        filtered = matches == null ? null : members.Where(t => matches.Contains(t.Name)).ToArray();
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
    private IReadOnlyList<Target> visible;
    private bool filterDirty;
    internal HostFilter Filter { get; private set; }
    internal string Pattern { get; private set; } = "";
    internal int Showing => visible.Count;
    public int Count => Filter == HostFilter.All ? marked.Count : visible.Count(t => marked.Contains(t.Name));
    internal int HiddenMarks => marked.Count - Count;
    internal static string Label(HostFilter filter) => filter switch
    {
        HostFilter.Text => "Hostname or IP address...",
        HostFilter.Scan => "Ready to scan", HostFilter.Deploy => "Ready to deploy",
        HostFilter.Upgrade => "RDA upgrade required", HostFilter.Updates => "Pending updates",
        HostFilter.Reboot => "Pending reboot", HostFilter.Issues => "Failed / unreachable",
        HostFilter.Unassessed => "Not assessed", _ => "All hosts"
    };

    internal string FilterSummary(int width)
    {
        string counts = $"   Showing {Showing}/{Total}   Marked {Count}   Hidden marks {HiddenMarks}";
        if (counts.Length + 12 > width) counts = $"   {Showing}/{Total}   {Count} marked   {HiddenMarks} hidden";
        string label = Filter == HostFilter.Text ? Pattern : Label(Filter);
        int room = Math.Max(1, width - counts.Length - 3);
        if (label.Length > room) label = label[..(room - 1)] + "…";
        return $" / {label}{counts}";
    }

    private bool MatchesText(string value) =>
        Pattern.Contains('*') || Pattern.Contains('?')
            ? System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(Pattern, value, ignoreCase: true)
            : value.Contains(Pattern, StringComparison.OrdinalIgnoreCase);

    private bool Matches(Target target)
    {
        var row = Status(target);
        return Filter switch
        {
            HostFilter.All => true,
            HostFilter.Text => MatchesText(target.Name) || MatchesText(target.Address),
            HostFilter.Unassessed => row == null && target.SkipReason == null,
            HostFilter.Scan => target.SkipReason == null && row is { Done: true, Failed: false, ReadyFor: Readiness.Scan },
            HostFilter.Deploy => target.SkipReason == null && !target.Local && !target.AgentOnly &&
                row is { Done: true, Failed: false, ReadyFor: Readiness.Deploy },
            HostFilter.Upgrade => !target.Local && target.SkipReason == null &&
                row?.ReadyFor != Readiness.Deploy && (row?.ReadyFor == Readiness.Upgrade || target.Outdated(row?.Version)),
            HostFilter.Updates => row?.Result is { Error: null } result && (result.Remaining?.Length ?? (result.Installed ? 0 : result.Updates.Length)) > 0,
            HostFilter.Reboot => row?.Result?.RebootRequired == true,
            HostFilter.Issues => row is { Failed: true } or { ReadyFor: Readiness.Issue } or { Check.Health.Ready: false },
            _ => false
        };
    }

    // Rebuild once per published batch and keep focus on the same occurrence of a host.
    internal int Refresh(int index, HostFilter? change = null, string? pattern = null)
    {
        if (change == null && (!filterDirty || Filter is HostFilter.All or HostFilter.Text)) return index;
        if (change == HostFilter.Text)
        {
            Pattern = pattern?.Trim() ?? "";
            if (Pattern.Length == 0) change = HostFilter.All;
        }
        var key = Entries.ElementAtOrDefault(index)?.Key;
        Filter = change ?? Filter;
        filterDirty = false;
        visible = Filter == HostFilter.All ? targets : targets.Where(Matches).ToArray();
        var names = Filter == HostFilter.All ? null : visible.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots) Apply(root);
        Rebuild();
        int match = Entries.FindIndex(e => e.Key == key);
        return match >= 0 ? match : change != null ? 0 : Math.Min(index, Math.Max(0, Entries.Count - 1));

        void Apply(ReviewEntry entry)
        {
            entry.Filter(names);
            foreach (var child in entry.Children) Apply(child);
        }
    }

    internal async Task<(HostFilter Kind, string? Pattern)?> PickFilter(Action background, CancellationToken ct, Func<MenuOrigin>? parent = null)
    {
        var filters = Enum.GetValues<HostFilter>();
        var items = filters.Select(f => new MenuItem((f == Filter ? "* " : "  ") + Label(f), 0, Shortcut: "")).ToArray();
        int selected = (int)Filter;
        while (true)
        {
            var pick = await ActionMenu.PickRowAsync("HOST FILTER", items, background, ct, selected, parent: parent);
            if (pick == null) return null;
            selected = pick.Value.Index;
            if (filters[selected] != HostFilter.Text) return (filters[selected], null);
            var text = await ConsoleForm.Field("Filter hosts", "Hostname or IP address",
                "Type part of a name or address, or a pattern like DTSRV01* or 192.168.1.*.\n * matches any text, ? matches one character. Leave blank for all hosts.",
                Pattern, 255, ct, "hosts", allowEmpty: true);
            if (text != null) return (HostFilter.Text, text);
            background();
        }
    }
    public int Total => targets.Count;
    private readonly Dictionary<string, Row> assessments = new(StringComparer.OrdinalIgnoreCase);
    public bool HasResults => assessments.Count > 0;
    public Row? Status(Target host) => assessments.GetValueOrDefault(host.Name);

    public void Update(Row row)
    {
        assessments[row.Host.Name] = row;
        filterDirty = true;
    }

    public void Update(Target host, Assessment outcome) =>
        Update(Row.FromAssessment(host, outcome));

    public Target[] DeploymentTargets(ReviewEntry? focus = null) => ScanTargets(focus).Where(Remote.CanDeploy).ToArray();

    public int MarkReady(Readiness readiness)
    {
        var matches = visible.Where(t => t.SkipReason == null && (readiness != Readiness.Deploy || Remote.CanDeploy(t)) &&
            Status(t) is { Done: true, Failed: false } row &&
            (row.ReadyFor == readiness || (readiness == Readiness.Deploy && row.ReadyFor == Readiness.Upgrade))).ToArray();
        // Keep existing marks if there are no matches.
        if (matches.Length == 0) return 0;
        marked.ExceptWith(visible.Select(t => t.Name));
        foreach (var target in matches) marked.Add(target.Name);
        return matches.Length;
    }

    public (int Done, int Deploy, int Scan, int Pair, int Upgrade, int Issues) Summary(IEnumerable<Target>? scope = null)
    {
        int done = 0, deploy = 0, scan = 0, pair = 0, upgrade = 0, issues = 0;
        foreach (var target in scope ?? visible)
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
        this.targets = visible = targets;
        foreach (var target in targets)
        {
            if (previous?.marked.Contains(target.Name) == true) marked.Add(target.Name);
            if (previous?.Status(target) is { Done: true } old &&
                old.Host.Address.Equals(target.Address, StringComparison.OrdinalIgnoreCase) &&
                old.Host.Ssh == target.Ssh && old.Host.AgentOnly == target.AgentOnly &&
                (target.AgentOnly || old.Host.Credential == target.Credential) &&
                old.Host.SkipReason == target.SkipReason &&
                old.Host.Local == target.Local && old.Host.DirectoryRole == target.DirectoryRole)
            {
                target.ReportedRole ??= old.Host.ReportedRole;
                target.Linux ??= old.Host.Linux;
                target.RepositoryIssues = old.Host.RepositoryIssues;
                target.LinuxEnrolled |= old.Host.LinuxEnrolled;
                target.OfferedKey ??= old.Host.OfferedKey;
                target.ReportedAgent ??= old.Host.ReportedAgent;
                if (old.Host.DirectoryWindows == target.DirectoryWindows)
                    target.ReportedWindows ??= old.Host.ReportedWindows;
                target.Health = old.Host.Health;
                target.Baseline = old.Host.Baseline;
                Update(old with { Host = target });
            }
            if (!target.Custom && target.Groups.Length == 0 && target.GroupPath == null) roots.Add(Leaf(target, null));
        }

        var custom = targets.Where(t => t.Custom).ToArray();
        if (custom.Length > 0)
        {
            var branch = Branch("Custom hosts", custom, null, "custom");
            foreach (var host in custom) branch.Children.Add(Leaf(host, branch));
            roots.Add(branch);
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
        if (previous != null && previous.Filter != HostFilter.All) Refresh(0, previous.Filter, previous.Pattern);
        else Rebuild();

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
            if (entry.Members.Length == 0) return;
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

    public bool ApplySelectionKey(ConsoleKey key)
    {
        var names = visible.Select(t => t.Name);
        if (key == ConsoleKey.Add) marked.UnionWith(names);
        else if (key == ConsoleKey.Subtract) marked.ExceptWith(names);
        else if (key == ConsoleKey.Multiply) marked.SymmetricExceptWith(names);
        else return false;
        return true;
    }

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
    public Target[] ScanTargets(ReviewEntry? focus = null) =>
        focus is { IsGroup: false, Members.Length: 1 } && Count == 0 ? focus.Members :
        visible.Where(t => marked.Contains(t.Name)).ToArray();
}
