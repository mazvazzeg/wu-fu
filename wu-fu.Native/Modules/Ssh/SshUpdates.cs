namespace WuFu.Native;

internal static partial class SshProvider
{
    internal static async Task<AptHealth> CheckApt(Target host, AptAction action, Action<string> progress,
        CancellationToken ct, SshPinStore? store = null)
    {
        AptHealth? health = null;
        var result = await Run(host, (s, _) => progress(s), ct, store, null, true, async (session, token) =>
        {
            health = await session.CheckApt(action, token);
            return new PackageScan("APT", false, [], false);
        });
        if (result.Packages == null || health == null) throw new InvalidOperationException(result.Message);
        return health;
    }

    internal static async Task<string[]> Preview(Target host, Options options, LinuxPolicy policy,
        PatchId[] ids, Action<string> progress, CancellationToken ct, SshPinStore? store = null)
    {
        policy = policy with { AptAllowRemovals = false };
        if (store == null && LinuxPairing.Find(host) is { } pair)
        {
            pair = await LinuxCertificates.BeforeWork(host, options.Port, pair, ct);
            using var cert = Identity.Controller(false);
            var client = new LinuxClient(host, options.Port, pair.Agent, cert, options.Renewals);
            var reply = await client.Call(new("preview", Updates: ids, Policy: policy), ct);
            if (reply.Result?.Removals is not { } names || !AptPreview.Valid(names))
                throw new InvalidDataException("Missing APT preview. Upgrade the Linux RDA with P.");
            return names;
        }
        string[]? removals = null;
        var result = await Run(host, (s, _) => progress(s), ct, store, null, true, async (session, token) =>
        {
            var scan = await session.Scan(token);
            removals = (await session.Preview(scan, PackageInstall.Resolve(scan, ids), token)).Removals;
            return scan;
        }, policy: policy);
        if (result.Packages == null || removals == null) throw new InvalidOperationException(result.Message);
        return removals;
    }

    internal static async Task<ScanResult> Install(Target host, UpdateRoute route, PatchId[] requested,
        Action<string> progress, CancellationToken ct, bool reconnect, SshPinStore? store = null)
    {
        if (!new Request("install-stream", route, Updates: requested).ValidOperation)
            throw new InvalidDataException("Invalid package selection.");
        // Never repeat an interrupted transaction. Reconcile only the versions on disk.
        var result = await Run(host, (s, _) => progress(s), ct, store, null, true,
            (session, token) => session.Install(requested, reconnect, token, route.ApprovedRemovals), policy: route.Linux);
        if (result.Packages == null) throw new InvalidOperationException(result.Message);
        return result.Packages.WithRoute(route);
    }

    internal static async Task<ScanResult> Restart(Target host, RetryOptions retry, ScanResult pass,
        bool pendingOnly, bool alwaysRestart, Action<string> progress, CancellationToken ct,
        BootMarker? previous, Action<BootMarker>? record, Action<bool> probe, SshPinStore? store = null)
    {
        var route = pass.Info?.Route ?? throw new InvalidOperationException("Missing package source.");
        if (!pass.RebootRequired && (pendingOnly || !alwaysRestart))
            throw new InvalidOperationException("No Linux restart authorized.");
        var before = previous;
        if (before == null)
        {
            var start = await Run(host, (s, _) => progress(s), ct, store, null, true, async (session, token) =>
            {
                var current = await session.ReadBoot(token);
                if (!pendingOnly && current != pass.InstallBoot)
                    throw new InvalidOperationException("Boot ID changed since installation. Verify the host.");
                var check = await session.Scan(token);
                if ((pendingOnly || !alwaysRestart) && !check.RebootRequired)
                    throw new InvalidOperationException("Linux no longer reports a required restart. Rescan.");
                await session.CheckRestart(token);
                before = current;
                record?.Invoke(current);
                progress("Linux | Scheduling restart in 60 seconds");
                await session.ScheduleRestart(token);
                return check;
            }, policy: route.Linux);
            if (start.Packages == null) throw new InvalidOperationException(start.Message);
        }
        if (before == null || !Guid.TryParseExact(before.Time, "D", out _))
            throw new InvalidOperationException("Missing Linux boot ID. Check this host.");
        progress("Linux | Waiting for a different boot ID over pinned SSH");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(retry.Restart);
        string reason = "Boot ID unchanged.";
        try
        {
            while (true)
            {
                await Task.Delay(retry.Interval, limit.Token);
                bool reached = false, changed = false;
                var state = await Run(host, (_, _) => { }, limit.Token, store, null, true, async (session, token) =>
                {
                    var current = await session.ReadBoot(token);
                    reached = true;
                    if (current == before) return new PackageScan("", false, [], false);
                    changed = true;
                    progress("Linux | New boot verified. Checking package manager");
                    return await session.Scan(token, inspect: true);
                }, policy: route.Linux);
                probe(reached);
                if (state.Packages == null)
                {
                    reason = state.Message;
                    if (reason.Contains("CHANGED") || reason.Contains("trust changed") || reason.Contains("authentication failed"))
                        throw new InvalidOperationException(reason);
                    if (changed) progress("Linux | Waiting for package manager. " + reason);
                    continue;
                }
                if (!changed) continue;
                return state.Packages.WithRoute(route) with { RestartVerified = true };
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out verifying Linux restart. " + reason);
        }
    }
}
