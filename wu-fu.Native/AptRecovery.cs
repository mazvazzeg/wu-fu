namespace WuFu.Native;

internal static class AptRecovery
{
    // One focused host, no automatic retry and no reboot permission.
    internal static async Task<bool> Show(Target host, Options options, Action<string> log, CancellationToken ct)
    {
        bool started = false;
        string message;
        try
        {
            Prompt.Box("CHECK DPKG AND INITRD", host.Label, "Checking configuration and initrd files...");
            var pair = LinuxPairing.Find(host);
            if (pair != null) pair = await LinuxCertificates.BeforeWork(host, options.Port, pair, ct);
            using var cert = pair == null ? null : Identity.Controller(false);
            var client = pair == null ? null : new LinuxClient(host, options.Port, pair.Agent, cert!, options.Renewals);
            var hello = client == null ? null : await client.Call(new("hello"), ct);
            if (hello != null && !LinuxClient.NeedsAudit(hello))
                throw new InvalidOperationException("This host does not use APT.");
            var target = client != null ? host : SshBinding.Capture(host)!.Bind(host);
            Task<AptHealth> Check(AptAction action) => client != null ? client.CheckApt(action, ct) :
                SshProvider.CheckApt(target, action, log, ct);
            var health = await Check(AptAction.Check);
            message = health.Problem ?? AptHealth.Healthy;
            if (health.Pending)
            {
                log(message);
                bool visible = false;
                var key = await ConsoleForm.Read(() => visible = Prompt.Box("FINISH DPKG CONFIGURATION?",
                    $"{host.Label}\nRun dpkg --configure -a for ALL pending packages on this host.\n" +
                    $"Package scripts may restart services. WU-FU will not reboot.\n{message}",
                    "[Y] Configure    [Esc] Cancel", true), ct);
                if (!visible || key.Key != ConsoleKey.Y) return false;
                started = true;
                log("APT | Confirmed dpkg --configure -a");
                Prompt.Box("DPKG RECOVERY", host.Label, "Configuring packages. Keep this window open.");
                health = await Check(AptAction.Configure);
                message = health.Problem ?? AptHealth.Healthy;
            }
            if (hello is { InitrdRepair: false } && health.Flag == "INITRD")
                message += "\nPress P to upgrade the Linux RDA for initrd repair.";
            else if (health.CanRepairInitrd)
            {
                log(message);
                bool visible = false;
                var key = await ConsoleForm.Read(() => visible = Prompt.Box("REPAIR INITRD AND REFRESH GRUB?",
                    $"{host.Label}\n{message}\nRebuild missing or empty images for installed kernels,\n" +
                    "repair broken initrd links and run update-grub.\nWU-FU will not reboot.",
                    "[Y] Repair    [Esc] Cancel", true), ct);
                if (!visible || key.Key != ConsoleKey.Y) return started;
                started = true;
                log("APT | Confirmed initrd repair and GRUB refresh");
                Prompt.Box("INITRD RECOVERY", host.Label, "Repairing boot files. Keep this window open.");
                health = await Check(AptAction.RepairInitrd);
                message = health.Problem ?? AptHealth.Healthy;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            message = "APT check or recovery failed. " + Dashboard.Clean(ex.Message);
            if (started) message += " Check the host before retrying.";
        }
        log(message);
        await ConsoleForm.Read(() => Prompt.Box("DPKG AND INITRD CHECK", host.Label + "\n" + message,
            started ? "Any key to rescan" : "Any key to return", message != AptHealth.Healthy), ct);
        return started;
    }
}
