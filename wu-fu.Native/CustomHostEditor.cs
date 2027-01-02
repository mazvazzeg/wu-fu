using System.Net;

namespace WuFu.Native;

internal static class CustomHostEditor
{
    internal static string? CredentialNotice(ReviewEntry focus) =>
        !focus.IsGroup && focus.Members[0] is { Custom: true, AgentOnly: true }
            ? "Agent-only hosts use RDA certificates. No Windows credential is needed."
            : null;

    internal static string? Blocked(Options options, bool busy, bool saved, PlanQueue hold, ReviewEntry focus, ConsoleKey key)
    {
        if (options.Module is not AdModule || options.RestrictedHosts) return "Open the full inventory to edit custom hosts.";
        if (busy || saved) return "Finish active work or resolve the saved queue before editing hosts.";
        if (key == ConsoleKey.Insert) return null;
        if (focus.IsGroup || !focus.Members[0].Custom) return "Highlight one custom host.";
        if (hold.Contains(focus.Members[0])) return "Remove this host from HOLD before editing it.";
        return null;
    }

    internal static async Task<string?> EditAsync(Options options, Target host, ConsoleKey key,
        Action background, CancellationToken ct, string? picked = null)
    {
        var module = (AdModule)options.Module;
        if (key == ConsoleKey.Insert)
        {
            string? name = (await ConsoleForm.Field("Add custom host", "Name",
                "Use the same name as the saved pairing. This is the [host:NAME] token.", "", 253, ct, "hosts"))?.Trim();
            if (name == null) return null;
            AdModule.ValidateAddress(name);
            string? address = (await ConsoleForm.Field("Add custom host   " + name, "Address",
                "Enter a DNS name or IPv4 address without a port.", "", 253, ct, "hosts"))?.Trim();
            if (address == null) return null;
            bool ip = IPAddress.TryParse(address, out _);
            if (!ip) AdModule.ValidateAddress(address);
            List<MenuItem> modes = [new("Agent only (manual enrollment)", 0, Shortcut: ""),
                new("SSH (Linux)", 0, Shortcut: "")];
            if (!ip) modes.Add(new("Domain (Kerberos / WinRM deployment)", 0, Shortcut: ""));
            modes.Add(new("Linux RDA (manual enrollment)", 0, Shortcut: ""));
            if (await ActionMenu.PickRowAsync("MANAGEMENT   " + name, modes, background, ct) is not { } mode) return null;
            if (mode.Index == modes.Count - 1)
                return module.AddCustom(options, name, address, false, new SshSettings(), null).Name;
            if (mode.Index == 1)
            {
                var login = await SshMenu.PickLogin(name, null, background, ct);
                if (login == null) return null;
                var settings = await SshMenu.Configure(name, new(), login.Length == 0 ? null : login, background, ct, address);
                if (settings == null) return null;
                return module.AddCustom(options, name, address, false, settings, login.Length == 0 ? null : login).Name;
            }
            return module.AddCustom(options, name, address, mode.Index == 0).Name;
        }
        if (key == ConsoleKey.Delete)
        {
            bool visible = false;
            var input = await ConsoleForm.Read(() => visible = Prompt.Box("DELETE CUSTOM HOST?",
                host.Label + "\nRemove the host definition and group memberships on save?\n" +
                "The agent, pairing and stored credentials stay intact." +
                (host.DirectorySource == null ? "" : "\nThe AD object remains in its OU."),
                "[Y] Delete   [Esc] Cancel", true), ct);
            if (!visible || input.Key != ConsoleKey.Y) return null;
            module.EditCustom(options, host, delete: true);
            return host.Name;
        }

        if (key == ConsoleKey.E && host.Ssh is { } current)
        {
            var settings = await SshMenu.Configure(host.Name, current, host.Credential, background, ct);
            if (settings == null) return null;
            module.EditCustom(options, host, false, host.Credential, settings);
            return host.Name;
        }
        picked ??= await PickCredential(host, background, ct);
        if (picked == null) return null;
        var loginRef = picked.Length == 0 ? null : picked;
        var ssh = host.Ssh;
        if (ssh != null && loginRef != host.Credential)
        {
            ssh = await SshMenu.Configure(host.Name, ssh with { ElevationCredential = null, KeyPassphrase = null }, loginRef, background, ct);
            if (ssh == null) return null;
        }
        module.EditCustom(options, host, delete: false, credential: loginRef, ssh: ssh);
        return host.Name;
    }

    internal static Task<string?> PickCredential(Target host, Action background, CancellationToken ct, Func<MenuOrigin>? parent = null) =>
        host.Ssh != null ? SshMenu.PickLogin(host.Name, host.Credential, background, ct, parent) :
        CredentialManager.PickAsync(CredentialKind.Windows, host.Credential,
            "ASSIGN   " + host.Name, background, ct, parent);
}
