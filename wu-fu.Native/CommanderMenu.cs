namespace WuFu.Native;

internal enum PlanCommand { None, Queue, Resume, Discard, Clear, Load, AddHosts, HoldHosts, AddUpdates, HoldUpdates, Pause, Recovery, StartAllHold, StartMarkedHold }
internal static class QueueCommands
{
    internal static bool IsAddition(this PlanCommand command) => command is
        PlanCommand.AddHosts or PlanCommand.HoldHosts or PlanCommand.AddUpdates or PlanCommand.HoldUpdates;
    internal static bool ToHold(this PlanCommand command) => command is PlanCommand.HoldHosts or PlanCommand.HoldUpdates;
    internal static bool Exact(this PlanCommand command) => command is PlanCommand.AddUpdates or PlanCommand.HoldUpdates;
    internal static PlanCommand Destination(bool held, bool exact) => held
        ? exact ? PlanCommand.HoldUpdates : PlanCommand.HoldHosts
        : exact ? PlanCommand.AddUpdates : PlanCommand.AddHosts;
}
internal enum MenuView { Tree, Updates, Host }

internal sealed partial class Options
{
    internal void Edit(string key, string value)
    {
        if (key.StartsWith("smtp_", StringComparison.Ordinal))
        {
            Mail.Set(key, key switch
            {
                "smtp_tls" => Mail.StartTls ? "no" : "yes",
                "smtp_format" => Mail.Html ? "text" : "html",
                _ => value
            });
            return;
        }
        int Number(int max) => int.TryParse(value, out int n) && n >= 1 && n <= max ? n :
            throw new ArgumentException($"Enter a number from 1 to {max}.");
        switch (key)
        {
            case "source": Route = Route with { Online = !Route.Online }; break;
            case "proxy": Route = Route with { Proxy = UpdateRoute.ParseProxy(value) }; break;
            case "state_file": SetStateFile(value); break;
            case "parallel": Parallel = Number(32); break;
            case "port": Port = Number(65535); break;
            case "auto_upgrade": NoUpgrade = !NoUpgrade; break;
            case "certificate_rotation": StrictRotation = !StrictRotation; break;
            case "certificate_renewal_days":
                int days = Number(365);
                CertificateLifetime.Validate(LifetimeMonths, days);
                RenewalDays = days;
                break;
            case "certificate_lifetime_months":
                int months = Number(CertificateLifetime.Maximum);
                CertificateLifetime.Validate(months, RenewalDays);
                LifetimeMonths = months;
                break;
            case "deploy_missing": DeployMissing = !DeployMissing; break;
            case "force_replication": ForceReplication = !ForceReplication; break;
            case "restart_policy": AlwaysRestart = !AlwaysRestart; break;
            case "auto_rescan": AutoRescan = !AutoRescan; break;
            case "apt_allow_removals": Route = Route with { Linux = Route.Linux with { AptAllowRemovals = !Route.Linux.AptAllowRemovals } }; break;
            case "allow_partial_repositories": Route = Route with { Linux = Route.Linux with { PartialRepositories = !Route.Linux.PartialRepositories } }; break;
            case "auto_uninstall_rda": AutoUninstallRda = !AutoUninstallRda; break;
            case "accept_eula": Route = Route with { AcceptEula = !Route.AcceptEula }; break;
            case "interactive_updates":
                Route = Route.WithInteractiveAction(Route.InteractiveAction switch
                {
                    "skip" => "abort", "abort" => "force", _ => "skip"
                });
                break;
            case "auto_email_report": AutoReport = !AutoReport; break;
            case "restore_point": Restore = Restore switch
                { RestorePolicy.Off => RestorePolicy.BestEffort, RestorePolicy.BestEffort => RestorePolicy.Required, _ => RestorePolicy.Off }; break;
            case "max_passes": MaxPasses = Number(UpdateCycle.Maximum); break;
            case "restart_failure_action": ContinueOnRestartFailure = !ContinueOnRestartFailure; break;
            case "restart_failure_threshold": RestartFailureThreshold = Number(int.MaxValue); break;
            case "default_action": DefaultAction = DefaultAction switch
                { "none" => "assess", "assess" => "scan", _ => "none" }; break;
            default: Retry = Retry.Change(key, value); break;
        }
    }
}

