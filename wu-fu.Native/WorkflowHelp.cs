namespace WuFu.Native;

internal enum HelpPage { Hosts, Updates, Queue }

internal static class WorkflowHelp
{
    internal static string[] Lines(HelpPage page, QueueStatus status, bool alwaysRestart)
    {
        string policy = alwaysRestart ? "Always restart after a successful install." : "Restart only when Windows requires it.";
        string next = status.Saved ? "F7 offers the saved queue. R restores it paused. F8 dispatches JOB." :
            status.Paused ? "F8 resumes JOB and reboots. Active steps can finish while paused." :
            status.Jobs > 0 ? "Workers keep running. Add idle hosts or use F8 to pause dispatch." :
            status.Held > 0 ? "Only HOLD remains. In F7, press F2 to start all or marked HOLD hosts." :
            "To prepare work without starting it, mark hosts or updates and use F6.";
        string[] lines = page switch
        {
            HelpPage.Hosts => [
                "#First run",
                "D discovers AD hosts when available. Space marks a host or OU.",
                "With no visible marks, actions use the highlighted computer. Mark OUs explicitly.",
                "A assesses hosts. 1 marks deployment targets, 2 marks scan-ready.",
                "P deploys or upgrades the agent after confirmation. S scans marked hosts.",
                "Enter expands a group, reviews scan results or opens a remote host.",
                "F2 > View RDA log reads the highlighted paired computer. F5 refreshes. Tab switches logs.",
                "#Custom hosts",
                "Insert adds a host. Delete removes a custom host.",
                "C assigns a Windows or SSH credential. Agent-only Windows hosts use certificates.",
                "Windows IP addresses use agent only. F4 then E enrolls a verified RDA fingerprint.",
                "For Linux, choose SSH. S scans APT or DNF. Verify the first fingerprint before pressing Y.",
                "A assesses Linux hosts. P deploys the systemd RDA over SSH. F4 then R pairs a manual install.",
                "After pairing, P upgrades over mutual TLS without SSH. S follows the auto-upgrade setting.",
                "Insert in a Windows or SMTP picker creates a credential. Enter assigns it.",
                "Shift+F9 reviews and saves settings. A yellow * means unsaved changes.",
                "#Choose the update scope",
                "B requests pending reboots. F3 or I shows information.",
                "F5 adds marked hosts to JOB for a fresh scan and all eligible updates.",
                "F6 stages fresh scans in HOLD. F2 also queues scanned updates for marked hosts.",
                $"Shift+F5 or Shift+F6   {policy}",
                "#Navigate",
                "/ filters by status, hostname or IP address. Esc clears the filter.",
                "Text matches part of a name or address. Use * for any text and ? for one character.",
                "Try DTSRV01* or 192.168.1.*. Matching ignores case.",
                "Hidden marks stay marked. Tree commands affect only matching hosts.",
                "+ marks all matches, - clears them and * inverts. Folded OUs include matches.",
                "F2 saves marked computers by name or loads a selection without starting work.",
                "In Load selection, F2 renames the highlighted entry. Delete asks before removing it.",
                "PgUp/PgDn scroll one page and keep the highlight on the same screen row.",
                "F3 or I shows details. Esc returns. F4 manages one host. U uninstalls RDAs on marked hosts.",
                "F2 lists available actions. F7 opens the queue. F9 shows all menus. F10 exits.",
                "Finish all jobs before discovery, host management or settings changes.",
                "J reviews interrupted work. Y confirms a request. Esc cancels the prompt."
            ],
            HelpPage.Updates => [
                "#One host at a time",
                "Space marks and advances. Enter toggles without moving.",
                "+ marks eligible updates, - clears and * inverts.",
                "#Linux packages over SSH or Linux RDA",
                "F3 shows package details. S scans this host again.",
                "APT cached means the indexes were not refreshed. HELD means held on the host.",
                "F5 queues marked packages or the highlight. F6 stages them. Shift allows restart.",
                "Linux installs need root, sudo or su. Required dependencies may change.",
                "#Windows updates",
                "With no marks, f, F5 and F6 use the highlighted update.",
                "F3 or I toggles details. F5 submits exact revisions to JOB after Y.",
                "F6 stages exact revisions in HOLD. F2 also offers a fresh scan for this host.",
                "Shift+F, Shift+F5 and Shift+F6 allow a restart.",
                policy,
                "B requests a pending reboot only. A, P and S target this host. Esc returns.",
                "#Special updates",
                "f tries a silent install once for a selection containing MANUAL updates.",
                "INTERACTIVE requires attention on the host. A retry may need a rescan.",
                "R releases a reoffered revision after confirmation. It starts no install.",
                "This update hold protects against retries. Queue HOLD parks work for later.",
                "F2 lists available actions. F7 opens the queue. F9 shows all menus."
            ],
            _ => [
                "#Reading the queue",
                "JOB counts unfinished hosts, including active work and waiting reboots.",
                "Workers count occupied host slots. Reboots run one at a time separately.",
                "HOLD counts parked hosts, including unmarked entries. F8 never starts HOLD.",
                "#Edit before dispatch",
                "Insert adds an idle host to HOLD for a fresh scan, with reboot off.",
                "Space marks updates across hosts in one section. Esc clears marks.",
                "Tab moves marked updates. Del removes them. F8 pauses while you edit.",
                "Without marks Tab moves the current row. JOB may start immediately.",
                "R toggles reboot permission on an unstarted install. Y confirms added risk.",
                policy,
                "+ moves up, - moves down. Del removes a waiting host or exact update.",
                "Enter folds a host or shows a revision. F3 or I opens details.",
                "Delete and re-add a host to switch between exact updates and a fresh scan.",
                "#Start or save",
                "Space marks a HOLD host. * inverts marks. S saves marked hosts.",
                "F2 opens Actions. Choose Remove completed work, then S to save the plan.",
                "When JOB is idle, press F2 to start all HOLD hosts or just marked hosts.",
                "Both require Y. Tab skips confirmation. F8 resumes if paused.",
                "Esc returns to add more work. F9 > Plans loads a saved plan from the tree."
            ]
        };
        return [next, .. lines];
    }

