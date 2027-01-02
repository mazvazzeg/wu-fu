using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace WuFu.Native;

internal static class SshPrivateKey
{
    internal const int MaxBytes = 2560;

    internal static Renci.SshNet.PrivateKeyFile Open(byte[] data, string? passphrase)
    {
        // SSH.NET can read encrypted OpenSSH keys directly. Normalize .NET encrypted
        // PKCS#8 keys in memory when their encryption format isn't supported.
        using var stream = new MemoryStream(data, writable: false);
        try { return new Renci.SshNet.PrivateKeyFile(stream, passphrase); }
        catch when (passphrase != null && data.AsSpan().StartsWith("-----BEGIN ENCRYPTED PRIVATE KEY-----"u8))
        {
            Span<char> pem = GC.AllocateArray<char>(data.Length, pinned: true);
            byte[]? der = null, bytes = null;
            char[]? plain = null;
            try
            {
                Encoding.ASCII.GetChars(data, pem);
                try
                {
                    using var ec = ECDsa.Create();
                    ec.ImportFromEncryptedPem(pem, passphrase);
                    der = ec.ExportECPrivateKey();
                    plain = PemEncoding.Write("EC PRIVATE KEY", der);
                }
                catch (CryptographicException)
                {
                    using var rsa = RSA.Create();
                    rsa.ImportFromEncryptedPem(pem, passphrase);
                    der = rsa.ExportRSAPrivateKey();
                    plain = PemEncoding.Write("RSA PRIVATE KEY", der);
                }
                bytes = Encoding.ASCII.GetBytes(plain);
                using var decoded = new MemoryStream(bytes, writable: false);
                return new Renci.SshNet.PrivateKeyFile(decoded);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(pem));
                if (der != null) CryptographicOperations.ZeroMemory(der);
                if (bytes != null) CryptographicOperations.ZeroMemory(bytes);
                if (plain != null) CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(plain.AsSpan()));
            }
        }
    }

    internal static int Load(string input, Span<byte> buffer)
    {
        string path = input.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path.AsSpan(2).Contains(':') || path.EndsWith(".pub", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Enter a local drive path to the SSH private key file, without .pub.");
        if (new DriveInfo(path[..3]).DriveType == DriveType.Network ||
            (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new ArgumentException("Choose a regular file on a local drive.");

        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
        int size = file.ReadAtLeast(buffer, MaxBytes + 1, throwOnEndOfStream: false);
        if (size > MaxBytes) throw new InvalidDataException("SSH private key exceeds the 2560-byte vault limit. Nothing saved.");
        Validate(buffer[..size]);
        return size;
    }

    private static InvalidDataException Invalid() =>
        new("Expected one OpenSSH or PEM private key. Check the file format.");

    // Validate the container without decrypting a key or prompting for its passphrase.
    internal static void Validate(ReadOnlySpan<byte> file)
    {
        if (file.Length is 0 or > MaxBytes || !Ascii.IsValid(file)) throw Invalid();
        Span<char> text = stackalloc char[file.Length];
        Span<byte> decoded = stackalloc byte[file.Length];
        try
        {
            Encoding.ASCII.GetChars(file, text);
            ReadOnlySpan<char> pem = text.Trim();
            if (!PemEncoding.TryFind(pem, out var fields) || pem[fields.Location].Length != pem.Length ||
                !Convert.TryFromBase64Chars(pem[fields.Base64Data], decoded, out int size)) throw Invalid();
            var label = pem[fields.Label];
            var data = decoded[..size];
            if (label is "OPENSSH PRIVATE KEY") ValidateOpenSsh(data);
            else if (label is "PRIVATE KEY" or "ENCRYPTED PRIVATE KEY" or "RSA PRIVATE KEY" or "EC PRIVATE KEY")
                ValidateDer(data, label);
            else throw Invalid();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded);
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(text));
        }
    }

    private static void ValidateDer(ReadOnlySpan<byte> data, ReadOnlySpan<char> label)
    {
        const AsnEncodingRules rules = AsnEncodingRules.DER;
        try
        {
            AsnDecoder.ReadSequence(data, rules, out int offset, out int length, out int consumed);
            if (consumed != data.Length) throw Invalid();
            var fields = data.Slice(offset, length);
            if (label is not "ENCRYPTED PRIVATE KEY")
            {
                AsnDecoder.ReadIntegerBytes(fields, rules, out consumed);
                fields = fields[consumed..];
            }
            if (label is "RSA PRIVATE KEY")
            {
                for (int i = 0; i < 8; i++)
                {
                    AsnDecoder.ReadIntegerBytes(fields, rules, out consumed);
                    fields = fields[consumed..];
                }
                return;
            }
            if (label is not "EC PRIVATE KEY")
            {
                AsnDecoder.ReadSequence(fields, rules, out _, out _, out consumed);
                fields = fields[consumed..];
            }
            if (!AsnDecoder.TryReadPrimitiveOctetString(fields, rules, out var key, out _) || key.IsEmpty)
                throw Invalid();
        }
        catch (AsnContentException) { throw Invalid(); }
    }

    private static void ValidateOpenSsh(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> magic = "openssh-key-v1\0"u8;
        if (!data.StartsWith(magic)) throw Invalid();
        data = data[magic.Length..];
        var cipher = Field(ref data);
        var kdf = Field(ref data);
        var parameters = Field(ref data);
        if (cipher.IsEmpty || kdf.IsEmpty || !data.StartsWith("\0\0\0\u0001"u8)) throw Invalid();
        data = data[4..];
        if (Field(ref data).IsEmpty || Field(ref data).Length < 16) throw Invalid();
        // Authenticated ciphers can append a 16-byte tag.
        if (cipher.SequenceEqual("none"u8))
        {
            if (!kdf.SequenceEqual("none"u8) || !parameters.IsEmpty || !data.IsEmpty) throw Invalid();
        }
        else if (parameters.IsEmpty || data.Length is not (0 or 16)) throw Invalid();
    }

    private static ReadOnlySpan<byte> Field(ref ReadOnlySpan<byte> data)
    {
        if (!BinaryPrimitives.TryReadUInt32BigEndian(data, out uint size) || size > data.Length - 4)
            throw Invalid();
        var field = data.Slice(4, (int)size);
        data = data[(4 + (int)size)..];
        return field;
    }
}
