using System.Diagnostics;

namespace WuFu.Rda;

// Only the installed service supplies the production root, trust anchors and
// maintenance operation. No peer-supplied path, arguments or script are used.
internal sealed class AgentUpgrade(Version installed, string[] trusted, string root,
    Func<string, ReleaseManifest, string, string, Task> handoff)
{
    internal static AgentUpgrade Installed() => new(Build.AgentVersion, ReleaseProof.TrustedKeys,
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StartUpgrade);

    private static Task StartUpgrade(string stage, ReleaseManifest manifest, string owner, string agent)
    {
        var config = LocalInstall.ReadInstalled(AppContext.BaseDirectory);
        if (config.Owner != owner || config.Agent != agent)
            throw new InvalidDataException("Agent identity changed. Inspect the installation.");
        // The helper comes from the running, trusted RDA. It rechecks the
        // hash and service under the enrollment mutex, then stops this process.
        var start = LocalInstall.SetupProcess("Upgrade", config, manifest.Version.ToString(), manifest.AgentHash);
        start.Environment["WF_STAGE"] = stage;
        start.Environment["WF_HANDOFF"] = "1";
        start.StandardOutputEncoding = start.StandardErrorEncoding = null;
        start.RedirectStandardOutput = start.RedirectStandardError = false;
        start.WorkingDirectory = Environment.SystemDirectory;
        var process = Process.Start(start) ?? throw new IOException("Cannot start RDA upgrade.");
        return Observe(process);

        static async Task Observe(Process process)
        {
            using (process) await process.WaitForExitAsync();
        }
    }

    internal sealed record Handoff(Task Completion);

    internal async Task<Handoff> Receive(Stream tls, string owner, string agent, CancellationToken ct)
    {
        var proof = await Protocol.Read(tls, Wire.Default.ReleaseProof, 2 * ReleaseProof.MaximumManifest, ct);
        var manifest = proof.Verify(trusted);
        manifest.RequireNewer(installed);
        var stage = Path.Combine(root, "wu-fu-stage-" + Guid.NewGuid().ToString("N"));
        var exe = Path.Combine(stage, "wu-fu-rda.exe");
        Directory.CreateDirectory(stage);
        if ((File.GetAttributes(stage) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Redirected staging directory.");
        bool started = false;
        try
        {
            using (var output = new FileStream(exe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await Protocol.Send(tls, new Reply(Build.FileVersion, Progress: "send-rda"), Wire.Default.Reply, ct);
                byte[] buffer = new byte[64 * 1024];
                int remaining = manifest.Length;
                while (remaining > 0)
                {
                    int count = await tls.ReadAsync(buffer.AsMemory(0, Math.Min(remaining, buffer.Length)), ct);
                    if (count == 0) throw new EndOfStreamException("Incomplete RDA transfer.");
                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                    remaining -= count;
                }
                output.Flush(true);
            }
            await manifest.CheckFile(exe, true, ct);
            await File.WriteAllBytesAsync(Path.Combine(stage, ReleaseProof.Name), proof.Manifest, ct);
            await File.WriteAllBytesAsync(Path.Combine(stage, ReleaseProof.SignatureName), proof.Signature, ct);
            ct.ThrowIfCancellationRequested();
            var completion = handoff(stage, manifest, owner, agent);
            started = true;
            return new(completion);
        }
        finally
        {
            if (!started)
            {
                File.Delete(exe);
                File.Delete(Path.Combine(stage, ReleaseProof.Name));
                File.Delete(Path.Combine(stage, ReleaseProof.SignatureName));
                Directory.Delete(stage);
            }
        }
    }
}
