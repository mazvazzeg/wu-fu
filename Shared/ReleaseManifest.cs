using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WuFu;

// The first three lines are also the exact proof expected by older Windows RDAs.
// Only hashes for fixed, locally selected payload names are used as deployment inputs.
internal sealed record ReleaseProof(byte[] Manifest, byte[] Signature)
{
    internal const string Name = "wu-fu-sha256sums.txt";
    internal const string SignatureName = Name + ".sig";
    internal const int MaximumSize = 128 * 1024 * 1024;
    internal const int MaximumManifest = 8192;
    internal const string LinuxX64 = "wu-fu-rda-linux-x64";
    private const string Compatibility = "# Windows-upgrade-signature ";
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
        return new(ReadFile(Name, MaximumManifest), ReadFile(SignatureName, 64));
    }

    internal ReleaseManifest Verify() => Verify(TrustedKeys);

    internal ReleaseManifest Verify(IEnumerable<string> keys)
    {
        if (Manifest is not { Length: > 0 and <= MaximumManifest } || Signature is not { Length: 64 } ||
            keys.FirstOrDefault(ValidSignature) is not { } signer)
            throw new InvalidDataException("Invalid WU-FU release signature. Restore a trusted release or check the signing key.");
        var text = Encoding.ASCII.GetString(Manifest);
        var match = Regex.Match(text,
            @"\A# WU-FU ([0-9]+\.[0-9]+\.[0-9]+\.[0-9]+) win-x64 ([0-9]+)\n([A-F0-9]{64})  wu-fu\.exe\n([A-F0-9]{64})  wu-fu-rda\.exe\n");
        if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var version) ||
            version.ToString() != match.Groups[1].Value || !int.TryParse(match.Groups[2].Value, out var length) ||
            length is <= 0 or > MaximumSize)
            throw new InvalidDataException("Malformed WU-FU release manifest.");
        var result = new ReleaseManifest(version, length, match.Groups[3].Value, match.Groups[4].Value);
        if (match.Length == text.Length) return result;

        var lines = text[match.Length..].Split('\n');
        if (lines.Length < 3 || lines[^1] != "" || !lines[^2].StartsWith(Compatibility, StringComparison.Ordinal))
            throw new InvalidDataException("Malformed unified WU-FU manifest.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        string? linuxHash = null;
        foreach (var line in lines[..^2])
        {
            var entry = Regex.Match(line, @"\A([A-F0-9]{64})  (wu-fu-rda-[a-z0-9]+(?:-[a-z0-9]+)*)\z");
            if (!entry.Success || !names.Add(entry.Groups[2].Value))
                throw new InvalidDataException("Invalid or duplicate RDA payload.");
            if (entry.Groups[2].Value == LinuxX64) linuxHash = entry.Groups[1].Value;
        }
        if (linuxHash == null) throw new InvalidDataException("Missing Linux x64 RDA checksum.");
        string encoded = lines[^2][Compatibility.Length..];
        var signature = new byte[64];
        if (!Convert.TryFromBase64String(encoded, signature, out int used) || used != signature.Length ||
            Convert.ToBase64String(signature) != encoded ||
            !new ReleaseProof(Manifest[..match.Length], signature).ValidSignature(signer))
            throw new InvalidDataException("Invalid Windows upgrade signature.");
        return result with { LinuxHash = linuxHash, WindowsProof = new(Manifest[..match.Length], signature) };
    }

    private bool ValidSignature(string encoded)
    {
        using var key = ECDsa.Create();
        byte[] publicKey = Convert.FromBase64String(encoded);
        key.ImportSubjectPublicKeyInfo(publicKey, out int used);
        return used == publicKey.Length && key.KeySize == 256 &&
            key.VerifyData(Manifest, Signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    internal static async Task<ReleaseManifest> VerifySelf(bool agent)
    {
        var manifest = Read(AppContext.BaseDirectory).Verify();
        await manifest.CheckFile(Environment.ProcessPath!, agent, default);
        if (manifest.Version != Build.AgentVersion) throw new InvalidDataException("Release version mismatch.");
        if (!agent && manifest.LinuxHash == null) throw new InvalidDataException("The controller requires the unified release manifest.");
        return manifest;
    }
}

internal sealed record ReleaseManifest(Version Version, int Length, string ControllerHash, string AgentHash)
{
    internal string? LinuxHash { get; init; }
    internal ReleaseProof? WindowsProof { get; init; }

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