internal sealed class CommanderMenu(Options options, MenuView view, bool idle = true, CommandContext? context = null)
{
    private static readonly string[] Titles = ["Hosts", "Updates", "Plans", "History", "Options"];
    private static readonly MenuItem[] History = [new("Update reports...", ConsoleKey.Enter, Shortcut: "", Reports: true)];
    internal bool OpenHistory { get; private set; }
    internal Target? OpenLog { get; private set; }
    internal Target? OpenApt { get; private set; }
    private MenuItem[] Hosts =>
    [
        new("Active Directory discovery", ConsoleKey.D), new("Assessment", ConsoleKey.A),
        new("Deploy / upgrade agent", ConsoleKey.P), new(context?.UninstallLabel ?? "Uninstall RDA...", ConsoleKey.U),
        new("Manage host", ConsoleKey.F4), new(view == MenuView.Updates ? "Update information" : "Host information", ConsoleKey.F3),
        new("Mark for deployment", ConsoleKey.D1), new("Mark scan-ready hosts", ConsoleKey.D2),
        new("Add host...", ConsoleKey.Insert), new("Assign credential...", ConsoleKey.C),
        new("Delete host...", ConsoleKey.Delete),
        .. (view == MenuView.Tree ? new[] { new MenuItem("Filter hosts...", ConsoleKey.Divide, Shortcut: "/") } : []),
        new("Quit", ConsoleKey.F10)
    ];
    private MenuItem[] Updates =>
    [
        new("Scan", ConsoleKey.S), .. QueueItems(view == MenuView.Updates).Take(2),
        new("Reboot pending", ConsoleKey.B),
        .. (view == MenuView.Updates ? new[] { new MenuItem("Release held update...", ConsoleKey.R),
            new MenuItem("Force install selection...", ConsoleKey.F),
            new MenuItem(options.AlwaysRestart ? "Force + always reboot" : "Force + reboot if needed", ConsoleKey.F, true) } : Array.Empty<MenuItem>())
    ];
    private IEnumerable<MenuItem> QueueItems(bool exact)
    {
        string scope = exact ? view == MenuView.Tree ? "Scanned updates" : "Selected updates" : "Hosts (fresh scan)";
        foreach (bool held in new[] { false, true })
            foreach (bool restart in new[] { false, true })
                yield return new($"{scope} to {(held ? "HOLD" : "JOB")}{(restart ? " + reboot" : "")}",
                    held ? ConsoleKey.F6 : ConsoleKey.F5, restart, QueueCommands.Destination(held, exact),
                    exact == (view == MenuView.Updates) ? null : "");
    }

