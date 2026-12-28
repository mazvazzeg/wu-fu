namespace WuFu.Native;

// Apply editor changes only after the journal commits both sides of a transfer.
internal sealed record QueueSubmission(InstallPlan Plan, int[] Positions, bool Immediate = false,
    IReadOnlyDictionary<int, InstallChoice>? Remainders = null);
internal sealed record WaitingEdit(InstallChoice? RemainingJob, InstallChoice? ToHold = null,
    QueueSubmission? FromHold = null);

internal sealed partial class PlanQueue
{
    private static bool SameTarget(Target host, Target target) =>
        host.Name.Equals(target.Name, StringComparison.OrdinalIgnoreCase) ||
        host.Address.Equals(target.Address, StringComparison.OrdinalIgnoreCase) || host.Local && target.Local;

    internal bool Contains(Target target) => order.Any(i => SameTarget(Choice(i)!.Row.Host, target));

    internal static (InstallChoice Item, InstallChoice? Remaining) Split(InstallChoice step, int package)
    {
        if (package < 0) return (step, null);
        if (step.NeedsScan || step.VerifyOnly || package >= step.Patches.Length)
            throw new InvalidOperationException("Select an available exact update.");
        var rest = step.Patches.Where((_, n) => n != package).ToArray();
        return (step with { Patches = [step.Patches[package]] }, rest.Length == 0 ? null : step with { Patches = rest });
    }

    internal static InstallChoice Combine(InstallChoice target, InstallChoice incoming)
    {
        var a = target.Row.Host;
        var b = incoming.Row.Host;
        if (target.NeedsScan || incoming.NeedsScan || target.VerifyOnly || incoming.VerifyOnly ||
            !a.Name.Equals(b.Name, StringComparison.OrdinalIgnoreCase) || a.Local != b.Local ||
            !a.Address.Equals(b.Address, StringComparison.OrdinalIgnoreCase) ||
            target.Route.Online != incoming.Route.Online || target.Route.Proxy != incoming.Route.Proxy)
            throw new InvalidOperationException("Only exact updates for the same host and source can be combined.");
        if (target.Restart != incoming.Restart)
            throw new InvalidOperationException("Match reboot permissions with R before combining updates.");
        var combined = target with { Patches = [.. target.Patches, .. incoming.Patches] };
        if (!new Request("install-stream", target.Route, Updates: combined.Ids).ValidOperation)
            throw new InvalidOperationException("Duplicate, invalid or too many updates.");
        return combined;
    }

    private InstallChoice Parked(InstallChoice addition) =>
        Held.FirstOrDefault(c => SameTarget(c.Row.Host, addition.Row.Host)) is { } existing
            ? Combine(existing, addition) : addition;

    private bool Editable(int i, Row row, bool revision) =>
        row.CanRemove && row.Result == null && jobs![i].Plan is { PendingOnly: false, Recovering: false } &&
        (!revision || Choice(i) is { NeedsScan: false, Route.Exact: true, Patches.Length: > 0 });

    private (int Index, InstallChoice? Merged) Promotion(Row[] snapshot, QueueSubmission move)
    {
        var step = move.Plan.Choices.Single();
        int j = Array.FindIndex(snapshot, r => !r.Done && SameTarget(r.Host, step.Row.Host));
        if (j < 0) return (-1, null);
        if (!Editable(j, snapshot[j], true))
            throw new InvalidOperationException("Host is busy. Only a waiting exact job can receive updates.");
        return (j, Combine(Choice(j)!, step));
    }

    internal InstallChoice[] Held => order.Select(i => Choice(i)!).ToArray();

    internal void Prepend(InstallChoice step)
    {
        int i = order.FindIndex(n => SameTarget(Choice(n)!.Row.Host, step.Row.Host));
        if (i >= 0)
        {
            i = order[i];
            order.Remove(i);
            plan!.Advance(i, step);
            excluded.Remove(i);
            unavailable.Remove(i);
            folded.Remove(i);
        }
        else i = plan!.Append(step);
        order.Insert(0, i);
        loaded.Add(i); // its completed scan has been replaced in the tree by WAIT
        index = 0;
        package = -1;
    }

