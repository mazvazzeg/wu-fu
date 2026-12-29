using WuFu.Native;

internal static class SelectionTests
{
    internal static void Run(Action<bool, string> check)
    {
        var window = new ListViewport();
        int index = 0;
        int Move(ConsoleKey key, int count = 33, int height = 7)
        {
            index = window.Move(key, index, count);
            return window.Show(index, count, height);
        }
        check(window.Show(0, 33, 7) == 0 && Move(ConsoleKey.End) == 26 && index == 32, "End fills the last page");
        for (int i = 0; i < 6; i++)
            check(Move(ConsoleKey.UpArrow) == 26, "Up moves the highlight within the page");
        check(Move(ConsoleKey.UpArrow) == 25 && index == 25, "Up scrolls only past the top");
        check(Move(ConsoleKey.Home) == 0 && index == 0, "Home resets viewport");
        for (int i = 0; i < 6; i++)
            check(Move(ConsoleKey.DownArrow) == 0, "Down stays within the page");
        check(Move(ConsoleKey.DownArrow) == 1 && index == 7, "Down scrolls only past the bottom");
        check(Move(ConsoleKey.UpArrow) == 1 && Move(ConsoleKey.PageDown) == 8 && index == 13 &&
            Move(ConsoleKey.PageUp) == 1 && index == 6, "paging preserves the screen row and uses the visible height");
        check(Move(ConsoleKey.PageUp) == 0 && index == 5 && Move(ConsoleKey.PageUp) == 0 && index == 5,
            "partial first page keeps the highlight still");
        check(window.Show(index, 33, 4) == 2 && Move(ConsoleKey.PageDown, 33, 4) == 6 && index == 9,
            "resizing updates page size without losing focus");
        check(Move(ConsoleKey.PageDown, 12, 4) == 8 && index == 11 &&
            Move(ConsoleKey.PageDown, 12, 4) == 8 && index == 11, "last page stops at the end of the inventory");
        check(window.Show(1, 3, 4) == 0 && window.Move(ConsoleKey.PageDown, 1, 3) == 1 &&
            window.Show(-1, 0, 4) == 0, "short and empty lists after collapsing groups");

        var temp = Directory.CreateTempSubdirectory("wu-fu-marks-");
        try
        {
            string path = Path.Combine(temp.FullName, "selections.dat");
            var store = new SelectionStore(path);
            var a = new Target("A", "A.example.test", false, ["Pilot"], "private-ref", GroupPath: ["Domain", "OU"]);
            var b = new Target("B", "b.example.test", false, [], GroupPath: ["Domain", "OU"]);
            var local = new Target("local", "local", true, []);
            var tree = new ReviewSelection([a, b, local]);
            tree.Toggle(tree.Entries.FindIndex(e => e.Label == "OU"));
            check(store.Save("Pilot", tree) && store.Read().Single().Hosts.Length == 2,
                "collapsed OU saves each marked host once across overlapping groups");
            tree.ApplySelectionKey(ConsoleKey.Subtract);
            tree.Toggle(0);
            check(store.Save("Local", tree) && !store.Save("PILOT", tree), "separate names and case-insensitive overwrite guard");
            var saved = new SelectionStore(path).Read();
            var c = b with { Name = "C", Address = "c.example.test" };
            var next = new ReviewSelection([c, b, a with { Address = "a.example.test.", Credential = null }, local]);
            next.ApplySelectionKey(ConsoleKey.Add);
            check(next.Restore(saved[1]) == 2 && next.ScanTargets().Select(t => t.Name).SequenceEqual(["B", "A"]),
                "load replaces marks after restart and ignores new OU members");
            var changed = new ReviewSelection([b, a with { Address = "other.example.test" }]);
            check(changed.Restore(saved[1]) == 1 && changed.ScanTargets().Single() == b &&
                changed.Restore(saved[0]) == 0 && changed.ScanTargets().Single() == b,
                "changed endpoints are skipped and a missing selection keeps previous marks");
            check(store.Save("PILOT", tree, true) && store.Read().Length == 2 && next.Restore(store.Read()[1]) == 1 &&
                next.ScanTargets().Single() == local, "confirmed replacement preserves the other selection");
            var pilot = store.Read()[1];
            check(!store.Rename(pilot, "LOCAL") && store.Read().Length == 2, "rename refuses a duplicate ignoring case");
            check(store.Rename(pilot, "pilot") && store.Read()[1].Name == "pilot", "allow a case-only rename");
            check(store.Rename(store.Read()[1], "Alpha"), "rename a saved selection");
            var reopened = new SelectionStore(path);
            var renamed = reopened.Read();
            check(renamed.Select(s => s.Name).SequenceEqual(["Alpha", "Local"]) &&
                renamed[0].Hosts.SequenceEqual(pilot.Hosts), "rename sorts the list and keeps the original computers");
            tree.ApplySelectionKey(ConsoleKey.Add);
            store.Save("Alpha", tree, true);
            try { reopened.Delete(renamed[0]); check(false, "refuse to delete a changed selection"); }
            catch (IOException) { check(reopened.Read()[0].Hosts.Length == 3, "stale delete preserves a replacement"); }
            reopened.Delete(reopened.Read()[0]);
            check(store.Read().Single().Name == "Local" && tree.Count == 3, "delete preserves other names and current marks");
            reopened.Delete(reopened.Read().Single());
            check(!File.Exists(path) && store.Read().Length == 0 && store.Save("Pilot", tree),
                "delete last selection removes the file and allows a new save");
            File.WriteAllText(path, "invalid");
            try { store.Save("Pilot", tree, true); check(false, "invalid selection file must be rejected"); }
            catch (InvalidDataException) { check(File.ReadAllText(path) == "invalid", "unreadable selections are never overwritten"); }
        }
        finally { temp.Delete(true); }
    }
}