    private MenuItem[] Plans =>
    [
        new(context?.SavedQueue == true ? "Restore saved queue..." : "Queue editor", ConsoleKey.F7, Plan: PlanCommand.Queue),
        new("Clear HOLD...", ConsoleKey.J, Plan: PlanCommand.Clear, Shortcut: ""),
        new("Load named plan...", ConsoleKey.J, Plan: PlanCommand.Load, Shortcut: ""),
        new("Resume plan...", ConsoleKey.J, Plan: PlanCommand.Resume, Shortcut: ""),
        new(context?.SavedQueue == true ? "Discard saved queue..." : "Discard plan...", ConsoleKey.J, Plan: PlanCommand.Discard, Shortcut: ""),
        .. QueueItems(view == MenuView.Updates),
        new(context?.Paused == true ? "Resume queue" : "Pause queue", ConsoleKey.F8, Plan: PlanCommand.Pause),
        new("Edit recovery queue...", ConsoleKey.J, Plan: PlanCommand.Recovery, Shortcut: ""),
        .. QueueItems(view != MenuView.Updates)
    ];
    private static readonly MenuItem[] Host =
    [
        new("Assessment", ConsoleKey.A), new("Deploy / upgrade agent", ConsoleKey.P),
        new("Uninstall RDA...", ConsoleKey.U), new("Inspect service", ConsoleKey.V),
        new("Connect / recover pin", ConsoleKey.C), new("Repair RDA", ConsoleKey.R),
        new("Enroll with RDA fingerprint...", ConsoleKey.E),
        new("Forget agent...", ConsoleKey.Delete),
        new("Edit named credential", ConsoleKey.K), new("Host information", ConsoleKey.F3), new("Return to tree", ConsoleKey.Escape)
    ];
    private static readonly (string Key, string Label, string Hint)[] MainSettings =
    [
        ("default_action", "Startup action", "Enter cycles none / assess / scan"),
        ("state_file", "Recovery file", "default, off or a file path"),
        ("install", "Installation settings...", "Update source, proxy, parallelism, restore points and install policies."),
        ("restart", "Restart settings...", "Reboot policy, retry limits, DC health checks and replication."),
        ("controller", "Controller options...", "Rotate or back up the certificate and manage agent pairings."),
        ("rda", "RDA settings...", "Agent port, deployment, upgrades and certificate renewal."),
        ("email", "Email settings...", "Enter or Right opens scheduled reports and SMTP settings."),
        ("credentials", "Credential manager...", "Manage Windows, SMTP, SSH password and SSH private key entries."),
        ("save", "Save settings...", "Shift+F9   Review changes before saving to wu-fu.conf")
    ];
    private static readonly (string Key, string Label, string Hint)[] InstallationSettings =
    [
        ("source", "Update source", "Enter switches default / online for future scans"),
        ("proxy", "Update proxy", "system or host:port for future scans"),
        ("parallel", "Parallel hosts", "1 to 32 hosts"),
        ("restore_point", "System restore point", "Off / best effort / required. Required blocks Windows Server."),
        ("accept_eula", "Accept update licenses", "Yes authorizes license acceptance during unattended installation."),
        ("interactive_updates", "Manual updates", "Skip, abort or force a silent attempt. License consent is separate."),
        ("apt_allow_removals", "APT allow removals", "Allow APT to remove conflicting packages during upgrades. May remove services."),
        ("allow_partial_repositories", "Allow partial repos", "APT and DNF: continue with working repositories and warn about incomplete coverage."),
        ("auto_rescan", "Install new offers", "Enter toggles automatic follow-up installs after a full selection."),
        ("max_passes", "Max install passes", $"1 to {UpdateCycle.Maximum} per host, including the first install."),
        ("auto_uninstall_rda", "Auto-uninstall RDA", "Remove paired RDA after success, including previously deployed agents.")
    ];
    private static readonly (string Key, string Label, string Hint)[] RestartSettings =
    [
        ("restart_timeout_minutes", "Reboot wait (min)", "1 to 240 minutes"),
        ("retry_interval_seconds", "Retry every (sec)", "1 to 300 seconds"),
        ("health_timeout_minutes", "DC health wait (min)", "1 to 240 minutes"),
        ("force_replication", "Force DC replication", "Enter toggles post-reboot sync. Health checks always run."),
        ("restart_policy", "Restart policy", "Shift+F5/F6 and Shift+F. Enter toggles required / always after installation."),
        ("restart_failure_action", "On restart failure", "Enter toggles abort at threshold / continue regardless of count."),
        ("restart_failure_threshold", "Abort at failures", "Total failed restarts per run. Only used with abort. Default 1.")
    ];
    private static readonly (string Key, string Label, string Hint)[] RdaSettings =
    [
        ("port", "RDA port", "1 to 65535. Must match the installed RDA"),
        ("auto_upgrade", "Auto-upgrade RDA", "Enter toggles yes / no"),
        ("certificate_rotation", "Controller rotation", "Gradual retries offline agents on contact. Strict checks all first."),
        ("certificate_renewal_days", "Renew certs (days)", "Renew controller and RDA certificates 1 to 365 days before expiry."),
        ("deploy_missing", "Deploy missing on scan", "Enter toggles yes / no")
    ];
    private static readonly (string Key, string Label, string Hint)[] EmailSettings =
    [
        ("auto_email_report", "Email scheduled runs", "Send one report after --run-plan, including failures."),
        ("smtp_server", "SMTP server", "Host name or IP. Leave empty to disable email."),
        ("smtp_port", "SMTP port", "1 to 65535. Default 587 with STARTTLS."),
        ("smtp_tls", "SMTP TLS (STARTTLS)", "Enter toggles STARTTLS. No TLS only for anonymous relays."),
        ("smtp_credential", "SMTP credential...", "Enter selects an SMTP credential. Insert in the list creates one."),
        ("smtp_from", "SMTP sender", "Sender email address"),
        ("smtp_to", "SMTP recipients", "Email addresses separated by commas"),
        ("smtp_format", "Report email format", "Enter toggles HTML / plain text")
    ];
    private int tab = view == MenuView.Updates ? 1 : 0;
    private MenuItem[] Commands => tab switch { 1 => Updates, 2 => Plans, 3 => History, _ => view == MenuView.Host ? Host : Hosts };
    private bool SettingsOpen => tab == 4;
    private int? parentIndex;
    private static (string Key, string Label, string Hint)[]? Submenu(string key) => key switch
    {
        "install" => InstallationSettings, "restart" => RestartSettings,
        "rda" => RdaSettings, "email" => EmailSettings, _ => null
    };
    private (string Key, string Label, string Hint)[] Settings =>
        parentIndex is int parent ? Submenu(MainSettings[parent].Key)! : MainSettings;
    private int index;
    private bool replace;
    internal bool PickingSmtp { get; private set; }

