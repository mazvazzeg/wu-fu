using System.Security.Cryptography.X509Certificates;
using static WuFu.Native.ConsoleForm;

namespace WuFu.Native;

internal static class PairingManager
{
    internal static Target Resolve(string name, Options options)
    {
        var host = options.Targets.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? options.Targets.FirstOrDefault(t => t.Address.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (host != null)
        {
            if (host.Local || host.SkipReason != null)
                throw new InvalidOperationException(host.SkipReason ?? "Select a remote computer.");
            return host;
        }
        AdModule.ValidateAddress(name);
        if (options.RestrictedHosts || options.Targets.Any(t => !t.Local))
            throw new InvalidOperationException("Use a host in the active inventory or run discovery first.");
        return new(name, name, false, []);
    }

    internal static async Task<Assessment?> Enroll(Target host, Options options, CancellationToken ct)
    {
        var pin = await Field(Dashboard.Clean(host.Label), "RDA SHA-256 fingerprint",
            "Paste the 64 hex digits shown by --install or --show-pin on the target.",
            "", 64, ct, "manual enrollment");
        if (pin == null) return null;
        Console.Clear();
        Line(0, $" Verifying {host.Address}:{options.Port} via mutual TLS...", ConsoleColor.Cyan);
        if (host.Ssh != null)
        {
            string version = await LinuxCertificates.Register(host, options.Port, pin, ct);
            return new(host.Outdated() ? Readiness.Upgrade : Readiness.Scan, $"Paired. Linux RDA {version} verified over mutual TLS.", version);
        }
        var reply = await Remote.EnrollManual(host, options.Port, pin, ct);
        return new(Remote.NeedsUpgrade(reply) ? Readiness.Upgrade : Readiness.Scan, $"Paired. RDA {reply.Version} verified over mutual TLS.", reply.Version);
    }

    internal static AgentPin[] Selected(AgentPin[] entries, int index, HashSet<AgentPin> marks) =>
        marks.Count == 0 ? entries.Skip(index).Take(1).ToArray() : entries.Where(marks.Contains).ToArray();

    internal static string Confirmation(AgentPin pin, int index, int count) =>
        $"{index + 1}/{count}   {pin.Host}\nRDA SHA-256\n{pin.Fingerprint}\n\n" +
        (count == 1 ? "Forget this saved pairing?" : $"Forget all {count} saved pairings?  PgUp/PgDn to review.") +
        "\nOnly this controller profile changes. Agents stay installed.";

    internal static async Task<bool> Forget(AgentPin[] selected, Options options, Action background,
        Action<Target, Assessment> changed, CancellationToken ct)
    {
        if (selected.Length == 0) return false;
        if (selected.Any(p => !Protocol.IsPin(p.Fingerprint)))
            throw new InvalidDataException("A selected pin is unreadable. Inspect it before removal.");
        int index = 0;
        bool fits = false;
        while (true)
        {
            var key = await Read(() =>
            {
                background();
                fits = Prompt.Box(selected.Length == 1 ? "FORGET AGENT" : $"FORGET {selected.Length} AGENTS",
                    Confirmation(selected[index], index, selected.Length), "[Y] Forget    [Esc] Cancel", true);
            }, ct);
            if (key.Key == ConsoleKey.Escape) return false;
            if (key.Key == ConsoleKey.Y && fits && key.Modifiers is 0 or ConsoleModifiers.Shift) break;
            index = key.Key switch
            {
                ConsoleKey.Home => 0, ConsoleKey.End => selected.Length - 1,
                ConsoleKey.PageDown or ConsoleKey.DownArrow => Math.Min(selected.Length - 1, index + 1),
                ConsoleKey.PageUp or ConsoleKey.UpArrow => Math.Max(0, index - 1), _ => index
            };
        }

        var keys = selected.Select(p => p.Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Remote.CheckPairingRemoval(keys.Concat(options.Targets.Where(t => keys.Contains(LinuxPairing.Key(t))).Select(t => t.Name)), options);
        var inventory = options.Targets.Where(t => !t.Local).DistinctBy(LinuxPairing.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(LinuxPairing.Key, StringComparer.OrdinalIgnoreCase);
        int count = 0;
        try
        {
            Identity.Forget(selected, name =>
            {
                count++;
                if (!inventory.TryGetValue(name, out var host)) return;
                host.ReportedAgent = null;
                host.LinuxEnrolled = false;
                host.LinuxRdaPort = 0;
                host.Linux = null;
                host.ReportedWindows = null;
                host.ReportedRole = null;
                host.Baseline = null;
                host.Health = null;
                changed(host, new(Readiness.Pair, "Saved fingerprint removed. Pair again before scanning."));
            });
        }
        catch (Exception ex) when (count > 0)
        {
            throw new IOException($"Forgot {count}/{selected.Length} pairings. {ex.Message}", ex);
        }
        return true;
    }

    internal static async Task Show(Options options, Action<Target, Assessment> changed, CancellationToken ct)
    {
        var inventory = options.Targets.Where(t => !t.Local).DistinctBy(LinuxPairing.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(LinuxPairing.Key, StringComparer.OrdinalIgnoreCase);
        var marks = new HashSet<AgentPin>();
        AgentPin[] entries = [];
        string owner = "", status = "", capability = "";
        ControllerRotation.Journal? rotation = null;
        string rotationExpiry = "";
        int index = 0, page = 1;
        void Refresh(string? focus = null)
        {
            marks.Clear();
            entries = [];
            try
            {
                owner = Identity.ControllerPin;
                entries = Identity.Pins.List().Concat(LinuxPairing.List(Identity.Root).Select(e =>
                    new AgentPin(e.Endpoint, e.Pair.Agent, e.Pair.Pending))).ToArray();
                capability = "";
                rotation = ControllerRotation.Pending(Identity.Root);
                if (rotation != null)
                {
                    capability = rotation.Progress + "  C Retry";
                    using var previous = Protocol.Find(StoreLocation.CurrentUser, rotation.Previous);
                    using var next = Protocol.Find(StoreLocation.CurrentUser, rotation.Next);
                    rotationExpiry = $" Previous expires {previous?.NotAfter:d}   New expires {next?.NotAfter:d}";
                }
                else if (Protocol.IsPin(owner))
                {
                    capability = "Key unavailable";
                    using var cert = Identity.Controller(false);
                    capability = $"Expires {cert.NotAfter:d}   {(options.StrictRotation ? "Strict" : "Gradual")}   Renew {options.RenewalDays}d";
                }
            }
            catch (Exception ex) { status = ex.Message; }
            if (focus != null) index = Array.FindIndex(entries, e => e.Host.Equals(focus, StringComparison.OrdinalIgnoreCase));
            index = Math.Clamp(index, 0, Math.Max(0, entries.Length - 1));
        }

        void Draw()
        {
            int w = Math.Max(1, Console.WindowWidth - 1), h = Math.Max(1, Console.WindowHeight - 1);
            int header = rotation == null ? 5 : 6;
            page = Math.Max(1, h - 5 - header);
            if (w < 70 || h < 12)
            {
                Line(0, " Enlarge window to 71 x 13. Esc Back", ConsoleColor.Yellow);
                return;
            }
            int start = Math.Max(0, index - page + 1);
            int hostWidth = Math.Clamp(w / 3, 22, 42);
            Line(0, $" CONTROLLER OPTIONS  |  {entries.Length} saved  {marks.Count} marked  |  L Lifetime {options.LifetimeMonths} mo", ConsoleColor.White, true);
            Line(1, " Controller SHA-256    " + capability, ConsoleColor.Cyan);
            Line(2, Protocol.IsPin(owner) ? " " + owner : " T Restore a backup or run wu-fu.exe --init-controller for a new key.", ConsoleColor.White);
            if (rotation != null) Line(3, rotationExpiry, ConsoleColor.Yellow);
            Line(header - 2, "     " + "HOST".PadRight(hostWidth) + "CERT       RDA SHA-256", ConsoleColor.Cyan);
            Line(header - 1, Prompt.Rule(w), ConsoleColor.DarkCyan);
            for (int i = 0; i < page; i++)
            {
                var item = entries.ElementAtOrDefault(start + i);
                if (item == null)
                    Line(header + i, i == 0 ? " No saved RDA fingerprints. Press Insert to pair an agent." : "");
                else
                {
                    string host = item.Host.Length < hostWidth ? item.Host : item.Host[..(hostWidth - 2)] + "…";
                    string mark = marks.Contains(item) ? "[x]" : "[ ]";
                    string state = rotation?.Waiting(item.Host) == true ? "PENDING" : item.Pending != null ? "RENEW RDA" : "ACTIVE";
                    Line(header + i, $" {mark} {host.PadRight(hostWidth)}{state,-11}{item.Fingerprint ?? "Unreadable"}",
                        item.Fingerprint == null || state != "ACTIVE" ? ConsoleColor.Yellow : ConsoleColor.White, index == start + i);
                }
            }
            var focus = entries.ElementAtOrDefault(index);
            Line(h - 5, Prompt.Rule(w), ConsoleColor.DarkCyan);
            Line(h - 4, focus == null ? "" : " " + (inventory.GetValueOrDefault(focus.Host)?.Label ??
                $"{focus.Host}   (outside current inventory)"), ConsoleColor.Cyan);
            Line(h - 3, " " + focus?.Fingerprint, ConsoleColor.White);
            Line(h - 2, " " + (status.Length > 0 ? status : "Space Mark   + All   - Clear   * Invert   R Refresh   Arrows Move"), ConsoleColor.Yellow);
            Line(h - 1, " Ins Add  Del Forget  C Rotate  B Backup  V Verify  T Restore  Esc Back", ConsoleColor.White, true);
        }

        Console.Clear();
        Refresh();
        try
        {
            while (true)
            {
                var input = await Read(Draw, ct);
                if (Options.SaveShortcut(input))
                {
                    status = await options.ConfirmSaveAsync(ct);
                    continue;
                }
                var key = SelectionKeys.Resolve(input);
                if (key == ConsoleKey.Escape) return;
                if (key == null || Console.WindowWidth < 71 || Console.WindowHeight < 13) continue;
                status = "";
                var item = entries.ElementAtOrDefault(index);
                if (SelectionKeys.Apply(key.Value, marks, entries.Where(p => p.Fingerprint != null))) continue;
                try
                {
                    switch (key)
                    {
                        case ConsoleKey.R: Refresh(item?.Host); break;
                        case ConsoleKey.L:
                            var value = await Field("Certificate lifetime", "Lifetime for new controller and RDA certificates (1-120 months)",
                                $"Current certificates keep their expiry. Renewal starts {options.RenewalDays} days before expiry.",
                                options.LifetimeMonths.ToString(), 3, ct, "controller");
                            if (value != null)
                            {
                                options.Edit("certificate_lifetime_months", value);
                                status = $"Lifetime set to {options.LifetimeMonths} months. Use Shift+F9 to keep it.";
                            }
                            break;
                        case ConsoleKey.C:
                            status = await ControllerRotation.Show(options, ct) ?? "Cancelled.";
                            Refresh(item?.Host);
                            break;
                        case ConsoleKey.B or ConsoleKey.V or ConsoleKey.T:
                            string command = key == ConsoleKey.B ? ControllerBackupView.Backup :
                                key == ConsoleKey.V ? ControllerBackupView.Verify : ControllerBackupView.Restore;
                            status = await ControllerBackupView.Run(command, null, ct) ?? "Cancelled.";
                            if (key == ConsoleKey.T) Refresh(item?.Host);
                            break;
                        case ConsoleKey.Insert:
                            var name = await Field("Add a pairing", "Host token or DNS name",
                                "Use the same name as in your inventory.", "", 253, ct, "controller");
                            if (name == null) break;
                            var host = Resolve(name, options);
                            if (host.Ssh != null ? LinuxPairing.Stored(host) != null : Identity.Known(host.Name) != null)
                                throw new InvalidOperationException("Already paired. Use Manage host to verify the connection.");
                            var assessment = await Enroll(host, options, ct);
                            if (assessment == null) break;
                            changed(host, assessment);
                            status = assessment.Message;
                            Refresh(LinuxPairing.Key(host));
                            break;
                        case ConsoleKey.Delete when item != null:
                            var selected = Selected(entries, index, marks);
                            if (await Forget(selected, options, Draw, changed, ct))
                            {
                                status = selected.Length == 1 ? "Forgot one pairing. Agent unchanged."
                                    : $"Forgot {selected.Length} pairings. Agents unchanged.";
                                Refresh();
                            }
                            break;
                        case ConsoleKey.Spacebar when item?.Fingerprint != null:
                            if (!marks.Add(item)) marks.Remove(item);
                            index++;
                            break;
                        case ConsoleKey.UpArrow: index--; break;
                        case ConsoleKey.DownArrow: index++; break;
                        case ConsoleKey.PageUp: index -= page; break;
                        case ConsoleKey.PageDown: index += page; break;
                        case ConsoleKey.Home: index = 0; break;
                        case ConsoleKey.End: index = entries.Length - 1; break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    status = ex.Message;
                    Refresh(item?.Host);
                    if (key == ConsoleKey.C)
                        await ControllerBackupView.Confirm("ROTATION STOPPED", Dashboard.Clean(ex.Message), ct, reviewOnly: true);
                }
                index = Math.Clamp(index, 0, Math.Max(0, entries.Length - 1));
            }
        }
        finally { Console.Clear(); }
    }
}
