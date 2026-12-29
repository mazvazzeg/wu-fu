namespace WuFu.Native;

internal sealed class PlanPicker(string path)
{
    internal string Path => path;

    internal async Task<bool> ConfirmReplace(bool clear, CancellationToken ct)
    {
        while (true)
        {
            var input = await ReadAsync(() => Prompt.Box(clear ? "CLEAR HOLD QUEUE?" : "REPLACE HOLD QUEUE?",
                "Unsaved entries and edits will be lost. Saved plans stay on disk.",
                "[Y] Continue   [Esc] Cancel", true), ct);
            if (input?.Key == ConsoleKey.Escape) return false;
            if (input?.Key == ConsoleKey.Y) return true;
        }
    }

    // A resize requests a fresh frame, without repainting while idle.
    private static async Task<ConsoleKeyInfo?> ReadAsync(Func<bool> draw, CancellationToken ct)
    {
        var size = (Console.WindowWidth, Console.WindowHeight);
        bool visible = draw();
        while (size == (Console.WindowWidth, Console.WindowHeight))
        {
            ct.ThrowIfCancellationRequested();
            if (Console.KeyAvailable)
            {
                var key = Console.ReadKey(true);
                if (visible || key.Key == ConsoleKey.Escape) return key;
            }
            await Task.Delay(35, ct);
        }
        return null;
    }

    internal async Task<NamedPlan?> SaveAsync(NamedPlan draft, string? original, PlanBinding? binding, CancellationToken ct)
    {
        var library = PlanLibrary.Read(path);
        string name = original ?? "";
        bool replace = false;
        int exact = draft.Hosts.Count(h => h.Updates != null);
        string scope = $"{draft.Kind} | Automatic hosts {draft.Hosts.Length - exact} | Exact hosts {exact}\n" +
            (draft.Prune ? "Remove confirmed work as it finishes. Keep unfinished work." :
                "Keep this plan unchanged after runs.");
        while (true)
        {
            var input = await ReadAsync(() => Prompt.Box(replace ? "REPLACE NAMED PLAN?" : "SAVE NAMED PLAN",
                scope + "\nNo work starts now.\n\n" +
                (replace ? name.Trim() : "Name   " + name + "_"),
                replace ? "[Y] Replace   [Esc] Back" : "[Enter] Save   [Esc] Cancel", replace), ct);
            if (input is not { } key) continue;
            if (replace)
            {
                if (key.Key == ConsoleKey.Escape) replace = false;
                if (key.Key != ConsoleKey.Y) continue;
            }
            else
            {
                if (key.Key == ConsoleKey.Escape) return null;
                if (key.Key == ConsoleKey.Backspace && name.Length > 0) name = name[..^1];
                else if (!char.IsControl(key.KeyChar) && name.Length < 60) name += key.KeyChar;
                if (key.Key != ConsoleKey.Enter || name.Trim().Length == 0) continue;
                if (library.Find(name.Trim()) != null) { replace = true; continue; }
            }
            var plan = draft with { Name = name.Trim() };
            if (plan.Name.Equals(original, StringComparison.OrdinalIgnoreCase) &&
                library.Find(plan.Name) is { } saved && saved.Binding == binding)
                plan = plan.PreserveProgress(saved);
            library.Change(path, plan);
            return plan;
        }
    }

    private static int RowHeight(int width) => width < 78 ? 3 : 2;

    internal static string[] Lines(NamedPlan plan, int width)
    {
        var stats = plan.Stats ?? PlanStats.Initial(plan);
        string kind = plan.Kind + (plan.Prune ? " | Remove done" : " | Keep all");
        int room = Math.Max(1, width - kind.Length - 4);
        string name = plan.Name.Length > room ? plan.Name[..(room - 1)] + "~" : plan.Name;
        string title = $" {name.PadRight(room)}  {kind}";
        string counts = $"   Hosts {stats.Completed}/{stats.Hosts.Length}   Updates {stats.Updates}";
        string last = stats.Started is { } started
            ? $"Last {started.LocalDateTime:yyyy-MM-dd HH:mm}  {stats.Result}"
            : plan.LastRun == null ? "Never run" : "Last run unavailable";
        if (RowHeight(width) == 3)
            return [title, counts, stats.Started is { } date ?
                $"   {date.LocalDateTime:yyyy-MM-dd HH:mm}  {stats.Result}" : "   " + last];
        return [title, counts + "   " + last];
    }

