using WuFu;
using WuFu.Native;

internal static class FilterTests
{
    internal static void Run(Options options, Action<bool, string> check)
    {
        Target Host(string name, string ou) => new(name, name + ".invalid", false, [], GroupPath: ["Domain", ou]);
        var old = Host("old", "Servers");
        var good = Host("good", "Servers");
        var missing = Host("missing", "Workstations");
        var other = Host("other", "Workstations");
        var view = new ReviewSelection([old, good, missing, other]);
        view.Update(old, new(Readiness.Upgrade, "Older agent"));
        check(Dashboard.HostStatus(old, view.Status(old)).Text == "RDA upgrade required" &&
            Dashboard.TaskLabel(Dashboard.TreeAction.Deploy, null, 0) + " queued" == "RDA Deploy queued",
            "RDA upgrade and deployment labels distinguish agent work from package updates");
        view.Update(good, new(Readiness.Scan, "Ready"));
        view.Update(missing, new(Readiness.Deploy, "Deploy"));
        view.Toggle(0);
        view.Refresh(0, HostFilter.Upgrade);
        check(view.Showing == 1 && view.HiddenMarks == 3 && view.Count == 1 &&
            view.Entries.Select(e => e.Label).SequenceEqual(["Domain", "Servers"]) &&
            view.Entries[1].Collapsed && view.Entries[0].Members.SequenceEqual([old]),
            "filter retains folded ancestors and removes empty OU branches");
        view.ApplySelectionKey(ConsoleKey.Subtract);
        check(view.Count == 0 && view.HiddenMarks == 3 && view.ScanTargets().Length == 0 &&
            InstallPlan.QueueSelection(view, null, options.Route, false, false) == null,
            "filtered minus keeps hidden marks out of work");
        view.ApplySelectionKey(ConsoleKey.Add);
        check(view.DeploymentTargets().SequenceEqual([old]) && view.ScanTargets().SequenceEqual([old]) &&
            InstallPlan.QueueSelection(view, null, options.Route, false, true)!.Choices.Single().Row.Host == old,
            "filtered plus scopes assessments, deployment and jobs to the matching marked set");
        view.ApplySelectionKey(ConsoleKey.Multiply);
        view.Toggle(1);
        check(view.Count == 1 && view.HiddenMarks == 3 && view.MarkReady(Readiness.Deploy) == 1,
            "invert, folded OU and readiness shortcuts preserve unrelated marks");
        view.Update(old, new(Readiness.Scan, "Upgraded"));
        check(view.Refresh(1) == 0 && view.Entries.Count == 0 && view.HiddenMarks == 4,
            "live change can empty a filter without losing marks or leaving a stale cursor");
        var hold = new PlanQueue(InstallPlan.EmptyDraft(), null);
        var context = CommandContext.DashboardView(options, view, 0, null, hold, default, [], null, false,
            null, null, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var actions = new CommanderMenu(options, MenuView.Tree, context: context).Available();
        check(actions.Any(a => a.Key == ConsoleKey.Divide) && actions.All(a =>
            a.Key is not (ConsoleKey.F3 or ConsoleKey.F4 or ConsoleKey.S or ConsoleKey.P or ConsoleKey.B or ConsoleKey.F5)),
            "empty filter still offers filter menu but disables target actions");
        view.Refresh(0, HostFilter.All);
        check(view.Count == 4 && view.HiddenMarks == 0 && view.Entries[1].Collapsed, "clearing filter restores marks and folds");
        void Expect(HostFilter filter, params Target[] expected)
        {
            view.Refresh(0, filter);
            check(view.ScanTargets().SequenceEqual(expected), "matching host scope for " + filter);
        }
        Expect(HostFilter.Scan, old, good);
        Expect(HostFilter.Unassessed, other);
        Expect(HostFilter.Deploy, missing);
        var patch = new Patch("Test", "KB1", "-", false, new(Guid.NewGuid(), 1));
        view.Update(new Row(good, Version: "0.0.1.1", Result: new([patch], true, Info: new(new(), "WU", "-", "-", "-", false)), Done: true));
        view.Update(new Row(old, Result: new([patch], false, Installed: true), Done: true));
        view.Update(new Row(other, "Offline", Done: true, Failed: true));
        Expect(HostFilter.Upgrade, good);
        Expect(HostFilter.Updates, good);
        Expect(HostFilter.Reboot, good);
        check(InstallPlan.MarkedHosts(view, true, pendingOnly: true).Choices.Single().Row.Host == good,
            "B scopes reboot to the matching host");
        Expect(HostFilter.Issues, other);

        var first = Host("dtsrv0101", "Servers");
        var second = Host("DTSRV0201", "Servers");
        var alias = Host("Shop", "Workstations") with { Address = "192.168.1.42", Custom = true };
        var tree = new ReviewSelection([first, second, alias]);
        tree.ApplySelectionKey(ConsoleKey.Add);
        void Search(string text, params Target[] expected)
        {
            tree.Refresh(0, HostFilter.Text, text);
            check(tree.ScanTargets().SequenceEqual(expected) && tree.HiddenMarks == 3 - expected.Length,
                "free text filter scopes matching hosts for " + text);
        }
        Search("DTSRV01*", first);
        Search("srv0", first, second);
        Search("DTSRV0?01", first, second);
        Search("*.INVALID", first, second);
        Search("192.168.1.*", alias);
        Search("168.1.4", alias);
        Search("192.168.1.4?", alias);
        Search("192X168*", []);
        Search("DTSRV01", first);
        Search("DTSRV*", first, second);
        tree = new ReviewSelection([first, second, alias], tree);
        check(tree.Pattern == "DTSRV*" && tree.Showing == 2 && tree.HiddenMarks == 1,
            "text filter survives inventory rebuild");
        Search(new string('x', 240));
        check(tree.FilterSummary(79).Length <= 79 && tree.FilterSummary(79).Contains("Hidden marks 3"),
            "long pattern leaves room for hidden marks");
        Search("  ", first, second, alias);
        check(tree.Filter == HostFilter.All, "blank text clears the filter");
    }
}
