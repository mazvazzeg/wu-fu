using System.Reflection;
using System.Runtime.InteropServices;

namespace WuFu;

internal sealed record PatchId(Guid Id, int Revision);
internal sealed record PackageResult(PatchId Identity, bool Installed, string? Error = null, bool Skipped = false,
    bool Interactive = false);
internal sealed record Patch(string Title, string Kb, string Severity, bool Cached, PatchId? Identity = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool Reoffered { get; init; }
    public bool NeedsEula { get; init; }
    public bool MayPrompt { get; init; }
    public bool Interactive { get; init; }
    internal string? ManualReason(UpdateRoute policy) => ManualReason(NeedsEula, MayPrompt, policy);
    internal static string? ManualReason(bool license, bool interactive, UpdateRoute policy) =>
        interactive && !policy.ForceInteractive ? license ? "License not accepted and installer may prompt" : "Installer may prompt for input" :
        license && !policy.AcceptEula ? "License not accepted" : null;
    internal string Label(UpdateRoute policy) => Interactive ? "INTERACTIVE" : ManualReason(policy) != null ? "MANUAL" :
        policy.ForceInteractive && (MayPrompt || NeedsEula) ? "FORCED" : NeedsEula ? "EULA" : "";
}
internal sealed record ScanResult(Patch[] Updates, bool RebootRequired, string? Warning = null,
    UpdateInfo? Info = null, string? Error = null, bool Installed = false, bool RestartScheduled = false, bool RestartVerified = false,
    Guid? RestartTicket = null, PatchId[]? Remaining = null, BootMarker? InstallBoot = null,
    PackageResult[]? Packages = null, RestoreOutcome? RestorePoint = null)
{
    internal int ReofferedCount => Updates.Count(p => p.Reoffered);
    internal bool OnlyManual => Error == null && !Installed && Remaining == null &&
        Packages is { Length: > 0 } && Packages.All(p => p.Skipped);

    // A restart boundary is only valid when this pass made forward progress.
    internal bool SuccessfulPass(PatchId[] requested) =>
        Error == null && Warning == null && !RestartScheduled && !RestartVerified &&
        (Remaining == null ? Installed :
            !Installed && RebootRequired && Remaining.Length > 0 && Remaining.Length < requested.Length &&
            Remaining.All(Request.ValidId) && Remaining.Distinct().Count() == Remaining.Length &&
            Remaining.All(requested.ToHashSet().Contains));
}

internal static partial class WindowsUpdate
{
    // WUA supplies IDispatch at runtime. There are no managed members to preserve.
    private static object Call(object com, string name, params object[] args) =>
        com.GetType().InvokeMember(name, BindingFlags.InvokeMethod | BindingFlags.GetProperty,
            null, com, args)!;

    private sealed class ComScope(Func<string, object>? activate = null) : IDisposable
    {
        private readonly Stack<object> objects = new();
        public object Keep(object obj)
        {
            if (Marshal.IsComObject(obj)) objects.Push(obj);
            return obj;
        }
        public object Create(string id) =>
            Keep(activate != null ? activate(id) : Activator.CreateInstance(Type.GetTypeFromProgID(id, true)!)!);
        public void Dispose()
        {
            while (objects.TryPop(out var obj))
                Marshal.ReleaseComObject(obj);
        }
    }

    private static void Set(object com, string name, object value) =>
        com.GetType().InvokeMember(name, BindingFlags.SetProperty, null, com, [value]);

    private static string DefaultService()
    {
        try
        {
            using var scope = new ComScope();
            var manager = scope.Create("Microsoft.Update.ServiceManager");
            var services = scope.Keep(Call(manager, "Services"));
            int count = (int)Call(services, "Count");
            for (int i = 0; i < count; i++)
            {
                var service = scope.Keep(Call(services, "Item", i));
                if ((bool)Call(service, "IsDefaultAUService"))
                    return UpdateInfo.Service((string)Call(service, "ServiceID"),
                        (bool)Call(service, "IsManaged"), (string)Call(service, "Name"));
            }
        }
        catch (Exception e) when (e is COMException or TargetInvocationException or MissingMemberException) { }
        return "unknown";
    }

