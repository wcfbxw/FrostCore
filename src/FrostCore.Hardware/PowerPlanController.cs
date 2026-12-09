using System.Runtime.InteropServices;
using FrostCore.Shared;

namespace FrostCore.Hardware;

public static class PowerPlanController
{
    private static Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static Guid ProcFreqMax = new("75b0ae3f-bce0-45a7-8c89-c9611c25e100");   // Efficiency Class 0 (All cores on non-hybrid, E-cores on Intel Hybrid)
    private static Guid ProcFreqMax1 = new("75b0ae3f-bce0-45a7-8c89-c9611c25e101");  // Efficiency Class 1 (P-cores on Intel 12th+ Hybrid)
    private static Guid ProcThrottleMin = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    private static Guid ProcThrottleMin1 = new("893dee8e-2bef-41e0-89c6-b55d0929964d");
    private static Guid ProcThrottleMax = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    private static Guid ProcThrottleMax1 = new("bc5038f7-23e0-4960-96da-33abaf5935ed");
    private static Guid PerfEpp = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
    private static Guid PerfEpp1 = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6864");
    private static Guid PerfBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");

    // Windows 11 Power Mode Overlay GUID for "Best Power Efficiency" (blocks custom PROCFREQMAX/PROCFREQMAX1 caps when active)
    private static readonly Guid BestEfficiencyOverlay = new("961cc777-2547-4f9d-8174-7d86181b8a7a");

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid overlaySchemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveOverlayScheme(Guid overlaySchemeGuid);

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
        double configuredMinGhz = 0,
        bool isHybridCpu = false)
    {
        if (baseClockGhz < 1.0) baseClockGhz = 3.10;
        if (!TryGetActiveScheme(out Guid scheme))
            return (configuredMinGhz > 0 ? configuredMinGhz : baseClockGhz, maxTurboGhz);

        uint minPct0 = 100, minPct1 = 100;
        uint maxMhz0 = 0, maxMhz1 = 0;

        uint rcMin0 = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcThrottleMin, out minPct0);
        uint rcMin1 = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcThrottleMin1, out minPct1);
        uint rcMax0 = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcFreqMax, out maxMhz0);
        uint rcMax1 = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcFreqMax1, out maxMhz1);

        // On Intel 12th+ Hybrid CPUs (P-core = Class 1, E-core = Class 0), Class 1 (ProcFreqMax1) governs P-core max clock!
        uint effectiveMaxMhz = (isHybridCpu && rcMax1 == 0)
            ? maxMhz1
            : (rcMax1 == 0 && maxMhz1 > maxMhz0 ? maxMhz1 : (rcMax0 == 0 ? maxMhz0 : 0));

        uint throttleMax = 100;
        if (isHybridCpu && PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcThrottleMax1, out uint tMax1) == 0)
            throttleMax = tMax1;
        else if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref SubProcessor, ref ProcThrottleMax, out uint tMax0) == 0)
            throttleMax = tMax0;

        double maxGhz;
        if (throttleMax < 100)
        {
            maxGhz = Math.Round((throttleMax / 100.0) * baseClockGhz, 2);
            if (effectiveMaxMhz > 0)
                maxGhz = Math.Min(maxGhz, Math.Round(Math.Floor(effectiveMaxMhz / 100.0) / 10.0, 2));
        }
        else
        {
            maxGhz = effectiveMaxMhz == 0
                ? maxTurboGhz
                : Math.Round(Math.Floor(effectiveMaxMhz / 100.0) / 10.0, 2);
        }
        maxGhz = Math.Clamp(maxGhz, 0.80, maxTurboGhz);

        uint minPct = (isHybridCpu && rcMin1 == 0) ? minPct1 : (rcMin0 == 0 ? minPct0 : 100);
        double minGhz;
        if (minPct >= 100)
        {
            minGhz = configuredMinGhz >= baseClockGhz - 0.05 && configuredMinGhz <= maxGhz
                ? Math.Round(configuredMinGhz, 2)
                : Math.Min(baseClockGhz, maxGhz);
        }
        else if (minPct <= 5)
        {
            minGhz = 0.80;
        }
        else
        {
            minGhz = Math.Round((minPct / 100.0) * baseClockGhz, 2);
        }

        minGhz = Math.Clamp(minGhz, 0.80, maxGhz);
        return (minGhz, maxGhz);
    }

    /// <summary>
    /// Enforces the user-configured frequency window across both P-Cores (Class 1) and E-Cores / Standard Cores (Class 0),
    /// clearing interfering Windows 11 Efficiency Overlays and syncing PERFBOOSTMODE + PROCTHROTTLEMAX + PROCFREQMAX/1.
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
        double ceilingGhz = Math.Max(maxTurboGhz, maxGhz);
        maxGhz = Math.Clamp(maxGhz, 0.80, ceilingGhz);
        minGhz = Math.Clamp(minGhz, 0.80, maxGhz);

        // Clear Windows 11 "Best Power Efficiency" overlay if active, as it overrides custom PROCFREQMAX/PROCFREQMAX1 caps
        try
        {
            if (PowerGetEffectiveOverlayScheme(out Guid activeOverlay) == 0 && activeOverlay == BestEfficiencyOverlay)
            {
                _ = PowerSetActiveOverlayScheme(Guid.Empty);
                FrostLogger.Info("PowerPlan", "Cleared Windows 11 Best Power Efficiency overlay so custom CPU frequency cap takes effect.");
            }
        }
        catch
        {
            // Older Windows 10 builds without overlay APIs ignore safely
        }

        uint minPct;
        if (minGhz >= baseClockGhz - 0.05)
        {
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

        bool allowTurbo = maxGhz > baseClockGhz + 0.03;
        uint maxPct = allowTurbo
            ? 100u
            : (uint)Math.Clamp((int)Math.Round((maxGhz / baseClockGhz) * 100.0), 5, 100);
        minPct = Math.Min(minPct, maxPct);

        // Compensate +50 MHz for Windows integer division against ACPI nominal+1 MHz turbo entry
        uint rawMaxMhz = maxGhz >= maxTurboGhz - 0.03
            ? 0u
            : (uint)(Math.Round(maxGhz * 1000.0) + 50);

        uint epp = eppOverride ?? (minGhz >= baseClockGhz - 0.05 || Math.Abs(maxGhz - minGhz) <= 0.15
            ? 0u
            : (minGhz <= 0.85 ? 50u : 15u));

        // Ensure Turbo Boost Mode is enabled (2 = Aggressive/Enabled) when target > base clock, or disabled (0) when capping at/below base clock
        uint boostMode = allowTurbo ? 2u : 0u;

        if (forceHardwareRefresh)
        {
            uint nudgePct = maxPct >= 100u ? 99u : (uint)Math.Max(5, (int)maxPct - 1);
            WriteBothAcDc(ref scheme, ref ProcThrottleMax, nudgePct);
            WriteBothAcDc(ref scheme, ref ProcThrottleMax1, nudgePct);
            _ = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        }

        WriteBothAcDc(ref scheme, ref PerfBoostMode, boostMode);
        WriteBothAcDc(ref scheme, ref ProcThrottleMax, maxPct);
        WriteBothAcDc(ref scheme, ref ProcThrottleMax1, maxPct);
        WriteBothAcDc(ref scheme, ref ProcThrottleMin, minPct);
        WriteBothAcDc(ref scheme, ref ProcThrottleMin1, minPct);
        WriteBothAcDc(ref scheme, ref ProcFreqMax, rawMaxMhz);
        WriteBothAcDc(ref scheme, ref ProcFreqMax1, rawMaxMhz);
        WriteBothAcDc(ref scheme, ref PerfEpp, epp);
        WriteBothAcDc(ref scheme, ref PerfEpp1, epp);

        uint rc = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        return rc == 0;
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
