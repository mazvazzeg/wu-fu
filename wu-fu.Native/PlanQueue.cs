namespace WuFu.Native;

// Only installs have revisions. Resolve the current step on each refresh
// because an automatic scan or a follow-up pass can replace it.
internal sealed record LiveJob(string Action, InstallPlan? Plan, int Index, WorkPool.Ticket? Ticket = null)
{
    internal InstallChoice? Choice => Plan?.Choices[Index];

    internal WorkPool.Ticket? MovableTicket(Row row)
    {
        if (!row.CanRemove || Plan?.Sequence != null || Plan?.Recovering == true) return null;
        if (row.Host.Local && Plan?.Restart == true) return null;
        if (row.Result != null) return Plan?.Restart == true ? Ticket : null;
        return Plan?.PendingOnly == true ? null : Ticket;
    }
}

// Only an unconfirmed draft can merge selections from the current scans.
internal sealed partial class PlanQueue
{
    private readonly ListViewport viewport = new();
    private int recoveryRows = 1;
    internal static PlanCommand Shortcut(ConsoleKeyInfo input) => input.Modifiers == 0 ? input.Key switch
    {
        ConsoleKey.F7 => PlanCommand.Queue,
        ConsoleKey.F8 => PlanCommand.Pause,
        _ => PlanCommand.None
    } : PlanCommand.None;

    private readonly InstallPlan? plan;
    private readonly SavedPlan? saved;
    private readonly Func<Row[]>? live;
    private readonly int liveRuns;
    private readonly LiveJob[]? jobs;
    private readonly WorkPool? pool;
    private readonly List<int> order;
    private readonly Action<int, Row>? removeWaiting;
    private readonly Func<int, int, bool>? swapSerial;
    private readonly RunArchive? archive;
    private readonly List<int> removed = [];
    private readonly HashSet<int> excluded = [];
    private int index, scroll;
    private int package = -1;
    private readonly HashSet<int> folded = [];
    private bool details, confirm;
    private string? notice;
    private bool Draft => saved == null && live == null;
    internal bool OrderSaved { get; private set; }
    internal bool HistoryFailed { get; private set; }
    private string? original;
    private PlanBinding? binding;
    private bool? removeCompleted;
    internal bool RemoveCompleted => removeCompleted ?? order.Any(i => !excluded.Contains(i) && !plan!.Choices[i].NeedsScan);
    internal void ToggleCleanup() => removeCompleted = !RemoveCompleted;
    private IEnumerable<Target>? inventory;
    private readonly HashSet<int> loaded = [];
    private readonly HashSet<int> unavailable = [];

    // Keep saved identities visible for editing even after a machine leaves
    // inventory. Resolve every retained identity again before save or execution.
    internal PlanQueue(NamedPlan named, UpdateRoute route, IEnumerable<Target> inventory)
        : this(InstallPlan.Ordered(named, named.Hosts.Select(h => {
            var target = new Target(h.Name, h.Address, h.Local, []);
            return h.Ssh?.Bind(target) ?? target;
        }).ToArray(),
            route, false, editing: true), null)
    {
        original = named.Name;
        binding = named.Binding;
        removeCompleted = named.Prune;
        loaded.UnionWith(order);
        this.inventory = inventory;
        var current = inventory.ToLookup(t => t.Name, StringComparer.OrdinalIgnoreCase);
        foreach (int i in order)
            if (named.Hosts[i].Match(current) == null) unavailable.Add(i);
    }

    internal PlanQueue(Target[] hosts, UpdateRoute route, string? name)
        : this(InstallPlan.Ordered(name ?? "New plan", hosts, route, true), null) => original = name;

    internal PlanQueue(InstallPlan? plan, SavedPlan? saved, Func<Row[]>? live = null,
        Action<int, Row>? removeWaiting = null, RunArchive? archive = null, int liveRuns = 1, LiveJob[]? jobs = null,
        WorkPool? pool = null, Func<int, int, bool>? swapSerial = null)
    {
        this.plan = live == null && saved == null && plan is { Sequence: null, PendingOnly: false }
            ? plan.Draft(Enumerable.Range(0, plan.Choices.Count), true) : plan;
        this.saved = saved;
        this.live = live;
        this.liveRuns = liveRuns;
        this.jobs = jobs;
        this.pool = pool;
        this.removeWaiting = removeWaiting;
        this.swapSerial = swapSerial;
        this.archive = archive;
        var snapshot = live?.Invoke();
        order = Enumerable.Range(0, snapshot?.Length ?? saved?.Hosts.Length ?? plan?.Choices.Count ?? 0)
            .Where(i => snapshot == null || !snapshot[i].Removed).ToList();
        if (pool != null && jobs != null)
        {
            order = order.OrderBy(i => jobs[i].Ticket?.Position ?? i).ToList();
            SyncRestarts(snapshot, keepSelection: false);
        }
    }