    internal void FinishSmtp(string? name)
    {
        PickingSmtp = false;
        if (name != null) options.Edit("smtp_credential", name);
    }
    private string? message;
    public PlanCommand Plan { get; private set; }
    internal SelectionCommand Selection { get; private set; }
    private string? editing, error;
    public bool Closed { get; private set; }
    public bool Save { get; private set; }
    internal bool OpenCredentials { get; private set; }
    internal bool OpenController { get; private set; }
    private int Count => SettingsOpen ? Settings.Length : Commands.Length;
    private const string Busy = "Wait for current work to finish.";
    internal string? Disabled(MenuItem item)
    {
        if (!idle && !item.Reports && !item.Plan.IsAddition() &&
            item.Plan is not (PlanCommand.Queue or PlanCommand.Load or PlanCommand.Pause or PlanCommand.Clear) &&
            (item.Plan != PlanCommand.None || item.Key is ConsoleKey.F4 or ConsoleKey.D or ConsoleKey.R))
            return Busy;
        return context?.Reason(item);
    }

    internal MenuItem[] Available()
    {
        var commands = new List<MenuItem>();
        if (context != null) commands.AddRange(context.Selection);
        if (view == MenuView.Host) commands.AddRange(Host.Where(i => i.Key != ConsoleKey.Escape));
        else
        {
            if (view == MenuView.Updates) commands.AddRange(Updates.Where(i => !i.Plan.IsAddition()));
            commands.AddRange(Hosts.Where(i => i.Key is not (ConsoleKey.F10 or ConsoleKey.D1 or ConsoleKey.D2)));
            if (view == MenuView.Tree) commands.AddRange(Updates.Where(i => !i.Plan.IsAddition()));
            var plans = Plans;
            commands.AddRange(plans.Where(i => i.Plan.IsAddition()));
            commands.AddRange(plans.Where(i => !i.Plan.IsAddition()));
        }
        return commands.Where(item => Disabled(item) == null).Select(item =>
            context?.FocusedHost is { } host && !item.Reports &&
                item.Key is ConsoleKey.F3 or ConsoleKey.F4 or ConsoleKey.Enter
                ? item with { Label = item.Label + "   " + host } : item).ToArray();
    }

