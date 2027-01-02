using System.Text.RegularExpressions;

namespace WuFu.Native;

// Extract only recognized fields. A maintainer script can print arbitrary
// terminal text, environment variables, repository credentials or secrets.
internal static partial class AptDiagnostics
{
    internal static string? Explain(string line)
    {
        if (line.Length is 0 or > 2048 || line.Any(char.IsControl)) return null;
        if (InitrdRepair.Explain(line) is { } reason) return "initrd | " + reason;
        if (line.Contains("Bad file descriptor", StringComparison.OrdinalIgnoreCase))
            return "dpkg | Bad file descriptor in package script.";
        if (line.Contains("No space left on device", StringComparison.OrdinalIgnoreCase))
            return "dpkg | No space left on device. Check /boot, temporary space and inodes.";
        if (line.StartsWith("dpkg: error processing package ") && Package().Match(line) is { Success: true } package)
            return "dpkg | Configuration failed for " + package.Groups[1].Value;
        if (PostInstall().Match(line) is { Success: true } post)
            return $"dpkg | {post.Groups[1].Value} post-installation script exited {post.Groups[2].Value}";
        if (Hook().Match(line) is { Success: true } hook)
            return $"dpkg | {hook.Groups[1].Value} exited {hook.Groups[2].Value}";
        if (Image().Match(line) is { Success: true } image)
            return $"update-initramfs | {image.Groups[1].Value} {image.Groups[2].Value}";
        if (line.StartsWith("update-initramfs: failed") || line.StartsWith("E: mkinitramfs failure"))
            return "dpkg | initramfs generation failed.";
        return null;
    }

    private const string Name = @"([a-z0-9][a-z0-9+.-]{0,150}(?::[a-z0-9-]+)?)";
    [GeneratedRegex(@"^dpkg: error processing package " + Name + @" \(--configure\)")]
    private static partial Regex Package();
    [GeneratedRegex(@"^(?:pmerror:\S+?:[0-9.]+:)?installed " + Name + @" package post-installation script subprocess returned error exit status ([0-9]{1,3})$")]
    private static partial Regex PostInstall();
    [GeneratedRegex(@"^run-parts: (/(?:etc/kernel/postinst\.d|usr/share/initramfs-tools/hooks)/[a-zA-Z0-9_.-]+) exited with return code ([0-9]{1,3})$")]
    private static partial Regex Hook();
    [GeneratedRegex(@"^update-initramfs: (Generating|failed for) (/boot/initrd\.img-[a-zA-Z0-9+_.-]+)(?: |$)")]
    private static partial Regex Image();
}