    internal async Task<NamedPlan?> LoadAsync(CancellationToken ct, Func<Task<NamedPlan?>>? save = null)
    {
        var library = PlanLibrary.Read(path);
        var plans = library.Plans.Select(p => p.WithHistory()).ToArray();
        int index = 0;
        bool delete = false;
        while (true)
        {
            bool Draw()
            {
                int w = Math.Max(1, Console.WindowWidth - 1), h = Console.WindowHeight - 1;
                if (h < 7 || w < 40) { Prompt.Band(0, " Enlarge window. Esc Back"); return false; }
                int height = RowHeight(w);
                int capacity = (h - 4) / height, first = Math.Max(0, index - capacity + 1);
                void Line(int y, string text, bool highlight = false)
                {
                    Console.SetCursorPosition(0, y);
                    Console.BackgroundColor = highlight ? ConsoleColor.DarkBlue : ConsoleColor.Black;
                    Console.ForegroundColor = highlight ? ConsoleColor.White : ConsoleColor.Cyan;
                    Console.Write(Dashboard.Clean(text).PadRight(w)[..w]);
                    Console.ResetColor();
                }
                bool unknown = plans.Any(p => p.Stats?.PendingScans ?? p.Hosts.Any(h => h.Updates == null));
                Line(0, $" NAMED PLANS  |  {plans.Length} saved" +
                    (unknown ? "  |  ? / +  Awaiting scans" : ""), true);
                Line(1, Prompt.Rule(w));
                int y = 2;
                for (int i = 0; i < capacity && first + i < plans.Length; i++)
                {
                    int n = first + i;
                    foreach (var line in Lines(plans[n], w)) Line(y++, line, index == n);
                }
                if (plans.Length == 0) Line(y++, " No saved plans. F6 adds to HOLD. F7 then S saves it.");
                while (y < h - 2) Line(y++, "");
                Line(h - 2, Prompt.Rule(w));
                Line(h - 1, (save == null ? "" : " Ins Save marked HOLD  ") + " Enter Load   Del Delete   Esc Back", true);
                return !delete || Prompt.Box("DELETE NAMED PLAN?", plans[index].Name +
                    "\nThe recovery file is unaffected.", "[Y] Delete   [Esc] Cancel", true);
            }
            var input = await ReadAsync(Draw, ct);
            if (input is not { } key) continue;
            if (delete)
            {
                if (key.Key == ConsoleKey.Y)
                {
                    library = library.Change(path, plans[index], delete: true);
                    plans = plans.Where((_, i) => i != index).ToArray();
                    index = Math.Max(0, Math.Min(index, library.Plans.Length - 1));
                }
                delete = false;
                continue;
            }
            if (key.Key == ConsoleKey.Escape) return null;
            if (key.Key == ConsoleKey.Insert && save != null)
            {
                if (await save() is { } saved)
                {
                    library = PlanLibrary.Read(path);
                    plans = library.Plans.Select(p => p.WithHistory()).ToArray();
                    index = Math.Max(0, Array.FindIndex(plans, p => p.Name == saved.Name));
                }
                continue;
            }
            if (plans.Length == 0) continue;
            switch (key.Key)
            {
                case ConsoleKey.Home: index = 0; break;
                case ConsoleKey.End: index = plans.Length - 1; break;
                case ConsoleKey.PageUp:
                case ConsoleKey.PageDown:
                    int page = Math.Max(1, (Console.WindowHeight - 5) / RowHeight(Console.WindowWidth - 1));
                    index = Math.Clamp(index + (key.Key == ConsoleKey.PageUp ? -page : page), 0, plans.Length - 1);
                    break;
                case ConsoleKey.UpArrow: index = Math.Max(0, index - 1); break;
                case ConsoleKey.DownArrow: index = Math.Min(plans.Length - 1, index + 1); break;
                case ConsoleKey.Delete: delete = true; break;
                case ConsoleKey.Enter: return plans[index];
            }
        }
    }
}
