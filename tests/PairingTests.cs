using WuFu;
using WuFu.Native;

internal static class PairingTests
{
    internal static void Run(Action<bool, string> check)
    {
        string pin1 = new('A', 64), pin2 = new('B', 64);
        var temp = Directory.CreateTempSubdirectory("wu-fu-pins-");
        try
        {
            var store = new AgentPinStore(temp.FullName);
            void Put(string name, string pin) => File.WriteAllText(store.PathFor(name), pin);
            Put("server.lab.test", pin2);
            Put("alias", pin1);
            Put("stale", pin1);
            Put("broken", "bad");
            File.WriteAllText(Path.Combine(temp.FullName, "controller.sha256"), pin1);
            File.WriteAllText(Path.Combine(temp.FullName, "rda-temp.sha256.pending"), pin1);
            var all = store.List();
            check(all.Select(x => x.Host).SequenceEqual(["alias", "broken", "server.lab.test", "stale"])
                && all[1].Fingerprint == null, "list includes stale and damaged assignments but excludes controller and temporary files");
            var marks = new HashSet<AgentPin>();
            check(PairingManager.Selected(all, 2, marks).Single() == all[2], "Delete uses the cursor when no pins are marked");
            marks.Add(all[2]);
            marks.Add(all[0]);
            var batch = PairingManager.Selected(all, 3, marks);
            check(batch.SequenceEqual([all[0], all[2]]), "marks take precedence over the cursor in display order");
            var text = PairingManager.Confirmation(batch[1], 1, 2);
            check(text.Contains("2/2") && text.Contains("server.lab.test") && text.Contains(pin2)
                && text.Contains("all 2") && PairingManager.Confirmation(all[0], 0, 1).Contains(pin1),
                "single and bulk confirmations show the exact host and SHA-256");
            SelectionKeys.Apply(ConsoleKey.Multiply, marks, all.Where(p => p.Fingerprint != null));
            check(marks.SetEquals([all[3]]), "inversion excludes unreadable pins");
            Put("server.lab.test", pin1);
            try { store.Forget(batch); throw new Exception("Stale pin was forgotten"); }
            catch (InvalidOperationException) { check(store.Known("alias") == pin1, "changed pin blocks the whole batch before removal"); }
            Put("server.lab.test", pin2);
            var removed = new List<string>();
            store.Forget(batch, removed.Add);
            check(removed.SequenceEqual(["alias", "server.lab.test"]) && store.List().Length == 2 &&
                store.Known("stale") == pin1 && File.ReadAllText(Path.Combine(temp.FullName, "controller.sha256")) == pin1,
                "forget clears only marked assignments and preserves other hosts sharing a pin");
            try { store.Forget([all[1]]); throw new Exception("Unreadable pin removed"); }
            catch (InvalidOperationException) { check(File.Exists(store.PathFor("broken")), "cannot forget an unreadable fingerprint"); }
            try { store.PathFor("../test"); throw new Exception("Unsafe path accepted"); }
            catch (ArgumentException) { check(true, "agent pin paths are limited to host names"); }

            var options = new Options();
            var host = new Target("alias", "srv.lab.test", false, []);
            options.Targets.Add(host);
            check(PairingManager.Resolve("ALIAS", options) == host && PairingManager.Resolve("srv.lab.test", options) == host,
                "Insert resolves the configured name or address to the same host");
            try { PairingManager.Resolve("other.lab.test", options); throw new Exception("Out of scope"); }
            catch (InvalidOperationException) { check(true, "Insert respects the current inventory"); }
            check(PairingManager.Resolve("srv.lab.test", new Options()).Address == "srv.lab.test",
                "Insert accepts a DNS name before inventory discovery");
            var saved = new SavedHost(host.Name, host.Address, false, pin1, null, new(), [], PlanPhase.Installing);
            var plan = new SavedPlan(Guid.NewGuid(), DateTimeOffset.UtcNow, "controller", 54322, pin2, false, false, [saved]);
            try { Remote.CheckUnfinished(["other", "ALIAS"], new([plan])); throw new Exception("Unfinished plan ignored"); }
            catch (InvalidOperationException) { check(true, "one unfinished host blocks bulk forget"); }
            Remote.CheckUnfinished(["alias"], new([plan with { Hosts = [saved with { Phase = PlanPhase.Finished }] }]));
            check(true, "finished plans permit forgetting a pin");
        }
        finally { temp.Delete(true); }
    }
}
