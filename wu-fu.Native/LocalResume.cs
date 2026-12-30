using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace WuFu.Native;

// Only the controller PC loses its process during a restart. No remote
// credentials, host list, configuration path or commands are checkpointed.
internal sealed record LocalCheckpoint(Guid Id, string Computer, string User, string Boot,
    MachineRole Role, DateTimeOffset Expires, UpdateRoute Route, PatchId[] Remaining, RetryOptions? Retry = null,
    bool ForceReplication = true, bool AlwaysRestart = false, UpdateCycle? Cycle = null, PatchId[]? Completed = null,
    Guid? RunId = null, Guid? PlanId = null, bool RemoveCompleted = true, PatchId[]? Interactive = null)
{
    internal bool Valid(Guid id, string user, string boot, DateTimeOffset now) =>
        Id != Guid.Empty && Id == id && User == user && Computer == Environment.MachineName &&
        !string.IsNullOrEmpty(Boot) && Boot != boot && Role != null && now < Expires &&
        Cycle is not { Valid: false } && (Remaining is { Length: 0 } ?
            (Cycle != null || PlanId != null && RunId != null) && Route.Valid :
            new Request("install-stream", Route, Updates: Remaining, Restart: true).ValidOperation);
}

internal static class LocalResume
{
    private const string TaskName = "WU-FU local update continuation";
    private const int InteractiveToken = 3;
    private const string Access = "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";

