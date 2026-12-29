using WuFu.Native;

internal static class CustomHostTests
{
    internal static async Task Run(Action<bool, string> check)
    {
        string path = Path.GetTempFileName();
        string token = "test-" + Guid.NewGuid().ToString("N");
        Task<Options> Load(params string[] args) => Options.LoadAsync(["--config", path, .. args], default,
            _ => new AdModule(_ => throw new Exception("Unexpected directory query"),
                (_, _) => throw new Exception("Unexpected credential prompt")));
        try
        {
            File.WriteAllText(path, $"[global]\ndeploy_missing=yes\n# keep me\n[host:{token}]\naddress=192.0.2.44\n" +
                "credential=unused\n[group:Test]\nhosts=" + token + ",dc.example.test\n");
            var options = await Load();
            var module = (AdModule)options.Module;
            var pc = options.Targets.Single(t => t.Custom);
            check(pc.AgentOnly && pc.Credential == "unused" && pc.Groups.Single() == "Test",
                "IPv4 selects agent only without reading the assigned credential");
            check((await Load("--host", pc.Address)).Targets.Single().Name == token,
                "configured IPv4 CLI selector retains the named pairing");
            var one = new ReviewSelection([pc]);
            one.Toggle(1);
            var hold = new PlanQueue(InstallPlan.EmptyDraft(), null);
            var context = CommandContext.DashboardView(options, one, 1, null, hold, default, [], null, false, null, null, path);
            var actions = new CommanderMenu(options, MenuView.Tree, context: context).Available().Select(i => i.Key).ToHashSet();
            check(actions.IsSupersetOf([ConsoleKey.A, ConsoleKey.Insert, ConsoleKey.C, ConsoleKey.Delete]) &&
                !actions.Overlaps([ConsoleKey.P, ConsoleKey.X]), "custom host F2 edits stay separate from RDA service operations");
            check(CustomHostEditor.CredentialNotice(one.Entries[1])?.Contains("RDA certificates") == true &&
                CustomHostEditor.CredentialNotice(one.Entries[0]) == null,
                "Assign credential explains certificate pairing only on the agent-only host row");
            var domain = new ReviewSelection([pc with { AgentOnly = false, Address = "lab.example.test" }]);
            check(CustomHostEditor.CredentialNotice(domain.Entries[1]) == null,
                "domain-managed custom hosts still open the Windows credential picker");
            var review = new ReviewSelection(options.Targets);
            review.ApplySelectionKey(ConsoleKey.Add);
            check(review.Entries.Single(e => e.Label == "Custom hosts").Members.Single() == pc &&
                review.DeploymentTargets().Single().Name == "dc.example.test", "custom branch shares marks and excludes agent from deployment");
            void Report(string message, string? version) => throw new Exception("Unexpected network path " + message);
            var outcome = await Remote.Assess(pc, options, Report, default);
            check(outcome.ReadyFor == Readiness.Pair && outcome.Message.Contains(token), "missing pin prompts for manual enrollment before Kerberos");
            async Task Reject(Func<Task> run, string message)
            {
                try { await run(); throw new Exception("Unexpected service action"); }
                catch (InvalidOperationException ex) when (ex.Message.Contains(message)) { }
            }
            await Reject(() => Remote.Scan(pc, options, Report, default), "No saved pin");
            await Reject(() => Remote.Manage(pc, options, Mode.Inspect, Report, default), "No saved pin");
            await Reject(() => Remote.Manage(pc, options, Mode.Connect, Report, default), "No saved pin");
            await Reject(() => module.DeployAsync(pc, options, Report, default), Remote.ManualService);
            await Reject(() => Remote.Uninstall(pc, options, Report, default), Remote.ManualService);
            await Reject(() => Bootstrap.Run(pc, options, "Inspect", null, null, default), Remote.ManualService);
            check(true, "agent-only enforces manual enrollment even with deploy_missing and blocks WinRM service operations");

            check(!options.HasChanges, "loaded inventory starts clean");
            options.Edit("smtp_credential", "mailer");
            check(options.HasChanges, "assigning SMTP marks config dirty");
            options.Edit("smtp_credential", "");
            check(!options.HasChanges, "reverting SMTP clears change marker");
            var added = module.AddCustom(options, "lab", "lab.example.test", true);
            check(CustomHostEditor.CredentialNotice(new ReviewSelection([added]).Entries[1]) != null,
                "DNS agent-only hosts also explain why Windows credentials are unnecessary");
            check(options.HasChanges, "new custom host is unsaved");
            module.EditCustom(options, added, false, "windows-ref");
            module.EditCustom(options, pc, true);
            options.SaveSettings();
            check(!options.HasChanges, "successful save clears change marker");
            var content = File.ReadAllText(path);
            check(content.Contains("# keep me") && content.Contains("hosts=dc.example.test") && !content.Contains(token)
                && content.Contains("credential=windows-ref"), "write edits and remove deleted static group references");
            options.SaveSettings();
            check(File.ReadAllText(path) == content, "saving custom hosts twice is stable");
            options = await Load();
            module = (AdModule)options.Module;
            var lab = options.Targets.Single(t => t.Custom);
            check(options.Targets.Count == 2 && lab.AgentOnly && lab.Credential == "windows-ref",
                "ungrouped DNS host with agent mode survives save alongside static groups");
            check((await Load("--host", lab.Address)).Targets.Single() is { Name: "lab", AgentOnly: true },
                "DNS alias preserves agent-only mode on the command line");
            module.EditCustom(options, lab, false);
            options.SaveSettings();
            check(!(await Load()).Targets.Any(t => t.Credential != null), "clear host credential reference");
            module.EditCustom(options, options.Targets.Single(t => t.Custom), true);
            options.SaveSettings();
            check(!new ReviewSelection((await Load()).Targets).Entries.Any(e => e.Label == "Custom hosts"),
                "empty custom branch disappears");
            File.WriteAllText(path, "[domain:example.test]\ncredential=domain\n[host:lab]\naddress=192.0.2.4\n");
            check((await Load("--host", "lab")).Targets.Single().AgentOnly, "agent filter skips unrelated AD lookup");
            foreach (var address in new[] { "0.0.0.0", "224.1.1.1", "192.1", "127.0.0.1", "192.0.2.20\nmanagement=kerberos",
                "192.0.2.20\nmanagement=other", "192.0.2.20\nmanagement=agent\nmanagement=agent" })
            {
                File.WriteAllText(path, "[host:lab]\naddress=" + address);
                try { await Load(); throw new Exception("Invalid endpoint accepted"); }
                catch (ArgumentException) { }
            }
            check(true, "invalid and ambiguous endpoints and management modes rejected");
        }
        finally { File.Delete(path); }
    }
}