    private ConsoleKeyInfo? Select(MenuItem item)
    {
        if (Disabled(item) is { } reason) { error = reason; return null; }
        Closed = true;
        if (item.LogHost != null) { OpenLog = item.LogHost; return null; }
        if (item.AptHost != null) { OpenApt = item.AptHost; return null; }
        if (item.Reports) { OpenHistory = true; return null; }
        if (item.Selection != SelectionCommand.None) { Selection = item.Selection; return null; }
        Plan = item.Plan;
        return item.Input;
    }

    public ConsoleKeyInfo? Input(ConsoleKeyInfo input)
    {
        var key = input.Key;
        error = message = null;
        if (editing != null)
        {
            if (key == ConsoleKey.Escape) editing = null;
            else if (key == ConsoleKey.Enter)
            {
                try { options.Edit(Settings[index].Key, editing.Trim()); editing = null; }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
                { error = ex.Message; }
            }
            else if (key == ConsoleKey.Backspace)
            {
                editing = replace || editing.Length == 0 ? "" : editing[..^1];
                replace = false;
            }
            else if (key == ConsoleKey.U && input.Modifiers.HasFlag(ConsoleModifiers.Control)) editing = "";
            else if (!char.IsControl(input.KeyChar))
            {
                editing = (replace ? "" : editing) + input.KeyChar;
                replace = false;
            }
            return null;
        }
        switch (key)
        {
            case ConsoleKey.Escape or ConsoleKey.LeftArrow when parentIndex.HasValue:
                index = parentIndex.Value;
                parentIndex = null;
                break;
            case ConsoleKey.Enter or ConsoleKey.RightArrow when SettingsOpen && Settings[index].Key == "smtp_credential":
                if (!idle) error = Busy;
                else PickingSmtp = true;
                break;
            case ConsoleKey.Enter or ConsoleKey.RightArrow when SettingsOpen && Settings[index].Key == "controller":
                if (!idle) { error = Busy; break; }
                OpenController = Closed = true;
                break;
            case ConsoleKey.Enter or ConsoleKey.RightArrow when SettingsOpen && Submenu(Settings[index].Key) != null:
                if (!idle) { error = Busy; break; }
                parentIndex = index;
                index = 0;
                break;
            case ConsoleKey.F9 or ConsoleKey.Escape: Closed = true; break;
            case ConsoleKey.LeftArrow or ConsoleKey.RightArrow or ConsoleKey.Tab:
                int step = key == ConsoleKey.LeftArrow || key == ConsoleKey.Tab && input.Modifiers.HasFlag(ConsoleModifiers.Shift) ? -1 : 1;
                tab = view == MenuView.Host ? (SettingsOpen ? 0 : 4) : (tab + Titles.Length + step) % Titles.Length;
                parentIndex = null;
                index = 0;
                break;
            case ConsoleKey.Home: index = 0; break;
            case ConsoleKey.End: index = Count - 1; break;
            case ConsoleKey.UpArrow: index = (index + Count - 1) % Count; break;
            case ConsoleKey.DownArrow: index = (index + 1) % Count; break;
            case ConsoleKey.Enter:
                if (!SettingsOpen) return Select(Commands[index]);
                if (!idle) { error = Busy; break; }
                string field = Settings[index].Key;
                if (field == "credentials") { OpenCredentials = Closed = true; break; }
                if (field == "save") { Save = Closed = true; break; }
                if (field is "source" or "default_action" or "auto_upgrade" or "deploy_missing" or "force_replication" or "certificate_rotation"
                    or "restart_policy" or "auto_rescan" or "auto_uninstall_rda" or "restart_failure_action" or "smtp_tls" or "smtp_format"
                    or "restore_point" or "auto_email_report" or "accept_eula" or "interactive_updates"
                    or "apt_allow_removals" or "allow_partial_repositories")
                    options.Edit(field, "");
                else { editing = options.GlobalValues()[field]; replace = true; }
                break;
        }
        return null;
    }