    // Never start an elevated sign-in task from a writable portable folder.
    private static string CacheController()
    {
        var folder = new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "WU-FU Resume"));
        var acl = new DirectorySecurity();
        acl.SetSecurityDescriptorSddlForm(Access);
        if (!folder.Exists) folder.Create(acl);
        folder.Refresh();
        const AccessControlSections parts = AccessControlSections.Owner | AccessControlSections.Access;
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            folder.GetAccessControl(parts).GetSecurityDescriptorSddlForm(parts) != acl.GetSecurityDescriptorSddlForm(parts))
            throw new UnauthorizedAccessException("Unexpected local continuation folder permissions.");
        using var source = File.OpenRead(Environment.ProcessPath!);
        var hash = SHA256.HashData(source);
        // Keep the proof with this build, even if a different task is already registered.
        var cache = folder.CreateSubdirectory(Convert.ToHexString(hash));
        if (cache.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException("Unexpected local continuation path.");
        string path = Path.Combine(cache.FullName, "wu-fu.exe");
        if (!File.Exists(path))
        {
            source.Position = 0;
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.CopyTo(output);
        }
        using var copy = File.OpenRead(path);
        if (!SHA256.HashData(copy).SequenceEqual(hash))
            throw new InvalidDataException("Local continuation executable verification failed.");
        foreach (var name in new[] { ReleaseProof.Name, ReleaseProof.SignatureName })
            File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(cache.FullName, name), true);
        return path;
    }

    internal static dynamic Scheduler()
    {
        dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        scheduler.Connect();
        return scheduler;
    }

    internal static object Definition(object service, LocalCheckpoint plan, string executable)
    {
        dynamic scheduler = service;
        dynamic task = scheduler.NewTask(0);
        task.RegistrationInfo.Description = "Resume the confirmed local WU-FU update plan after restart.";
        task.Principal.UserId = plan.User;
        task.Principal.LogonType = InteractiveToken;
        task.Principal.RunLevel = 1; // Same administrator, elevated.
        task.Settings.DisallowStartIfOnBatteries = false;
        task.Settings.StopIfGoingOnBatteries = false;
        task.Settings.ExecutionTimeLimit = $"PT{240 + (plan.Retry ?? new()).HealthMinutes}M";
        task.Settings.DeleteExpiredTaskAfter = "PT1H";
        dynamic trigger = task.Triggers.Create(9); // TASK_TRIGGER_LOGON
        trigger.UserId = plan.User;
        trigger.EndBoundary = plan.Expires.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        dynamic action = task.Actions.Create(0);
        action.Path = executable;
        action.Arguments = $"--resume-local {plan.Id:D}";
        task.Data = JsonSerializer.Serialize(plan);
        return task;
    }

    internal static void Schedule(ScanResult pass, Action<string> progress, RetryOptions retry, bool forceReplication,
        bool alwaysRestart, UpdateCycle? cycle, InstallHistory history)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var plan = new LocalCheckpoint(Guid.NewGuid(), Environment.MachineName, identity.User!.Value,
            WindowsUpdate.BootTime(), MachineRole.Local(), DateTimeOffset.UtcNow.AddHours(24),
            pass.Info!.Route, pass.Remaining ?? [], retry, forceReplication, alwaysRestart, cycle, history.Snapshot(),
            history.Recorder?.Id ?? history.Progress?.RunId, history.Progress?.PlanId, history.Progress?.RemoveCompleted == true,
            history.Interactive);
        object scheduler = Scheduler();
        dynamic root = ((dynamic)scheduler).GetFolder(@"\");
        var task = Definition(scheduler, plan, CacheController());
        // TASK_CREATE refuses to replace an outstanding continuation.
        root.RegisterTaskDefinition(TaskName, task, 2, plan.User, null, InteractiveToken,
            "D:P(A;;FA;;;SY)(A;;FA;;;BA)");
        try
        {
            progress("Local continuation armed. Sign in as the same administrator within 24 hours.");
            WindowsRestart.ScheduleLocal(progress);
        }
        catch
        {
            root.DeleteTask(TaskName, 0);
            throw;
        }
    }

    internal static async Task<int> Run(Guid id, CancellationToken ct)
    {
        var host = new Target(Environment.MachineName, Environment.MachineName, true, []);
        RunRecorder? recorder = null;
        PlanProgress? progress = null;
        int Finish(int code, string message, ScanResult? result = null)
        {
            if (code == 0 && result != null) progress?.Finish(host, result);
            recorder?.Finish(new(host, message, Result: result, Done: true, Failed: code != 0));
            recorder?.End();
            try
            {
                progress?.End(result?.RestartScheduled == true ? "Restart pending" :
                    recorder?.Report.Outcome ?? (code == 0 ? "Success" : "Failed"));
            }
            catch (Exception ex) { Report("Plan progress write failed. " + ex.Message); }
            if (recorder?.Error != null) Report("History write failed. " + recorder.Error);
            return code;
        }
        void Report(string message)
        {
            Console.WriteLine(Dashboard.Clean(message));
            UpdateLog.Write(new Row(host, "Local continuation | " + message, Build.FileVersion, Done: true), null);
        }
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            dynamic root = Scheduler().GetFolder(@"\");
            string data = root.GetTask(TaskName).Definition.Data;
            var plan = JsonSerializer.Deserialize<LocalCheckpoint>(data);
            if (plan == null || !plan.Valid(id, identity.User!.Value, WindowsUpdate.BootTime(), DateTimeOffset.UtcNow))
                throw new InvalidOperationException("Stale or invalid local continuation. Verify boot and rescan.");
            host.ReportedWindows = WindowsBuild.Local();
            if (plan.RunId is { } runId)
            {
                if (plan.PlanId is { } planId) progress = new(PlanLibrary.DefaultPath, planId, runId, plan.RemoveCompleted);
                try
                {
                    var archive = RunArchive.Default;
                    recorder = new(archive, archive.Read(runId));
                    recorder.Start(host);
                }
                catch (Exception ex) { Report("Cannot reopen run history. " + ex.Message); }
            }
            // Windows can shut down again before the verification scan finishes.
            // Keep the sign-in task until the read-only checks have completed.
            var retry = plan.Retry ?? new();
            ScanResult scan;
            bool keepTask = false;
            try
            {
                host.ReportedRole = plan.Role;
                var role = MachineRole.Local();
                Remote.RequireRole(host, role);
                host.ReportedRole = role;
                Report("Restart verified. " + host.RoleName);
                if (host.IsDc)
                {
                    var sync = plan.ForceReplication ? new PostBootSync() : null;
                    Report(plan.ForceReplication ? "DC replication sync enabled." : "DC replication check only.");
                    await Remote.WaitForDirectory(token => Task.Run(() => DomainHealth.Check(sync), token),
                        check => Report(check.Details), retry.Health, retry.Interval, ct, output =>
                        {
                            if (!UpdateLog.Replication(host, output)) Report("Cannot write repadmin output to update log.");
                        });
                }
                ct.ThrowIfCancellationRequested();
                Report("Rescanning via " + plan.Route.Source + ", proxy " + (plan.Route.Proxy ?? "system"));
                scan = WindowsUpdate.Run(new("search", plan.Route)) with { RestartVerified = true };
                if (WindowsRestart.InProgress(scan.Error)) throw new InvalidOperationException(scan.Error);
            }
            catch (Exception ex) when (WindowsRestart.InProgress(Protocol.Error(ex)))
            {
                keepTask = true;
                Report("Windows shutdown in progress (0x8007045B). Sign in after the next reboot to continue.");
                return 0;
            }
            finally
            {
                // Consume before installation. Another sign-in cannot replay it.
                if (!keepTask) root.DeleteTask(TaskName, 0);
            }
            RestartFlow.RequireRescan(scan, plan.Route, plan.Remaining);
            var history = new InstallHistory(plan.Completed, HoldStore.Default, host, plan.Interactive) { Recorder = recorder, Progress = progress };
            var cycle = plan.Cycle;
            var ids = plan.Remaining;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (ids.Length == 0)
                {
                    scan = history.Flag(scan, Report);
                    var eligible = cycle == null ? InstallHistory.Eligible(scan) : history.FollowUp(scan, Report);
                    if (scan.ReofferedCount > 0) Report(InstallHistory.HoldWarning(scan.ReofferedCount));
                    if (scan.ReofferedCount > 0 && eligible.Updates.Length == 0)
                        return Finish(1, InstallHistory.HoldWarning(scan.ReofferedCount), scan);
                    if (cycle == null) return Finish(0, Dashboard.ScanSummary(scan), scan);
                    cycle = cycle.Next(eligible, plan.Route, out var warning);
                    if (warning != null) { Report(warning); return Finish(1, warning, scan); }
                    if (cycle == null) { Report("No further unattended updates."); return Finish(0, Dashboard.ScanSummary(scan), scan); }
                    ids = eligible.Updates.Select(p => p.Identity!).ToArray();
                }
                Report((cycle == null ? "Resuming" : cycle.Label) + " | " +
                    string.Join(", ", ids.Select(p => $"{p.Id:D}/{p.Revision}")));
                HoldStore.Default.CheckSelection(host, ids);
                recorder?.Change(host, h => h.Select(scan.Updates.Where(p => p.Identity != null && ids.Contains(p.Identity))));
                var pass = WindowsUpdate.Run(new("install-stream", plan.Route, Updates: ids, Restart: true), Report);
                host.ReportedWindows = WindowsBuild.Local();
                recorder?.Pass(host, ids, pass);
                progress?.Record(host, ids, pass);
                if (pass.OnlyManual) return Finish(0, Dashboard.ScanSummary(pass), pass);
                RestartFlow.RequirePass(pass, ids, plan.Route, true);
                history.Record(ids, pass);
                ct.ThrowIfCancellationRequested();
                if (!RestartFlow.NeedsRestart(pass, plan.AlwaysRestart))
                {
                    scan = RestartFlow.FinishWithoutRestart(pass, Report);
                    ids = [];
                    continue;
                }
                if (pass.Remaining != null || cycle != null || progress?.RemoveCompleted == true)
                    Schedule(pass, Report, retry, plan.ForceReplication, plan.AlwaysRestart, cycle, history);
                else WindowsRestart.ScheduleLocal(Report);
                recorder?.Change(host, h => h.BeginRestart());
                string message = pass.Remaining == null ? "Pass restart scheduled." : "Intermediate restart scheduled.";
                Report(message);
                return Finish(0, message, pass with { RestartScheduled = true });
            }
        }
        catch (Exception ex)
        {
            Report("Stopped. " + ex.Message + " Review and rescan before retrying.");
            return Finish(1, ex.Message);
        }
    }
}
