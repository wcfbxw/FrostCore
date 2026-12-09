using System.Text.Json;

namespace FrostCore.Shared;

public enum PerformanceMode
{
    Eco,
    Frost,
    Apex
}

public sealed class FrostCoreConfig
{
    public PerformanceMode ActiveMode { get; set; } = PerformanceMode.Frost;
    public int PollingIntervalMs { get; set; } = 600;
    public bool AutoStartWithWindows { get; set; } = false;
    public bool StartMinimizedToTray { get; set; } = true;

    // CPU Settings (0 = follow live system frequency window until user explicitly applies custom bounds)
    public double AcMinFreqGhz { get; set; } = 0;
    public double AcMaxFreqGhz { get; set; } = 0;
    public int CpuVoltageOffsetMv { get; set; } = 0;
    public double CpuPl1Watts { get; set; } = 0; // 0 = Unlimited
    public double CpuPl2Watts { get; set; } = 0; // 0 = Unlimited
    public bool AutoApplyOnBoot { get; set; } = false;

    // GPU Settings (per-item enable checkboxes so only checked items take effect)
    public bool GpuCoreOffsetEnabled { get; set; } = false;
    public int GpuCoreOffsetMhz { get; set; } = 0;
    public bool GpuMemOffsetEnabled { get; set; } = false;
    public int GpuMemOffsetMhz { get; set; } = 0;
    public bool GpuPowerLimitEnabled { get; set; } = false;
    public double GpuTargetPowerWatts { get; set; } = 0; // 0 = VBIOS Default
    public bool GpuTempLimitEnabled { get; set; } = false;
    public int GpuTargetTempC { get; set; } = 78;

    // Fan Control: CPU Curve [55,65,74,82,90]°C, GPU Curve [52,62,70,78,85]°C, plus per-fan % offset
    public string FanControlMode { get; set; } = "curve";
    public bool CustomFanCurveEnabled { get; set; } = true;
    public int[] FanCurveDuties { get; set; } = [22, 34, 54, 76, 100];
    public int[] GpuFanCurveDuties { get; set; } = [22, 35, 56, 78, 100];
    public int CpuFanOffsetPercent { get; set; } = 0;
    public int GpuFanOffsetPercent { get; set; } = 0;
    public int ManualCpuFanPercent { get; set; } = 34;
    public int ManualGpuFanPercent { get; set; } = 34;

    // Keyboard Lighting
    public string LightingMode { get; set; } = "thermal"; // "thermal" | "zone" | "off"
    public string ZoneLeftHex { get; set; } = "#7CE7FF";
    public string ZoneMidHex { get; set; } = "#E2E8F0";
    public string ZoneRightHex { get; set; } = "#32D74B";
    public int BrightnessPercent { get; set; } = 85;
    public bool AutoOffOnIdle { get; set; } = true;
    public int IdleTimeoutSeconds { get; set; } = 180;
    public bool AutoOffOnBattery { get; set; } = true;
}

public static class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string DataDirectory
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FrostCore");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string ConfigPath => Path.Combine(DataDirectory, "config.json");
    public static string BootLockPath => Path.Combine(DataDirectory, "boot.lock");

    public static FrostCoreConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                return JsonSerializer.Deserialize<FrostCoreConfig>(json, JsonOpts) ?? new FrostCoreConfig();
            }
        }
        catch (Exception ex)
        {
            // Fall back to safe defaults on corrupt file
            FrostLogger.Warn("Config", $"Failed to load config.json; falling back to safe defaults: {ex.Message}");
        }
        return new FrostCoreConfig();
    }

    public static void Save(FrostCoreConfig cfg)
    {
        string json = JsonSerializer.Serialize(cfg, JsonOpts);
        File.WriteAllText(ConfigPath, json);
    }
}

/// <summary>
/// Anti-Brick Crash Guard: prevents infinite BSOD loops if aggressive undervolting/OC crashes within 60s of boot.
/// </summary>
public sealed class CrashGuardManager
{
    public bool TrippedOnStartup { get; private set; }
    public bool IsVerified { get; private set; } = true;

    public bool CheckAndArmOnBoot(FrostCoreConfig cfg)
    {
        if (File.Exists(ConfigStore.BootLockPath))
        {
            // Previous boot crashed before the 60s stability window completed!
            TrippedOnStartup = true;
            IsVerified = false;
            cfg.AutoApplyOnBoot = false;
            ConfigStore.Save(cfg);
            TryClearLock();
            FrostLogger.Warn("CrashGuard", "BOOT.LOCK TRIPPED! Previous session failed to complete 60s stability window; AutoApplyOnBoot disabled and safe defaults restored.");
            return false;
        }

        if (!cfg.AutoApplyOnBoot)
        {
            return true;
        }

        IsVerified = false;
        File.WriteAllText(ConfigStore.BootLockPath, DateTimeOffset.UtcNow.ToString("O"));
        FrostLogger.Info("CrashGuard", "Armed 60s boot.lock crash guard for AutoApplyOnBoot.");
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            TryClearLock();
            IsVerified = true;
            FrostLogger.Info("CrashGuard", "60s boot stability window passed; boot.lock cleared.");
        });
        return true;
    }

    public static void TryClearLock()
    {
        try
        {
            if (File.Exists(ConfigStore.BootLockPath))
            {
                File.Delete(ConfigStore.BootLockPath);
            }
        }
        catch
        {
            // Ignore IO errors during cleanup
        }
    }
}