    // The overlay owns input until dismissed. Redraw the background only
    // when the dropdown moves, the edit line closes, or the window resizes.
    public async Task<ConsoleKeyInfo?> ShowAsync(Action background, CancellationToken ct, bool actions = false,
        Func<MenuItem, Func<MenuOrigin>, Task<bool>>? child = null, Func<bool>? applyState = null)
    {
        if (actions)
        {
            var command = await ActionMenu.PickAsync(context?.Scope ?? "Commands", Available(), background, ct, child);
            return command == null ? null : Select(command);
        }
        bool restore = false;
        while (!Closed)
        {
            ct.ThrowIfCancellationRequested();
            var size = (Console.WindowWidth, Console.WindowHeight);
            if (restore) background();
            Draw(drawParent: restore);
            while (!Console.KeyAvailable && size == (Console.WindowWidth, Console.WindowHeight))
                await Task.Delay(35, ct);
            if (size != (Console.WindowWidth, Console.WindowHeight)) { restore = true; continue; }
            var key = Console.ReadKey(true);
            if ((size.Item1 < 39 || size.Item2 < 8) && key.Key is not (ConsoleKey.Escape or ConsoleKey.F9)) continue;
            if (Options.SaveShortcut(key))
            {
                if (editing != null) { error = "Press Enter to apply the field before saving."; continue; }
                if (applyState != null && !applyState()) return null;
                error = null;
                message = await options.ConfirmSaveAsync(ct);
                restore = true;
                continue;
            }
            var oldTab = tab;
            var oldParent = parentIndex;
            bool wasEditing = editing != null;
            var command = Input(key);
            if (PickingSmtp)
            {
                try
                {
                    var name = await CredentialManager.PickAsync(CredentialKind.Smtp, options.Mail.Credential,
                        "SMTP CREDENTIAL", background, ct, () => Draw(muted: true));
                    FinishSmtp(name);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    FinishSmtp(null);
                    error = Dashboard.Clean(ex.Message);
                }
                restore = true;
                continue;
            }
            if (command != null)
            {
                if (child == null || await child(Commands[index], () => Draw(muted: true))) return command;
                Closed = false;
                restore = true;
                continue;
            }
            restore = oldTab != tab || oldParent != parentIndex || wasEditing && editing == null;
        }
        return null;
    }

