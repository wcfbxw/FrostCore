using System.Runtime.InteropServices;

namespace FrostCore.Hardware;

public static class PowerPlanController
{
    private static Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static Guid ProcFreqMax = new("75b0ae3f-bce0-45a7-8c89-c9611c25e100");
    private static Guid ProcThrottleMin = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    private static Guid PerfEpp = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");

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

    public static (double minGhz, double maxGhz) ReadCurrentFrequencyWindow(double maxTurboGhz)
    {
        if (!TryGetActiveScheme(out Guid scheme))
            return (0.80, maxTurboGhz);

        uint minPct = 5;
        uint maxMhz = 0;

        PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcThrottleMin, out minPct);
        PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcFreqMax, out maxMhz);

        double minGhz = minPct <= 5
            ? 0.80
            : Math.Round((minPct / 100.0) * maxTurboGhz, 1);

        double maxGhz = maxMhz == 0
            ? maxTurboGhz
            : Math.Round(Math.Floor(maxMhz / 100.0) / 10.0, 2);

        maxGhz = Math.Clamp(maxGhz, 0.80, maxTurboGhz);
        minGhz = Math.Clamp(minGhz, 0.80, maxGhz);
        return (minGhz, maxGhz);
    }

    /// <summary>
    /// Applies exact frequency floor and ceiling via Windows SpeedShift / P-State policy,
    /// automatically compensating for Intel ACPI 3101 MHz integer truncation (+50 MHz).
    /// </summary>
    public static bool ApplyFrequencyWindow(double minGhz, double maxGhz, double maxTurboGhz, uint? eppOverride = null)
    {
        if (!TryGetActiveScheme(out Guid scheme))
            return false;

        maxGhz = Math.Clamp(maxGhz, 1.20, maxTurboGhz);
        minGhz = Math.Clamp(minGhz, 0.80, maxGhz);

        uint acMinPct = minGhz <= 0.85
            ? 5u
            : (uint)Math.Clamp((int)Math.Round((minGhz / maxTurboGhz) * 100.0), 5, 100);

        // Compensate +50 MHz for Windows integer division against ACPI 3101 MHz nominal turbo entry
        uint rawMaxMhz = maxGhz >= maxTurboGhz - 0.03
            ? 0u
            : (uint)(Math.Round(maxGhz * 1000.0) + 50);

        PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcThrottleMin, acMinPct);
        PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcThrottleMin, 5u);

        PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcFreqMax, rawMaxMhz);
        PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcFreqMax, rawMaxMhz);

        if (eppOverride.HasValue)
        {
            PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref PerfEpp, eppOverride.Value);
        }

        return PowerSetActiveScheme(IntPtr.Zero, ref scheme) == 0;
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