    // Install completion order can differ from submission order. Only reorder
    // the rows waiting for a reboot, keeping the cursor on the same host.
    private bool SyncRestarts(Row[]? rows, bool keepSelection = true)
    {
        if (pool == null || jobs == null || rows == null || order.Count < 2) return false;
        var ranks = pool.RestartOrder();
        if (ranks.Count < 2) return false;
        var positions = new List<int>();
        for (int n = 0; n < order.Count; n++)
            if (jobs[order[n]].MovableTicket(rows[order[n]]) is { } ticket && ranks.ContainsKey(ticket))
                positions.Add(n);
        var sorted = positions.Select(n => order[n]).OrderBy(i => ranks[jobs[i].Ticket!]).ToArray();
        int selected = order[index];
        bool changed = false;
        for (int n = 0; n < sorted.Length; n++)
        {
            if (order[positions[n]] != sorted[n]) changed = true;
            order[positions[n]] = sorted[n];
        }
        if (changed && keepSelection) index = order.IndexOf(selected);
        return changed;
    }

    internal int HostCount => order.Count;
    internal int PackageCount => order.Sum(i => Patches(i).Length);

    internal List<(int? Index, InstallChoice Choice)> CheckAppend(InstallPlan addition)
    {
        if (!Draft || plan == null || addition.PendingOnly || addition.Saved != null)
            throw new InvalidOperationException("Only unconfirmed choices can be added to a draft.");
        var existing = order.ToDictionary(i => plan.Choices[i].Row.Host.Name, StringComparer.OrdinalIgnoreCase);
        var changes = new List<(int? Index, InstallChoice Choice)>();
        foreach (var choice in addition.Choices)
        {
            if (!existing.TryGetValue(choice.Row.Host.Name, out int i))
            {
                changes.Add((null, choice));
                continue;
            }
            var old = plan.Choices[i];
            if (old.VerifyOnly) throw new InvalidDataException($"Verify {choice.Row.Host.Label} before adding updates.");
            if (old.NeedsScan != choice.NeedsScan)
                throw new InvalidDataException($"{choice.Row.Host.Label} already queued. Remove it first to change mode.");
            if (old.Row.Host.Local != choice.Row.Host.Local ||
                SshBinding.Capture(old.Row.Host) != SshBinding.Capture(choice.Row.Host) ||
                !old.Row.Host.Address.Equals(choice.Row.Host.Address, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Address changed for {choice.Row.Host.Label}. Remove it first.");
            if (old.NeedsScan)
            {
                changes.Add((i, choice with { Restart = old.Restart }));
                continue;
            }
            if (!ReferenceEquals(old.Row.Result, choice.Row.Result))
            {
                var offers = choice.Row.Result!.Updates.Where(p => !p.Reoffered && !p.PackageHeld).Select(p => p.Identity).ToHashSet();
                if (!loaded.Contains(i) || old.Route.Online != choice.Route.Online ||
                    old.Route.Proxy != choice.Route.Proxy || !old.Ids.All(offers.Contains))
                    throw new InvalidDataException($"Scan changed for {choice.Row.Host.Label}. Remove it from the queue first.");
            }
            var merged = old.Patches.Concat(choice.Patches).DistinctBy(p => p.Identity).ToArray();
            if (merged.Length > Request.BatchLimit) throw new InvalidDataException("Too many updates. Select a smaller batch.");
            changes.Add((i, choice with { Patches = merged, Restart = old.Restart }));
        }
        return changes;
    }

    internal void Append(InstallPlan addition)
    {
        var changes = CheckAppend(addition);
        if (plan == null) throw new InvalidOperationException("No HOLD queue.");
        foreach (var (position, choice) in changes)
        {
            if (position is int i)
            {
                plan.Advance(i, choice);
                loaded.Remove(i);
                unavailable.Remove(i);
                excluded.Remove(i);
                folded.Remove(i);
            }
            else
            {
                int at = order.Count;
                if (!choice.Row.Host.Local && at > 0 && plan.Choices[order[^1]].Row.Host.Local) at--;
                order.Insert(at, plan.Append(choice));
            }
        }
        index = 0;
        package = -1;
        notice = null;
    }

    internal void ValidateScans(ReviewSelection review, IEnumerable<int>? selected = null)
    {
        foreach (int i in selected ?? order.Where(i => !excluded.Contains(i)))
        {
            if (loaded.Contains(i) || plan!.Choices[i].NeedsScan) continue;
            var row = plan!.Choices[i].Row;
            var current = review.Status(row.Host);
            if (current == null || !ReferenceEquals(current.Result, row.Result) ||
                current.Host != row.Host && (row.Host.Ssh == null ||
                    current.Host.Address != row.Host.Address || SshBinding.Capture(current.Host) != SshBinding.Capture(row.Host)))
                throw new InvalidDataException($"Stale scan for {row.Host.Label}. Remove this host and add it again.");
        }
    }

    internal bool Move(int direction)
    {
        if (order.Count == 0 || direction is not (-1 or 1)) return false;
        if (package >= 0)
        {
            if (!Draft) return false;
            int i = order[index], to = package + direction;
            var patches = Patches(i).ToArray();
            if (to < 0 || to >= patches.Length) return false;
            (patches[package], patches[to]) = (patches[to], patches[package]);
            plan!.Advance(i, plan.Choices[i] with { Patches = patches });
            package = to;
            return true;
        }
        if (live != null)
        {
            if (pool == null || jobs == null) return false;
            var rows = live();
            SyncRestarts(rows);
            if (swapSerial != null && jobs[order[index]].Plan is { Sequence: not null, Recovering: false })
            {
                int to = index + direction;
                if (to < 0 || to >= order.Count) return false;
                if (!swapSerial(order[index], order[to])) return false;
                index = to;
                return true;
            }
            bool reboot = rows[order[index]].Result != null;
            WorkPool.Ticket? TicketAt(int n)
            {
                var row = rows[order[n]];
                return (row.Result != null) == reboot ? jobs[order[n]].MovableTicket(row) : null;
            }
            if (TicketAt(index) is not { } selected) return false;
            for (int n = index + direction; n >= 0 && n < order.Count; n += direction)
            {
                if (TicketAt(n) is not { } other) continue;
                if (!pool.TrySwap(selected, other, reboot)) return false;
                (order[index], order[n]) = (order[n], order[index]);
                index = n;
                return true;
            }
            return false;
        }
        int next = index + direction;
        if (next < 0 || next >= order.Count) return false;
        int a = order[index], b = order[next];
        if (saved != null)
        {
            if (!saved.Hosts[a].Movable || !saved.Hosts[b].Movable || saved.Hosts[a].Phase != saved.Hosts[b].Phase)
                return false;
        }
        else if (plan!.Choices[a].Row.Host.Local || plan.Choices[b].Row.Host.Local) return false;
        (order[index], order[next]) = (b, a);
        index = next;
        return true;
    }

    internal Target[] Included()
    {
        var hosts = Steps().Select(s => s.Row.Host).ToArray();
        return inventory == null || hosts.Length == 0 ? hosts : NamedPlan.Create(original ?? "Queue", hosts).Resolve(inventory);
    }
    internal bool Toggle(ConsoleKey key)
    {
        if (!Draft || order.Count == 0) return false;
        if (key == ConsoleKey.Multiply)
        {
            excluded.SymmetricExceptWith(order);
            return true;
        }
        if (key != ConsoleKey.Spacebar) return false;
        if (package >= 0) { notice = "Mark hosts on the host row. Del removes an update."; return true; }
        if (!excluded.Add(order[index])) excluded.Remove(order[index]);
        index = Math.Min(index + 1, order.Count - 1);
        return true;
    }

    internal bool HandleOrderKey(ConsoleKeyInfo input)
    {
        int direction = SelectionKeys.Resolve(input) switch
        {
            ConsoleKey.Add => -1, ConsoleKey.Subtract => 1, _ => 0
        };
        if (direction == 0) return false;
        if (!Move(direction))
            notice = package >= 0 ? "Move updates within their draft host only." :
                live != null ? "No move available. Choose another WAIT host in the same queue." :
                "Cannot move past this position. The controller always restarts last.";
        return true;
    }

    internal bool Delete(Row? expected = null)
    {
        if (order.Count == 0) return false;
        int i = order[index];
        if (package >= 0)
        {
            if (!Draft) return false;
            var patches = Patches(i).Where((_, n) => n != package).ToArray();
            package = Math.Min(package, patches.Length - 1);
            if (patches.Length > 0)
            {
                plan!.Advance(i, plan.Choices[i] with { Patches = patches });
                return true;
            }
            // Removing the final package also removes its host.
        }
        if (live != null)
        {
            if (removeWaiting == null || expected?.CanRemove != true) return false;
            removeWaiting(i, expected);
        }
        if (saved != null)
        {
            if (!saved.Hosts[i].Removable) return false;
            removed.Add(i);
        }
        excluded.Remove(i);
        order.RemoveAt(index);
        if (Draft && order.Count == 0)
        {
            original = null;
            binding = null;
            removeCompleted = null;
        }
        index = Math.Min(index, Math.Max(0, order.Count - 1));
        return true;
    }

    internal void Save(string path)
    {
        HistoryFailed = !PlanStore.Reorder(path, saved!, order.ToArray(), removed.ToArray(), archive);
        OrderSaved = true;
    }

    private InstallChoice[] Steps() => order.Where(i => !excluded.Contains(i)).Select(i => plan!.Choices[i])
        .OrderBy(step => step.Row.Host.Local).ToArray();
    internal NamedPlan Snapshot() => NamedPlan.Capture(original ?? "Queue", Included(), Steps(), RemoveCompleted);

    internal InstallPlan Review(bool reboot)
    {
        if (original != null && (binding?.RemoveCompleted ?? false) != RemoveCompleted)
            throw new InvalidDataException("Press S to save the changed cleanup setting first.");
        return InstallPlan.Queue(original ?? "Queue", Included(), Steps(), reboot, binding);
    }

    private List<(int Host, int Package)> VisibleRows()
    {
        var rows = new List<(int, int)>();
        for (int n = 0; n < order.Count; n++)
        {
            rows.Add((n, -1));
            if (folded.Contains(order[n])) continue;
            int count = Patches(order[n]).Length;
            for (int p = 0; p < count; p++) rows.Add((n, p));
        }
        return rows;
    }

    internal void Navigate(ConsoleKey key)
    {
        if (order.Count == 0) return;
        if (!details && key == ConsoleKey.LeftArrow)
        {
            if (package >= 0) package = -1;
            else folded.Add(order[index]);
            return;
        }
        if (!details && key == ConsoleKey.RightArrow)
        {
            folded.Remove(order[index]);
            return;
        }
        if (key is not (ConsoleKey.Home or ConsoleKey.End or ConsoleKey.UpArrow or ConsoleKey.DownArrow
            or ConsoleKey.PageUp or ConsoleKey.PageDown)) return;
        var rows = VisibleRows();
        if (details)
            scroll = ListViewport.Scroll(key, scroll, Patches(order[index]).Length + 1, recoveryRows);
        else (index, package) = rows[viewport.Move(key, rows.IndexOf((index, package)), rows.Count)];
    }

    internal async Task ShowRecoveryAsync(string path, CancellationToken ct)
    {
        if (saved == null) throw new InvalidOperationException("No recovery queue.");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var size = (Console.WindowWidth, Console.WindowHeight);
            DrawRecovery();
            bool visible = !confirm || Prompt.Box("SAVE RECOVERY QUEUE?",
                removed.Count == 0 ? "Save the new queue order. No work starts now." :
                    $"Remove {removed.Count} host(s) from recovery and save the order.\n" +
                    string.Join(", ", removed.Take(4).Select(Name)) + (removed.Count > 4 ? " ..." : "") +
                    "\nSkipped restarts may still be required. No work starts now.",
                "[Y] Save queue   [Esc] Cancel", removed.Count > 0);
            while (!Console.KeyAvailable && size == (Console.WindowWidth, Console.WindowHeight))
                await Task.Delay(60, ct);
            if (!Console.KeyAvailable) continue;
            var input = Console.ReadKey(true);
            notice = null;
            if (SelectionKeys.Resolve(input) is not { } key) continue;
            if (confirm)
            {
                if (key == ConsoleKey.Escape) confirm = false;
                else if (key == ConsoleKey.Y && visible) { Save(path); return; }
                continue;
            }
            if (key == ConsoleKey.Escape && !details) return;
            if (key == ConsoleKey.S && !details) { confirm = true; continue; }
            if (order.Count == 0) continue;
            if (key is ConsoleKey.Enter or ConsoleKey.Escape)
            {
                details = !details;
                scroll = 0;
                continue;
            }
            Navigate(key);
            if (details) continue;
            if (key == ConsoleKey.Delete)
                notice = Delete() ? "Removal staged. S saves changes. Esc discards them." :
                    "Cannot remove an active, completed or unverified step.";
            else HandleOrderKey(input);
        }
    }

    private InstallChoice? Choice(int i) => jobs?[i].Choice ?? plan?.Choices[i];
    private Patch[] Patches(int i) => saved?.Hosts[i].Patches ?? Choice(i)?.Patches ?? [];
    private string Name(int i) => saved?.Hosts[i].Name ?? plan!.Choices[i].Row.Host.Label;

    private void DrawRecovery()
    {
        int width = Math.Max(1, Console.WindowWidth - 1), height = Console.WindowHeight - 1, y = 0;
        var columns = new HostColumns(width);
        void Line(string text, ConsoleColor color = ConsoleColor.Gray, bool highlight = false, bool? outdated = null)
        {
            if (y >= height) return;
            Console.SetCursorPosition(0, y++);
            Console.BackgroundColor = highlight ? ConsoleColor.DarkBlue : ConsoleColor.Black;
            Console.ForegroundColor = color;
            columns.Write(Dashboard.Clean(text).PadRight(width)[..width], outdated);
        }
        string Label(int i, Patch patch) => patch.Label(saved!.Hosts[i].Route);
        Line($" RECOVERY QUEUE | Hosts {order.Count} | {saved!.Sequence ?? "Interrupted run"}", ConsoleColor.White, true);
        Line(details ? " " + Name(order[index]) : "    ORDER   HOST   /   UPDATES   /   STATUS", ConsoleColor.Cyan);
        Line(Prompt.Rule(width), ConsoleColor.DarkCyan);
        int capacity = Math.Max(1, height - 6);
        recoveryRows = capacity;
        if (order.Count == 0) Line(" No steps left. S saves removals. Esc cancels.", ConsoleColor.Yellow);
        else if (details)
        {
            int i = order[index];
            var patches = Patches(i);
            var route = saved.Hosts[i].Route;
            scroll = Math.Min(scroll, Math.Max(0, patches.Length + 1 - capacity));
            if (scroll == 0) Line($" Source {route.Source}   Proxy {route.Proxy ?? "system"}", ConsoleColor.Cyan);
            if (saved.Hosts[i].Phase == PlanPhase.AwaitScan) Line(" Fresh scan at this step.");
            foreach (var patch in patches.Skip(Math.Max(0, scroll - 1)).Take(height - y - 3))
                Line($" {Label(i, patch)} {patch.Kb}  rev {patch.Identity?.Revision}  {patch.Title}");
        }
        else
        {
            var rows = VisibleRows();
            if (!rows.Contains((index, package))) package = -1;
            int start = viewport.Show(rows.IndexOf((index, package)), rows.Count, capacity);
            foreach (var (n, p) in rows.Skip(start).Take(capacity))
            {
                int i = order[n];
                bool selected = index == n && package == p;
                if (p >= 0)
                {
                    var patches = Patches(i);
                    if (p >= patches.Length) continue; // live pass changed
                    var patch = patches[p];
                    string flag = Label(i, patch);
                    Line($"            {(flag.Length == 0 ? "" : flag + "  ")}{patch.Kb}  {patch.Title}",
                        flag != "" ? ConsoleColor.Yellow : excluded.Contains(i) ? ConsoleColor.DarkGray : ConsoleColor.Gray, selected);
                    continue;
                }
                string arrow = Patches(i).Length == 0 ? " " : folded.Contains(i) ? ">" : "v";
                var host = saved.Hosts[i];
                string count = host.Phase == PlanPhase.AwaitScan ? "All" : host.Patches.Length.ToString();
                string reboot = (host.Restart ?? saved.Restart) ? "Reboot allowed" : "No reboot";
                Line($" {n + 1,3} {arrow}  {Name(i)}   |   {count}   |   {host.Phase}   |   {reboot}   {host.Cycle?.Label}",
                    ConsoleColor.White, selected);
            }
        }
        while (y < height - 3) Line("");
        Line(Prompt.Rule(width), ConsoleColor.DarkCyan);
        Line(notice ?? (details ? " Up/Down Scroll    Esc Back" :
            " Arrows Navigate/fold    Enter Details    Esc Close"), ConsoleColor.Cyan);
        Line(details ? " Esc Back" : " + Up  - Down   Del Remove waiting host   S Save changes", ConsoleColor.White, true);
        Console.ResetColor();
    }
}