    private MenuOrigin Draw(bool muted = false, bool drawParent = true)
    {
        int w = Console.WindowWidth - 1, h = Console.WindowHeight - 1;
        if (w < 38 || h < 7) { Prompt.Band(0, " Enlarge window. Esc Back"); return default; }
        int width = Math.Min(w, SettingsOpen ? 66 : tab == 2 ? 52 : 42), x = 0;
        void Write(int col, int row, string s, ConsoleColor bg, ConsoleColor fg)
        {
            Console.SetCursorPosition(col, row);
            Console.BackgroundColor = bg;
            Console.ForegroundColor = fg;
            Console.Write(Dashboard.Clean(s));
        }
        Write(0, 0, new string(' ', w), ConsoleColor.Gray, ConsoleColor.Black);
        int start = 0;
        for (int i = 0; i < Titles.Length; i++)
        {
            if (view == MenuView.Host && i is 1 or 2 or 3) continue;
            string label = " " + Titles[i] + " ";
            if (i == tab) x = Math.Min(w - width, start);
            Write(start, 0, label, i == tab ? ConsoleColor.DarkBlue : ConsoleColor.Gray,
                i == tab ? ConsoleColor.White : ConsoleColor.Black);
            start += label.Length + 1;
        }
        int y = 1;
        bool inactive = muted || parentIndex.HasValue;
        void Row(string s, bool selected = false, bool disabled = false)
        {
            string content = s.Length > width - 4 ? s[..(width - 5)] + "…" : s.PadRight(width - 4);
            Write(x, y++, "│ " + content + " │", selected ? inactive ? ConsoleColor.DarkCyan : ConsoleColor.DarkBlue : ConsoleColor.Cyan,
                disabled ? selected ? ConsoleColor.Gray : ConsoleColor.DarkGray :
                selected ? ConsoleColor.White : ConsoleColor.Black);
        }
        void Edge(char left, char right) => Write(x, y++, left + Prompt.Rule(width - 2) + right,
            ConsoleColor.Cyan, inactive ? ConsoleColor.DarkGray : ConsoleColor.Black);
        var values = options.GlobalValues();
        string Setting((string Key, string Label, string Hint) item) =>
            item.Key == "controller" || Submenu(item.Key) != null ? item.Label.PadRight(width - 5) + ">" :
            item.Label.PadRight(24) + (item.Key == "save" ? "Shift+F9" : values.GetValueOrDefault(item.Key, ""));
        if (parentIndex is int parent)
        {
            if (drawParent)
            {
                Edge('┌', '┐');
                int startRow = Math.Max(0, parent - (h - 5) + 1);
                for (int i = startRow; i < Math.Min(MainSettings.Length, startRow + h - 5); i++)
                    Row(Setting(MainSettings[i]), i == parent);
                Edge('└', '┘');
            }
            inactive = muted;
            (x, y) = new MenuOrigin(x, 1).Child(w, h - 2);
            width = Math.Min(width, w - x);
            string title = "┌─ " + MainSettings[parent].Label.TrimEnd('.') + "   Esc Back ";
            title = title[..Math.Min(width - 1, title.Length)];
            Write(x, y++, title + Prompt.Rule(width - title.Length - 1) + "┐",
                muted ? ConsoleColor.DarkGray : ConsoleColor.DarkBlue, ConsoleColor.White);
        }
        else Edge('┌', '┐');
        var origin = new MenuOrigin(x, y - 1);
        int visible = Math.Min(Count, h - y - 3), first = Math.Max(0, index - visible + 1);
        var commands = Commands;
        for (int i = first; i < first + visible; i++)
        {
            if (!SettingsOpen)
            {
                var item = commands[i];
                Row(item.Format(width - 4), i == index, Disabled(item) != null);
            }
            else Row(Setting(Settings[i]), i == index, !idle);
        }
        Edge('└', '┘');
        var reason = SettingsOpen ? idle ? null : Busy : Disabled(commands[index]);
        var target = !SettingsOpen && context?.FocusedHost is { } host &&
            commands[index].Key is ConsoleKey.F3 or ConsoleKey.F4 ? "Highlighted host   " + host : null;
        var hint = error ?? message ?? reason ?? target ?? (editing != null ? "Enter Apply   Esc Cancel   Ctrl+U Clear" :
            SettingsOpen ? Settings[index].Hint : "Left/Right Menu    Up/Down Move    Enter Run    Esc Close");
        if (editing != null)
        {
            var value = editing[Math.Max(0, editing.Length - w + 5)..];
            Write(0, h - 2, (" > " + value + "_").PadRight(w), ConsoleColor.Black, ConsoleColor.Yellow);
        }
        Write(0, h - 1, (" " + hint).PadRight(w)[..w], error == null ? ConsoleColor.DarkBlue : ConsoleColor.DarkRed,
            reason == null ? ConsoleColor.White : ConsoleColor.Yellow);
        Console.ResetColor();
        return origin;
    }
}
