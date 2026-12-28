using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WuFu.Native;

internal enum CredentialKind { Windows, Smtp, SshPassword, SshPrivateKey }

// The manager displays metadata only. Never copy passwords into list entries.
internal sealed record CredentialInfo(string Name, CredentialKind Kind, string User, long Written)
{
    internal string Target => WindowsCredential.TargetName(Name, Kind);
    internal string TypeLabel => Label(Kind);
    internal static string Label(CredentialKind kind) => kind switch
    {
        CredentialKind.Windows => "Windows",
        CredentialKind.Smtp => "SMTP",
        CredentialKind.SshPassword => "SSH password",
        CredentialKind.SshPrivateKey => "SSH private key",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

internal static partial class WindowsCredential
{
    private const string Prefix = "wu-fu/";
    private static string TargetPrefix(CredentialKind kind) => kind switch
    {
        CredentialKind.Windows => Prefix,
        CredentialKind.Smtp => Prefix + "smtp/",
        CredentialKind.SshPassword => Prefix + "ssh-password/",
        CredentialKind.SshPrivateKey => Prefix + "ssh-private/",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static string TargetName(string name, CredentialKind kind) => Options.IsCredential(name)
        ? TargetPrefix(kind) + name : throw new ArgumentException("Invalid WU-FU credential name.");

    internal static CredentialInfo? Metadata(string target, uint type, string user, long written)
    {
        if (type != 1) return null;
        foreach (var kind in Enum.GetValues<CredentialKind>())
        {
            string prefix = TargetPrefix(kind);
            if (target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && Options.IsCredential(target[prefix.Length..]))
                return new(target[prefix.Length..], kind, user, written);
        }
        return null;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredEnumerateW(string filter, uint flags, out uint count, out IntPtr entries);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredDeleteW(string name, uint type, uint flags);

    private static CredentialInfo? Info(IntPtr pointer)
    {
        var entry = Marshal.PtrToStructure<Entry>(pointer);
        return Metadata(entry.Target, entry.Type, entry.User ?? "", entry.LastWritten);
    }

    internal static CredentialInfo[] List()
    {
        if (!CredEnumerateW(Prefix + "*", 0, out uint count, out var entries))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 1168) return [];
            throw new Win32Exception(error);
        }
        try
        {
            var result = new List<CredentialInfo>();
            for (int i = 0; i < count; i++)
                if (Info(Marshal.ReadIntPtr(entries, i * IntPtr.Size)) is { } item) result.Add(item);
            return result.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        finally { CredFree(entries); }
    }

    internal static CredentialInfo? Find(string reference)
    {
        foreach (var kind in Enum.GetValues<CredentialKind>())
        {
            if (CredReadW(TargetName(reference, kind), 1, 0, out var pointer))
            {
                try { return Info(pointer) ?? throw new InvalidDataException("Invalid WU-FU credential metadata."); }
                finally { CredFree(pointer); }
            }
            int error = Marshal.GetLastWin32Error();
            if (error != 1168) throw new Win32Exception(error);
        }
        return null;
    }

    internal static void Delete(CredentialInfo expected)
    {
        if (Find(expected.Name) != expected) throw new IOException("Entry changed. Refresh and review it again.");
        if (!CredDeleteW(expected.Target, 1, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