    internal void ToggleRestart()
    {
        int i = order[index];
        var choice = Choice(i)!;
        plan!.Advance(i, choice with { Restart = !choice.Restart });
    }

    internal QueueSubmission Prepare(ReviewSelection review, IEnumerable<Target> targets,
        bool single = false, bool all = false)
    {
        int[] positions = single ? [order[index]] : order.Where(i => all || !excluded.Contains(i)).ToArray();
        if (positions.Length == 0) throw new InvalidOperationException("No HOLD hosts selected.");
        ValidateScans(review, positions);
        var steps = positions.Select(i => Choice(i)!).OrderBy(c => c.Row.Host.Local).ToArray();
        var hosts = NamedPlan.Create("Queue", steps.Select(c => c.Row.Host)).Resolve(targets);
        for (int i = 0; i < steps.Length; i++)
            steps[i] = steps[i] with { Row = steps[i].Row with { Host = hosts[i] } };
        InstallChoice? remainder = null;
        if (single) (steps[0], remainder) = Split(steps[0], package);
        bool linked = !single && positions.Length == order.Count && binding != null;
        if (linked && binding!.RemoveCompleted != RemoveCompleted)
            throw new InvalidOperationException("Save the changed cleanup setting first.");
        return new(InstallPlan.Jobs(steps, linked ? original : null, linked ? binding : null), positions, single,
            remainder == null ? null : new Dictionary<int, InstallChoice> { [positions[0]] = remainder });
    }

    internal void Submitted(QueueSubmission submission, bool dispatched = true)
    {
        foreach (int i in submission.Positions)
        {
            if (submission.Remainders?.TryGetValue(i, out var remainder) == true)
            {
                plan!.Advance(i, remainder);
                if (dispatched) loaded.Add(i);
                continue;
            }
            order.Remove(i);
            excluded.Remove(i);
        }
        if (order.Count == 0) { original = null; binding = null; removeCompleted = null; }
        index = Math.Clamp(index, 0, Math.Max(0, order.Count - 1));
        package = -1;
    }

