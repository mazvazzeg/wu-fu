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
                "Enter a DNS name or IP address without a port. IP uses agent only.", "", 253, ct, "hosts"))?.Trim();
            if (address == null) return null;
            bool agent = true;
            if (!IPAddress.TryParse(address, out _))
            {
                AdModule.ValidateAddress(address);
                MenuItem[] modes = [new("Agent only (manual enrollment)", 0, Shortcut: ""),
                    new("Domain (Kerberos / WinRM deployment)", 0, Shortcut: "")];
                if (await ActionMenu.PickRowAsync("MANAGEMENT   " + name, modes, background, ct) is not { } mode) return null;
                agent = mode.Index == 0;
            }
            return module.AddCustom(options, name, address, agent).Name;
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

        picked ??= await PickCredential(host, background, ct);
        if (picked == null) return null;
        module.EditCustom(options, host, delete: false, credential: picked.Length == 0 ? null : picked);
        return host.Name;
    }

    internal static Task<string?> PickCredential(Target host, Action background, CancellationToken ct, Func<MenuOrigin>? parent = null) =>
        CredentialManager.PickAsync(CredentialKind.Windows, host.Credential,
            "ASSIGN   " + host.Name, background, ct, parent);
}