    // Help consumes its own keys. Opening it never pauses or submits work.
    internal static async Task ShowAsync(HelpPage page, QueueStatus status, bool alwaysRestart, CancellationToken ct)
    {
        int top = 0;
        try
        {
            while (true)
            {
                var size = (Console.WindowWidth, Console.WindowHeight);
                int width = Math.Max(1, size.WindowWidth - 1), height = Math.Max(1, size.WindowHeight - 1);
                int capacity = Math.Max(1, height - 3), y = 0;
                var lines = new List<(string Text, ConsoleColor Color)>();
                foreach (string raw in Lines(page, status, alwaysRestart))
                {
                    bool heading = raw.StartsWith('#');
                    string remaining = heading ? raw[1..] : raw;
                    int limit = Math.Max(1, width - 2);
                    var color = heading ? ConsoleColor.Cyan : lines.Count == 0 ? ConsoleColor.Yellow : ConsoleColor.White;
                    while (remaining.Length > 0)
                    {
                        int count = Math.Min(remaining.Length, limit);
                        if (count < remaining.Length && remaining.LastIndexOf(' ', count) is > 0 and var split) count = split;
                        lines.Add((" " + remaining[..count], color));
                        remaining = remaining[count..].TrimStart();
                    }
                }
                int last = Math.Max(0, lines.Count - capacity);
                top = Math.Clamp(top, 0, last);
                void Write(string text, ConsoleColor color, bool band = false)
                {
                    if (y >= height) return;
                    Console.SetCursorPosition(0, y++);
                    Console.BackgroundColor = band ? ConsoleColor.DarkBlue : ConsoleColor.Black;
                    Console.ForegroundColor = color;
                    Console.Write(text.PadRight(width)[..width]);
                }
                string tabs = string.Join("   ", Enum.GetValues<HelpPage>().Select(p => p == page ? $"[{p}]" : p.ToString()));
                Write(" F1 HELP    " + tabs, ConsoleColor.White, true);
                Write(Prompt.Rule(width), ConsoleColor.DarkCyan);
                foreach (var line in lines.Skip(top).Take(capacity)) Write(line.Text, line.Color);
                while (y < height - 1) Write("", ConsoleColor.Gray);
                Write(" Esc Back   Tab / Left / Right Page" + (last > 0 ? $"   Up/Down Scroll  {top + 1}-{top + capacity}/{lines.Count}" : ""),
                    ConsoleColor.White, true);
                while (!Console.KeyAvailable && size == (Console.WindowWidth, Console.WindowHeight)) await Task.Delay(70, ct);
                ct.ThrowIfCancellationRequested();
                if (!Console.KeyAvailable) continue;
                var input = Console.ReadKey(true);
                switch (input.Key)
                {
                    case ConsoleKey.F1 or ConsoleKey.Escape: return;
                    case ConsoleKey.LeftArrow or ConsoleKey.RightArrow or ConsoleKey.Tab:
                        bool back = input.Key == ConsoleKey.LeftArrow ||
                            input.Key == ConsoleKey.Tab && input.Modifiers.HasFlag(ConsoleModifiers.Shift);
                        int count = Enum.GetValues<HelpPage>().Length;
                        page = (HelpPage)(((int)page + (back ? count - 1 : 1)) % count);
                        top = 0;
                        break;
                    case ConsoleKey.DownArrow: top++; break;
                    case ConsoleKey.UpArrow: top--; break;
                    case ConsoleKey.PageDown: top += capacity; break;
                    case ConsoleKey.PageUp: top -= capacity; break;
                    case ConsoleKey.Home: top = 0; break;
                    case ConsoleKey.End: top = last; break;
                }
            }
        }
        finally { Console.ResetColor(); }
    }
}