    private static object Prepare(ComScope scope, object session, ref UpdateInfo info)
    {
        var route = info.Route;
        if (route.Proxy != null)
        {
            var proxy = scope.Create("Microsoft.Update.WebProxy");
            Set(proxy, "AutoDetect", false);
            Set(proxy, "BypassProxyOnLocal", false);
            Set(proxy, "Address", route.Proxy);
            Set(session, "WebProxy", proxy);
        }
        try
        {
            var current = scope.Keep(Call(session, "WebProxy"));
            string? address = Call(current, "Address") as string;
            bool auto = (bool)Call(current, "AutoDetect");
            info = info with { SessionProxy = (auto ? "auto" : "manual") + " / " + UpdateInfo.Endpoint(address) };
            if (route.Proxy != null && (auto || !route.Proxy.Equals(address, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("WUA did not accept the requested proxy.");
        }
        catch (Exception e) when (route.Proxy == null && e is COMException or TargetInvocationException or MissingMemberException) { }

        var searcher = scope.Keep(Call(session, "CreateUpdateSearcher"));
        if (route.Online)
        {
            if (info.OnlineBlocked) throw new InvalidOperationException("Internet updates blocked by policy.");
            const int ssWindowsUpdate = 2;
            Set(searcher, "ServerSelection", ssWindowsUpdate);
            if ((int)Call(searcher, "ServerSelection") != ssWindowsUpdate)
                throw new InvalidOperationException("WUA did not accept the requested online source.");
        }
        // Online means contacting the selected service, which may be WSUS.
        Set(searcher, "Online", true);
        if (!(bool)Call(searcher, "Online"))
            throw new InvalidOperationException("WUA did not accept a live search.");
        return searcher;
    }

    // Exercise WUA configuration without contacting an update service.
    internal static UpdateInfo Inspect(UpdateRoute route)
    {
        using var scope = new ComScope();
        var info = UpdateInfo.Read(route, DefaultService());
        Prepare(scope, scope.Create("Microsoft.Update.Session"), ref info);
        return info;
    }

    internal static bool PendingRestart()
    {
        using var scope = new ComScope();
        return (bool)Call(scope.Create("Microsoft.Update.SystemInfo"), "RebootRequired");
    }

    internal static string BootTime()
    {
        using var scope = new ComScope();
        var locator = scope.Create("WbemScripting.SWbemLocator");
        var services = scope.Keep(Call(locator, "ConnectServer", ".", @"root\cimv2"));
        var set = scope.Keep(Call(services, "ExecQuery", "SELECT LastBootUpTime FROM Win32_OperatingSystem"));
        var os = scope.Keep(Call(set, "ItemIndex", 0));
        var properties = scope.Keep(Call(os, "Properties_"));
        var property = scope.Keep(Call(properties, "Item", "LastBootUpTime"));
        string value = (string)Call(property, "Value");
        if (value.Length != 25 || !value[..14].All(char.IsAsciiDigit))
            throw new InvalidDataException("Windows boot time unavailable.");
        return value;
    }

    public static ScanResult Run(Request request, Action<string>? progress = null) =>
        RunSession(request, progress, UpdateInfo.Read(request.Route ?? new(), DefaultService()), null);

    // A controller crash loses local COM job handles. Disappearance from the
    // pending list alone is not proof of installation (e.g. supersedence).
    internal static ScanResult RecoverLocal(Request request, Action<string> progress)
    {
        if (!request.ValidOperation || request.Action != "install-stream")
            throw new InvalidOperationException("Invalid local recovery request.");
        using var scope = new ComScope();
        var session = scope.Create("Microsoft.Update.Session");
        if ((bool)Call(scope.Keep(Call(session, "CreateUpdateInstaller")), "IsBusy"))
            throw new InvalidOperationException("Windows Update is still working. Retry recovery later.");
        progress("Checking local update status after interruption");
        var scan = Run(new("search", request.Route));
        if (scan.Error != null || scan.Warning != null || scan.Info == null)
            throw new InvalidDataException(scan.Error ?? scan.Warning ?? "Local recovery scan incomplete.");
        var info = scan.Info;
        var searcher = Prepare(scope, session, ref info);
        var offered = scan.Updates.Select(p => p.Identity).ToHashSet();
        var installed = new HashSet<PatchId>();
        foreach (var group in request.Updates!.Where(p => !offered.Contains(p)).Chunk(20))
        {
            using var batch = new ComScope();
            var criteria = string.Join(" or ", group.Select(p =>
                $"(IsInstalled=1 and UpdateID='{p.Id:D}' and RevisionNumber={p.Revision})"));
            var (matches, partial) = Search(batch, searcher, criteria);
            if (partial) throw new InvalidDataException("Incomplete local installation history.");
            int count = (int)Call(matches, "Count");
            for (int i = 0; i < count; i++)
                installed.Add(Identity(batch, batch.Keep(Call(matches, "Item", i))));
        }
        return ReconcileLocal(request, scan, installed, next => Run(next, progress));
    }

    internal static ScanResult ReconcileLocal(Request request, ScanResult scan, HashSet<PatchId> installed,
        Func<Request, ScanResult> run)
    {
        var pending = scan.Updates.Select(p => p.Identity).ToHashSet();
        var remaining = request.Updates!.Where(p => !installed.Contains(p)).ToArray();
        if (!remaining.All(pending.Contains))
            throw new InvalidDataException("Cannot verify all selected revisions. Review Windows Update manually.");
        var verified = request.Updates!.Where(installed.Contains).Select(id => new PackageResult(id, true)).ToArray();
        if (remaining.Length == 0) return scan with { Installed = true, Packages = verified };
        if (!scan.RebootRequired)
        {
            var pass = run(request with { Updates = remaining });
            return verified.Length == 0 ? pass : pass with { Packages = [.. verified, .. pass.Packages ?? []] };
        }
        if (request.Restart && remaining.Length < request.Updates!.Length)
            return scan with { Remaining = remaining, Packages = verified };
        return scan with { Error = "Restart and rescan first. Use B to reboot only.", Packages = verified };
    }

    internal static ScanResult RunSession(Request request, Action<string>? progress, UpdateInfo info,
        Func<string, object>? activate, Func<RestoreOutcome>? createPoint = null)
    {
        if (!request.ValidOperation) throw new ArgumentException("Invalid update operation.");
        using var scope = new ComScope(activate);
        bool installed = false, reboot = false;
        int completed = 0;
        var packages = new List<PackageResult>();
        RestoreOutcome? point = null;
        void Protect()
        {
            if (point != null || request.Restore == RestorePolicy.Off) return;
            progress?.Invoke("Creating a pre-update system restore point");
            try { point = (createPoint ?? CreateRestorePoint)(); }
            catch (Exception ex) { point = new(false, "Unavailable. " + Protocol.Error(ex.GetBaseException())); }
            progress?.Invoke("System restore point | " + point.Detail);
            if (!point.Created && request.Restore == RestorePolicy.Required)
            {
                point = point with { Blocked = true };
                throw new InvalidOperationException("Required restore point not verified. " + point.Detail);
            }
        }
        try
        {
            var session = scope.Create("Microsoft.Update.Session");
            var searcher = Prepare(scope, session, ref info);
            var system = scope.Create("Microsoft.Update.SystemInfo");
            if (request.Installing)
            {
                reboot = (bool)Call(system, "RebootRequired");
                if (reboot) throw new InvalidOperationException("Pending reboot. Restart and rescan first.");
                var requested = request.Updates ?? [request.Update!];
                var remaining = requested.ToHashSet();
                if (info.Route.Exact)
                {
                    progress?.Invoke("Manual queue. Resolving selected revisions in the local WUA catalog");
                    Set(searcher, "Online", false);
                    if ((bool)Call(searcher, "Online"))
                        throw new InvalidOperationException("WUA cannot verify the manual selection offline.");
                }
                while (remaining.Count > 0)
                {
                    progress?.Invoke($"Checking applicability of {remaining.Count} selected update(s)");
                    using var pass = new ComScope(activate);
                    bool needsRestart = InstallPass(pass, session, searcher, requested, remaining, info.Route, progress, packages, Protect);
                    completed = packages.Count(p => p.Installed);
                    reboot = needsRestart || (bool)Call(system, "RebootRequired");
                    if (reboot && remaining.Count > 0)
                    {
                        if (request is { Action: "install-stream", Restart: true })
                        {
                            progress?.Invoke($"Intermediate restart required. Installed {completed}, {remaining.Count} selected update(s) left.");
                            return new([], true, Info: info, Remaining: requested.Where(remaining.Contains).ToArray(), Packages: packages.ToArray(),
                                RestorePoint: point);
                        }
                        throw new InvalidOperationException($"Restart and rescan before installing the remaining {remaining.Count} update(s).");
                    }
                }
                installed = packages.Any(p => p.Installed);
                progress?.Invoke(installed ? "Installed. Rescanning" : "All selected updates skipped. Rescanning");
                if (info.Route.Exact)
                {
                    Set(searcher, "Online", true);
                    if (!(bool)Call(searcher, "Online"))
                        throw new InvalidOperationException("WUA did not accept a live post-install search.");
                }
            }
            // PriorOffers is diagnostic only. The post-install scan cannot
            // expand a manual queue to any newly offered revisions.
            var prior = request.Installing ? (Count: (int?)null, Kbs: "") : PriorOffers(session, info.Route);
            var (updates, partial) = Search(scope, searcher, Pending);
            var rows = new List<Patch>();
            var interactive = packages.Where(p => p.Interactive).Select(p => p.Identity).ToHashSet();
            int count = (int)Call(updates, "Count");
            if (!request.Installing)
            {
                string selector = (int)Call(searcher, "ServerSelection") switch
                {
                    0 => "default", 1 => "managed", 2 => "Windows Update", _ => "other"
                };
                info = info with { Scan = new(Environment.MachineName, DateTimeOffset.Now, prior.Count,
                    prior.Kbs, count, partial ? 3 : 2, selector) };
            }
            for (int i = 0; i < count; i++)
            {
                using var item = new ComScope();
                var update = item.Keep(Call(updates, "Item", i));
                var behavior = item.Keep(Call(update, "InstallationBehavior"));
                var id = Identity(item, update);
                rows.Add(new((string)Call(update, "Title"), Kbs(item, update),
                    Call(update, "MsrcSeverity") as string ?? "-", (bool)Call(update, "IsDownloaded"), id)
                {
                    Interactive = interactive.Contains(id),
                    NeedsEula = !(bool)Call(update, "EulaAccepted"),
                    MayPrompt = (bool)Call(behavior, "CanRequestUserInput")
                });
            }
            var scan = new ScanResult(rows.ToArray(), reboot || (bool)Call(system, "RebootRequired"),
                partial ? "Windows Update reported partial results" : null, info, Installed: installed,
                Packages: packages.Count > 0 ? packages.ToArray() : null, RestorePoint: point);
            // Older controllers schedule directly. Streamed batches wait for the controller queue.
            if (request.Action != "install-batch" || !request.Restart || !installed || partial) return scan;
            try
            {
                WindowsRestart.Schedule();
                return scan with { RestartScheduled = true };
            }
            catch (Exception ex) { return scan with { Warning = "Restart failed. " + Protocol.Error(ex) }; }
        }
        catch (Exception e)
        {
            var message = e is InvalidOperationException ? e.Message : Protocol.Error(e);
            if (!installed && completed > 0)
                message = $"Installed {completed} update(s). " + message;
            return new([], reboot, Info: info, Error: message, Installed: installed,
                Packages: packages.Count == 0 ? null : packages.ToArray(), RestorePoint: point);
        }
    }

    private const string Pending = "IsInstalled=0 and IsHidden=0";

    private static string Kbs(ComScope scope, object update)
    {
        var kb = scope.Keep(Call(update, "KBArticleIDs"));
        return string.Join(",", Enumerable.Range(0, (int)Call(kb, "Count")).Select(j => "KB" + Call(kb, "Item", j)));
    }

    private static (int? Count, string Kbs) PriorOffers(object session, UpdateRoute route)
    {
        try
        {
            using var scope = new ComScope();
            var cached = scope.Keep(Call(session, "CreateUpdateSearcher"));
            if (route.Online) Set(cached, "ServerSelection", 2);
            Set(cached, "Online", false);
            if ((bool)Call(cached, "Online")) return (null, "");
            var (updates, partial) = Search(scope, cached, Pending);
            if (partial) return (null, "");
            int count = (int)Call(updates, "Count");
            const int limit = 100;
            var labels = new List<string>();
            for (int i = 0; i < Math.Min(count, limit); i++)
            {
                var ids = Kbs(scope, scope.Keep(Call(updates, "Item", i)));
                if (ids.Length > 0) labels.Add(ids);
            }
            if (count > limit) labels.Add("...");
            return (count, string.Join(", ", labels));
        }
        catch (Exception e) when (e is COMException or TargetInvocationException or MissingMemberException
            or InvalidOperationException or InvalidCastException)
        {
            // Diagnostics must not prevent a live scan when the cache is unavailable.
            return (null, "");
        }
    }

    private static (object Updates, bool Partial) Search(ComScope scope, object searcher, string criteria)
    {
        var result = scope.Keep(Call(searcher, "Search", criteria));
        int code = (int)Call(result, "ResultCode");
        if (code is not (2 or 3)) throw new InvalidOperationException($"Windows Update search returned result {code}.");
        return (scope.Keep(Call(result, "Updates")), code == 3);
    }

    private static PatchId Identity(ComScope scope, object update)
    {
        var identity = scope.Keep(Call(update, "Identity"));
        return new(Guid.Parse((string)Call(identity, "UpdateID")), (int)Call(identity, "RevisionNumber"));
    }

    // Both COM jobs have their own 0..100 scale. Each exclusive installer
    // occupies its own slice of the selected work; cached batches need no download.
    internal readonly record struct WorkRange(int Finished, int Batch, int Total, bool Download)
    {
        internal int Percent(string phase, int value)
        {
            int units = Download ? (phase == "Download" ? 0 : 100) + value : 2 * value;
            return (200 * Finished + Batch * units) / (2 * Total);
        }
    }

    // Poll GetProgress on the worker thread so no COM callback ever blocks on I/O.
    private static object ExecuteWithProgress(ComScope scope, object worker, string method,
        string[] titles, Action<string> report, WorkRange work)
    {
        var callback = new UpdateCallback();
        report(PackageProgress(method, titles, -1, 0, 0, work));
        var job = scope.Keep(Call(worker, "Begin" + method, callback, callback, ""));
        try
        {
            string? last = null;
            while (!(bool)Call(job, "IsCompleted"))
            {
                try
                {
                    using var sample = new ComScope();
                    var state = sample.Keep(Call(job, "GetProgress"));
                    var message = PackageProgress(method, titles, (int)Call(state, "CurrentUpdateIndex"),
                        (int)Call(state, "CurrentUpdatePercentComplete"), (int)Call(state, "PercentComplete"), work);
                    if (message != last) { report(message); last = message; }
                }
                catch (Exception e) when (e is TargetInvocationException or COMException)
                {
                    // A job can finish between IsCompleted and GetProgress.
                }
                Thread.Sleep(500);
            }
            return scope.Keep(Call(worker, "End" + method, job));
        }
        finally
        {
            try { Call(job, "CleanUp"); }
            catch (Exception e) when (e is TargetInvocationException or COMException) { }
            GC.KeepAlive(callback);
        }
    }

    internal static string PackageProgress(string phase, string[] titles, int index, int package, int total,
        WorkRange? range = null)
    {
        string status = index >= 0 && index < titles.Length
            ? $"{phase} {index + 1}/{titles.Length} {package}% {titles[index]}" : phase;
        if (total is < 0 or > 100) return status;
        var work = range ?? new WorkRange(0, 1, 1, true);
        return $"{status} | phase {total}% | overall {work.Percent(phase, total)}%";
    }

    private const int QuietUnsupported = unchecked((int)0x80242004); // WU_E_UH_DOESNOTSUPPORTACTION
    private const int RequiresInput = unchecked((int)0x8024200A); // WU_E_UH_CANREQUIREINPUT

    // Validate the entire remaining selection before doing any work. WUA forbids
    // mixing an exclusive update with any other update in one installer call.
    private static bool InstallPass(ComScope scope, object session, object searcher,
        PatchId[] requested, HashSet<PatchId> remaining, UpdateRoute policy,
        Action<string>? progress, List<PackageResult> packages, Action protect)
    {
        // A saved queue contains identities, not COM handles. Resolve only the
        // specified revisions offline. Never fall back to a general live scan.
        IEnumerable<string> queries = policy.Exact
            ? requested.Where(remaining.Contains).Chunk(20).Select(batch => string.Join(" or ", batch.Select(p =>
                $"({Pending} and UpdateID='{p.Id:D}' and RevisionNumber={p.Revision})")))
            : [Pending];
        var availableById = new Dictionary<PatchId, (object Collection, int Index)>();
        var indices = new List<(PatchId Id, bool Accept)>();
        bool exclusive = false, forced = false, batchFull = false;
        string? blocked = null;
        foreach (var criteria in queries)
        {
            var (available, partial) = Search(scope, searcher, criteria);
            if (partial) throw new InvalidOperationException("Incomplete applicability search. Rescan.");
            int count = (int)Call(available, "Count");
            for (int i = 0; i < count; i++)
            {
                using var item = new ComScope();
                var update = item.Keep(Call(available, "Item", i));
                availableById.Add(Identity(item, update), (available, i));
            }
        }
        if (!remaining.All(availableById.ContainsKey))
            throw new InvalidOperationException(policy.Exact
                ? "Exact revision unavailable in the local catalog. Rescan and prepare a new queue."
                : "An update is no longer applicable or its revision changed. Rescan.");
        // Use the approved queue order, with WUA's exclusive handling taking priority.
        foreach (var id in requested)
        {
            if (!remaining.Contains(id)) continue;
            var (available, i) = availableById[id];
            using var item = new ComScope();
            var update = item.Keep(Call(available, "Item", i));
            var behavior = item.Keep(Call(update, "InstallationBehavior"));
            bool needsLicense = !(bool)Call(update, "EulaAccepted");
            bool mayPrompt = (bool)Call(behavior, "CanRequestUserInput");
            if (Patch.ManualReason(needsLicense, mayPrompt, policy) is { } reason)
            {
                string message = $"{reason} for {Call(update, "Title")}.";
                progress?.Invoke($"Skipped (MANUAL) | {message}");
                packages.Add(new(id, false, reason, Skipped: true));
                remaining.Remove(id);
                if (policy.AbortInteractive) blocked ??= message;
                continue;
            }
            if (exclusive) continue;
            const int iiRequiresExclusiveHandling = 2;
            if ((int)Call(behavior, "Impact") == iiRequiresExclusiveHandling)
            {
                exclusive = true;
                indices.Clear();
            }
            else
            {
                // Preserve queue order on either side of a single quiet attempt.
                // Keep checking for exclusive installers and blocked licenses.
                if (mayPrompt) batchFull = true;
                if (batchFull && indices.Count > 0) continue;
            }
            forced = mayPrompt;
            indices.Add((id, needsLicense));
        }
        if (blocked != null)
        {
            foreach (var id in remaining) packages.Add(new(id, false, "Batch aborted", Skipped: true));
            throw new InvalidOperationException($"{blocked} MANUAL. Batch aborted. Review on the host, then rescan.");
        }
        if (indices.Count == 0) return false;

        protect();
        var matches = scope.Create("Microsoft.Update.UpdateColl");
        var downloads = scope.Create("Microsoft.Update.UpdateColl");
        foreach (var (id, accept) in indices)
        {
            var (available, index) = availableById[id];
            var update = scope.Keep(Call(available, "Item", index));
            if (accept)
            {
                try { Call(update, "AcceptEula"); }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"License acceptance failed for {Call(update, "Title")}. {Protocol.Error(ex)}", ex);
                }
                if (!(bool)Call(update, "EulaAccepted"))
                    throw new InvalidOperationException($"License acceptance failed for {Call(update, "Title")}.");
                progress?.Invoke($"Accepted EULA | {Call(update, "Title")}");
            }
            if (forced)
                progress?.Invoke($"FORCE | Trying silent installation separately | {Call(update, "Title")}");
            else if (exclusive)
                progress?.Invoke($"Installing separately (exclusive): {Call(update, "Title")}");
            Call(matches, "Add", update);
            if (!(bool)Call(update, "IsDownloaded")) Call(downloads, "Add", update);
        }

        bool needsDownload = (int)Call(downloads, "Count") > 0;
        int finished = packages.Count(p => p.Installed || p.Interactive);
        var work = new WorkRange(finished, indices.Count, finished + remaining.Count, needsDownload);
        void Unsupported(int code)
        {
            string reason = code == RequiresInput
                ? "User input required (WU_E_UH_CANREQUIREINPUT, 0x8024200A)"
                : "Silent install unsupported (WU_E_UH_DOESNOTSUPPORTACTION, 0x80242004)";
            packages.Add(new(indices[0].Id, false, reason, Skipped: true, Interactive: true));
            var update = scope.Keep(Call(matches, "Item", 0));
            progress?.Invoke($"Skipped (INTERACTIVE) | {reason} | {Call(update, "Title")}");
        }
        object? Execute(object worker, string method, object collection)
        {
            Set(worker, "Updates", collection);
            int total = (int)Call(collection, "Count");
            var titles = new string[total];
            var ids = new PatchId[total];
            for (int i = 0; i < total; i++)
            {
                using var item = new ComScope();
                var update = item.Keep(Call(collection, "Item", i));
                ids[i] = Identity(item, update);
                var kb = item.Keep(Call(update, "KBArticleIDs"));
                string label = (int)Call(kb, "Count") > 0 ? $"KB{Call(kb, "Item", 0)} " : "";
                titles[i] = label + (string)Call(update, "Title");
            }
            object result;
            try
            {
                result = progress == null ? scope.Keep(Call(worker, method))
                    : ExecuteWithProgress(scope, worker, method, titles, progress, work);
            }
            catch (Exception ex) when (forced && method == "Install" &&
                ex.GetBaseException() is COMException { HResult: QuietUnsupported or RequiresInput })
            {
                Unsupported(ex.GetBaseException().HResult);
                return null;
            }
            int succeeded = 0;
            string? firstError = null;
            for (int i = 0; i < total; i++)
            {
                var item = scope.Keep(Call(result, "GetUpdateResult", i));
                bool ok = (int)Call(item, "ResultCode") == 2;
                int code = ok ? 0 : (int)Call(item, "HResult");
                if (forced && method == "Install" && code is QuietUnsupported or RequiresInput)
                {
                    Unsupported(code);
                    return result;
                }
                string outcome = ok ? "OK" : $"failed 0x{code:X8}";
                if (method == "Install" || !ok)
                    packages.Add(new(ids[i], ok, ok ? null : $"{method} {outcome}"));
                progress?.Invoke($"{method} {i + 1}/{total} {outcome} {titles[i]}");
                if (ok) succeeded++;
                else if (firstError == null)
                {
                    var update = scope.Keep(Call(collection, "Item", i));
                    firstError = $"{Call(update, "Title")} (0x{code:X8})";
                }
            }
            if ((int)Call(result, "ResultCode") != 2 || succeeded != total)
                throw new InvalidOperationException($"{method} incomplete. {succeeded}/{total} succeeded. Rescan. {firstError}");
            progress?.Invoke(PackageProgress(method, titles, -1, 100, 100, work));
            return result;
        }

        if (needsDownload)
            Execute(scope.Keep(Call(session, "CreateUpdateDownloader")), "Download", downloads);
        var installer = scope.Keep(Call(session, "CreateUpdateInstaller"));
        if ((bool)Call(installer, "IsBusy") || (bool)Call(installer, "RebootRequiredBeforeInstallation"))
            throw new InvalidOperationException("Installer busy or restart required.");
        Set(installer, "AllowSourcePrompts", false);
        Set(installer, "ForceQuiet", true);
        var installation = Execute(installer, "Install", matches);
        bool reboot = installation != null && (bool)Call(installation, "RebootRequired");
        foreach (var (id, _) in indices) remaining.Remove(id);
        return reboot;
    }
}

[ComVisible(true), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IUpdateCallback
{
    [DispId(0)] void Invoke(object job, object args);
}

// WUA's four IUnknown callback contracts from wuapi.h. The pointers belong
// to the caller. Our worker observes job completion and progress by polling.
[ComVisible(true), Guid("77254866-9f5b-4c8e-b9e2-c77a8530d64b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDownloadCompletedCallback { void Invoke(IntPtr job, IntPtr args); }
[ComVisible(true), Guid("8c3f1cdd-6173-4591-aebd-a56a53ca77c1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDownloadProgressChangedCallback { void Invoke(IntPtr job, IntPtr args); }
[ComVisible(true), Guid("45f4f6f3-d602-4f98-9a8a-3efa152ad2d3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IInstallationCompletedCallback { void Invoke(IntPtr job, IntPtr args); }
[ComVisible(true), Guid("e01402d5-f8da-43ba-a012-38894bd048f1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IInstallationProgressChangedCallback { void Invoke(IntPtr job, IntPtr args); }

[ComVisible(true), ClassInterface(ClassInterfaceType.None), ComDefaultInterface(typeof(IUpdateCallback))]
public sealed class UpdateCallback : IUpdateCallback, IDownloadCompletedCallback, IDownloadProgressChangedCallback,
    IInstallationCompletedCallback, IInstallationProgressChangedCallback
{
    public void Invoke(object job, object args) { }
    public void Invoke(IntPtr job, IntPtr args) { }
}
