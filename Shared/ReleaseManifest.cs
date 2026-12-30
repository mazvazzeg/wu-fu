using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WuFu;

// The signature covers the exact ASCII bytes including the release, length and
// both role-specific filenames. No paths or verification keys come from the peer.
internal sealed record ReleaseProof(byte[] Manifest, byte[] Signature)
{
    internal const string Name = "wu-fu-sha256sums.txt";
    internal const string SignatureName = Name + ".sig";
    internal const int MaximumSize = 128 * 1024 * 1024;
    internal static readonly string[] TrustedKeys = LoadKeys();

    private static string[] LoadKeys()
    {
        using var reader = new StreamReader(typeof(ReleaseProof).Assembly.GetManifestResourceStream("ReleaseKeys.txt")!);
        return reader.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    internal static ReleaseProof Read(string folder)
    {
        byte[] ReadFile(string name, int maximum)
        {
            using var file = File.OpenRead(Path.Combine(folder, name));
            if (file.Length <= 0 || file.Length > maximum) throw new InvalidDataException($"Invalid {name} length.");
            byte[] data = new byte[file.Length];
            file.ReadExactly(data);
            return data;
        }
        return new(ReadFile(Name, 512), ReadFile(SignatureName, 64));
    }

    internal ReleaseManifest Verify() => Verify(TrustedKeys);

    internal ReleaseManifest Verify(IEnumerable<string> keys)
    {
        if (Manifest is not { Length: > 0 and <= 512 } || Signature is not { Length: 64 } ||
            !keys.Any(ValidSignature))
            throw new InvalidDataException("Invalid WU-FU release signature. Restore a trusted release or check the signing key.");
        var match = Regex.Match(Encoding.ASCII.GetString(Manifest),
            @"\A# WU-FU ([0-9]+\.[0-9]+\.[0-9]+\.[0-9]+) win-x64 ([0-9]+)\n([A-F0-9]{64})  wu-fu\.exe\n([A-F0-9]{64})  wu-fu-rda\.exe\n\z");
        if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var version) ||
            version.ToString() != match.Groups[1].Value || !int.TryParse(match.Groups[2].Value, out var length) ||
            length is <= 0 or > MaximumSize)
            throw new InvalidDataException("Malformed WU-FU release manifest.");
        return new(version, length, match.Groups[3].Value, match.Groups[4].Value);
    }

    private bool ValidSignature(string encoded)
    {
        using var key = ECDsa.Create();
        byte[] publicKey = Convert.FromBase64String(encoded);
        key.ImportSubjectPublicKeyInfo(publicKey, out int used);
        return used == publicKey.Length && key.KeySize == 256 &&
            key.VerifyData(Manifest, Signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    internal static async Task VerifySelf(bool agent)
    {
        var manifest = Read(AppContext.BaseDirectory).Verify();
        await manifest.CheckFile(Environment.ProcessPath!, agent, default);
        if (manifest.Version != Build.AgentVersion) throw new InvalidDataException("Release version mismatch.");
    }
}

internal sealed record ReleaseManifest(Version Version, int Length, string ControllerHash, string AgentHash)
{
    internal async Task CheckFile(string path, bool agent, CancellationToken ct)
    {
        using var stream = File.OpenRead(path);
        if ((agent && stream.Length != Length) ||
            Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)) != (agent ? AgentHash : ControllerHash))
            throw new InvalidDataException($"Checksum mismatch for {Path.GetFileName(path)}. Restore the signed release.");
        if (FileVersionInfo.GetVersionInfo(path).FileVersion != Version.ToString())
            throw new InvalidDataException("Executable version does not match signed release.");
    }

    internal void RequireNewer(Version installed)
    {
        if (Version <= installed) throw new InvalidDataException("Only a strictly newer signed RDA can be installed.");
    }
}
