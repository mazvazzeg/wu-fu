using WuFu;
using WuFu.Native;

internal static class BootTests
{
    internal static async Task Run(Action<bool, string> check)
    {
        const string message = "A system shutdown is in progress. (0x8007045B) (0x8007045B)";
        var before = new BootMarker("boot 1", Guid.NewGuid());
        var second = new BootMarker("boot 2", Guid.NewGuid());
        var third = new BootMarker("boot 3", Guid.NewGuid());
        var logs = new List<string>();
        var seen = new List<BootMarker>();
        var limit = TimeSpan.FromSeconds(2);
        var interval = TimeSpan.FromMilliseconds(1);
        var good = new ScanResult([], false, RestartVerified: true);
        int reads = 0;
        var result = await Remote.VerifyStableBoot(before, _ => ++reads switch
        {
            1 => Task.FromResult(before),
            2 => throw new IOException("host down"),
            3 => Task.FromResult(second),
            _ => Task.FromResult(third)
        }, (boot, _) =>
        {
            seen.Add(boot);
            return Task.FromResult(boot == before ? good with { Error = message } :
                boot == second ? good with { Warning = "stale scan" } : good);
        }, limit, interval, logs.Add, default);
        check(seen.SequenceEqual([before, second, third]) && result == good &&
            logs.Any(s => s.Contains("0x8007045B")) && logs.Count(s => s.Contains("Additional Windows reboot")) == 2,
            "shutdown and boot change during rescan both rerun verification before accepting scan");
        check(WindowsRestart.InProgress(Protocol.Error(new System.ComponentModel.Win32Exception(1115))) &&
            !WindowsRestart.InProgress("0x80070005") &&
            Protocol.Error(new System.Runtime.InteropServices.COMException("Shutdown (0x8007045B)", unchecked((int)0x8007045B)))
                == "Shutdown (0x8007045B)", "localized shutdown code recognized without duplicating HRESULT");
        try
        {
            await Remote.VerifyStableBoot(before, _ => Task.FromResult(before),
                (_, _) => Task.FromResult(good with { Error = message }), TimeSpan.FromMilliseconds(55), interval, logs.Add, default);
            throw new Exception("unchanged boot incorrectly accepted");
        }
        catch (TimeoutException) { check(true, "shutdown without new boot times out"); }
        try
        {
            await Remote.VerifyStableBoot(before, _ => throw new Remote.IdentityFailure(),
                (_, _) => Task.FromResult(good), limit, interval, logs.Add, default);
            throw new Exception("untrusted agent accepted");
        }
        catch (Remote.IdentityFailure) { check(true, "changed certificate fails during final boot check"); }
        int attempts = 0;
        try
        {
            await Remote.VerifyStableBoot(before, _ => Task.FromResult(second),
                (_, _) => { attempts++; throw new TimeoutException("DC health"); }, limit, interval, logs.Add, default);
        }
        catch (TimeoutException) { check(attempts == 1, "health timeout is not retried as a second reboot"); }
    }
}