    internal List<MenuItem> ActionsFor(PlanQueue owner, PlanQueue hold, Row[] snapshot,
        Options options, ReviewSelection review, bool canSubmit)
    {
        var actions = new List<MenuItem>();
        bool held = owner == hold;
        bool busy = snapshot.Any(row => !row.Done);
        bool Ready(bool single = false, bool all = false)
        {
            if (!canSubmit) return false;
            try
            {
                var submission = hold.Prepare(review, options.Targets, single, all);
                if (single && Promotion(snapshot, submission).Merged != null) return true;
                var steps = submission.Plan.Choices;
                return (!busy || !steps.Any(c => c.Restart && c.Row.Host.Local)) &&
                    WorkPool.IdleTargets(steps.Select(c => c.Row.Host), snapshot).Length == steps.Count;
            }
            catch (InvalidDataException) { return false; }
            catch (InvalidOperationException) { return false; }
        }
        if (owner.HostCount > 0)
        {
            int i = owner.order[owner.index];
            bool host = owner.package < 0;
            var step = owner.Choice(i);
            var row = held ? step!.Row : snapshot[i];
            if (!host) actions.Add(new("Revision details", ConsoleKey.Enter));
            else if (owner.Patches(i).Length > 0)
                actions.Add(new(owner.folded.Contains(i) ? "Expand updates" : "Collapse updates", ConsoleKey.Enter));
            actions.Add(new("Host version", ConsoleKey.H));
            if (held && Ready(single: true))
                actions.Add(new(host ? "Move host to JOB now" : "Move update to JOB now", ConsoleKey.Tab));
            bool editable = !held && Editable(i, row, !host);
            if (editable)
            {
                try
                {
                    hold.Parked(Split(step!, owner.package).Item);
                    actions.Add(new(host ? "Move host to HOLD" : "Move update to HOLD", ConsoleKey.Tab));
                }
                catch (InvalidOperationException) { }
            }
            if (host && (held || editable && (step!.Restart || !row.Host.Local || liveRuns == 1)))
                actions.Add(new(step!.Restart ? "Remove reboot permission" : held ? "Allow reboot" : "Allow reboot...", ConsoleKey.R));
            if (held || (host ? row.CanRemove : editable))
                actions.Add(new(!host ? "Remove revision" : held ? "Remove HOLD host" :
                    row.Result != null ? "Skip waiting reboot..." : "Remove waiting job...", ConsoleKey.Delete));
        }
        if (hold.HostCount > 0)
        {
            if (!busy && Ready(all: true)) actions.Add(new("Start all HOLD hosts...", ConsoleKey.G));
            if (!busy && Ready()) actions.Add(new("Start marked HOLD hosts...", ConsoleKey.I));
            if (hold.order.Any(i => !hold.excluded.Contains(i)))
            {
                try
                {
                    hold.ValidateScans(review);
                    hold.Snapshot();
                    actions.Add(new("Save marked HOLD hosts as plan...", ConsoleKey.S));
                }
                catch (InvalidDataException) { }
            }
            actions.Add(new("Remove completed work from saved plan", ConsoleKey.F2,
                Shortcut: hold.RemoveCompleted ? "[ON]" : "[OFF]"));
        }
        actions.Add(new(pool!.Paused ? "Resume queue" : "Pause queue", ConsoleKey.F8));
        if (MarkedCount + hold.MarkedCount is > 0 and var count)
        {
            actions.RemoveAll(a => a.Key is ConsoleKey.Tab or ConsoleKey.Delete or ConsoleKey.G or ConsoleKey.I);
            foreach (bool move in new[] { true, false })
            {
                try
                {
                    EditMarked(hold, snapshot, move, options, review, canSubmit);
                    string destination = hold.MarkedCount > 0 ? "JOB now" : "HOLD";
                    actions.Insert(0, move ? new($"Move {count} marked updates to {destination}", ConsoleKey.Tab)
                        : new($"Remove {count} marked updates", ConsoleKey.Delete));
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException) { }
            }
        }
        return actions;
    }

