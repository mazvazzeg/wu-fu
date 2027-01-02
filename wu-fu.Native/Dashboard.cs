namespace WuFu.Native;

internal static partial class Dashboard
{
    internal enum TreeAction { Idle, Assess, Deploy, Scan, Install, Mixed, Uninstall }

    internal static string TaskLabel(TreeAction action, InstallPlan? plan, int index) => action switch
    {
        TreeAction.Assess => "Assessment",
        TreeAction.Deploy => "RDA Deploy",
        TreeAction.Uninstall => "RDA Uninstall",
        TreeAction.Scan => "Scan",
        TreeAction.Install when plan?.PendingOnly == true => "Reboot",
        TreeAction.Install when plan?.Choices[index].Restart == true => "Install + reboot",
        TreeAction.Install => "Install",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private sealed class Batch(TreeAction action, Row[] rows, InstallPlan? installation, PlanRun? run, WorkPool.Ticket[] tickets)
    {
        internal readonly TreeAction Action = action;
        internal readonly Row[] Rows = rows;
        internal readonly WorkPool.Ticket[] Tickets = tickets;
        internal readonly Row[] Published = new Row[rows.Length];
        internal readonly InstallPlan? Installation = installation;
        internal readonly PlanRun? Run = run;
        internal RunRecorder? Recorder;
        internal RunReport? CompletedReport;
        internal string? ReportError;
        internal Task Worker = Task.CompletedTask;
        internal bool RebootsController => Installation != null && Array.FindIndex(Rows, r => r.Host.Local && !r.Removed) is >= 0 and var i &&
            Installation.Choices[i].Restart;
    }

    public static async Task<int> Run(Options options, CancellationTokenSource stop,
        Func<Row, InstallChoice?, bool>? writeLog = null, PlanPicker? picker = null, HoldStore? holds = null,
        RunArchive? archive = null, string? libraryPath = null)
    {
        writeLog ??= UpdateLog.Write;
        holds ??= HoldStore.Default;
        archive ??= RunArchive.Default;
        var active = new List<Batch>();
        WorkPool pool = new(options);
        bool plain = options.Plain || Console.IsOutputRedirected || Console.IsInputRedirected;
        var rows = options.Targets.Select(Row.Queued).ToArray();
        bool logFailed = false;
        var gate = new object();
        var ct = stop.Token;
        var action = options.Mode == Mode.Deploy && options.Targets.All(t => t.Ssh != null) ? TreeAction.Deploy :
            options.AssessFirst ? TreeAction.Assess : options.StartImmediately ? TreeAction.Scan : TreeAction.Idle;
        InstallPlan? installation = null;
        InstallPlan? confirmation = null;
        int recoveryCount = 0;
        SavedPlan? saved = null;
        string? recoveryError = null;
        RecoveryState? pendingQueue = null;
        QueueState queue = QueueState.Empty(options.Port);
        PlanStore? writer = null;
        string? statePath = options.StateFile;
        bool interactive = !plain && options.RunPlan == null;
        SshTrustQueue? sshTrust = interactive ? new() : null;
        QueueChange? Change(Func<QueueState, QueueState> update)
        {
            if (!interactive || options.StateFile == null) return null;
            if (pendingQueue != null) throw new InvalidOperationException("Press F7 to restore or discard the saved queue first.");
            var before = queue;
            if (before.Hold == null && before.Tasks.Length == 0 && !File.Exists(options.StateFile))
                before = QueueState.Empty(options.Port);
            return QueueChange.Create(before, update(before) with { Port = options.Port });
        }
        void Persist(Func<QueueState, QueueState> update)
        {
            lock (gate)
            {
                if (Change(update) is not { } edit)
                {
                    if (interactive) queue = update(queue);
                    return;
                }
                PlanStore.EditQueue(options.StateFile!, edit, writer);
                queue = edit.Next;
            }
        }
        void CheckRecovery()
        {
            lock (gate)
            {
                saved = null;
                pendingQueue = null;
                recoveryError = null;
                try
                {
                    var state = options.StateFile is { } path ? PlanStore.ReadState(path) : new RecoveryState([]);
                    recoveryCount = state.Plans.Count;
                    saved = state.Plans.FirstOrDefault();
                    if (state.Queue != null && (saved == null || saved.WaitingJob) &&
                        (saved != null || state.Queue.Generation != queue.Generation))
                    {
                        pendingQueue = state;
                        saved = null;
                    }
                }
                catch (Exception e) { recoveryError = Clean(e.Message); }
            }
        }
        if (!plain)
        {
            CheckRecovery();
            if (saved != null || recoveryError != null || pendingQueue != null) action = TreeAction.Idle;
        }
        var installer = options.Module as IUpdateInstaller;
        var deployment = options.Module as IAgentDeployment;
        if (plain) Console.WriteLine(Build.Banner);
        void LogRoles(IEnumerable<Target> inventory)
        {
            foreach (var dc in inventory.Where(t => t.IsDc))
                if (!writeLog(new Row(dc, "Domain controller detected", Done: true), null)) logFailed = true;
        }
        LogRoles(options.Targets);
        Batch Launch(TreeAction kind, Row[] work, InstallPlan? plan = null, PlanRun? run = null, bool restoring = false,
            Dictionary<string, RdaRemoval>? removals = null)
        {
            if (interactive && !restoring && plan == null && work.Length > 0)
                Persist(q => q.Add(work.Select(r => r.Host.Name)) with {
                    Tasks = q.Tasks.Concat(work.Select(r => new PendingTask(kind, r.Host.Name, r.Host.Address, r.Host.Local,
                        r.Host.Ssh, r.Host.Ssh == null && kind != TreeAction.Uninstall ? null : r.Host.Credential,
                        kind == TreeAction.Deploy && r.Host.Ssh != null && !r.Host.LinuxEnrolled ? r.Host.OfferedKey : null,
                        kind == TreeAction.Deploy && r.Host.LinuxEnrolled ? LinuxPairing.Find(r.Host)?.Binding : null,
                        removals?[r.Host.Name]))).ToArray()
                });
            if (active.Count == 0)
            {
                bool paused = pool.Paused;
                pool = new(options);
                pool.SetPaused(paused);
            }
            for (int i = 0; i < work.Length; i++)
                work[i] = work[i] with { State = TaskLabel(kind, plan, i) + " queued" };
            if (interactive && active.Count == 0)
                sshTrust = new SshTrustQueue();
            var batch = new Batch(kind, work, plan, run, pool.Tickets(work.Length));
            lock (gate)
            {
                active.Add(batch);
                if (run?.Journal != null) writer = run.Journal;
            }
            batch.Worker = Execute(batch);
            return batch;
        }

        // All mutable run data belongs to this invocation. Adding work never
        // changes the rows, choices, recovery writer or recorder of another task.
        async Task Execute(Batch batch)
        {
            var rows = batch.Rows;
            var action = batch.Action;
            var installation = batch.Installation;
            var run = batch.Run;
            var journal = run?.Journal;
            RunRecorder? recorder = null;
            string? reportError = null;
            if (installation != null)
            {
                try { batch.Recorder = recorder = archive.Begin(installation); }
                catch (Exception ex) { reportError = ex.Message; }
            }
            try
            {
                await RunBatch();
                if (!ct.IsCancellationRequested && recorder != null)
                {
                    recorder.End();
                    batch.CompletedReport = recorder.Report;
                }
            }
            finally
            {
                if (run?.Progress is { } stats)
                {
                    try
                    {
                        string result = ct.IsCancellationRequested || rows.Any(r => !r.Done) ? "Interrupted" :
                            rows.Any(r => r.Result?.RestartScheduled == true) ? "Restart pending" :
                            recorder?.Report.Outcome ?? (rows.Any(r => r.Failed) ? "Failed" : "Incomplete");
                        stats.End(result);
                    }
                    catch (Exception ex) { reportError ??= "Plan progress: " + Clean(ex.Message); }
                }
                reportError ??= recorder?.Error;
                batch.ReportError = reportError;
                run?.Dispose();
            }

            async ValueTask Work(int i, CancellationToken token, bool restarting = false)
            {
                Row row;
                lock (gate)
                {
                    if (rows[i].Removed) return;
                    row = rows[i] = rows[i] with { Waiting = false, Restarting = restarting,
                        State = restarting ? "Starting restart checks" : "Starting" };
                }
                var installed = restarting ? row.Result : null;
                bool limitReached = false;
                bool checkingRestart = false;
                PatchId[]? completed = null;
                int? workPercent = row.WorkPercent;
                bool cleanupWarning = false;
                Guid? unusedTicket = null;
                Guid? installOperation = restarting ? row.InstallOperation : null;
                var loggedIssues = new HashSet<string>();
                if (row.Host.Ssh != null && action is TreeAction.Scan or TreeAction.Install)
                    row.Host.RepositoryIssues = [];
                void Report(string state, string? version = null, ScanResult? result = null, bool done = false, bool failed = false,
                    Readiness? readyFor = null, DcAssessment? check = null, bool waiting = false, bool continueQueue = false)
                {
                    lock (gate)
                    {
                        if (state == AptHealth.Healthy && action is TreeAction.Assess or TreeAction.Scan &&
                            loggedIssues.Add(state) && !writeLog(row with { State = state }, null)) logFailed = true;
                        if (result is PackageScan packages)
                        {
                            foreach (var p in packages.Offers.Where(p => p.KeptReason != null))
                            {
                                string line = $"APT | KEPT {p.Name}:{p.Architecture} | {p.KeptReason}";
                                if (loggedIssues.Add(line) && !writeLog(row with { State = Clean(line) }, installation?.Choices[i]))
                                    logFailed = true;
                            }
                            if (packages.KeptUnknown && loggedIssues.Add(PackageScan.KeptWarning) &&
                                !writeLog(row with { State = PackageScan.KeptWarning }, installation?.Choices[i])) logFailed = true;
                        }
                        if (action is TreeAction.Scan or TreeAction.Install)
                            foreach (string issue in row.Host.RepositoryIssues)
                                if (loggedIssues.Add(issue) && !writeLog(row with { State = Clean(issue) }, installation?.Choices[i]))
                                    logFailed = true;
                        row = rows[i] = row with { State = Clean(state), Version = version ?? row.Version, LimitReached = limitReached,
                            Cycle = installation?.Choices[i].Cycle, Completed = completed, ContinueQueue = continueQueue,
                            WorkPercent = workPercent, CleanupWarning = cleanupWarning, InstallOperation = installOperation,
                            Result = result, Done = done, Failed = failed, ReadyFor = readyFor, Check = check, Waiting = waiting };
                        var message = $"{DateTime.Now:HH:mm:ss}  {row.Host.Label}  {row.State}";
                        if (done) recorder?.Finish(row);
                        if (plain)
                        {
                            Console.WriteLine(message);
                            if (done && (row.Host.Local || row.Host.Ssh != null || row.Host.ReportedAgent != null))
                                Console.WriteLine($"  {row.Host.VersionDetails(row.Version)}");
                            if (done && row.Host.IsDc) Console.WriteLine($"  AD DC  {row.Host.RoleDetails}");
                            if (result?.Info is { } info)
                            {
                                Console.WriteLine(Clean($"  {row.Host.Label}  {info.SourceLine}"));
                                Console.WriteLine(Clean($"  {row.Host.Label}  {info.ProxyLine}"));
                                if (info.Scan is { } trace)
                                    Console.WriteLine(Clean($"  {row.Host.Label}  {trace.Summary} | Prior KBs: {trace.PriorKbs}"));
                            }
                            if (result is PackageScan linux)
                                foreach (var package in linux.Offers) Console.WriteLine("  " + Clean(package.Summary));
                            else if (result != null)
                                foreach (var item in result.Updates)
                                    Console.WriteLine("  " + Clean((item.Label(result.Info?.Route ?? options.Route) + " " + Detail(item)).TrimStart()));
                        }
                        if ((action == TreeAction.Install || done && (action == TreeAction.Uninstall || result != null || row.Host.IsDc || row.Host.Ssh != null)) &&
                            !writeLog(row, installation?.Choices[i]))
                        {
                            logFailed = true;
                            if (plain) Console.Error.WriteLine("Unable to write the update log.");
                        }
                    }
                }
                async Task CompleteInstall(string summary, ScanResult result)
                {
                    var readiness = Readiness.Scan;
                    if (installation!.AutoUninstallRda && row.Host.UsesKerberos && !installation.PendingOnly)
                    {
                        bool parked;
                        lock (gate) parked = queue.Hold?.Contains(row.Host) == true;
                        string detail;
                        try
                        {
                            if (parked) detail = "RDA retained for HOLD updates.";
                            else if (limitReached || result is not { Error: null, Warning: null, RebootRequired: false,
                                RestartScheduled: false, Remaining: null, ReofferedCount: 0 } ||
                                restarting && !result.RestartVerified || recorder?.Confirmed(row.Host) != true)
                                detail = "RDA retained. Pending work or unverified result.";
                            else
                            {
                                token.ThrowIfCancellationRequested();
                                if (options.Module is not IAgentRemoval removal)
                                    throw new InvalidOperationException("The selected module cannot remove agents.");
                                var outcome = await removal.UninstallAsync(row.Host, options,
                                    (message, version) => Report(message, version), unusedTicket, token);
                                if (outcome.ReadyFor is not (Readiness.Deploy or Readiness.Scan))
                                    throw new InvalidOperationException(outcome.Message);
                                readiness = outcome.ReadyFor;
                                detail = outcome.Message;
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            cleanupWarning = true;
                            detail = "RDA uninstall failed. " + Clean(ex.Message);
                        }
                        summary += " | " + detail;
                    }
                    Report(summary, readiness == Readiness.Deploy ? "-" : null, result, done: true, readyFor: readiness);
                }
                try
                {
                    // Non-install tasks have no install receipts. Claim them durably
                    // before calling the module so a crash cannot dispatch one twice.
                    RdaRemoval? removalRequest = null;
                    if (interactive && installation == null) Persist(q =>
                    {
                        if (action == TreeAction.Uninstall)
                            removalRequest = q.Tasks.Single(t => t.Name == row.Host.Name && t.Action == action).Removal
                                ?? throw new InvalidDataException("Missing uninstall confirmation.");
                        return q.Remove(row.Host.Name);
                    });
                    if (row.Host.SkipReason is { } reason)
                    {
                        Report($"Skipped: {reason}", done: true, failed: rows.Length == 1);
                        return;
                    }
                    if (action is TreeAction.Assess or TreeAction.Deploy or TreeAction.Uninstall)
                    {
                        void Progress(string state, string? version) => Report(state, version);
                        var outcome = action switch
                        {
                            TreeAction.Uninstall => await removalRequest!.Run(row.Host, options, Progress, sshTrust!.ConfirmAsync, token),
                            TreeAction.Deploy => await deployment!.DeployAsync(row.Host, options, Progress, token),
                            _ => await options.Module.AssessAsync(row.Host, options, Progress, token,
                                sshTrust == null ? null : sshTrust.ConfirmAsync)
                        };
                        Report(outcome.Message, outcome.Version, done: true, failed: outcome.ReadyFor == Readiness.Issue,
                            readyFor: outcome.ReadyFor, check: outcome.Check);
                        return;
                    }
                    ScanResult? result;
                    if (action == TreeAction.Install)
                    {
                        var choice = installation!.Choices[i];
                        string name = row.Host.Name;
                        var state = journal?.Get(name);
                        var restore = restarting || state?.RestoreHandled == true ? RestorePolicy.Off : installation.Restore;
                        if (!restarting) recorder?.Start(row.Host);
                        var history = new InstallHistory(state?.Completed ?? choice.Completed, holds, row.Host,
                            state?.Interactive ?? choice.Interactive)
                            { Recorder = recorder, Progress = run?.Progress };
                        if (choice.NeedsScan)
                        {
                            Report($"Plan {installation.Sequence} | {i + 1}/{rows.Length} | Fresh scan");
                            var scan = await options.Module.ScanAsync(row.Host, options,
                                (message, version) => Report(message, version), token)
                                ?? throw new InvalidDataException("No scan result.");
                            token.ThrowIfCancellationRequested();
                            scan = holds.Apply(row.Host, scan);
                            if (scan.Error == null && scan.Warning == null)
                                run?.Progress?.Scanned(row.Host, scan.Updates);
                            recorder?.Change(row.Host, h =>
                            {
                                if (installation.Saved == null || h.Before == "-") h.Before = row.Host.WindowsLabel(release: true);
                                h.PartialRepositories |= scan is PackageScan { PartialRepositories: true };
                                h.Select(scan.Updates.Where(p => p.Reoffered), "Skipped (HOLD)");
                                h.Select(scan.Updates.Where(p => p.PackageHeld), "Skipped (APT hold)");
                                if (scan.RebootRequired && row.Host.Ssh == null || scan.Warning != null || scan.Error != null)
                                    h.Select(scan.Updates, "Skipped");
                            });
                            if (scan is { Error: null, Warning: null, Updates.Length: > 0 } &&
                                scan.Updates.All(p => p.PackageHeld || p.Reoffered))
                            {
                                journal?.Change(name, h => h with { Phase = PlanPhase.Finished });
                                Report(row.Host.Ssh != null ? "All pending packages are held." :
                                    "All pending revisions are held. R in update review to release.", result: scan,
                                    done: true, failed: true, readyFor: Readiness.Scan);
                                return;
                            }
                            InstallChoice? selected;
                            lock (gate) selected = installation.SelectFresh(i, row with { Result = scan, Done = true });
                            if (selected == null)
                            {
                                run?.Progress?.Finish(row.Host, scan);
                                journal?.Change(name, h => h with { Phase = PlanPhase.Finished });
                                await CompleteInstall(scan is PackageScan { PartialRepositories: true }
                                    ? "No updates from available repositories. " + PackageScan.RepositoryWarning
                                    : "Up to date. No restart needed.", scan);
                                return;
                            }
                            choice = selected;
                            recorder?.Change(row.Host, h => h.Select(choice.Patches));
                            Report($"Fresh scan selected {choice.Patches.Length} update(s)", result: scan);
                        }
                        async Task<ScanResult> Install(PatchId[] ids, bool reconnect)
                        {
                            // A continuation after an intermediate reboot shares the
                            // install limit with initial passes still running elsewhere.
                            if (!restarting) return await InstallPass(ids, reconnect);
                            ScanResult? continuation = null;
                            await pool.Run(async () => { continuation = await InstallPass(ids, reconnect); }, token);
                            return continuation!;
                        }
                        async Task<ScanResult> InstallPass(PatchId[] ids, bool reconnect)
                        {
                            Guid? operation = reconnect ? state!.Operation : Guid.NewGuid();
                            var route = choice.Route;
                            if (!reconnect)
                            {
                                holds.CheckSelection(row.Host, ids);
                                if (sshTrust != null && row.Host.Ssh != null &&
                                    PackageProviders.Detect(row.Host.Linux?.Packages ?? "") is not DnfProvider)
                                {
                                    Report("APT | Checking proposed removals");
                                    var names = await SshProvider.Preview(row.Host, options, route.Linux, ids, InstallProgress, token);
                                    if (names.Length == 0)
                                        route = route with { Linux = route.Linux with { AptAllowRemovals = false } };
                                    else
                                    {
                                        foreach (string package in names) Report("APT | Would remove " + package);
                                        Report($"APT | Review removal of {names.Length} package(s)");
                                        if (!await sshTrust.ConfirmRemovals(row.Host.Label, names, route.Linux.AptAllowRemovals, token))
                                            throw new InvalidOperationException("APT removals declined. No installation started.");
                                        Report("APT | Approved listed removals for this pass only");
                                        route = route.ApproveAptRemovals(names);
                                    }
                                    token.ThrowIfCancellationRequested();
                                }
                                var selected = ids.ToHashSet();
                                journal?.Change(name, h => h with { Phase = PlanPhase.Installing, Operation = operation,
                                    Pin = state?.Phase == PlanPhase.AwaitScan && !h.Local && h.Ssh == null ? Identity.Known(name) : h.Pin,
                                    Role = row.Host.ReportedRole ?? h.Role,
                                    Before = null, Pass = null, Cycle = choice.Cycle, Completed = history.Snapshot(), Interactive = history.Interactive,
                                    Patches = choice.Patches.Where(p => selected.Contains(p.Identity!)).ToArray() });
                            }
                            void InstallProgress(string message)
                            {
                                if (JobProgress.Reading(message).Value is { } value)
                                    workPercent = JobProgress.Scale(workPercent, choice.Patches.Length, ids.Length, value);
                                Report(message);
                            }
                            installOperation = operation;
                            var pass = await installer!.InstallAsync(row.Host, options, route, ids, choice.Restart,
                                InstallProgress, token, operation, reconnect, restore);
                            if (pass is PackageScan linuxPass) pass = linuxPass.WithRoute(choice.Route);
                            unusedTicket = choice.Restart && !RestartFlow.NeedsRestart(pass, installation.AlwaysRestart)
                                ? pass.RestartTicket : null;
                            if (pass.SuccessfulPass(ids))
                                workPercent = JobProgress.Scale(workPercent, choice.Patches.Length, pass.Remaining?.Length ?? 0, 0);
                            recorder?.Pass(row.Host, ids, pass);
                            run?.Progress?.Record(row.Host, ids, pass);
                            if (restore != RestorePolicy.Off)
                            {
                                if (pass.RestorePoint != null)
                                    journal?.Change(name, h => h with { RestoreHandled = true });
                                restore = RestorePolicy.Off;
                            }
                            if (choice.Restart && pass.Error == null && pass.Warning == null && !pass.OnlyManual)
                            {
                                RestartFlow.RequirePass(pass, ids, choice.Route, row.Host.Local, row.Host.Ssh != null);
                                if (RestartFlow.NeedsRestart(pass, installation.AlwaysRestart))
                                    journal?.Change(name, h => h with { Phase = PlanPhase.Queued, QueuedAt = DateTimeOffset.UtcNow, Pass = pass with { Updates = [] },
                                        Role = row.Host.ReportedRole ?? h.Role });
                            }
                            return pass;
                        }
                        if (!restarting && state is { Phase: PlanPhase.Queued or PlanPhase.Restarting, Pass: { } prior })
                        {
                            if (!choice.PendingOnly)
                            {
                                recorder?.Pass(row.Host, choice.Ids, prior);
                                run?.Progress?.Record(row.Host, choice.Ids, prior);
                            }
                            Report($"Recovered {state.Phase} stage. Waiting for serial queue", result: prior, waiting: true);
                            return;
                        }
                        if (!restarting && choice.PendingOnly)
                        {
                            Report("Pending reboot queued", choice.Row.Version, choice.Row.Result, waiting: true);
                            return;
                        }
                        var previous = state?.Before;
                        async Task<ScanResult> Restart(ScanResult pass)
                        {
                            await pool.WaitForResume(token);
                            recorder?.Change(row.Host, h =>
                            {
                                if (previous == null || h.Restarts == 0) h.BeginRestart();
                                h.After = null;
                            });
                            checkingRestart = true;
                            var scan = await installer!.RestartAsync(row.Host, options, pass, choice.PendingOnly,
                                installation.AlwaysRestart, choice.Cycle, history, message => Report(message), token, previous, before =>
                                {
                                    // A failed journal write is never permission to proceed.
                                    checkingRestart = false;
                                    journal?.Change(name, h => h with { Phase = PlanPhase.Restarting, Before = before,
                                        Pass = pass with { Updates = [] }, Role = row.Host.ReportedRole ?? h.Role });
                                    checkingRestart = true;
                                });
                            checkingRestart = row.Host.Local ? !scan.RestartScheduled :
                                !scan.RestartVerified || scan.RestartScheduled || scan.RebootRequired;
                            previous = null;
                            return scan;
                        }
                        bool reconnect = state?.Phase == PlanPhase.Installing;
                        async Task<ScanResult> Dispatch(PatchId[] ids)
                        {
                            if (!reconnect && pool.Paused)
                            {
                                Report("Paused before installation. F8 resumes.");
                                await pool.WaitForResume(token);
                            }
                            // Only the interrupted operation can reuse its receipt.
                            bool resume = reconnect;
                            reconnect = false;
                            return await Install(ids, resume);
                        }
                        void Advance(InstallChoice next)
                        {
                            workPercent = null;
                            choice = next;
                            run?.Progress?.Scanned(row.Host, next.Patches);
                            recorder?.Change(row.Host, h => h.Select(next.Patches));
                            lock (gate) installation.Advance(i, choice);
                            Report($"Installing {choice.Patches.Length} new offer(s)", result: choice.Row.Result);
                        }
                        if (!restarting)
                            Report(reconnect ? "Reconnecting to previous installation" :
                                $"Starting installation of {choice.Patches.Length} update(s)", choice.Row.Version);
                        var outcome = await InstallFlow.Run(choice, installed, installation.AlwaysRestart, previous != null,
                            Dispatch, Restart, Advance, message => Report(message), token, history);
                        result = outcome.Result;
                        completed = history.Snapshot();
                        limitReached = outcome.LimitReached;
                        if (outcome.Queued)
                        {
                            Report(result.Remaining == null ? "Installed. Restart queued" :
                                $"Intermediate restart queued. {result.Remaining.Length} selected update(s) left", result: result, waiting: true);
                            return;
                        }
                        bool failedStep = installation.Sequence != null && (result.Error != null || result.Warning != null);
                        if (!failedStep) run?.Progress?.Finish(row.Host, result);
                        journal?.Change(name, h => failedStep && run?.Progress?.RemoveCompleted == true ?
                            PlanProgress.AfterFailure(h, result) : h with
                            { Phase = failedStep ? PlanPhase.Failed : PlanPhase.Finished, Pass = null, Before = null });
                    }
                    else result = await options.Module.ScanAsync(row.Host, options,
                        (state, version) => Report(state, version), token, sshTrust == null ? null : sshTrust.ConfirmAsync);
                    if (row.Host.Ssh != null && result == null)
                    {
                        Report("SSH key declined. Host skipped.", done: true, readyFor: Readiness.Skipped);
                        return;
                    }
                    if (result == null) { Report("Inspection complete", done: true); return; }
                    if (action == TreeAction.Scan) result = holds.Apply(row.Host, result);
                    if (result.Error != null)
                    {
                        var prefix = result.Installed
                            ? $"Installed. {(result.RebootRequired ? "Reboot required. " : "")}Rescan failed. " : "";
                        Report(prefix + result.Error, result: result, done: true, failed: true);
                        return;
                    }
                    var summary = result.RestartScheduled && row.Cycle != null
                        ? "Restart scheduled. Sign back in within 24h to continue automatic rescans."
                        : ScanSummary(result);
                    var warning = result.Warning ?? (result.ReofferedCount > 0 ? InstallHistory.HoldWarning(result.ReofferedCount) : null);
                    if (action == TreeAction.Install && warning == null) await CompleteInstall(summary, result);
                    else Report(warning is null ? summary : $"{summary} | {warning}",
                        result: result, done: true, failed: warning != null, readyFor: Readiness.Scan);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    string error = row.Host.Local ? Protocol.Error(ex) : ex.Message;
                    if (checkingRestart)
                    {
                        var decision = pool.Failures.Record();
                        Report($"{decision.Message} {error} Verify this host before retrying.", done: true, failed: true,
                            continueQueue: decision.Continue);
                    }
                    else if (installed != null)
                        Report($"Restart sequence stopped. {error} Rescan before retrying.", done: true, failed: true);
                    else Report(action == TreeAction.Install ? $"{error} Verify before retrying." :
                        action == TreeAction.Uninstall ? $"Uninstall failed. {error}" : $"Skipped: {error}",
                        done: true, failed: true);
                }
            }

            async Task RunBatch()
            {
                // A saved pass is local evidence of an already finished install.
                // Recreate its restart wait without taking a worker or dispatching an install.
                bool HasPass(int i) => installation?.RestoredWaiting == true &&
                    (installation.PendingOnly || journal!.Get(rows[i].Host.Name).Phase == PlanPhase.Queued);
                async Task<bool> RestartStep(int i)
                {
                    lock (gate)
                    {
                        if (journal != null && rows.Any(r => r.BlocksRestarts(journal))) return false;
                        if (rows[i].Done) return true;
                    }
                    await Work(i, ct, restarting: true);
                    // Pending offers at the cap do not imply a failed reboot or health check.
                    return !rows[i].Failed || rows[i].ContinueQueue || rows[i].LimitReached || rows[i].OnlyReoffers;
                }
                void Defer(int i)
                {
                    if (rows[i].Done || rows[i].Result is not { } pass) return;
                    string reason = journal != null ? "Restart deferred. Verify interrupted plan (J)." :
                        "Restart deferred after earlier restart failure.";
                    rows[i] = rows[i] with { State = reason, Done = true, Failed = true, Waiting = false,
                        Result = pass with { Warning = reason, RestartTicket = null } };
                    recorder?.Finish(rows[i], skipped: true);
                    if (!writeLog(rows[i], installation!.Choices[i])) logFailed = true;
                }
                if (installation?.Sequence != null)
                {
                    int visited = await RunOrdered(rows.Length, async (i, reboot) =>
                    {
                        lock (gate) if (rows[i].Removed) return rows[i];
                        if (reboot)
                        {
                            if (!await pool.Restart(() => RestartStep(i), ct, batch.Tickets[i])) lock (gate) Defer(i);
                        }
                        else if (HasPass(i)) await Work(i, ct);
                        else await pool.Run(() => Work(i, ct), ct, batch.Tickets[i]);
                        return rows[i];
                    }, ct);
                    lock (gate)
                    {
                        for (int i = visited; i < rows.Length; i++)
                        {
                            if (rows[i].Removed) continue;
                            rows[i] = rows[i] with { State = "Not started. Earlier plan step failed.", Done = true, Failed = true };
                            recorder?.Finish(rows[i], skipped: true);
                            if (!writeLog(rows[i], installation.Choices[i])) logFailed = true;
                        }
                    }
                    return;
                }
                int local = Array.FindIndex(rows, r => r.Host.Local);
                // A previous controller may have lost contact during a reboot. Verify
                // that host before authorizing any new restart, regardless of its index.
                int[]? recovery = installation?.Recovering != true ? null : Enumerable.Range(0, rows.Length)
                    .OrderByDescending(i => journal!.Get(rows[i].Host.Name).Phase == PlanPhase.Restarting)
                    .ToArray();
                bool editable = installation is { Recovering: false, PendingOnly: false };
                await RunPhases(rows.Length, pool, (i, token) => Work(i, token),
                    installation?.Restart == true || editable ? RestartStep : null, ct, local,
                    installation is { OrderedRestarts: true } or { PendingOnly: true }, recovery, batch.Tickets,
                    i => { lock (gate) return !rows[i].Done; }, HasPass);
                if (installation?.Restart == true)
                    lock (gate)
                        for (int i = 0; i < rows.Length; i++) Defer(i);
            }
        }
        // Only --run-plan explicitly authorizes unattended installation. Neither
        // redirected I/O nor a startup scan can enter this branch.
        if (options.RunPlan != null)
        {
            if (installer == null) throw new InvalidOperationException("Installation unavailable.");
            var path = libraryPath ?? PlanLibrary.DefaultPath;
            using var lease = PlanStore.Lock(path + ".scheduled");
            var named = PlanLibrary.Read(path).Find(options.RunPlan)
                ?? throw new InvalidOperationException("Saved plan not found. Check the scheduled task's Windows account.");
            installation = InstallPlan.Ordered(named, options.Targets.ToArray(), options.Route, options.PlanRestart)
                .WithPolicies(options);
            rows = installation.Choices.Select(choice => Row.Queued(choice.Row.Host)).ToArray();
            if (options.StateFile != null)
            {
                if (PlanStore.Read(options.StateFile) != null)
                    throw new InvalidOperationException("Unfinished plan exists. Review it in F9 Plans before scheduling another run.");
            }
            var scheduled = Launch(TreeAction.Install, rows, installation, PlanLibrary.Begin(path, installation, options));
            await scheduled.Worker;
            await options.Renewals.Flush(options, ct, Console.WriteLine);
            var reportError = scheduled.ReportError;
            var completedReport = scheduled.CompletedReport;
            ct.ThrowIfCancellationRequested();
            if (reportError != null) Console.Error.WriteLine("History write failed. " + Clean(reportError));
            if (completedReport == null) return 3;
            Console.WriteLine(completedReport.Summary);
            if (options.AutoReport)
            {
                try
                {
                    await options.Mail.Send(completedReport, options.Mail.Html, ct);
                    Console.WriteLine("Report accepted by SMTP server.");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Console.Error.WriteLine("Email failed. " + Clean(ex.GetBaseException().Message));
                    return 3;
                }
            }
            if (reportError != null || logFailed) return 3;
            return completedReport.Outcome == "Success" ? 0 : 1;
        }
        // AD inventory may already be loaded. Host operations wait for a start action.
        if (action != TreeAction.Idle) Launch(action, rows);
        if (plain && active.Count == 0)
        {
            Console.WriteLine($"Review only | {rows.Length} hosts | No scan started");
            Console.WriteLine($"Config  {Source(options)}");
            Console.WriteLine(Settings(options));
            Console.WriteLine($"Source {options.Route.Source}  Proxy {options.Route.Proxy ?? "system"}");
            foreach (var row in rows) Console.WriteLine(TargetLine(row.Host));
            Console.WriteLine("Use --scan to start.");
            return 0;
        }
        if (!plain)
        {
            var review = new ReviewSelection(options.Targets);
            PlanQueue staged = new(InstallPlan.EmptyDraft(), null);
            QueueSubmission? stagedConfirmation = null;
            bool queueOpen = false;
            string? queueMessage = null;
            picker ??= new(libraryPath ?? PlanLibrary.DefaultPath);
            UpdateReview? updates = null;
            void PairingChanged(Target host, Assessment outcome)
            {
                review.Update(host, outcome);
                if (updates?.Host.Name.Equals(host.Name, StringComparison.OrdinalIgnoreCase) == true) updates = null;
            }
            int selected = 0, scroll = 0;
            var tree = new ListViewport();
            bool detail = false;
            string? notice = logFailed ? "Unable to write the update log." : null;
            Target[]? pendingAgents = null;
            string? agentPrompt = null;
            Dictionary<string, RdaRemoval>? pendingRemovals = null;
            bool recoveryPrompt = saved != null || recoveryError != null || pendingQueue != null, discard = false;
            var discovery = options.Module as IInventoryDiscovery;
            void Finished(Batch batch)
            {
                var snapshot = batch.Rows;
                var action = batch.Action;
                var installation = batch.Installation;
                var completedReport = batch.CompletedReport;
                var reportError = batch.ReportError;
                if (action == TreeAction.Assess && snapshot.Any(r => r.Check != null))
                {
                    int dc = snapshot.Count(r => r.Check != null);
                    int ok = snapshot.Count(r => r.Check?.Ready == true);
                    int unavailable = snapshot.Count(r => r.Check is { Health: null });
                    notice = $"DC health: {ok}/{dc} OK, {dc - ok - unavailable} failed, {unavailable} unverified. F3 for details.";
                }
                else if (action == TreeAction.Deploy)
                {
                    int ready = snapshot.Count(r => r.ReadyFor == Readiness.Scan && !r.Failed);
                    notice = $"Deployment finished. {ready}/{snapshot.Length} ready to scan. F3 for details.";
                }
                else if (action == TreeAction.Uninstall)
                {
                    int removed = snapshot.Count(r => r.ReadyFor == Readiness.Deploy && !r.Failed);
                    notice = $"RDA uninstall finished. {removed}/{snapshot.Length} removed. F3 for details.";
                }
                else if (action == TreeAction.Scan)
                {
                    int count = snapshot.Where(r => r.Result?.Error == null).Sum(r => r.Result?.Updates.Length ?? 0);
                    int heldCount = snapshot.Sum(r => r.Result?.ReofferedCount ?? 0);
                    int manual = snapshot.Sum(r => r.Result?.Updates.Count(p => p.ManualReason(options.Route) != null) ?? 0);
                    int failed = snapshot.Count(r => r.Failed);
                    notice = (failed == snapshot.Length ? "Scan failed." : $"{count} updates found.") +
                        (failed > 0 ? $" {failed} issue(s). F3 for details." : "") + (manual > 0 ? $" {manual} MANUAL." : "") +
                        (heldCount > 0 ? $" {heldCount} held. Enter to review." : "");
                }
                else if (action == TreeAction.Install)
                {
                    int limited = snapshot.Count(r => r.LimitReached);
                    int skipped = snapshot.Count(r => r.Removed);
                    int manual = completedReport?.Hosts.Sum(h => h.Packages.Count(p =>
                        p.Outcome.StartsWith("Skipped (MANUAL)", StringComparison.Ordinal))) ?? 0;
                    int interactive = completedReport?.Hosts.Sum(h => h.Packages.Count(p =>
                        p.Outcome.StartsWith("Skipped (INTERACTIVE)", StringComparison.Ordinal))) ?? 0;
                    int repeats = snapshot.Sum(r => r.Result?.ReofferedCount ?? 0);
                    int unprotected = completedReport?.Hosts.Count(h => h.RestorePoint is { Created: false }) ?? 0;
                    int cleanupWarnings = snapshot.Count(r => r.CleanupWarning);
                    notice = cleanupWarnings > 0 ? $"RDA removal failed on {cleanupWarnings} host(s). F9 History for results." :
                        repeats > 0 ? $"Reoffered after install: {repeats}. Automatic retry skipped. Enter to review." :
                        unprotected > 0 ? $"Restore point unavailable on {unprotected} host(s). F9 History for results." :
                        limited > 0 ? $"Pass limit reached on {limited} {(limited == 1 ? "host" : "hosts")}. Review pending updates and rescan." :
                        interactive > 0 ? $"{completedReport!.Summary}. {interactive} INTERACTIVE skipped. F9 History for results." :
                        manual > 0 ? $"{completedReport!.Summary}. {manual} MANUAL skipped. F9 History for results." :
                        skipped > 0 ? $"Finished. {skipped} removed from queue, {snapshot.Count(r => r.Failed)} failed. F9 History for results." :
                        snapshot.Length == 1 ? snapshot[0].State :
                        $"{(installation!.PendingOnly ? "Reboot" : "Install")} complete. {snapshot.Count(r => !r.Failed)}/{snapshot.Length} succeeded. F3 for details.";
                    if (!active.Any(b => b.Installation != null)) CheckRecovery();
                    if (pendingQueue != null && active.Count == 0) recoveryPrompt = true;
                    if (saved != null) notice = "Interrupted plan saved. F9 Plans   F3 Host details";
                }
                if (logFailed) { notice = "Cannot write update log. Check LocalAppData permissions."; logFailed = false; }
                if (reportError != null) notice = "History write failed. " + Clean(reportError);
            }

            string? Admission() => pendingQueue != null ? "Press F7 to review the saved queue first." : active.Any(b => b.RebootsController)
                ? "Controller restart planned. Wait for this run to finish." : null;

            void Submit(TreeAction kind, Target[] targets, Dictionary<string, RdaRemoval>? removals = null)
            {
                if (Admission() is { } error) { notice = error; return; }
                var eligible = WorkPool.IdleTargets(targets, active.SelectMany(b => b.Published));
                if (eligible.Length == 0) { notice = "Selected hosts are already busy or queued."; return; }
                try { Launch(kind, eligible.Select(Row.Queued).ToArray(), removals: removals); }
                catch (Exception ex) { notice = "Cannot save queue. " + Clean(ex.Message); return; }
                notice = targets.Length > eligible.Length ? $"Skipped {targets.Length - eligible.Length} busy or queued host(s)." : null;
            }

            void SaveHold()
            {
                try { Persist(q => q with { Hold = staged.CaptureHold() }); }
                catch (Exception e) { throw new IOException("HOLD changes not saved. " + Clean(e.Message), e); }
            }
            void SaveOrder()
            {
                lock (gate)
                {
                    var entries = active.SelectMany(b => b.Rows.Select((r, i) => (Row: r, Ticket: b.Tickets[i])))
                        .Where(e => !e.Row.Done).ToArray();
                    var restarts = pool.RestartOrder();
                    Persist(q => q with {
                        Order = entries.OrderBy(e => e.Ticket.Position).Select(e => e.Row.Host.Name).ToArray(),
                        Reboots = entries.Where(e => restarts.ContainsKey(e.Ticket)).OrderBy(e => restarts[e.Ticket])
                            .Select(e => e.Row.Host.Name).ToArray()
                    });
                }
            }

            void RestoreQueue(RecoveryState state)
            {
                var data = state.Queue!;
                data.Verify(options);
                var draft = PlanQueue.RestoreHold(data.Hold, options);
                var tasks = data.Tasks.Select(t => (t.Action, Host: t.Resolve(options))).ToArray();
                var plans = state.Plans.Select(p => p.Review(options).RestoreWaiting()).ToArray();
                if (plans.Length > 0 && installer == null) throw new InvalidDataException("Installation unavailable.");
                var targets = plans.SelectMany(p => p.Choices.Select(c => c.Row.Host)).Concat(tasks.Select(t => t.Host)).ToArray();
                if (WorkPool.IdleTargets(targets, []).Length != targets.Length ||
                    plans.Length + tasks.Length > 1 && plans.Any(p => p.Choices.Any(c => c.Restart && c.Row.Host.Local)))
                    throw new InvalidDataException("Conflicting saved jobs or controller restart.");
                var runs = new List<PlanRun>();
                try
                {
                    foreach (var plan in plans)
                        runs.Add(PlanLibrary.Begin(picker.Path, plan, options, runs.FirstOrDefault()?.Journal));
                    // Claim this generation only after every target and run has passed review.
                    var claim = QueueChange.Create(data, data);
                    PlanStore.EditQueue(options.StateFile!, claim, runs.FirstOrDefault()?.Journal);
                    queue = claim.Next;
                }
                catch { foreach (var run in runs) run.Dispose(); throw; }
                pendingQueue = null;
                staged = draft;
                var missing = targets.Where(t => !options.Targets.Any(existing =>
                    existing.Name.Equals(t.Name, StringComparison.OrdinalIgnoreCase))).ToArray();
                if (missing.Length > 0)
                {
                    options.Targets.AddRange(missing);
                    review = new ReviewSelection(options.Targets, review);
                    selected = 0;
                }
                pool.SetPaused(true);
                for (int i = 0; i < plans.Length; i++)
                    Launch(TreeAction.Install, plans[i].Choices.Select(c => Row.Queued(c.Row.Host)).ToArray(), plans[i], runs[i], true);
                foreach (var task in tasks) Launch(task.Action, [Row.Queued(task.Host)], restoring: true);
                var rebootOrder = data.Reboots.Concat(state.Plans.SelectMany(p => p.Hosts)
                    .Where(h => h.Phase == PlanPhase.Queued).OrderBy(h => h.QueuedAt).Select(h => h.Name)).Distinct().ToArray();
                pool.RestoreOrder(active.SelectMany(b => b.Rows.Select((r, i) => (b.Tickets[i], r.Host.Name))), data.Order, rebootOrder);
                queueMessage = "Restored paused. F8 dispatches JOB only. HOLD stays parked.";
                queueOpen = true;
            }

            void StartInstall(InstallPlan request, Row[] snapshot, QueueSubmission? submission)
            {
                if (Admission() is { } error) throw new InvalidOperationException(error);
                var installs = active.Where(b => b.Installation != null).ToArray();
                if (active.Count != 0 && request.Choices.Any(c => c.Restart && c.Row.Host.Local))
                    throw new InvalidOperationException("Finish other work before restarting this controller.");
                if ((request.Saved != null && active.Count > 0) || installs.Any(b => b.Installation?.Recovering == true))
                    throw new InvalidOperationException("Reconcile interrupted work separately from new installations.");
                if (WorkPool.IdleTargets(request.Choices.Select(c => c.Row.Host), snapshot).Length != request.Choices.Count)
                    throw new InvalidOperationException("A selected host is busy or queued. Select idle hosts.");
                lock (gate)
                {
                    var edit = request.Saved != null ? null : Change(q =>
                        q.Add(request.Choices.Select(c => c.Row.Host.Name)) with {
                            Hold = staged.CaptureHold(submission?.Positions, remainders: submission?.Remainders)
                        });
                    var run = PlanLibrary.Begin(picker.Path, request, options, installs.FirstOrDefault()?.Run?.Journal, edit);
                    if (edit != null) queue = edit.Next;
                    else if (options.StateFile == null && submission != null)
                        queue = queue with { Hold = staged.CaptureHold(submission.Positions, remainders: submission.Remainders) };
                    Launch(TreeAction.Install, request.Choices.Select(choice => Row.Queued(choice.Row.Host)).ToArray(),
                        request, run);
                }
                if (submission != null)
                {
                    staged.Submitted(submission);
                    if (staged.HostCount == 0) staged = new(InstallPlan.EmptyDraft(), null);
                }
            }

            PlanQueue LiveQueue(out Action<int, Row> toggleRestart, out Action<int, Row, WaitingEdit> editJob)
            {
                var entries = active.SelectMany(b => Enumerable.Range(0, b.Rows.Length).Select(i => (batch: b, index: i))).ToArray();
                var jobs = entries.Select(e => new LiveJob(TaskLabel(e.batch.Action, e.batch.Installation, e.index),
                    e.batch.Installation, e.index, e.batch.Tickets[e.index])).ToArray();
                Row[] Live()
                {
                    lock (gate) return entries.Select(e => e.batch.Rows[e.index]).ToArray();
                }
                bool SwapSerial(int left, int right)
                {
                    lock (gate)
                    {
                        var (batch, a) = entries[left];
                        var (other, b) = entries[right];
                        if (other != batch || batch.Installation is not { Recovering: false, Sequence: not null } sequence ||
                            batch.Rows[a] is not { CanRemove: true, Result: null, Host.Local: false } first ||
                            batch.Rows[b] is not { CanRemove: true, Result: null, Host.Local: false } second)
                            return false;
                        batch.Run?.Journal?.SwapWaiting(first.Host.Name, second.Host.Name);
                        var old = sequence.Choices[a];
                        sequence.Advance(a, sequence.Choices[b]);
                        sequence.Advance(b, old);
                        (batch.Rows[a], batch.Rows[b]) = (second, first);
                        return true;
                    }
                }
                toggleRestart = (index, expected) =>
                {
                    lock (gate)
                    {
                        var (batch, i) = entries[index];
                        if (batch.Worker.IsCompleted || !ReferenceEquals(expected, batch.Rows[i]) ||
                            !expected.CanRemove || expected.Result != null ||
                            batch.Installation is not { Recovering: false, PendingOnly: false } plan)
                            throw new InvalidOperationException("This host has already started or is in recovery.");
                        bool enable = !plan.Choices[i].Restart;
                        if (enable && expected.Host.Local && active.Count > 1)
                            throw new InvalidOperationException("Wait for other runs before enabling a controller reboot.");
                        batch.Run?.Journal?.SetRestart(expected.Host.Name, enable, options.AlwaysRestart);
                        plan.SetRestart(i, enable, options.AlwaysRestart);
                        batch.Rows[i] = expected with { State = enable ? "Install + reboot queued" : "Install queued" };
                        if (!writeLog(batch.Rows[i], plan.Choices[i])) logFailed = true;
                    }
                };
                void EditWaiting(int index, Row expected, WaitingEdit? change)
                {
                    lock (gate)
                    {
                        var (batch, i) = entries[index];
                        if (batch.Worker.IsCompleted) throw new InvalidOperationException("Run already finished.");
                        if (!ReferenceEquals(batch.Rows[i], expected) || !expected.CanRemove)
                            throw new InvalidOperationException("The step changed or started. Nothing removed.");
                        var remaining = change?.RemainingJob;
                        var source = change?.FromHold;
                        QueueState UpdateQueue(QueueState q) => (remaining == null ? q.Remove(expected.Host.Name) : q) with {
                            Hold = staged.CaptureHold(source?.Positions, change?.ToHold, source?.Remainders)
                        };
                        var edit = batch.Installation?.Recovering == true ? null : Change(UpdateQueue);
                        if (remaining != null)
                        {
                            if (expected.Result != null || batch.Installation is not { Recovering: false, PendingOnly: false } plan ||
                                !plan.Choices[i].Route.Exact)
                                throw new InvalidOperationException("Only waiting exact updates can be edited.");
                            batch.Run?.Journal?.SetWaitingPatches(expected.Host.Name, remaining.Patches, edit);
                            if (edit != null && batch.Run?.Journal == null)
                                PlanStore.EditQueue(options.StateFile!, edit, writer);
                            if (edit != null) queue = edit.Next;
                            else if (options.StateFile == null) queue = UpdateQueue(queue);
                            plan.Advance(i, remaining);
                            batch.Recorder?.Change(expected.Host, h =>
                            {
                                h.Packages.RemoveAll(p => p.Outcome == "Selected");
                                h.Select(remaining.Patches);
                            });
                            batch.Rows[i] = expected with { State = $"Updates queued: {remaining.Patches.Length}" };
                            if (!writeLog(batch.Rows[i], remaining)) logFailed = true;
                            return;
                        }
                        if (edit != null && batch.Run?.Journal == null)
                            PlanStore.EditQueue(options.StateFile!, edit, writer);
                        var removed = batch.Rows[i] = batch.Rows[i].RemoveWaiting(expected, batch.Run?.Journal, edit);
                        if (edit != null) queue = edit.Next;
                        else if (options.StateFile == null) queue = UpdateQueue(queue);
                        batch.Recorder?.Change(removed.Host, h => h.RemoveFromQueue(expected.Result != null));
                        if (batch.Installation?.Recovering != true)
                            pool.Withdraw(batch.Tickets[i], expected.Result != null);
                        if (!writeLog(removed, jobs[index].Choice)) logFailed = true;
                    }
                }
                editJob = EditWaiting;
                return new(null, null, Live, (i, row) => EditWaiting(i, row, null),
                    liveRuns: active.Count, jobs: jobs, pool: pool, swapSerial: SwapSerial);
            }

            Console.CursorVisible = false;
            try
            {
                Console.Clear();
                while (!ct.IsCancellationRequested)
                {
                    // Publish each change once. A completed host may be reused while
                    // another host in its previous batch is still running.
                    var ended = active.Where(b => b.Worker.IsCompleted).ToArray();
                    lock (gate)
                    {
                        foreach (var b in active)
                            for (int i = 0; i < b.Rows.Length; i++)
                                if (!ReferenceEquals(b.Published[i], b.Rows[i]))
                                {
                                    review.Update(b.Rows[i]);
                                    b.Published[i] = b.Rows[i];
                                }
                    }
                    foreach (var b in ended)
                    {
                        await b.Worker;
                        active.Remove(b);
                        Finished(b);
                    }
                    if (ended.Length != 0 && active.Count == 0)
                        await options.Renewals.Flush(options, ct, message =>
                        {
                            notice = Clean(message);
                            if (message.StartsWith(ControllerRotation.BackupWarning, StringComparison.Ordinal))
                                Prompt.Band(1, notice, true);
                        });
                    action = active.Count switch { 0 => TreeAction.Idle, 1 => active[0].Action, _ => TreeAction.Mixed };
                    installation = active.Count == 1 ? active[0].Installation : null;
                    var snapshot = active.SelectMany(b => b.Published)
                        .Where(row => ReferenceEquals(review.Status(row.Host), row)).ToArray();
                    var status = QueueStatus.Read(snapshot, staged.HostCount, options.Parallel, pool, pendingQueue);
                    if (updates == null)
                    {
                        var prior = review.Entries.ElementAtOrDefault(selected)?.Key;
                        selected = review.Refresh(selected);
                        if (prior != review.Entries.ElementAtOrDefault(selected)?.Key) { detail = false; scroll = 0; }
                    }
                    bool canInstall = installer != null;
                    if (queueOpen && confirmation == null)
                    {
                        // Refresh the worker snapshot after leaving the editor before admitting a Tab transfer.
                        if (stagedConfirmation is { Immediate: true } move)
                        {
                            stagedConfirmation = null;
                            try
                            {
                                if (!canInstall || saved != null || recoveryError != null)
                                    throw new InvalidOperationException("Review unfinished work under F9 Plans.");
                                StartInstall(move.Plan.WithPolicies(options), snapshot, move);
                                updates = null;
                                queueMessage = move.Plan.Choices.Count == 1 ? "Moved to JOB. " + move.Plan.Choices[0].Row.Host.Label :
                                    $"Moved to JOB. {move.Plan.Choices.Count} hosts, {move.Plan.Choices.Sum(c => c.Patches.Length)} updates.";
                            }
                            catch (Exception ex) { queueMessage = "Cannot move to JOB. " + Clean(ex.Message); }
                            continue;
                        }
                        var editor = LiveQueue(out var toggleRestart, out var editJob);
                        stagedConfirmation = await editor.EditAsync(staged, options, review, picker, gate, toggleRestart,
                            SaveHold, SaveOrder, editJob, canInstall && saved == null && recoveryError == null &&
                            Admission() == null && !active.Any(b => b.Installation?.Recovering == true), ct, queueMessage, sshTrust);
                        queueMessage = null;
                        if (stagedConfirmation?.Immediate == true) continue;
                        if (stagedConfirmation == null) queueOpen = false;
                        else if (!canInstall || saved != null || recoveryError != null)
                        {
                            stagedConfirmation = null;
                            queueMessage = "Installation unavailable. Review unfinished work under F9 Plans.";
                        }
                        else confirmation = stagedConfirmation.Plan.WithPolicies(options);
                        continue;
                    }
                    bool canPrompt = confirmation == null && pendingAgents == null && !recoveryPrompt && updates?.PendingRelease == null;
                    var fingerprint = canPrompt ? sshTrust?.Current : null;
                    bool showKeys = canPrompt && fingerprint == null;
                    bool shifted = showKeys && CommandBar.ShiftDown;
                    var bar = CommandBar.ForDashboard(review, selected, updates, status, action == TreeAction.Idle, canInstall,
                        Admission() == null && saved == null && recoveryError == null, snapshot, staged);
                    void Background()
                    {
                        if (confirmation != null) confirmation.Draw(options);
                        else if (updates != null) updates.Draw(options.Route, status);
                        else Draw(snapshot, selected, tree, detail, scroll, options, review, action, notice, status,
                            confirming: pendingAgents != null, installation: installation);
                        if (showKeys) bar.Draw(shifted);
                    }
                    var size = (Console.WindowWidth, Console.WindowHeight);
                    Background();
                    bool visible = fingerprint?.Draw() ?? true;
                    if (updates?.PendingRelease is { } held)
                        visible = Prompt.Box("RELEASE UPDATE HOLD?",
                            $"{updates.HostLabel}\n{held.Kb}  {held.Title}\n{held.Identity?.Id:D} rev {held.Identity?.Revision}\nAllow retry. No installation starts now.",
                            "[Y] Release hold    [Esc] Cancel", true);
                    if (pendingAgents != null)
                        visible = Prompt.Box(pendingRemovals == null ? "CONFIRM RDA DEPLOYMENT" : "UNINSTALL RDA?", agentPrompt + "\n" +
                            string.Join(", ", pendingAgents.Take(4).Select(t => t.Label)) +
                            (pendingAgents.Length > 4 ? $" and {pendingAgents.Length - 4} more" : ""),
                            pendingRemovals == null ? "[Y] Deploy    [Esc] Cancel" : "[Y] Uninstall    [Esc] Cancel", pendingRemovals != null);
                    if (recoveryPrompt && pendingQueue is { Queue: { } data } storedQueue)
                    {
                        int jobs = storedQueue.Plans.Sum(p => p.Hosts.Count(h => h.Phase != PlanPhase.Finished)) + data.Tasks.Length;
                        int reboot = storedQueue.Plans.Sum(p => p.Hosts.Count(h => h.Phase != PlanPhase.Finished && (h.Restart ?? p.Restart)));
                        int deploy = data.Tasks.Count(t => t.Action == TreeAction.Deploy);
                        int uninstall = data.Tasks.Count(t => t.Action == TreeAction.Uninstall);
                        string summary = $"JOB {jobs}   HOLD {data.Hold?.Hosts.Length ?? 0}   JOB reboots allowed {reboot}   Deploy {deploy}\n" +
                            (uninstall > 0 ? $"Includes {uninstall} RDA uninstall(s). Review before resuming.\n" : "") +
                            (discard ? "Remove all waiting JOB and HOLD entries? Named plans stay saved." :
                                "Restore paused for review. F8 starts waiting jobs.") +
                            (recoveryError == null ? "" : "\n" + recoveryError);
                        visible = Prompt.Box(discard ? "DISCARD QUEUE?" : "RESTORE QUEUE?", summary,
                            discard ? "[Y] Discard queue   [Esc] Keep" : "[R] Restore paused   [X] Discard   [Esc] Later", discard || uninstall > 0);
                    }
                    else if (recoveryPrompt)
                    {
                        var summary = saved == null ? recoveryError ?? "No unfinished plan." :
                            $"{(saved.PendingOnly ? "Reboot only" : saved.Restart ? InstallPlan.RestartLabel(saved.AlwaysRestart) : "Install")}   {saved.Created.LocalDateTime:g}\n" +
                            $"{saved.Hosts.Count(h => h.Phase != PlanPhase.Finished)} unfinished of {saved.Hosts.Length} hosts" +
                            (recoveryCount > 1 ? $"\nFirst of {recoveryCount} runs. Others remain saved." : "") +
                            "\n" + string.Join(", ", saved.Hosts.Where(h => h.Phase != PlanPhase.Finished).Take(4).Select(h => h.Name));
                        visible = discard
                            ? Prompt.Box("DISCARD SAVED PLAN?", summary + "\nOnly this record is removed. Hosts may still be working.\n" +
                                options.StateFile, "[Y] Discard plan    [Esc] Keep", true)
                            : Prompt.Box(saved == null ? "RECOVERY FILE" : "INTERRUPTED UPDATE PLAN",
                                summary + "\n" + options.StateFile + (saved != null && recoveryError != null ? "\n" + recoveryError : ""),
                                saved == null ? "[Esc] Back" : "[R] Review   [X] Discard   [Esc] Later");
                    }
                    // Idle dialogs must not repaint the dashboard under them.
                    // Only the clock changes while an unchanged tree is idle.
                    int second = DateTime.Now.Second;
                    while (!Console.KeyAvailable && size == (Console.WindowWidth, Console.WindowHeight))
                    {
                        await Task.Delay(60, ct);
                        if (canPrompt && fingerprint != sshTrust?.Current) break;
                        if (active.Count > 0)
                        {
                            lock (gate)
                                if (active.Any(b => b.Worker.IsCompleted || !b.Rows.AsSpan().SequenceEqual(b.Published)) ||
                                    status.Jobs > 0 && pool.Free != status.Limit - status.Workers) break;
                        }
                        if (showKeys && shifted != CommandBar.ShiftDown)
                        {
                            shifted = !shifted;
                            bar.Draw(shifted);
                        }
                        var now = DateTime.Now;
                        if (second != now.Second && updates == null && confirmation == null &&
                            !recoveryPrompt && pendingAgents == null)
                        {
                            second = now.Second;
                            int column = Header(action, installation, status).Length;
                            if (column + 8 < Console.WindowWidth)
                            {
                                Console.SetCursorPosition(column, 0);
                                Console.BackgroundColor = ConsoleColor.DarkBlue;
                                Console.ForegroundColor = ConsoleColor.Cyan;
                                Console.Write(now.ToString("HH:mm:ss"));
                                Console.ResetColor();
                            }
                        }
                    }
                    if (Console.KeyAvailable)
                    {
                        var inputKey = Console.ReadKey(true);
                        if (fingerprint is { } shown && inputKey.Key != ConsoleKey.F10)
                        {
                            sshTrust!.Handle(shown, inputKey, visible && size == (Console.WindowWidth, Console.WindowHeight));
                            continue;
                        }
                        if (updates?.PendingRelease != null)
                        {
                            if (inputKey.Key == ConsoleKey.Escape || visible && inputKey.Key == ConsoleKey.Y &&
                                (inputKey.Modifiers & (ConsoleModifiers.Alt | ConsoleModifiers.Control)) == 0)
                            {
                                var released = updates.ConfirmRelease(inputKey.Key == ConsoleKey.Y, holds, r => writeLog(r, null));
                                if (released != null)
                                {
                                    review.Update(released);
                                    notice = null;
                                }
                            }
                            continue;
                        }
                        PlanCommand planAction = PlanCommand.None;
                        bool commandsAllowed = !recoveryPrompt && confirmation == null && pendingAgents == null;
                        string? picked = null;
                        (HostFilter Kind, string? Pattern)? filter = null;
                        if (commandsAllowed && Options.SaveShortcut(inputKey))
                        {
                            notice = await options.ConfirmSaveAsync(ct);
                            updates?.Notify(notice);
                            continue;
                        }
                        if (commandsAllowed && inputKey.Key is ConsoleKey.F9 or ConsoleKey.F2)
                        {
                            if (!active.Any(b => b.Installation != null)) CheckRecovery();
                            var context = CommandContext.DashboardView(options, review, selected, updates, staged,
                                QueueStatus.Read(snapshot, staged.HostCount, options.Parallel, pool, pendingQueue),
                                snapshot, Admission(), active.Any(b => b.Installation?.Recovering == true), saved, recoveryError, picker.Path);
                            var menu = new CommanderMenu(options, updates == null ? MenuView.Tree : MenuView.Updates,
                                action == TreeAction.Idle, context);
                            bool ApplyState()
                            {
                                if (options.StateFile != statePath)
                                {
                                    try
                                    {
                                        if (staged.HostCount > 0 && statePath != null)
                                        {
                                            // Detach a saved draft when switching files. Do not copy
                                            // its outstanding work into a second recovery file.
                                            PlanStore.EditQueue(statePath, QueueChange.Create(queue,
                                                queue with { Hold = staged.CaptureHold() }));
                                            staged = new(InstallPlan.EmptyDraft(), null);
                                            notice = "HOLD kept in the previous recovery file.";
                                        }
                                        queue = QueueState.Empty(options.Port);
                                        if (staged.HostCount > 0)
                                        {
                                            if (!PlanStore.ReadState(options.StateFile!).Empty)
                                                throw new IOException("The selected recovery file already contains work.");
                                            SaveHold();
                                        }
                                        statePath = options.StateFile;
                                        CheckRecovery();
                                        recoveryPrompt = saved != null || recoveryError != null || pendingQueue != null;
                                        if (recoveryPrompt) return false;
                                    }
                                    catch (Exception ex)
                                    {
                                        options.SetStateFile(statePath ?? "off");
                                        notice = Clean(ex.Message);
                                        return false;
                                    }
                                }
                                return true;
                            }
                            async Task<bool> OpenChild(MenuItem item, Func<MenuOrigin> parent)
                            {
                                try
                                {
                                    if (item.Key == ConsoleKey.Divide)
                                    {
                                        filter = await review.PickFilter(Background, ct, parent);
                                        return filter != null;
                                    }
                                    if (item.Selection != SelectionCommand.None)
                                    {
                                        Background();
                                        var selections = new SelectionStore(SelectionStore.PathFor(picker.Path));
                                        notice = await selections.ShowAsync(item.Selection, review, Background, ct, parent, review.Entries.ElementAtOrDefault(selected));
                                        return notice != null;
                                    }
                                    if (item.Key == ConsoleKey.C && updates == null &&
                                        CustomHostEditor.CredentialNotice(review.Entries[selected]) == null)
                                    {
                                        picked = await CustomHostEditor.PickCredential(review.Entries[selected].Members[0], Background, ct, parent);
                                        return picked != null;
                                    }
                                    return true;
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    await ConsoleForm.Read(() => Prompt.Box("ACTION FAILED", Clean(ex.Message), "Any key to return", true), ct);
                                    return false;
                                }
                            }
                            var command = await menu.ShowAsync(Background, ct, inputKey.Key == ConsoleKey.F2, OpenChild, ApplyState);
                            if (menu.OpenApt is { } aptHost)
                            {
                                void ReportApt(string message)
                                {
                                    if (!writeLog(new Row(aptHost, Clean(message), aptHost.AgentLabel()), null)) logFailed = true;
                                }
                                if (await AptRecovery.Show(aptHost, options, ReportApt, ct))
                                {
                                    updates = null;
                                    review.Update(aptHost, new Assessment(Readiness.Scan, "APT recovery attempted. Rescan.", aptHost.AgentLabel()));
                                    Submit(TreeAction.Scan, [aptHost]);
                                }
                                continue;
                            }
                            if (menu.OpenLog is { } logHost)
                            {
                                await AgentLogView.Show(logHost, options.Port, ct);
                                continue;
                            }
                            if (menu.Selection != SelectionCommand.None || !ApplyState()) continue;
                            if (menu.Save)
                            {
                                notice = await options.ConfirmSaveAsync(ct);
                                updates?.Notify(notice);
                            }
                            if (menu.OpenCredentials) await CredentialManager.ShowAsync(ct, options);
                            if (menu.OpenController) await PairingManager.Show(options, PairingChanged, ct);
                            if (menu.OpenHistory)
                            {
                                await HistoryView.Show(archive, options.Mail, ct);
                                Console.Clear();
                            }
                            if (command == null) continue;
                            inputKey = command.Value;
                            planAction = menu.Plan;
                        }
                        if (commandsAllowed && inputKey.Key == ConsoleKey.F1)
                        {
                            await WorkflowHelp.ShowAsync(updates == null ? HelpPage.Hosts : HelpPage.Updates,
                                status, options.AlwaysRestart, ct);
                            continue;
                        }
                        if (SelectionKeys.Resolve(inputKey) is not { } key) continue;
                        if (commandsAllowed && updates == null && (key == ConsoleKey.Divide || inputKey.KeyChar == '/'))
                        {
                            filter ??= await review.PickFilter(Background, ct);
                            if (filter != null)
                            {
                                selected = review.Refresh(selected, filter.Value.Kind, filter.Value.Pattern);
                                detail = false;
                                scroll = 0;
                                notice = null;
                            }
                            continue;
                        }
                        if (planAction == PlanCommand.None && commandsAllowed)
                            planAction = key switch
                            {
                                ConsoleKey.F5 or ConsoleKey.F6 => QueueCommands.Destination(key == ConsoleKey.F6, updates != null),
                                _ => PlanQueue.Shortcut(inputKey)
                            };
                        bool shift = inputKey.Modifiers.HasFlag(ConsoleModifiers.Shift);
                        if (planAction != PlanCommand.None)
                        {
                            try
                            {
                                void Feedback(string message)
                                {
                                    if (updates != null) updates.Notify(message);
                                    else notice = message;
                                }
                                if (planAction == PlanCommand.Pause)
                                {
                                    if (pendingQueue != null) { recoveryPrompt = true; continue; }
                                    pool.SetPaused(!pool.Paused);
                                    Feedback(pool.Paused ? "Queue PAUSED. Active steps finish. F8 resumes." : "Queue resumed.");
                                    continue;
                                }
                                if (!active.Any(b => b.Installation != null)) CheckRecovery();
                                if (pendingQueue != null)
                                {
                                    recoveryPrompt = true;
                                    discard = planAction == PlanCommand.Discard;
                                    continue;
                                }
                                if (planAction.IsAddition())
                                {
                                    if (!canInstall) { Feedback("Installation unavailable."); continue; }
                                    if (!planAction.ToHold() && (saved != null || recoveryError != null))
                                    {
                                        if (active.Count > 0) Feedback("Review recovery when active work finishes.");
                                        else recoveryPrompt = true;
                                        continue;
                                    }
                                    var addition = InstallPlan.QueueSelection(review, updates, options.Route, planAction.Exact(), shift,
                                        review.Entries.ElementAtOrDefault(selected));
                                    if (addition == null || addition.Choices.Count == 0)
                                    {
                                        Feedback(addition?.Skipped.FirstOrDefault().Reason ?? "Select an available update first.");
                                        continue;
                                    }
                                    var hosts = addition.Choices.Select(c => c.Row.Host).ToArray();
                                    if (WorkPool.IdleTargets(hosts, snapshot).Length != hosts.Length)
                                    {
                                        Feedback("A selected host is busy or queued. Select idle hosts.");
                                        continue;
                                    }
                                    if (planAction.ToHold())
                                    {
                                        staged.Append(addition);
                                        SaveHold();
                                        Feedback($"HOLD | Hosts {staged.HostCount} | Exact updates {staged.PackageCount}" +
                                            (addition.Excluded > 0 ? $" | Skipped {addition.Excluded} hosts" : "") + " | F7 Queue" +
                                            (options.StateFile == null ? " | Recovery off" : ""));
                                    }
                                    else if (hosts.Any(staged.Contains))
                                        Feedback("Already in HOLD. Use F7 then Tab to promote the host.");
                                    else if (Admission() is { } blocked) Feedback(blocked);
                                    else confirmation = addition.AsJob().WithPolicies(options);
                                    continue;
                                }
                                if (planAction == PlanCommand.Clear)
                                {
                                    if (staged.HostCount == 0 || await picker.ConfirmReplace(true, ct))
                                    {
                                        Persist(q => q with { Hold = null });
                                        staged = new(InstallPlan.EmptyDraft(), null);
                                        Feedback("HOLD cleared. Saved plans unchanged.");
                                    }
                                    continue;
                                }
                                if (planAction is PlanCommand.Queue or PlanCommand.Load)
                                {
                                    if (planAction == PlanCommand.Load)
                                    {
                                        var named = await picker.LoadAsync(ct, staged.HostCount == 0 ? null :
                                            () => staged.SaveNamed(options, review, picker, SaveHold, ct));
                                        if (named == null) continue;
                                        if (staged.HostCount > 0 && !await picker.ConfirmReplace(false, ct)) continue;
                                        var loaded = new PlanQueue(named, options.Route, options.Targets);
                                        Persist(q => q with { Hold = loaded.CaptureHold() });
                                        staged = loaded;
                                    }
                                    queueOpen = true;
                                    continue;
                                }
                                if (planAction == PlanCommand.Recovery && saved != null)
                                {
                                    var recovery = new PlanQueue(null, saved, archive: archive);
                                    await recovery.ShowRecoveryAsync(options.StateFile!, ct);
                                    if (recovery.OrderSaved)
                                    {
                                        CheckRecovery();
                                        Feedback(recovery.HistoryFailed ? "Recovery saved. Cannot update History." :
                                            saved == null ? "Recovery cleared." : "Recovery saved. Use F9 Plans to resume.");
                                    }
                                }
                                else if (saved == null)
                                {
                                    recoveryError ??= "No unfinished plan.";
                                    recoveryPrompt = true;
                                }
                                else if (planAction == PlanCommand.Resume) confirmation = saved.Review(options);
                                else recoveryPrompt = discard = true;
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                if (planAction.IsAddition() || planAction is PlanCommand.Clear or PlanCommand.Load or PlanCommand.Queue)
                                {
                                    updates = null;
                                    notice = Clean(ex.Message);
                                    continue;
                                }
                                recoveryError = Clean(ex.Message);
                                recoveryPrompt = true;
                            }
                            continue;
                        }
                        if (key == ConsoleKey.F10)
                        {
                            if (!await options.ConfirmExitAsync(ct)) continue;
                            if (active.Any(b => !b.Worker.IsCompleted)) stop.Cancel();
                            break;
                        }
                        if (recoveryPrompt)
                        {
                            if (key == ConsoleKey.Escape)
                            {
                                if (discard) discard = false;
                                else { recoveryPrompt = false; notice = pendingQueue != null ? "Queue kept. Press F7 to restore." :
                                    saved == null ? null : "Recovery deferred. Review it under F9 Plans."; }
                            }
                            else if (visible && pendingQueue != null)
                            {
                                try
                                {
                                    if (discard && key == ConsoleKey.Y)
                                    {
                                        PlanStore.DiscardQueue(options.StateFile!, pendingQueue);
                                        queue = QueueState.Empty(options.Port);
                                        pendingQueue = null;
                                        recoveryPrompt = discard = false;
                                        notice = "Saved queue discarded.";
                                    }
                                    else if (key == ConsoleKey.X) discard = true;
                                    else if (!discard && key == ConsoleKey.R)
                                    {
                                        RestoreQueue(pendingQueue);
                                        recoveryPrompt = false;
                                        recoveryError = null;
                                    }
                                }
                                catch (Exception ex) { discard = false; recoveryError = Clean(ex.Message); }
                            }
                            else if (visible && saved != null)
                            {
                                try
                                {
                                    if (discard && key == ConsoleKey.Y)
                                    {
                                        PlanStore.Discard(options.StateFile!, saved);
                                        CheckRecovery();
                                        discard = false;
                                        recoveryPrompt = saved != null || pendingQueue != null || recoveryError != null;
                                        notice = "Saved plan discarded. Remote operations were not cancelled.";
                                    }
                                    else if (key == ConsoleKey.X) discard = true;
                                    else if (!discard && key == ConsoleKey.R)
                                    {
                                        confirmation = saved.Review(options);
                                        recoveryPrompt = false;
                                    }
                                }
                                catch (Exception ex) { discard = false; recoveryError = Clean(ex.Message); }
                            }
                            continue;
                        }
                        bool navigation = key is ConsoleKey.UpArrow or ConsoleKey.DownArrow or ConsoleKey.Home
                            or ConsoleKey.End or ConsoleKey.PageUp or ConsoleKey.PageDown;
                        if (confirmation != null)
                        {
                            if (confirmation.Input(key) && canInstall)
                            {
                                try
                                {
                                    StartInstall(confirmation, snapshot, stagedConfirmation);
                                }
                                catch (Exception ex)
                                {
                                    notice = "Cannot start plan. " + Clean(ex.Message);
                                    if (queueOpen) queueMessage = notice;
                                    stagedConfirmation = null;
                                    confirmation = null;
                                    updates = null;
                                    continue;
                                }
                                if (confirmation.Saved != null)
                                {
                                    var missing = confirmation.Choices.Select(c => c.Row.Host)
                                        .Where(t => !options.Targets.Contains(t)).ToArray();
                                    if (missing.Length != 0)
                                    {
                                        options.Targets.AddRange(missing);
                                        review = new ReviewSelection(options.Targets, review);
                                        selected = 0;
                                    }
                                }
                                updates = null;
                                notice = null;
                            }
                            if (confirmation.Closed) { confirmation = null; stagedConfirmation = null; }
                            continue;
                        }
                        var reviewedHost = updates?.Host;
                        bool singleHost = reviewedHost != null;
                        if (updates != null && key is ConsoleKey.S or ConsoleKey.A or ConsoleKey.P
                            or ConsoleKey.F4 or ConsoleKey.U or ConsoleKey.D or ConsoleKey.D1 or ConsoleKey.D2)
                            updates = null;
                        if (updates != null)
                        {
                            if (key is ConsoleKey.B or ConsoleKey.F && Admission() is { } blocked)
                            {
                                updates.Notify(blocked);
                                continue;
                            }
                            confirmation = updates.Input(key, canInstall, shift, options.Route)?.WithPolicies(options);
                            if (updates.Closed) updates = null;
                            continue;
                        }
                        notice = null;
                        if (pendingAgents != null)
                        {
                            var confirmed = pendingAgents;
                            var removals = pendingRemovals;
                            pendingAgents = null;
                            pendingRemovals = null;
                            if (key != ConsoleKey.Y || !visible || size != (Console.WindowWidth, Console.WindowHeight) ||
                                (inputKey.Modifiers & (ConsoleModifiers.Alt | ConsoleModifiers.Control)) != 0)
                            {
                                notice = removals == null ? "Deployment cancelled." : "Uninstall cancelled.";
                                continue;
                            }
                            Submit(removals == null ? TreeAction.Deploy : TreeAction.Uninstall, confirmed, removals);
                            continue;
                        }
                        if (key == ConsoleKey.Escape)
                        {
                            if (!detail && review.Filter != HostFilter.All) selected = review.Refresh(selected, HostFilter.All);
                            detail = false;
                            scroll = 0;
                            continue;
                        }
                        if (key == ConsoleKey.D && action == TreeAction.Idle && discovery?.DiscoveryLabel != null)
                        {
                            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            Draw(snapshot, selected, tree, detail, scroll, options, review, action,
                                "Reading directory...  Esc Cancel   F10 Quit", status, busy: true);
                            try
                            {
                                var pending = discovery.DiscoverAsync(lookup.Token);
                                while (!pending.IsCompleted)
                                {
                                    if (Console.KeyAvailable)
                                    {
                                        var input = Console.ReadKey(true).Key;
                                        if (input == ConsoleKey.F10)
                                        {
                                            lookup.Cancel();
                                            if (await options.ConfirmExitAsync(ct)) return 0;
                                            break;
                                        }
                                        if (input == ConsoleKey.Escape) { lookup.Cancel(); break; }
                                    }
                                    await Task.WhenAny(pending, Task.Delay(60, ct));
                                    ct.ThrowIfCancellationRequested();
                                }
                                var inventory = await pending;
                                lookup.Token.ThrowIfCancellationRequested();
                                if (inventory.Length == 0) throw new InvalidDataException("No computers found.");
                                var next = new ReviewSelection(inventory, review);
                                var previous = review.Entries.ElementAtOrDefault(selected);
                                int index = next.Entries.FindIndex(e => e.Key.Equals(previous?.Key, StringComparison.OrdinalIgnoreCase));
                                if (index < 0 || !review.Entries.Any(e => e.Members[0].GroupPath != null))
                                    index = next.Entries.FindIndex(e => e.IsGroup && e.Members[0].GroupPath != null);
                                selected = Math.Max(0, index);
                                notice = review.Count > 0 && next.Count == 0
                                    ? "Marked hosts no longer listed. Select hosts again."
                                    : $"Discovery complete. {inventory.Length} hosts in review.";
                                options.Targets.Clear();
                                options.Targets.AddRange(inventory);
                                rows = inventory.Select(host => new Row(host)).ToArray();
                                review = next;
                                LogRoles(inventory);
                                if (logFailed) notice = "Discovery complete. Unable to write the update log.";
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            { notice = "Discovery cancelled. Inventory unchanged."; }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            { notice = "Discovery failed. " + Clean(ex.Message); }
                            continue;
                        }
                        if (review.Entries.Count == 0)
                        {
                            notice = "No matching hosts. Press / to change the filter or Esc to clear it.";
                            continue;
                        }
                        if (detail && navigation)
                        {
                            var host = review.Entries[selected].Members[0];
                            int width = Math.Max(1, Console.WindowWidth - 3);
                            int count = DetailLines(host, review.Status(host), width).Length;
                            scroll = ListViewport.Scroll(key, scroll, count, Math.Clamp((Console.WindowHeight - 1) / 4, 1, 7));
                            continue;
                        }
                        if (key is ConsoleKey.F3 or ConsoleKey.I && !review.Entries[selected].IsGroup)
                        {
                            detail = !detail;
                            scroll = 0;
                            continue;
                        }
                        var current = review.Entries[selected];
                        if (key == ConsoleKey.Enter && !current.IsGroup && review.Status(current.Members[0]) is { Done: true, Result: not null } scanned)
                        {
                            updates = new UpdateReview(scanned);
                            continue;
                        }
                        bool sshSettings = false;
                        if (key is ConsoleKey.F4 or ConsoleKey.Enter && !current.IsGroup && current.Members[0] is { Ssh: not null } sshHost)
                        {
                            if (action != TreeAction.Idle) { notice = "Finish active jobs before managing SSH keys."; continue; }
                            try
                            {
                                key = await SshMenu.Manage(sshHost, Background, ct, options);
                                if (key == ConsoleKey.A) Submit(TreeAction.Assess, [sshHost]);
                                if (key == ConsoleKey.Delete)
                                {
                                    review.Update(new Row(sshHost));
                                    notice = "Host trust updated. Assess and verify the host again.";
                                }
                                if (key is not (ConsoleKey.C or ConsoleKey.E)) continue;
                                sshSettings = key == ConsoleKey.E;
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            { notice = "SSH. " + Clean(ex.Message); continue; }
                        }
                        if (key == ConsoleKey.C && CustomHostEditor.CredentialNotice(current) is { } explanation)
                        {
                            notice = explanation;
                            continue;
                        }
                        detail = false;
                        scroll = 0;
                        if (sshSettings || key is ConsoleKey.Insert or ConsoleKey.Delete or ConsoleKey.C)
                        {
                            if (action == TreeAction.Idle) CheckRecovery();
                            if (CustomHostEditor.Blocked(options, action != TreeAction.Idle, pendingQueue != null ||
                                saved != null || recoveryError != null, staged, current, key) is { } problem)
                            {
                                notice = problem;
                                continue;
                            }
                            try
                            {
                                var edited = await CustomHostEditor.EditAsync(options, current.Members[0], key, Background, ct, picked);
                                if (edited == null) continue;
                                review = new ReviewSelection(options.Targets, review);
                                rows = options.Targets.Select(t => new Row(t)).ToArray();
                                if (key == ConsoleKey.Insert)
                                {
                                    int group = review.Entries.FindIndex(e => e.IsGroup && e.Key.StartsWith("custom/"));
                                    if (group >= 0 && review.Entries[group].Collapsed) review.Navigate(group, ConsoleKey.RightArrow);
                                }
                                int found = review.Entries.FindIndex(e => !e.IsGroup && e.Members[0].Name == edited);
                                selected = found >= 0 ? found : Math.Clamp(selected, 0, Math.Max(0, review.Entries.Count - 1));
                                notice = $"{edited} changed. Press Shift+F9 to save.";
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            { notice = "Custom host. " + Clean(ex.Message); }
                            continue;
                        }
                        if (review.ApplySelectionKey(key))
                        {
                            if (review.Count == 0) notice = review.HiddenMarks == 0 ? "Selection cleared." :
                                $"Matching marks cleared. {review.HiddenMarks} hidden marks kept.";
                            continue;
                        }
                        if (action != TreeAction.Idle && (key is ConsoleKey.D or ConsoleKey.F4 or ConsoleKey.J ||
                            key == ConsoleKey.Enter && !current.IsGroup))
                        {
                            notice = "Wait for active work before changing inventory, managing an agent or opening recovery.";
                            continue;
                        }
                        if (key == ConsoleKey.B)
                        {
                            if (Admission() is { } reason) notice = reason;
                            else if (!canInstall) notice = "Installation unavailable.";
                            else if (review.Count == 0 && current.IsGroup) notice = "Highlight a computer or mark an OU with Space.";
                            else confirmation = InstallPlan.MarkedHosts(review, true, pendingOnly: true, focus: current)
                                .WithPolicies(options);
                            continue;
                        }
                        if (key == ConsoleKey.J)
                        {
                            CheckRecovery();
                            recoveryPrompt = saved != null || recoveryError != null || pendingQueue != null;
                            if (!recoveryPrompt) notice = options.StateFile == null ? "Recovery disabled. Change in F9 Options." : "No unfinished plan.";
                            continue;
                        }
                        if (key == ConsoleKey.U && options.Module is IAgentRemoval)
                        {
                            if (action == TreeAction.Idle) CheckRecovery();
                            if (Admission() is { } problem) { notice = problem; continue; }
                            Target[] scope = reviewedHost == null ? review.ScanTargets(current) : [reviewedHost];
                            var candidates = RdaRemoval.Candidates(scope, staged, snapshot,
                                saved != null || recoveryError != null || active.Any(b => b.Installation?.Recovering == true), out var reason);
                            if (reason != null) { notice = reason; continue; }
                            var removals = new Dictionary<string, RdaRemoval>(StringComparer.OrdinalIgnoreCase);
                            foreach (var target in candidates)
                            {
                                try { removals.Add(target.Name, RdaRemoval.Capture(target)); }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                { reason ??= $"{target.Name}: {Clean(ex.Message)}"; }
                            }
                            if (removals.Count == 0) { notice = reason; continue; }
                            pendingRemovals = removals;
                            pendingAgents = candidates.Where(t => removals.ContainsKey(t.Name)).ToArray();
                            int excluded = scope.Length - removals.Count;
                            int linux = pendingAgents.Count(t => t.Ssh != null);
                            agentPrompt = $"Uninstall on {removals.Count} host(s)? SSH {linux}, Windows {removals.Count - linux}, excluded {excluded}.\n" +
                                "Remove services, settings, certificates, logs, managed firewall rules and RDA pairings. Keep hosts and credentials." +
                                (removals.Count == 1 && removals.Values.Single().Agent is { } pin ? "\nRDA SHA-256   " + pin : "");
                            continue;
                        }
                        if (key == ConsoleKey.P && deployment != null)
                        {
                            if (Admission() is { } error) { notice = error; continue; }
                            var targets = WorkPool.IdleTargets(singleHost ? current.Members.Where(Remote.CanDeploy)
                                : review.DeploymentTargets(current), snapshot);
                            if (targets.Length == 0)
                            {
                                notice = "Mark idle hosts. For first Linux deployment, assess SSH with root access on x64 glibc and systemd.";
                                continue;
                            }
                            pendingAgents = targets;
                            int excluded = singleHost ? 0 : review.ScanTargets(current).Length - targets.Length;
                            string verb = options.NoUpgrade ? "Deploy" : "Deploy or upgrade";
                            string skipped = excluded == 0 ? "" : $" {excluded} excluded.";
                            string hosts = targets.Length == 1 ? "host" : "hosts";
                            agentPrompt = $"{verb} RDA on {targets.Length} remote {hosts}?{skipped} No scan.";
                            continue;
                        }
                        if (key is ConsoleKey.D1 or ConsoleKey.NumPad1 or ConsoleKey.D2 or ConsoleKey.NumPad2)
                        {
                            bool deploy = key is ConsoleKey.D1 or ConsoleKey.NumPad1;
                            int count = review.MarkReady(deploy ? Readiness.Deploy : Readiness.Scan);
                            notice = count == 0 ? "No matching hosts. Selection unchanged."
                                : deploy ? $"Marked {count} for deployment or upgrade. Press P to review and confirm."
                                : $"Marked {count} ready to scan. Press S to scan the selection.";
                            continue;
                        }
                        selected = tree.Move(key, selected, review.Entries.Count);
                        if (key is ConsoleKey.RightArrow or ConsoleKey.LeftArrow ||
                            key == ConsoleKey.Enter && review.Entries[selected].IsGroup)
                        {
                            selected = review.Navigate(selected, key);
                            continue;
                        }
                        if (key == ConsoleKey.Spacebar) selected = review.Toggle(selected);
                        var focus = review.Entries[selected];
                        if (key == ConsoleKey.F4 && (focus.IsGroup || focus.Members[0].Local || focus.Members[0].SkipReason != null))
                        {
                            notice = "Highlight one eligible remote computer first.";
                            continue;
                        }
                        if (key is ConsoleKey.Enter or ConsoleKey.F4 && !focus.IsGroup && !focus.Members[0].Local && focus.Members[0].SkipReason == null)
                        {
                            var outcome = await options.Module.ShowHostAsync(focus.Members[0], options, ct, false, PairingChanged);
                            if (outcome != null)
                            {
                                review.Update(focus.Members[0], outcome);
                                notice = Clean(outcome.Message);
                            }
                        }
                        if (key is ConsoleKey.S or ConsoleKey.A)
                        {
                            var targets = singleHost ? focus.Members : review.ScanTargets(focus);
                            if (targets.Length == 0)
                            {
                                notice = "Select at least one host with Space, or + for all.";
                                continue;
                            }
                            Submit(key == ConsoleKey.A ? TreeAction.Assess : TreeAction.Scan, targets);
                        }
                        continue;
                    }
                }
            }
            finally
            {
                Console.ResetColor();
                Console.CursorVisible = true;
                Console.Clear();
                if (active.Count > 0)
                {
                    stop.Cancel();
                    try { await Task.WhenAll(active.Select(b => b.Worker)); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                }
            }
            return ct.IsCancellationRequested ? 130 : 0;
        }
        await Task.WhenAll(active.Select(b => b.Worker));
        await options.Renewals.Flush(options, ct, Console.WriteLine);
        return rows.All(r => r.Host.SkipReason != null) || rows.Any(r => r.Failed || r.Check?.Health is { Ready: false }) ? 1 : 0;
    }
}
