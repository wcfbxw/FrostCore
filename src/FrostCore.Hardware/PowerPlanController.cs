using System.Runtime.InteropServices;

namespace FrostCore.Hardware;

public static class PowerPlanController
{
    private static Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static Guid ProcFreqMax = new("75b0ae3f-bce0-45a7-8c89-c9611c25e100");
    private static Guid ProcFreqMax1 = new("75b0ae3f-bce0-45a7-8c89-c9611c25e101");
    private static Guid ProcThrottleMin = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    private static Guid ProcThrottleMin1 = new("893dee8e-2bef-41e0-89c6-b55d0929964d");
    private static Guid ProcThrottleMax = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    private static Guid ProcThrottleMax1 = new("bc5038f7-23e0-4960-96da-33abaf5935ed");
    private static Guid PerfEpp = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
    private static Guid PerfEpp1 = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6864");

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(
        IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid, out uint acValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(
        IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid, uint acValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteDCValueIndex(
        IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid, uint dcValueIndex);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static (double minGhz, double maxGhz) ReadCurrentFrequencyWindow(
        double maxTurboGhz,
        double baseClockGhz = 3.10,
        double configuredMinGhz = 0)
    {
        if (!TryGetActiveScheme(out Guid scheme))
            return (configuredMinGhz > 0 ? configuredMinGhz : baseClockGhz, maxTurboGhz);

        uint minPct = 100;
        uint maxMhz = 0;

        PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcThrottleMin, out minPct);
        PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcFreqMax, out maxMhz);

        double maxGhz = maxMhz == 0
            ? maxTurboGhz
            : Math.Round(Math.Floor(maxMhz / 100.0) / 10.0, 2);
        maxGhz = Math.Clamp(maxGhz, 0.80, maxTurboGhz);

        if (baseClockGhz < 1.0) baseClockGhz = 3.10;

        double minGhz;
        if (minPct >= 100)
        {
            minGhz = configuredMinGhz >= baseClockGhz - 0.05 && configuredMinGhz <= maxGhz
                ? Math.Round(configuredMinGhz, 2)
                : maxGhz;
        }
        else if (minPct <= 5)
        {
            minGhz = 0.80;
        }
        else
        {
            minGhz = Math.Round((minPct / 100.0) * baseClockGhz, 1);
        }

        minGhz = Math.Clamp(minGhz, 0.80, maxGhz);
        return (minGhz, maxGhz);
    }

    /// <summary>
    /// Strictly enforces the user-configured frequency window without unintended SpeedShift downclocking.
    /// PROCTHROTTLEMIN scales against nominal base clock (100% = Turbo P0 floor), and EPP=0 prevents autonomous frequency drop.
    /// </summary>
    public static bool ApplyFrequencyWindow(
        double minGhz,
        double maxGhz,
        double maxTurboGhz,
        double baseClockGhz = 3.10,
        uint? eppOverride = null,
        bool forceHardwareRefresh = false)
    {
        if (!TryGetActiveScheme(out Guid scheme))
            return false;

        if (baseClockGhz < 1.0) baseClockGhz = 3.10;
        maxGhz = Math.Clamp(maxGhz, 0.80, maxTurboGhz);
        minGhz = Math.Clamp(minGhz, 0.80, maxGhz);

        uint minPct;
        if (minGhz >= baseClockGhz - 0.05)
        {
            // Keep processor in Turbo P-state (>= base clock) with zero downclock below base
            minPct = 100u;
        }
        else if (minGhz <= 0.85)
        {
            minPct = 5u;
        }
        else
        {
            minPct = (uint)Math.Clamp((int)Math.Round((minGhz / baseClockGhz) * 100.0), 5, 99);
        }

        // Compensate +50 MHz for Windows integer division against ACPI 3101 MHz nominal turbo entry
        uint rawMaxMhz = maxGhz >= maxTurboGhz - 0.03
            ? 0u
            : (uint)(Math.Round(maxGhz * 1000.0) + 50);

        // EPP=0 disables autonomous SpeedShift downclocking whenever user specifies a firm floor; only relax if user explicitly chose 0.8GHz
        uint epp = eppOverride ?? (minGhz >= baseClockGhz - 0.05 || Math.Abs(maxGhz - minGhz) <= 0.15
            ? 0u
            : (minGhz <= 0.85 ? 50u : 15u));

        if (forceHardwareRefresh)
        {
            // Nudge ProcThrottleMax 99 -> 100 so Windows intelppm.sys unconditionally re-commits IA32_HWP_REQUEST (0x774) across all cores
            WriteBothAcDc(ref scheme, ref ProcThrottleMax, 99u);
            WriteBothAcDc(ref scheme, ref ProcThrottleMax1, 99u);
            PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        }

        WriteBothAcDc(ref scheme, ref ProcThrottleMax, 100u);
        WriteBothAcDc(ref scheme, ref ProcThrottleMax1, 100u);
        WriteBothAcDc(ref scheme, ref ProcThrottleMin, minPct);
        WriteBothAcDc(ref scheme, ref ProcThrottleMin1, minPct);
        WriteBothAcDc(ref scheme, ref ProcFreqMax, rawMaxMhz);
        WriteBothAcDc(ref scheme, ref ProcFreqMax1, rawMaxMhz);
        WriteBothAcDc(ref scheme, ref PerfEpp, epp);
        WriteBothAcDc(ref scheme, ref PerfEpp1, epp);

        return PowerSetActiveScheme(IntPtr.Zero, ref scheme) == 0;
    }

    private static void WriteBothAcDc(ref Guid scheme, ref Guid setting, uint value)
    {
        PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref setting, value);
        PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref setting, value);
    }

    private static bool TryGetActiveScheme(out Guid scheme)
    {
        scheme = Guid.Empty;
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) != 0 || ptr == IntPtr.Zero)
            return false;
        try
        {
            scheme = Marshal.PtrToStructure<Guid>(ptr);
            return true;
        }
        finally
        {
            LocalFree(ptr);
        }
    }
}