    internal async Task<QueueSubmission?> EditAsync(PlanQueue hold, Options options,
        ReviewSelection review, PlanPicker picker, object workerGate, Action<int, Row> toggleRestart,
        Action saveHold, Action saveOrder, Action<int, Row, WaitingEdit> editJob,
        bool canSubmit, CancellationToken ct, string? message = null)
    {
        var owner = order.Count == 0 ? hold : this;
        marks.Clear();
        hold.marks.Clear();
        Row? pending = null;
        bool confirmRestart = false;
        var snapshot = live!();
        notice = message;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var size = (Console.WindowWidth, Console.WindowHeight);
            SyncRestarts(snapshot);
            if (owner.HostCount == 0) owner = order.Count == 0 ? hold : this;
            var rows = VisibleRows().Select(r => (Queue: this, r.Host, r.Package))
                .Concat(hold.VisibleRows().Select(r => (Queue: hold, r.Host, r.Package))).ToList();
            int current = rows.IndexOf((owner, owner.index, owner.package));
            if (current < 0 && rows.Count > 0)
            {
                owner.package = -1;
                current = rows.IndexOf((owner, owner.index, -1));
            }
            var status = QueueStatus.Read(snapshot, hold.HostCount, options.Parallel, pool!);
            DrawEditor(hold, options, snapshot, rows, current, status);
            bool visible = pending == null || Prompt.Box(confirmRestart ? "ALLOW REBOOT?" : "REMOVE WAITING HOST?",
                pending.Host.Label + "\n" + (confirmRestart ? "Apply the restart policy after installation." :
                pending.Result == null ? "Skip this host for this run." : "Skip restart and remaining steps. Installed updates stay installed."),
                "[Y] Confirm   [Esc] Cancel", true);
            while (!Console.KeyAvailable && size == (Console.WindowWidth, Console.WindowHeight))
            {
                await Task.Delay(80, ct);
                var latest = live();
                if (!latest.SequenceEqual(snapshot) || SyncRestarts(latest) ||
                    status.Jobs > 0 && pool!.Free != status.Limit - status.Workers) { snapshot = latest; break; }
            }
            if (!Console.KeyAvailable) continue;
            var input = Console.ReadKey(true);
            if (SelectionKeys.Resolve(input) is not { } key) continue;
            notice = null;
            try
            {
                if (pending != null)
                {
                    if (key == ConsoleKey.Escape) pending = null;
                    else if (key == ConsoleKey.Y && visible)
                    {
                        var expected = pending;
                        pending = null;
                        if (confirmRestart) toggleRestart(order[index], expected);
                        else Delete(expected);
                        snapshot = live();
                    }
                    continue;
                }
                if (key == ConsoleKey.F2)
                {
                    var item = await ActionMenu.PickAsync(owner == hold ? "HOLD" : "JOB",
                        ActionsFor(owner, hold, snapshot, options, review, canSubmit),
                        () => DrawEditor(hold, options, snapshot, rows, current, status), ct);
                    var latest = live();
                    bool changed = owner == this && HostCount > 0 && !ReferenceEquals(snapshot[order[index]], latest[order[index]]);
                    snapshot = latest;
                    if (item == null) continue;
                    key = item.Key;
                    if (changed && key is ConsoleKey.Tab or ConsoleKey.R or ConsoleKey.Delete or ConsoleKey.Add or ConsoleKey.Subtract)
                    {
                        notice = "This job changed. Review it again before editing.";
                        continue;
                    }
                    if (key == ConsoleKey.F2)
                    {
                        hold.ToggleCleanup();
                        saveHold();
                        notice = hold.RemoveCompleted ? "Remove completed work. S saves the plan." : "Keep completed work. S saves the plan.";
                        continue;
                    }
                }
                if (key == ConsoleKey.Escape && MarkedCount + hold.MarkedCount > 0)
                {
                    marks.Clear();
                    hold.marks.Clear();
                    continue;
                }
                if (key is ConsoleKey.Escape or ConsoleKey.F7) return null;
                if (key == ConsoleKey.F1)
                {
                    await WorkflowHelp.ShowAsync(HelpPage.Queue, status, options.AlwaysRestart, ct);
                    snapshot = live();
                    continue;
                }
                if (key == ConsoleKey.F8)
                {
                    pool!.SetPaused(!pool.Paused);
                    continue;
                }
                if (key is ConsoleKey.F5 or ConsoleKey.F6)
                {
                    notice = "Esc to select hosts or updates, then F5 JOB or F6 HOLD. Shift allows reboot.";
                    continue;
                }
                if (rows.Count == 0) continue;
                if (key is ConsoleKey.DownArrow or ConsoleKey.UpArrow or ConsoleKey.Home or ConsoleKey.End
                    or ConsoleKey.PageDown or ConsoleKey.PageUp)
                {
                    current = Math.Clamp(key switch
                    {
                        ConsoleKey.Home => 0, ConsoleKey.End => rows.Count - 1,
                        ConsoleKey.DownArrow => current + 1, ConsoleKey.UpArrow => current - 1,
                        ConsoleKey.PageDown => current + 8, _ => current - 8
                    }, 0, rows.Count - 1);
                    owner = rows[current].Queue;
                    owner.index = rows[current].Host;
                    owner.package = rows[current].Package;
                    continue;
                }
                int i = owner.order[owner.index];
                bool held = owner == hold;
                if (key is ConsoleKey.Spacebar or ConsoleKey.Insert && owner.package >= 0)
                {
                    if ((held ? this : hold).MarkedCount > 0)
                        throw new InvalidOperationException("Mark updates in one section at a time. Esc clears marks.");
                    owner.MarkUpdate(i, owner.package, snapshot);
                    if (current + 1 < rows.Count && rows[current + 1].Queue == owner)
                    {
                        owner.index = rows[current + 1].Host;
                        owner.package = rows[current + 1].Package;
                    }
                }
                else if (MarkedCount + hold.MarkedCount > 0 && key is ConsoleKey.Tab or ConsoleKey.Delete)
                {
                    bool fromHold = hold.MarkedCount > 0;
                    int count = MarkedCount + hold.MarkedCount;
                    QueueSubmission? move;
                    // Keep a worker from claiming the next marked host halfway through the edit.
                    lock (workerGate)
                    {
                        snapshot = live();
                        move = EditMarked(hold, snapshot, key == ConsoleKey.Tab, options, review, canSubmit, editJob, saveHold);
                    }
                    marks.Clear();
                    hold.marks.Clear();
                    if (move != null) return move;
                    if (key == ConsoleKey.Tab) owner = fromHold ? this : hold;
                    snapshot = live();
                    notice = $"{(key == ConsoleKey.Tab ? "Moved" : "Removed")} {count} marked update(s).";
                }
                else if (MarkedCount + hold.MarkedCount > 0 && key is ConsoleKey.G or ConsoleKey.I)
                    notice = "Tab moves marked updates. Esc clears marks before starting HOLD hosts.";
                else if (key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow) owner.Navigate(key);
                else if (key == ConsoleKey.H)
                {
                    var host = held ? owner.Choice(i)!.Row.Host : snapshot[i].Host;
                    notice = host.Label + " | " + host.VersionDetails(held ? owner.Choice(i)!.Row.Version : snapshot[i].Version);
                }
                else if (key == ConsoleKey.Enter)
                {
                    if (owner.package >= 0)
                    {
                        var patch = owner.Patches(i)[owner.package];
                        notice = $"{patch.Kb} {patch.Identity?.Id:D} rev {patch.Identity?.Revision} {patch.Title}";
                    }
                    else if (!owner.folded.Remove(i)) owner.folded.Add(i);
                }
                else if (key is ConsoleKey.Add or ConsoleKey.Subtract)
                {
                    if (!owner.Move(key == ConsoleKey.Add ? -1 : 1))
                        notice = "Cannot move this row. Only waiting peers in the same section can swap.";
                    else if (held) saveHold();
                    else saveOrder();
                    snapshot = live();
                }
                else if (key == ConsoleKey.S && hold.HostCount > 0)
                {
                    hold.inventory = options.Targets;
                    hold.ValidateScans(review);
                    if (await picker.SaveAsync(hold.Snapshot(), hold.original, hold.binding, ct) is { } savedPlan)
                    {
                        hold.original = savedPlan.Name;
                        hold.binding = savedPlan.Binding;
                        hold.removeCompleted = savedPlan.Prune;
                        saveHold();
                        notice = "Saved HOLD as " + savedPlan.Name;
                    }
                }
                else if (key is ConsoleKey.G or ConsoleKey.I)
                {
                    if (hold.HostCount == 0) notice = "No HOLD items.";
                    else if (snapshot.Any(r => !r.Done)) notice = "JOB still active. Tab promotes one HOLD host.";
                    else return hold.Prepare(review, options.Targets, all: key == ConsoleKey.G);
                }
                else if (key == ConsoleKey.Delete)
                {
                    if (held) { hold.Delete(); saveHold(); }
                    else if (package < 0 && snapshot[i].CanRemove) { pending = snapshot[i]; confirmRestart = false; }
                    else if (package >= 0 && Editable(i, snapshot[i], true))
                    {
                        var (_, rest) = Split(Choice(i)!, package);
                        editJob(i, snapshot[i], new(rest));
                        AfterRemoval(rest);
                        snapshot = live();
                    }
                    else notice = "Only waiting jobs and their exact updates can be removed.";
                }
                else if (key is ConsoleKey.Tab or ConsoleKey.R)
                {
                    if (key == ConsoleKey.R && owner.package >= 0) { notice = "Select the host row first."; continue; }
                    if (held)
                    {
                        if (key == ConsoleKey.Tab)
                        {
                            if (!canSubmit) throw new InvalidOperationException("Cannot submit while recovery or admission is blocked.");
                            var move = hold.Prepare(review, options.Targets, single: true);
                            var (j, merged) = Promotion(snapshot, move);
                            if (merged == null) return move;
                            editJob(j, snapshot[j], new(merged, FromHold: move));
                            hold.Submitted(move);
                            owner = this;
                            index = order.IndexOf(j);
                            folded.Remove(j);
                            package = -1;
                            snapshot = live();
                            continue;
                        }
                        hold.ToggleRestart();
                        saveHold();
                        continue;
                    }
                    var row = snapshot[i];
                    if (!Editable(i, row, package >= 0) || Choice(i) is not { } step)
                    {
                        notice = "Choose an unstarted installation. Recovery steps are locked.";
                        continue;
                    }
                    if (key == ConsoleKey.Tab)
                    {
                        var (item, rest) = Split(step, package);
                        var parked = hold.Parked(item);
                        editJob(i, row, new(rest, parked));
                        AfterRemoval(rest);
                        hold.Prepend(parked);
                        owner = hold;
                    }
                    else if (step.Restart) toggleRestart(i, row);
                    else { pending = row; confirmRestart = true; }
                    snapshot = live();
                }
                else if (held && hold.Toggle(key)) saveHold();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pending = null;
                notice = Dashboard.Clean(ex.Message);
                snapshot = live();
            }
        }
    }

    private void AfterRemoval(InstallChoice? rest)
    {
        if (rest == null)
        {
            order.RemoveAt(index);
            index = Math.Min(index, Math.Max(0, order.Count - 1));
            package = -1;
        }
        else package = Math.Min(package, rest.Patches.Length - 1);
    }

    private void DrawEditor(PlanQueue hold, Options options, Row[] snapshot,
        List<(PlanQueue Queue, int Host, int Package)> rows, int current, QueueStatus queue)
    {
        int width = Math.Max(1, Console.WindowWidth - 1), height = Console.WindowHeight - 1, y = 0;
        void Line(string text, ConsoleColor color = ConsoleColor.Gray, bool highlight = false)
        {
            if (y >= height) return;
            Console.SetCursorPosition(0, y++);
            Console.BackgroundColor = highlight ? ConsoleColor.DarkBlue : ConsoleColor.Black;
            Console.ForegroundColor = color;
            Console.Write(Dashboard.Clean(text).PadRight(width)[..width]);
        }
        Line(queue.Summary(width), queue.Paused ? ConsoleColor.Yellow : ConsoleColor.White, true);
        bool wide = width >= 115;
        Line($" Queue  {"Host / package",-23} Reboot  Status   " + (wide ? "Windows / Build       RDA         " : "") +
            $"Step   |  Prune {(hold.RemoveCompleted ? "yes" : "no")}", ConsoleColor.Cyan);
        Line(Prompt.Rule(width), ConsoleColor.DarkCyan);
        int capacity = Math.Max(1, height - 7);
        int start = Math.Max(0, current - capacity + 1);
        if (rows.Count == 0) Line(" Empty. Esc to mark hosts or updates. F5 adds JOB, F6 adds HOLD.");
        for (int n = start; n < Math.Min(rows.Count, start + capacity); n++)
        {
            var (q, host, p) = rows[n];
            int i = q.order[host];
            bool held = q == hold;
            var choice = q.Choice(i);
            var row = held ? choice!.Row : snapshot[i];
            if (p >= 0)
            {
                if (choice == null || p >= choice.Patches.Length) continue;
                var patch = choice.Patches[p];
                string label = patch.Label(held ? options.Route : choice.Route);
                string box = q.Marked(choice, patch) ? "[x]" : (held ? !choice.VerifyOnly : Editable(i, row, true)) ? "[ ]" : "   ";
                Line($"        {box} {(label == "" ? "" : label + "  ")}{patch.Kb}  {patch.Title}",
                    label.Length > 0 ? ConsoleColor.Yellow : ConsoleColor.Gray, n == current);
                continue;
            }
            string arrow = choice?.Patches.Length > 0 ? q.folded.Contains(i) ? ">" : "v" : " ";
            string mark = held ? q.excluded.Contains(i) ? "[ ] " : "[x] " : "";
            string name = mark + row.Host.Label;
            if (name.Length > 21) name = name[..20] + "~";
            string reboot = choice == null ? "-" : choice.Restart ? "yes" : "no";
            string status = held ? "HOLD" : JobProgress.Describe(row).Label;
            string step = choice == null ? jobs![i].Action : choice.NeedsScan ? "Auto" : choice.PendingOnly ? "Reboot" : $"Exact {choice.Patches.Length}";
            if (!held) step += "  " + row.State;
            if (held && hold.unavailable.Contains(i)) step = "Unavailable";
            string version = wide ? $"{row.Host.WindowsLabel(),-21} {row.Version,-11} " : "";
            Line($" {(held ? "HOLD" : "JOB ")}  {arrow} {name,-21} {reboot,-7} {status,-8} {version}{step}",
                held ? hold.unavailable.Contains(i) ? ConsoleColor.Yellow : ConsoleColor.Cyan :
                row.Failed ? ConsoleColor.Red : row.Done ? ConsoleColor.Green :
                row.Waiting ? ConsoleColor.Yellow : ConsoleColor.White, n == current);
        }
        while (y < height - 4) Line("");
        Line(Prompt.Rule(width), ConsoleColor.DarkCyan);
        string rowHint = " Esc to mark hosts or updates, then F5 JOB or F6 HOLD. Shift allows reboot.";
        if (current >= 0)
        {
            var (owner, position, item) = rows[current];
            int i = owner.order[position];
            rowHint = owner == hold
                ? item >= 0 ? " Space/Ins Mark   Tab To JOB now   +/- Move   Del Remove   Enter Details"
                    : " Tab To JOB now   R Reboot permission   +/- Move   Del Remove   Enter Fold"
                : item >= 0 ? Editable(i, snapshot[i], true)
                    ? " Space/Ins Mark   Tab To HOLD   Del Remove update   Enter Details   Left Host"
                    : " Enter Details   Left Host   Only waiting exact updates are editable."
                : snapshot[i].Done ? " Finished. Completed rows are excluded from the JOB count."
                : !snapshot[i].CanRemove ? " In progress. F8 controls future dispatch. This step can finish."
                : snapshot[i].Result != null ? " Waiting for reboot   +/- Priority   Del Skip restart   Enter Fold"
                : jobs![i].Plan is { PendingOnly: false, Recovering: false }
                    ? " Tab To HOLD   R Reboot permission   +/- Move   Del Remove   Enter Fold"
                    : jobs[i].Plan == null ? " Waiting   +/- Move   Del Remove" : " Waiting   Del Remove   Enter Fold";
        }
        if (MarkedCount + hold.MarkedCount > 0) rowHint = " Space/Ins Toggle update   Arrows Move   Enter Details";
        Line(notice ?? rowHint,
            notice == null ? ConsoleColor.Cyan : ConsoleColor.Yellow);
        Line(MarkedCount + hold.MarkedCount is > 0 and var count
            ? $" {count} marked in {(MarkedCount > 0 ? "JOB" : "HOLD")}   Tab To {(MarkedCount > 0 ? "HOLD" : "JOB now")}   Del Remove marked   Esc Clear marks"
            : hold.HostCount == 0 ? " Esc to add more work from the tree or update review." :
            (queue.Jobs == 0 ? " G Start all HOLD   i Start marked   " : " ") +
            "S Save marked   Space/Ins Mark   * Invert", ConsoleColor.White, true);
        string back = MarkedCount + hold.MarkedCount > 0 ? "F7 Back" : "Esc Back";
        Line($" F1 Help  F2 Actions  {queue.DispatchKey}  H Version  Arrows Move  Home/End  {back}");
        Console.ResetColor();
    }
}
