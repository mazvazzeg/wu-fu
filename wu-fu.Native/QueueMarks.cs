namespace WuFu.Native;

internal sealed partial class PlanQueue
{
    // Marks are an editor selection, separate from the HOLD hosts used by Save and Start.
    // Identities survive reordering, and two hosts may offer the same revision.
    private readonly HashSet<(string Host, PatchId Id)> marks = [];
    internal int MarkedCount => marks.Count;

    private bool Marked(InstallChoice step, Patch patch) =>
        patch.Identity is { } id && marks.Contains((step.Row.Host.Name, id));

    internal void MarkUpdate(int i, int p, Row[] snapshot)
    {
        var step = Choice(i);
        if (step == null || step.VerifyOnly || step.NeedsScan || p < 0 || p >= step.Patches.Length ||
            step.Patches[p].Identity is not { } id || live != null && !Editable(i, snapshot[i], true))
            throw new InvalidOperationException("Only waiting exact updates can be marked.");
        var key = (step.Row.Host.Name, id);
        if (!marks.Remove(key)) marks.Add(key);
    }

    internal QueueSubmission MarkedUpdates(Row[] snapshot, ReviewSelection? review = null,
        IEnumerable<Target>? targets = null)
    {
        var selected = new List<InstallChoice>();
        var positions = new List<int>();
        var remaining = new Dictionary<int, InstallChoice>();
        foreach (int i in order)
        {
            if (live != null && snapshot[i].Done) continue;
            if (Choice(i) is not { } step) continue;
            var take = step.Patches.Where(p => Marked(step, p)).ToArray();
            if (take.Length == 0) continue;
            if (live != null && !Editable(i, snapshot[i], true))
                throw new InvalidOperationException("A marked host started. Esc clears marks.");
            positions.Add(i);
            selected.Add(step with { Patches = take });
            if (step.Patches.Length != take.Length)
                remaining[i] = step with { Patches = step.Patches.Where(p => !Marked(step, p)).ToArray() };
        }
        if (selected.Count == 0 || selected.Sum(s => s.Patches.Length) != marks.Count)
            throw new InvalidOperationException("Marked updates changed. Esc clears marks.");
        if (review != null && targets != null)
        {
            ValidateScans(review, positions);
            // A transfer can put the controller first in HOLD. Resolve in safe order
            // while keeping the original offsets for partial transfers.
            var hosts = NamedPlan.Create("Queue", selected.Select(c => c.Row.Host).OrderBy(t => t.Local))
                .Resolve(targets).ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
            for (int n = 0; n < selected.Count; n++)
            {
                var row = selected[n].Row;
                selected[n] = selected[n] with { Row = row with { Host = hosts[row.Host.Name] } };
            }
        }
        return new(InstallPlan.Jobs(selected.ToArray()), positions.ToArray(), true, remaining);
    }

    private static QueueSubmission Subset(QueueSubmission selection, int[] offsets)
    {
        int[] positions = offsets.Select(n => selection.Positions[n]).ToArray();
        var steps = offsets.Select(n => selection.Plan.Choices[n]).OrderBy(c => c.Row.Host.Local).ToArray();
        return new(InstallPlan.Jobs(steps), positions, true,
            selection.Remainders!.Where(p => positions.Contains(p.Key)).ToDictionary());
    }

    // Preflight every target before changing either section. Each live job
    // commits under its worker lock, including the matching change to HOLD.
    internal QueueSubmission? EditMarked(PlanQueue hold, Row[] snapshot, bool move, Options options,
        ReviewSelection review, bool canSubmit, Action<int, Row, WaitingEdit>? editJob = null,
        Action? saveHold = null)
    {
        bool fromHold = hold.MarkedCount > 0;
        var source = fromHold ? hold : this;
        bool submit = fromHold && move;
        if (submit && !canSubmit) throw new InvalidOperationException("Cannot submit while recovery or admission is blocked.");
        var selection = source.MarkedUpdates(snapshot, submit ? review : null, submit ? options.Targets : null);
        var offsets = Enumerable.Range(0, selection.Positions.Length);
        if (!fromHold)
        {
            var parked = selection.Plan.Choices.Select(step => move ? hold.Parked(step) : null).ToArray();
            if (editJob == null) return null;
            // Prepending in reverse preserves visible host order.
            foreach (int n in offsets.Reverse())
            {
                int i = selection.Positions[n];
                var rest = selection.Remainders!.GetValueOrDefault(i);
                editJob(i, snapshot[i], new(rest, parked[n]));
                if (parked[n] != null) hold.Prepend(parked[n]!);
                if (rest == null) order.Remove(i);
                index = Math.Min(index, Math.Max(0, order.Count - 1));
                package = -1;
            }
            return null;
        }
        if (!move)
        {
            if (editJob != null)
            {
                hold.Submitted(selection, dispatched: false);
                saveHold!();
            }
            return null;
        }
        var transfers = offsets.Select(n => Subset(selection, [n])).ToArray();
        var destinations = transfers.Select(t => Promotion(snapshot, t)).ToArray();
        int[] fresh = offsets.Where(n => destinations[n].Merged == null).ToArray();
        var start = fresh.Length == 0 ? null : Subset(selection, fresh);
        if (start != null && snapshot.Any(r => !r.Done) && start.Plan.Choices.Any(c => c.Restart && c.Row.Host.Local))
            throw new InvalidOperationException("Finish other work before restarting this controller.");
        if (editJob != null)
            foreach (int n in offsets)
            {
                var (j, merged) = destinations[n];
                if (merged == null) continue;
                editJob(j, snapshot[j], new(merged, FromHold: transfers[n]));
                hold.Submitted(transfers[n]);
            }
        return start;
    }
}
