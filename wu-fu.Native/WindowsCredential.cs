using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;

namespace WuFu.Native;

internal static partial class WindowsCredential
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Entry
    {
        public uint Flags, Type;
        public string Target;
        public IntPtr Comment;
        public long LastWritten;
        public int BlobSize;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes, Alias;
        public string User;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredWriteW(ref Entry entry, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredReadW(string name, uint type, uint flags, out IntPtr entry);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(IntPtr entry);

    internal static bool Exists(string reference, CredentialKind kind = CredentialKind.Windows)
    {
        var current = Find(reference);
        if (current != null && current.Kind != kind)
            throw new InvalidOperationException($"{reference} is {current.TypeLabel}. Choose a {CredentialInfo.Label(kind)} credential.");
        return current != null;
    }

    internal static NetworkCredential Read(string reference) => ReadAccount(reference, CredentialKind.Windows);
    internal static NetworkCredential ReadSmtp(string reference) => ReadAccount(reference, CredentialKind.Smtp);

    private static NetworkCredential ReadAccount(string reference, CredentialKind kind)
    {
        string target = TargetName(reference, kind);
        if (!CredReadW(target, 1, 0, out var pointer))
            throw new InvalidOperationException(kind == CredentialKind.SshPassword ? $"Missing SSH password credential {reference}." : kind == CredentialKind.Smtp
                ? $"Cannot read SMTP credential {reference}. Run wu-fu.exe --set-smtp-credential {reference} under this account."
                : $"Cannot read Windows credential {target}. Run wu-fu.exe --credentials or --set-credential {reference} under this account.");
        try
        {
            var entry = Marshal.PtrToStructure<Entry>(pointer);
            if (string.IsNullOrWhiteSpace(entry.User) || entry.BlobSize is < 2 or > 2560 || entry.BlobSize % 2 != 0)
                throw new InvalidDataException($"Invalid credential {target}.");
            using var password = new SecureString();
            for (int i = 0; i < entry.BlobSize; i += 2)
                password.AppendChar((char)Marshal.ReadInt16(entry.Blob, i));
            password.MakeReadOnly();
            if (kind != CredentialKind.Windows) return new NetworkCredential(entry.User, password);
            string[] parts = entry.User.Split('\\', 2);
            return parts.Length == 2 ? new NetworkCredential(parts[1], password, parts[0])
                : new NetworkCredential(entry.User, password);
        }
        finally { CredFree(pointer); }
    }

    internal static NetworkCredential SshPassword(string name) => ReadAccount(name, CredentialKind.SshPassword);

    internal static Renci.SshNet.PrivateKeyFile SshKey(CredentialInfo credential, string? passphrase)
    {
        if (credential.Kind != CredentialKind.SshPrivateKey || !CredReadW(credential.Target, 1, 0, out var pointer))
            throw new InvalidOperationException("SSH private key unavailable.");
        byte[]? data = null;
        try
        {
            var entry = Marshal.PtrToStructure<Entry>(pointer);
            if (Info(pointer) != credential || entry.BlobSize is < 1 or > SshPrivateKey.MaxBytes)
                throw new InvalidDataException("SSH key changed or invalid. Reassess the host.");
            data = GC.AllocateArray<byte>(entry.BlobSize, pinned: true);
            Marshal.Copy(entry.Blob, data, 0, data.Length);
            try { return SshPrivateKey.Open(data, passphrase); }
            catch (Exception) { throw new InvalidDataException("Cannot load SSH key. Check format and key_passphrase_credential."); }
        }
        finally
        {
            if (data != null) CryptographicOperations.ZeroMemory(data);
            CredFree(pointer);
        }
    }

    public static void Save(Target host, string user, SecureString password)
        => Save(host.CredentialTarget, user, password);

    internal static void Save(string? target, string user, SecureString password)
    {
        if (target == null || Metadata(target, 1, user, 0) is not { Kind: CredentialKind.Windows } info)
            throw new ArgumentException("Invalid WU-FU credential target.");
        Write(info.Name, info.Kind, user, password, Find(info.Name));
    }

    internal static void Write(string name, CredentialKind kind, string user, SecureString password, CredentialInfo? expected)
    {
        if (kind == CredentialKind.SshPrivateKey || password.Length is < 1 or > 1280)
            throw new ArgumentException("Expected a text credential of 1 to 1280 characters.");
        var blob = Marshal.SecureStringToCoTaskMemUnicode(password);
        try
        {
            WriteBlob(name, kind, user, blob, password.Length * sizeof(char), expected);
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
    }

    internal static void ImportPrivateKey(string name, string user, string path, CredentialInfo? expected)
    {
        // Keep the original file bytes, including encryption and line endings.
        // Avoid string copies, UTF-16 expansion and temporary on-disk files.
        byte[] buffer = GC.AllocateArray<byte>(SshPrivateKey.MaxBytes + 1, pinned: true);
        try
        {
            int size = SshPrivateKey.Load(path, buffer);
            WriteBlob(name, CredentialKind.SshPrivateKey, user, Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0), size, expected);
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static void WriteBlob(string name, CredentialKind kind, string user, IntPtr blob, int size, CredentialInfo? expected)
    {
        if (string.IsNullOrWhiteSpace(user) || user.Length > 513 || user.Any(char.IsControl))
            throw new ArgumentException("Enter a username of up to 513 characters.");
        if (expected != null && expected.Kind != kind)
            throw new InvalidOperationException("That name is used by another credential type.");
        if (Find(name) != expected) throw new IOException("Entry changed. Refresh and review it again.");
        var entry = new Entry
        {
            Type = 1,    // CRED_TYPE_GENERIC
            Persist = 2, // CRED_PERSIST_LOCAL_MACHINE, current user's vault on this machine
            Target = TargetName(name, kind),
            User = user,
            BlobSize = size,
            Blob = blob
        };
        if (!CredWriteW(ref entry, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
