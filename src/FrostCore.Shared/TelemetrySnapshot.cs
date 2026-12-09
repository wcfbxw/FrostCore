namespace FrostCore.Shared;

public static class EcBusSync
{
    /// <summary>
    /// Global in-process mutex serializing all Embedded Controller / WMI calls across FanControl and Lighting.
    /// </summary>
    public static readonly object Gate = new();
}

public sealed class TelemetrySnapshot
{
    public long TimestampUnixMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public bool IsElevated { get; set; }
    public bool OnAcPower { get; set; } = true;
    public double ProcessWorkingSetMb { get; set; }
    public CpuTelemetry Cpu { get; set; } = new();
    public GpuTelemetry Gpu { get; set; } = new();
    public MemoryTelemetry Memory { get; set; } = new();
    public FanTelemetry Fans { get; set; } = new();
    public HealthDiagnostic Health { get; set; } = new();
}

public sealed class CpuTelemetry
{
    public string Name { get; set; } = "Unknown CPU";
    public string ArchitectureTag { get; set; } = "x86_64";
    public int PhysicalCores { get; set; } = 8;
    public int LogicalProcessors { get; set; } = 16;
    public double BaseClockGhz { get; set; } = 3.10;
    public double MaxTurboGhz { get; set; } = 4.50;
    public double PackageTempC { get; set; }
    public double MaxCoreFreqGhz { get; set; }
    public double AvgCoreFreqGhz { get; set; }
    public double CoreVidVolts { get; set; }
    public double PackagePowerWatts { get; set; }
    public double TotalLoadPercent { get; set; }
    public double[] CoreFrequenciesGhz { get; set; } = [];
    public int ActiveVoltageOffsetMv { get; set; }
    public double TdpWatts { get; set; }
    public double ActivePl1Watts { get; set; } = 4095.875;
    public double ActivePl2Watts { get; set; } = 4095.875;
    public bool IsPl1Unlimited => ActivePl1Watts >= 500.0 || ActivePl1Watts <= 0;
    public double LockedMinFreqGhz { get; set; } = 0.80;
    public double LockedMaxFreqGhz { get; set; } = 4.50;
    public bool IsMultiplierUnlocked { get; set; }
    public bool ThermalThrottling { get; set; }
    public bool PowerLimitThrottling { get; set; }
}

public sealed class GpuTelemetry
{
    public bool Available { get; set; }
    public string Name { get; set; } = "No Discrete GPU";
    public string Vendor { get; set; } = "Unknown";
    public string DriverVersion { get; set; } = "--";
    public string VbiosVersion { get; set; } = "--";
    public string BusInterface { get; set; } = "PCIe";
    public string PState { get; set; } = "P0";
    public double TempC { get; set; }
    public double PowerWatts { get; set; }
    public double DefaultPowerLimitWatts { get; set; }
    public double MinPowerLimitWatts { get; set; }
    public double MaxVbiosPowerLimitWatts { get; set; }
    public double EnforcedPowerLimitWatts { get; set; }
    public int CoreClockMhz { get; set; }
    public int MaxCoreClockMhz { get; set; }
    public int MemoryClockMhz { get; set; }
    public int MaxMemoryClockMhz { get; set; }
    public double VramUsedGb { get; set; }
    public double VramTotalGb { get; set; }
    public int CoreLoadPercent { get; set; }
    public bool DirectPowerLimitSupported { get; set; } = true;
}

public sealed class MemoryTelemetry
{
    public double UsedGb { get; set; }
    public double TotalGb { get; set; }
    public double LoadPercent { get; set; }
    public int SpeedMhz { get; set; }
    public double VoltageVolts { get; set; } = 1.20;
    public string ChannelMode { get; set; } = "Dual";
    public string EstimatedCasLatency { get; set; } = "CL17";
    public List<DimmSlotInfo> Slots { get; set; } = [];
}

public sealed class DimmSlotInfo
{
    public string Locator { get; set; } = "";
    public string PartNumber { get; set; } = "";
    public double SizeGb { get; set; }
    public int SpeedMhz { get; set; }
}

public sealed class FanTelemetry
{
    public string ProviderName { get; set; } = "Standard";
    public string BoardModel { get; set; } = "";
    public string BiosVersion { get; set; } = "";
    public string EcVersion { get; set; } = "";
    public string ControlModeText { get; set; } = "主板 EC 自动温控";
    public int CpuFanRpm { get; set; }
    public int CpuFanDutyPercent { get; set; }
    public int GpuFanRpm { get; set; }
    public int GpuFanDutyPercent { get; set; }
    public bool MaxCoolActive { get; set; }
    public bool EmergencyOverrideActive { get; set; }
    public bool CanControlFans { get; set; }
}

public sealed class HealthDiagnostic
{
    public bool GpuIdleP0Warning { get; set; }
    public string GpuIdleDiagnosticText { get; set; } = "显卡空载节能状态正常";
    public bool CrashGuardTrippedLastBoot { get; set; }
    public bool CrashGuardVerified { get; set; } = true;
}
