namespace WuFu;

internal enum RestorePolicy { Off, BestEffort, Required }
internal sealed record RestoreOutcome(bool Created, string Detail, bool Blocked = false);

internal static partial class WindowsUpdate
{
    // Use the local Windows SystemRestore provider only. Never change System
    // Protection settings or the OS restore-point creation frequency.
    private static RestoreOutcome CreateRestorePoint()
    {
        using var scope = new ComScope();
        object Get(object obj, string name, params object[] args) => scope.Keep(Call(obj, name, args));
        object Property(object obj, string name) => Get(Get(obj, "Properties_"), "Item", name);
        object Value(object obj, string name) => Call(Property(obj, name), "Value");
        var locator = scope.Create("WbemScripting.SWbemLocator");
        var system = Get(locator, "ConnectServer", ".", @"root\cimv2");
        var os = Get(Get(system, "ExecQuery", "SELECT ProductType FROM Win32_OperatingSystem"), "ItemIndex", 0);
        if (Convert.ToInt32(Value(os, "ProductType")) != 1)
            return new(false, "Unsupported on Windows Server, including domain controllers.");

        var services = Get(locator, "ConnectServer", ".", @"root\default");
        const string type = "SystemRestore", method = "CreateRestorePoint";
        var definition = Get(Get(Get(services, "Get", type), "Methods_"), "Item", method);
        var input = Get(Get(definition, "InParameters"), "SpawnInstance_");
        string description = $"WU-FU before updates {DateTime.UtcNow:yyyyMMdd-HHmmss} {Guid.NewGuid():N}";
        Set(Property(input, "Description"), "Value", description);
        Set(Property(input, "RestorePointType"), "Value", 12); // MODIFY_SETTINGS
        void Invoke(int eventType)
        {
            Set(Property(input, "EventType"), "Value", eventType);
            var result = Get(services, "ExecMethod", type, method, input);
            long code = Convert.ToInt64(Value(result, "ReturnValue"));
            if (code != 0) throw new InvalidOperationException($"System Restore failed (0x{code:X8}).");
        }
        Invoke(100); // BEGIN_SYSTEM_CHANGE
        Invoke(101); // END_SYSTEM_CHANGE
        // Windows can return success when a prior point suppresses creation.
        var points = Get(services, "ExecQuery", $"SELECT SequenceNumber FROM SystemRestore WHERE Description='{description}'");
        if (Convert.ToInt32(Call(points, "Count")) != 1)
            return new(false, "No new point verified. Check System Protection and Windows creation frequency.");
        var number = Value(Get(points, "ItemIndex", 0), "SequenceNumber");
        return new(true, $"Created #{number} | {description}");
    }
}
