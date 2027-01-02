namespace WuFu.Native;

internal static class HostMenu
{
    public static async Task<Assessment?> Run(Target host, Options options, CancellationToken ct, bool remove = false,
        Action<Target, Assessment>? pairingChanged = null)
    {
        var messages = new List<string>();
        int scroll = 0;
        Assessment? assessment = null;
        void Changed(Target target, Assessment outcome)
        {
            if (target.Name.Equals(host.Name, StringComparison.OrdinalIgnoreCase))
            {
                assessment = outcome;
                messages.Add(outcome.Message);
                scroll = 0;
            }
            pairingChanged?.Invoke(target, outcome);
        }
        async Task Assess()
        {
            assessment = await Remote.Assess(host, options, Report, ct);
            await options.Renewals.Flush(options, ct, message => Report(message));
            messages.Add(assessment.Message);
            if (assessment.Check != null && !UpdateLog.Write(Row.FromAssessment(host, assessment), null))
                messages.Add("Cannot write the assessment log. Check LocalAppData permissions.");
        }
        string? confirmation = null;
        bool confirmVisible = false;
        ConsoleKey? pending = null;
        void Draw(bool busy = false)
        {
            int width = Math.Max(1, Console.WindowWidth - 1), height = Console.WindowHeight - 1;
            int y = 0;
            void Line(string text, ConsoleColor color = ConsoleColor.Gray)
            {
                if (y >= height) return;
                Console.SetCursorPosition(0, y++);
                Console.ForegroundColor = color;
                text = Dashboard.Clean(text);
                Console.Write(text.Length > width ? text[..width] : text.PadRight(width));
            }
            Line($" {Build.Banner}   |   MANAGE ONE HOST", ConsoleColor.Cyan);
            options.DrawChangeMarker();
            Line($" {host.Label}", ConsoleColor.White);
            Line(" " + host.VersionDetails(), ConsoleColor.Cyan);
            Line($" Role    {host.RoleName}", ConsoleColor.Cyan);
            Line($" Admin   {options.Module.Describe(host)}  {host.Address}     Agent   mutual TLS :{options.Port}");
            Line(host.AgentOnly ? $" Reference   {host.Credential ?? "(none)"}   RDA uses certificates only" :
                " Account " + (host.CredentialTarget ?? "Current Windows user"));
            try
            {
                Line(" Owner   " + Identity.ControllerPin);
                Line(" Pin     " + (Identity.Known(host.Name) ?? "Not paired"));
            }
            catch (Exception e) { Line(e.Message, ConsoleColor.Red); }
            Line(Prompt.Rule(width), ConsoleColor.DarkCyan);
            Line(" ACTIVITY   |   No update scan is started here", ConsoleColor.White);

            var lines = new List<string>();
            var activity = messages.AsEnumerable();
            if (host.Baseline is { } check) activity = activity.Concat(check.Details.Split(" | "));
            if (host.Health is { } health) activity = activity.Append("After restart: " + health.Details);
            foreach (var raw in activity)
            {
                string text = Dashboard.Clean(raw);
                for (int i = 0; i < text.Length; i += width)
                    lines.Add(text.Substring(i, Math.Min(width, text.Length - i)));
            }
            int capacity = Math.Max(0, height - y - 4);
            scroll = Math.Clamp(scroll, 0, Math.Max(0, lines.Count - capacity));
            foreach (var line in lines.Skip(Math.Max(0, lines.Count - capacity - scroll)).Take(capacity))
                Line(line);
            while (y < height - 4) Line("");
            Line(Prompt.Rule(width), ConsoleColor.DarkCyan);
            Line(confirmation != null ? " Confirm host action" : busy ? " Working...  Ctrl+C Cancel run" :
                host.AgentOnly ? " A Assess   P Upgrade   E Enroll   Del Forget agent" : " A Assess   P Deploy   E Enroll   Del Forget agent", ConsoleColor.Cyan);
            Line(" Arrows Scroll   Home/End First/last line   Esc Back", ConsoleColor.White);
            bool enabled = !busy && confirmation == null;
            new CommandBar(false, enabled, enabled, false, false, false, false, false, enabled, false).Draw();
            if (confirmation != null)
                confirmVisible = Prompt.Box(pending == ConsoleKey.U ? "UNINSTALL RDA" : "CONFIRM HOST ACTION",
                    host.Label + "\n" + confirmation.Trim(), "[Y] Confirm    [Esc] Cancel", pending == ConsoleKey.U);
        }

        void Report(string message, string? version = null)
        {
            messages.Add(message);
            scroll = 0;
            Draw(true);
        }

        Console.ResetColor();
        Console.Clear();
        bool direct = remove;
        while (!ct.IsCancellationRequested)
        {
            Draw();
            var key = remove ? new ConsoleKeyInfo('u', ConsoleKey.U, false, false, false) : await ReadKey(ct);
            remove = false;
            if (pending == null && Options.SaveShortcut(key))
            {
                messages.Add(await options.ConfirmSaveAsync(ct));
                continue;
            }
            if (key.Key is ConsoleKey.F9 or ConsoleKey.F2 && pending == null)
            {
                var menu = new CommanderMenu(options, MenuView.Host, context: CommandContext.Host(host));
                var command = await menu.ShowAsync(() => Draw(), ct, key.Key == ConsoleKey.F2);
                if (menu.OpenLog != null) await AgentLogView.Show(host, options.Port, ct);
                if (menu.OpenCredentials) await CredentialManager.ShowAsync(ct, options);
                if (menu.OpenController) await PairingManager.Show(options, Changed, ct);
                if (menu.Save) messages.Add(await options.ConfirmSaveAsync(ct));
                if (command == null) continue;
                key = command.Value;
            }
            if (pending != null)
            {
                var action = pending.Value;
                pending = null;
                confirmation = null;
                if (key.Key != ConsoleKey.Y || !confirmVisible)
                {
                    if (direct) return null;
                    continue;
                }
                key = new ConsoleKeyInfo('\0', action, false, false, false);
            }
            else
            {
                if (key.Key == ConsoleKey.Escape) return assessment;
                if (key.Modifiers.HasFlag(ConsoleModifiers.Control)) continue;
                if (key.Key is ConsoleKey.F3 or ConsoleKey.I)
                {
                    await ConsoleForm.Information("HOST INFORMATION",
                        $"{host.Label}\n{host.VersionDetails(assessment?.Version)}\n{host.RoleDetails}", () => Draw(), ct);
                    continue;
                }
                if (key.Key == ConsoleKey.Home) { scroll = int.MaxValue; continue; }
                if (key.Key == ConsoleKey.End) { scroll = 0; continue; }
                if (host.AgentOnly && key.Key is ConsoleKey.R or ConsoleKey.U or ConsoleKey.K)
                {
                    messages.Add(Remote.ManualService);
                    continue;
                }
                if (key.Key == ConsoleKey.K && host.CredentialTarget == null)
                {
                    messages.Add("Set credential=NAME for this host to use Credential Manager.");
                    continue;
                }
                if (key.Key == ConsoleKey.UpArrow) { scroll++; continue; }
                if (key.Key == ConsoleKey.DownArrow) { scroll--; continue; }
                confirmation = key.Key switch
                {
                    ConsoleKey.P => " Deploy or upgrade the RDA on this host without scanning?",
                    ConsoleKey.R => " Reinstall this controller's agent and preserve settings?",
                    ConsoleKey.U => "Remove the RDA service, executable, settings, firewall rule, certificate and local pairing?",
                    ConsoleKey.K when host.CredentialTarget != null => " Save or replace this credential for ALL hosts that share it?",
                    _ => null
                };
                if (confirmation != null) { pending = key.Key; continue; }
            }
            try
            {
                if (key.Key == ConsoleKey.U)
                {
                    messages.Clear();
                    assessment = await Remote.Uninstall(host, options, Report, ct);
                    messages.Add(assessment.Message);
                    if (!UpdateLog.Write(Row.FromAssessment(host, assessment), null)) messages.Add("Cannot write uninstall log.");
                    if (direct) return assessment;
                    continue;
                }
                if (key.Key == ConsoleKey.K && host.CredentialTarget != null)
                {
                    bool saved = await CredentialPrompt.EditAsync(host.CredentialTarget, ct);
                    messages.Add(saved ? $"Saved {host.CredentialTarget} in Windows Credential Manager." : "Cancelled.");
                    continue;
                }
                if (key.Key == ConsoleKey.Delete)
                {
                    if (Identity.Known(host.Name) is not { } pin)
                        messages.Add("No saved RDA fingerprint for this host.");
                    else
                        await PairingManager.Forget([new(host.Name, pin)], options, () => Draw(), Changed, ct);
                    continue;
                }
                if (key.Key == ConsoleKey.E)
                {
                    if (await PairingManager.Enroll(host, options, ct) is { } paired) Changed(host, paired);
                    continue;
                }
                if (key.Key == ConsoleKey.A)
                {
                    messages.Clear();
                    await Assess();
                    continue;
                }
                Mode? mode = key.Key switch
                {
                    ConsoleKey.V => Mode.Inspect, ConsoleKey.C => Mode.Connect,
                    ConsoleKey.P => Mode.Deploy, ConsoleKey.R => Mode.Repair, _ => null
                };
                if (mode == null) continue;
                messages.Clear();
                Report($"{mode}  {host.Label}");
                var result = await Remote.Manage(host, options, mode.Value, Report, ct);
                await options.Renewals.Flush(options, ct, message => Report(message));
                if (result != null) assessment = result;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                if (key.Key is not (ConsoleKey.K or ConsoleKey.Delete)) assessment = new(Readiness.Issue, e.Message);
                messages.Add("Failed: " + e.Message);
                if (key.Key == ConsoleKey.U) UpdateLog.Write(new Row(host, "Uninstall failed. " + e.Message, Done: true, Failed: true), null);
                if (direct) return assessment;
                scroll = 0;
            }
        }
        return assessment;
    }

    private static async Task<ConsoleKeyInfo> ReadKey(CancellationToken ct)
    {
        while (!Console.KeyAvailable) await Task.Delay(60, ct);
        return Console.ReadKey(true);
    }
}
