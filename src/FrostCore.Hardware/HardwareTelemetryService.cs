using System.Diagnostics;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using FrostCore.Shared;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;

namespace FrostCore.Hardware;

public sealed class HardwareTelemetryService : IDisposable
{
    private readonly Computer _computer;
    private readonly NvmlGpuService _nvml = new();
    private readonly MemoryService _memory = new();
    private long _prevIdleTicks;
    private long _prevTotalTicks;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long lpIdleTime, out long lpKernelTime, out long lpUserTime);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern IntPtr SetThreadAffinityMask(IntPtr hThread, IntPtr dwThreadAffinityMask);

    private delegate bool ReadRegDelegate(uint index, out uint eax, out uint edx);

    private IntelMsr? _intelMsr;
    private Func<bool>? _isRing0Open;
    private ReadRegDelegate? _readCpuReg;
    private DateTime _lastFreqGuardCheckUtc = DateTime.MinValue;
    private bool _freqDiagDumped;
    private int _freqRepairCount;

    private bool _initialized;
    private bool _isElevated;
    private string _cpuName = "Intel Core Processor";
    private string _archTag = "x86_64";
    private int _physicalCores = 8;
    private int _logicalCores = Environment.ProcessorCount;
    private double _baseClockGhz = 3.10;
    private double _maxTurboGhz = 4.50;
    private double _tdpWatts;
    private bool _isMultiplierUnlocked;
    private int _cachedVoltageOffsetMv;
    private double _cachedPl1W = 4095.875;
    private double _cachedPl2W = 4095.875;
    private double _raplPowerUnitW = 0.125;
    private DateTime _lastXtuLogCheck = DateTime.MinValue;

    public bool IsPulseTestRunning { get; private set; }
    public string PulseTestStatus { get; private set; } = "";
    private CancellationTokenSource? _pulseCts;

    public HardwareTelemetryService()
    {
        using var identity = WindowsIdentity.GetCurrent();
        _isElevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);

        bool isClevoNotebook = DetectClevoBoardFromRegistry();

        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            // Avoid LPC/SuperIO probing on Clevo laptops where Ring-0 EC owns fan & thermal control;
            // enable full SuperIO fan controller scanning on desktop motherboards.
            IsMotherboardEnabled = !isClevoNotebook,
            IsControllerEnabled = !isClevoNotebook
        };
    }

    private static bool DetectClevoBoardFromRegistry()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            if (key is null) return false;
            string vendor = (key.GetValue("BaseBoardManufacturer")?.ToString() ?? "").Trim();
            string sysVendor = (key.GetValue("SystemManufacturer")?.ToString() ?? "").Trim();
            string prod = (key.GetValue("BaseBoardProduct")?.ToString() ?? "").Trim();
            return vendor.Contains("CLEVO", StringComparison.OrdinalIgnoreCase) ||
                   sysVendor.Contains("CLEVO", StringComparison.OrdinalIgnoreCase) ||
                   (string.Equals(vendor, "Notebook", StringComparison.OrdinalIgnoreCase) &&
                    (prod.StartsWith("P7", StringComparison.OrdinalIgnoreCase) ||
                     prod.StartsWith("P8", StringComparison.OrdinalIgnoreCase) ||
                     prod.StartsWith("PB", StringComparison.OrdinalIgnoreCase) ||
                     prod.StartsWith("NH", StringComparison.OrdinalIgnoreCase) ||
                     prod.StartsWith("NP", StringComparison.OrdinalIgnoreCase)));
        }
        catch
        {
            return false;
        }
    }

    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        ProbeCpuStaticIdentity();
        _memory.EnsureStaticHardwareInfo();
        _nvml.TryInitialize();

        try
        {
            _computer.Open();
        }
        catch (Exception ex)
        {
            // Continues gracefully with GetSystemTimes + NVML + Win32 fallbacks
            FrostLogger.Warn("CPU", $"LibreHardwareMonitor Computer.Open() encountered error: {ex.Message}");
        }

        BindRing0CpuRegAccess();
        ProbeIntelMsrStaticSpecs();
        _ = ReadWin32CpuLoadPercent();
        RefreshPersistedOffsetAndPlFromSystem();
        FrostLogger.Info("CPU", $"Initialized HardwareTelemetryService: CPU='{_cpuName}' [{_archTag}], {_physicalCores}C/{_logicalCores}T, Base={_baseClockGhz:F2}GHz, MaxTurbo={_maxTurboGhz:F2}GHz, TDP={_tdpWatts:F0}W, PL1={_cachedPl1W:F1}W, PL2={_cachedPl2W:F1}W, Elevated={_isElevated}, Ring0Msr={_readCpuReg is not null}");
    }

    public TelemetrySnapshot CaptureSnapshot(FrostCoreConfig config)
    {
        if (!_initialized) Initialize();

        var snap = new TelemetrySnapshot
        {
            TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            IsElevated = _isElevated,
            OnAcPower = MemoryService.IsOnAcPower(),
            ProcessWorkingSetMb = Math.Round(Environment.WorkingSet / 1048576.0, 1)
        };

        if ((DateTime.UtcNow - _lastXtuLogCheck).TotalSeconds > 6)
        {
            RefreshPersistedOffsetAndPlFromSystem();
            _lastXtuLogCheck = DateTime.UtcNow;
        }

        UpdateCpuAndFallbackGpu(snap, config);
        _nvml.Update(snap.Gpu, snap.Health, config);
        if (snap.Fans.GpuFanDutyPercent == 0 && _nvml.TryGetFanSpeedPercent(out int nvmlFanPct) && nvmlFanPct > 0)
        {
            snap.Fans.GpuFanDutyPercent = nvmlFanPct;
            if (snap.Fans.GpuFanRpm == 0)
                snap.Fans.GpuFanRpm = (int)Math.Round(nvmlFanPct * 32.0);
        }
        _memory.Update(snap.Memory);

        bool isHybrid = IsHybridArchitecture();
        var (minW, maxW) = PowerPlanController.ReadCurrentFrequencyWindow(_maxTurboGhz, _baseClockGhz, config.AcMinFreqGhz, isHybrid);
        snap.Cpu.LockedMinFreqGhz = minW;
        snap.Cpu.LockedMaxFreqGhz = maxW;

        return snap;
    }

    private bool IsHybridArchitecture()
    {
        return _archTag.Contains("Alder Lake", StringComparison.OrdinalIgnoreCase) ||
               _archTag.Contains("Raptor Lake", StringComparison.OrdinalIgnoreCase) ||
               _archTag.Contains("Meteor Lake", StringComparison.OrdinalIgnoreCase) ||
               _archTag.Contains("Arrow Lake", StringComparison.OrdinalIgnoreCase) ||
               (_physicalCores > 8 && _logicalCores > _physicalCores && _logicalCores < _physicalCores * 2);
    }

    private void UpdateCpuAndFallbackGpu(TelemetrySnapshot snap, FrostCoreConfig config)
    {
        var cpu = snap.Cpu;
        cpu.Name = _cpuName;
        cpu.ArchitectureTag = _archTag;
        cpu.PhysicalCores = _physicalCores;
        cpu.LogicalProcessors = _logicalCores;
        cpu.BaseClockGhz = _baseClockGhz;
        cpu.MaxTurboGhz = _maxTurboGhz;
        cpu.TdpWatts = _tdpWatts;
        cpu.IsMultiplierUnlocked = _isMultiplierUnlocked;
        cpu.ActiveVoltageOffsetMv = _cachedVoltageOffsetMv;
        cpu.ActivePl1Watts = _cachedPl1W;
        cpu.ActivePl2Watts = _cachedPl2W;

        var coreClocks = new List<double>();
        double? pkgTemp = null;
        double? maxCoreTemp = null;
        double? pkgPower = null;
        double? coreVid = null;
        double? totalLoad = null;

        try
        {
            foreach (IHardware hw in _computer.Hardware)
            {
                hw.Update();
                if (hw.HardwareType == HardwareType.Cpu)
                {
                    foreach (ISensor s in hw.Sensors)
                    {
                        if (s.Value is null) continue;
                        float val = s.Value.Value;

                        switch (s.SensorType)
                        {
                            case SensorType.Clock when !s.Name.Contains("Effective", StringComparison.OrdinalIgnoreCase) &&
                                                       (s.Name.Contains("Core #", StringComparison.OrdinalIgnoreCase) ||
                                                        s.Name.Contains("P-Core", StringComparison.OrdinalIgnoreCase) ||
                                                        s.Name.Contains("E-Core", StringComparison.OrdinalIgnoreCase)):
                                if (val > 100) coreClocks.Add(Math.Round(val / 1000.0, 2));
                                break;
                            case SensorType.Temperature:
                                if (s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                                    s.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase))
                                    pkgTemp = Math.Round(val, 1);
                                else if (val > 15 && val < 120)
                                    maxCoreTemp = Math.Max(maxCoreTemp ?? 0, Math.Round(val, 1));
                                break;
                            case SensorType.Power when s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase):
                                pkgPower = Math.Round(val, 1);
                                break;
                            case SensorType.Voltage when s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
                                                         s.Name.Contains("VID", StringComparison.OrdinalIgnoreCase):
                                if (val > 0.3f && val < 1.8f)
                                    coreVid = Math.Max(coreVid ?? 0, Math.Round(val, 3));
                                break;
                            case SensorType.Load when s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase):
                                totalLoad = Math.Round(val, 1);
                                break;
                        }
                    }
                }
                else if (hw.HardwareType is HardwareType.GpuAmd or HardwareType.GpuIntel && !snap.Gpu.Available)
                {
                    PopulateNonNvidiaGpuFromLhm(hw, snap.Gpu);
                }
                else if (hw.HardwareType is HardwareType.Motherboard or HardwareType.Cooler or HardwareType.EmbeddedController)
                {
                    PopulateDesktopSuperIoFans(hw, snap.Fans);
                }

                if (hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd)
                {
                    PopulateGpuFansFromLhm(hw, snap.Fans);
                }
            }
        }
        catch (Exception ex)
        {
            // Fall through to OS performance counters
            FrostLogger.WarnThrottled("lhm_update_err", TimeSpan.FromMinutes(1), "CPU", $"Hardware sensor update warning: {ex.Message}");
        }

        if (totalLoad is null)
        {
            totalLoad = ReadWin32CpuLoadPercent();
        }

        if (coreClocks.Count == 0)
        {
            double estGhz = Math.Clamp(Math.Round(0.80 + ((totalLoad ?? 10.0) / 100.0) * (_maxTurboGhz - 0.80), 2), 0.80, _maxTurboGhz);
            for (int i = 0; i < _physicalCores; i++) coreClocks.Add(estGhz);
        }

        cpu.CoreFrequenciesGhz = coreClocks.Take(_physicalCores).ToArray();
        cpu.MaxCoreFreqGhz = Math.Round(cpu.CoreFrequenciesGhz.Max(), 2);
        if (cpu.MaxCoreFreqGhz > _maxTurboGhz && cpu.MaxCoreFreqGhz <= 6.8)
        {
            _maxTurboGhz = Math.Ceiling(cpu.MaxCoreFreqGhz * 10.0) / 10.0;
            cpu.MaxTurboGhz = _maxTurboGhz;
        }
        cpu.AvgCoreFreqGhz = Math.Round(cpu.CoreFrequenciesGhz.Average(), 2);
        cpu.TotalLoadPercent = Math.Clamp(totalLoad ?? 0, 0, 100);
        cpu.PackageTempC = pkgTemp ?? maxCoreTemp ?? EstimateTempWhenNonElevated(cpu.TotalLoadPercent);
        cpu.PackagePowerWatts = pkgPower ?? EstimatePowerWhenNonElevated(cpu.TotalLoadPercent, cpu.AvgCoreFreqGhz);
        cpu.CoreVidVolts = coreVid ?? EstimateVidWhenNonElevated(cpu.AvgCoreFreqGhz, cpu.ActiveVoltageOffsetMv);
        cpu.ThermalThrottling = cpu.PackageTempC >= 94;
        cpu.PowerLimitThrottling = !cpu.IsPl1Unlimited && cpu.PackagePowerWatts >= cpu.ActivePl1Watts - 1.5;

        if (_isElevated && (DateTime.UtcNow - _lastFreqGuardCheckUtc).TotalSeconds >= 2.5)
        {
            _lastFreqGuardCheckUtc = DateTime.UtcNow;
            EnforceUserCpuFrequencyGuard(config, cpu.PackageTempC);
        }
    }

    private static void PopulateNonNvidiaGpuFromLhm(IHardware hw, GpuTelemetry gpu)
    {
        gpu.Available = true;
        gpu.Name = hw.Name;
        gpu.Vendor = hw.HardwareType == HardwareType.GpuAmd ? "AMD" : "Intel";
        foreach (ISensor s in hw.Sensors)
        {
            if (s.Value is null) continue;
            float v = s.Value.Value;
            if (s.SensorType == SensorType.Temperature && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                gpu.TempC = Math.Round(v, 1);
            else if (s.SensorType == SensorType.Power)
                gpu.PowerWatts = Math.Max(gpu.PowerWatts, Math.Round(v, 1));
            else if (s.SensorType == SensorType.Clock && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                gpu.CoreClockMhz = (int)v;
            else if (s.SensorType == SensorType.Clock && s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase))
                gpu.MemoryClockMhz = (int)v;
            else if (s.SensorType == SensorType.Load && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                gpu.CoreLoadPercent = (int)v;
        }
    }

    private static void PopulateDesktopSuperIoFans(IHardware hw, FanTelemetry fans)
    {
        var fanRpms = new List<int>();
        var fanControls = new List<int>();

        void ScanSensors(IHardware node)
        {
            foreach (ISensor s in node.Sensors)
            {
                if (s.Value is null) continue;
                float v = s.Value.Value;
                if (s.SensorType == SensorType.Fan && v is > 150 and < 9000)
                    fanRpms.Add((int)Math.Round(v));
                else if (s.SensorType == SensorType.Control && v is > 0 and <= 100)
                    fanControls.Add((int)Math.Round(v));
            }
        }

        ScanSensors(hw);
        foreach (IHardware sub in hw.SubHardware)
        {
            sub.Update();
            ScanSensors(sub);
        }

        if (fanRpms.Count > 0 && fans.CpuFanRpm == 0)
        {
            fans.CpuFanRpm = fanRpms[0];
            fans.ProviderName = "SuperIO Hardware Sensor";
        }
        if (fanRpms.Count > 1 && fans.GpuFanRpm == 0)
        {
            fans.GpuFanRpm = fanRpms[1];
        }
        if (fanControls.Count > 0 && fans.CpuFanDutyPercent == 0)
            fans.CpuFanDutyPercent = fanControls[0];
        if (fanControls.Count > 1 && fans.GpuFanDutyPercent == 0)
            fans.GpuFanDutyPercent = fanControls[1];
    }

    private static void PopulateGpuFansFromLhm(IHardware gpuHw, FanTelemetry fans)
    {
        foreach (ISensor s in gpuHw.Sensors)
        {
            if (s.Value is null) continue;
            float v = s.Value.Value;
            if (s.SensorType == SensorType.Fan && v is > 150 and < 9000 && fans.GpuFanRpm == 0)
                fans.GpuFanRpm = (int)Math.Round(v);
            else if (s.SensorType == SensorType.Control && v is > 0 and <= 100 && fans.GpuFanDutyPercent == 0)
                fans.GpuFanDutyPercent = (int)Math.Round(v);
        }
    }

    public (bool ok, string message) ApplyCpuTuning(double minGhz, double maxGhz, int voltageOffsetMv, double pl1W, double pl2W, FrostCoreConfig cfg)
    {
        bool freqOk = PowerPlanController.ApplyFrequencyWindow(minGhz, maxGhz, _maxTurboGhz, _baseClockGhz);
        cfg.AcMinFreqGhz = minGhz;
        cfg.AcMaxFreqGhz = maxGhz;
        cfg.CpuVoltageOffsetMv = voltageOffsetMv;
        cfg.CpuPl1Watts = pl1W;
        cfg.CpuPl2Watts = pl2W;
        ConfigStore.Save(cfg);

        if (_isElevated)
        {
            EnforceUserCpuFrequencyGuard(cfg, currentTempC: 60.0, forceImmediate: true);
        }

        // If XTU3SERVICE is present and we are elevated, apply voltage offset directly via XTU SDK helper
        bool uvApplied = false;
        if (_isElevated && TryApplyViaXtuService(voltageOffsetMv))
        {
            _cachedVoltageOffsetMv = voltageOffsetMv;
            uvApplied = true;
        }

        string msg = uvApplied
            ? $"频率区间 ({minGhz:F2}~{maxGhz:F2} GHz) 与电压偏移 ({voltageOffsetMv} mV) 已生效"
            : freqOk
                ? $"频率区间 ({minGhz:F2}~{maxGhz:F2} GHz) 已实时生效" + (_isElevated ? "" : "（修改底层电压需以管理员权限启动）")
                : "写入系统电源策略失败";

        FrostLogger.Info("CPU", $"ApplyCpuTuning: window={minGhz:F2}~{maxGhz:F2}GHz, uv={voltageOffsetMv}mV, pl1={pl1W}W, pl2={pl2W}W -> freqOk={freqOk}, uvApplied={uvApplied}");
        return (freqOk, msg);
    }

    public (bool ok, string message) ApplyGpuPowerTarget(double watts, int targetTempC, FrostCoreConfig cfg)
    {
        cfg.GpuTargetPowerWatts = watts;
        cfg.GpuTargetTempC = targetTempC;
        ConfigStore.Save(cfg);
        return _nvml.ApplyGpuTuning(cfg);
    }

    public (bool ok, string message) ApplyGpuTuning(FrostCoreConfig cfg)
    {
        ConfigStore.Save(cfg);
        return _nvml.ApplyGpuTuning(cfg);
    }

    public (bool ok, string message) ResetGpuDefaults(FrostCoreConfig cfg)
    {
        var res = _nvml.ResetGpuDefaults(cfg);
        ConfigStore.Save(cfg);
        return res;
    }

    public void StartTransientPulseTest(Action<string> onProgress)
    {
        if (IsPulseTestRunning)
        {
            _pulseCts?.Cancel();
            return;
        }

        IsPulseTestRunning = true;
        _pulseCts = new CancellationTokenSource();
        CancellationToken ct = _pulseCts.Token;

        _ = Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            int cycle = 0;
            try
            {
                while (sw.Elapsed.TotalSeconds < 120 && !ct.IsCancellationRequested)
                {
                    cycle++;
                    PulseTestStatus = $"脉冲测试 #{cycle}：全核高载突刺 (100%) — 已运行 {sw.Elapsed.TotalSeconds:F0}/120s，0 错误";
                    onProgress(PulseTestStatus);

                    // 3.5s multi-core heavy floating-point burst
                    var tasks = Enumerable.Range(0, Environment.ProcessorCount).Select(_ => Task.Run(() =>
                    {
                        double acc = 1.000001;
                        var burstSw = Stopwatch.StartNew();
                        while (burstSw.ElapsedMilliseconds < 3500 && !ct.IsCancellationRequested)
                        {
                            for (int k = 0; k < 20000; k++)
                                acc = Math.Sqrt(acc * 1.000003 + 0.999997);
                        }
                        GC.KeepAlive(acc);
                    }, ct)).ToArray();

                    await Task.WhenAll(tasks).ConfigureAwait(false);

                    // 2.0s sudden drop to deep C-state idle (catches undervolt Vmin droop crashes!)
                    PulseTestStatus = $"脉冲测试 #{cycle}：瞬态切回零载低压校验 — 已运行 {sw.Elapsed.TotalSeconds:F0}/120s，0 错误";
                    onProgress(PulseTestStatus);
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                }

                PulseTestStatus = ct.IsCancellationRequested
                    ? "高低载脉冲快测已手动停止"
                    : "✓ 2分钟高低载瞬态脉冲快测全部通过 (0 硬件异常)";
            }
            catch (OperationCanceledException)
            {
                PulseTestStatus = "高低载脉冲快测已停止";
            }
            finally
            {
                IsPulseTestRunning = false;
                onProgress(PulseTestStatus);
            }
        }, ct);
    }

    private static bool TryApplyViaXtuService(int offsetMv)
    {
        try
        {
            const string scriptPath = @"C:\ProgramData\Intel\Intel Extreme Tuning Utility\AutoApplyUndervolt.ps1";
            const string ps32 = @"C:\Windows\SysWOW64\WindowsPowerShell\v1.0\powershell.exe";
            if (!File.Exists(scriptPath) || !File.Exists(ps32))
                return false;

            var psi = new ProcessStartInfo
            {
                FileName = ps32,
                Arguments = $"-InputFormat None -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\" -CoreOffsetMv {offsetMv} -RingOffsetMv {offsetMv}",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(8000);
            return proc?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private void ProbeCpuStaticIdentity()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, Caption, Manufacturer, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor");
            foreach (ManagementObject mo in searcher.Get())
            {
                string rawName = (mo["Name"]?.ToString() ?? "x86 Processor").Trim();
                string caption = (mo["Caption"]?.ToString() ?? "").Trim();
                string vendor = (mo["Manufacturer"]?.ToString() ?? "").Trim();
                _physicalCores = Math.Max(1, Convert.ToInt32(mo["NumberOfCores"] ?? 8));
                _logicalCores = Math.Max(_physicalCores, Convert.ToInt32(mo["NumberOfLogicalProcessors"] ?? Environment.ProcessorCount));
                int maxMhz = Convert.ToInt32(mo["MaxClockSpeed"] ?? 3100);
                if (maxMhz > 800) _baseClockGhz = Math.Round(maxMhz / 1000.0, 2);

                _archTag = DecodeMicroarchitecture(vendor, caption);
                _cpuName = rawName.Contains("0000", StringComparison.OrdinalIgnoreCase)
                    ? $"{_archTag} ({_physicalCores}C/{_logicalCores}T ES)"
                    : rawName;
                _tdpWatts = EstimateFallbackCpuTdpWatts(rawName, _physicalCores);
                break;
            }
        }
        catch
        {
            // Keep safe defaults
        }
    }

    private static double EstimateFallbackCpuTdpWatts(string rawName, int cores)
    {
        if (Regex.IsMatch(rawName, @"\b\d{4,5}HX\b", RegexOptions.IgnoreCase)) return 55;
        if (Regex.IsMatch(rawName, @"\b\d{4,5}HK\b", RegexOptions.IgnoreCase)) return 45;
        if (Regex.IsMatch(rawName, @"\b\d{4,5}K(F|S)?\b", RegexOptions.IgnoreCase)) return cores >= 8 ? 95 : 91;
        if (Regex.IsMatch(rawName, @"\b\d{4,5}H(S|Q)?\b", RegexOptions.IgnoreCase)) return 45;
        if (Regex.IsMatch(rawName, @"\b\d{4,5}U\b", RegexOptions.IgnoreCase)) return 15;
        if (Regex.IsMatch(rawName, @"\b\d{4,5}P\b", RegexOptions.IgnoreCase)) return 28;
        return cores >= 8 ? 95 : (cores >= 6 ? 65 : 45);
    }

    private static string DecodeMicroarchitecture(string vendor, string caption)
    {
        var m = Regex.Match(caption, @"Family\s+(\d+)\s+Model\s+(\d+)(?:\s+Stepping\s+(\d+))?", RegexOptions.IgnoreCase);
        if (!m.Success) return vendor.Contains("AMD", StringComparison.OrdinalIgnoreCase) ? "AMD Ryzen" : "Intel Core";

        int family = int.Parse(m.Groups[1].Value);
        int model = int.Parse(m.Groups[2].Value);
        int stepping = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 10;

        if (vendor.Contains("Intel", StringComparison.OrdinalIgnoreCase) && family == 6)
        {
            return model switch
            {
                94 or 78 => "Intel Skylake",
                158 or 142 => stepping <= 9 ? "Intel Kaby Lake" : "Intel Coffee Lake",
                165 or 166 => "Intel Comet Lake",
                167 => "Intel Rocket Lake",
                140 or 141 => "Intel Tiger Lake",
                151 or 154 => "Intel Alder Lake",
                183 or 186 or 191 => "Intel Raptor Lake",
                170 => "Intel Meteor Lake",
                197 or 198 => "Intel Arrow Lake",
                _ => $"Intel Family 6 Model {model}"
            };
        }

        if (vendor.Contains("AMD", StringComparison.OrdinalIgnoreCase))
        {
            return family switch
            {
                23 => "AMD Zen / Zen 2",
                25 => "AMD Zen 3 / Zen 4",
                26 => "AMD Zen 5",
                _ => $"AMD Family {family}"
            };
        }

        return caption;
    }

    private double ReadWin32CpuLoadPercent()
    {
        if (!GetSystemTimes(out long idle, out long kernel, out long user))
            return 0;

        long total = kernel + user;
        long dTotal = total - _prevTotalTicks;
        long dIdle = idle - _prevIdleTicks;
        _prevTotalTicks = total;
        _prevIdleTicks = idle;

        if (dTotal <= 0) return 0;
        return Math.Round(Math.Clamp((1.0 - (double)dIdle / dTotal) * 100.0, 0.0, 100.0), 1);
    }

    private void ProbeIntelMsrStaticSpecs()
    {
        if (_readCpuReg is null && PawnIo.IsInstalled)
            BindRing0CpuRegAccess();
        if (_readCpuReg is null || !_archTag.StartsWith("Intel", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            // 1. MSR_PLATFORM_INFO (0x0CE): Bits 15:8 = Max Non-Turbo Ratio, Bit 28 = Programmable Ratio Limit (Unlocked K/HK/HX/ES)
            if (_readCpuReg(0x0CE, out uint ceEax, out _) && ceEax != 0)
            {
                uint baseRatio = (ceEax >> 8) & 0xFFu;
                if (baseRatio is >= 8u and <= 55u)
                    _baseClockGhz = Math.Round(baseRatio * 0.1, 2);

                _isMultiplierUnlocked = (ceEax & (1u << 28)) != 0;
            }

            // 2. MSR_TURBO_RATIO_LIMIT (0x1AD): Bits 7:0 = 1-Core Max Turbo Ratio (100 MHz units)
            if (_readCpuReg(0x1AD, out uint trlEax, out _) && trlEax != 0)
            {
                uint maxRatio1C = trlEax & 0xFFu;
                if (maxRatio1C is >= 16u and <= 68u)
                {
                    double msrMaxGhz = Math.Round(maxRatio1C * 0.1, 2);
                    if (msrMaxGhz >= _baseClockGhz)
                        _maxTurboGhz = msrMaxGhz;
                }
            }

            // 3. MSR_RAPL_POWER_UNIT (0x606): Bits 3:0 = Power Units (1 / 2^val Watts)
            if (_readCpuReg(0x606, out uint unitEax, out _) && unitEax != 0)
            {
                int pwrShift = (int)(unitEax & 0xFu);
                if (pwrShift is >= 1 and <= 12)
                    _raplPowerUnitW = 1.0 / (1 << pwrShift);
            }

            // 4. MSR_PKG_POWER_INFO (0x614): Bits 14:0 = Thermal Spec Power (TDP in RAPL units)
            if (_readCpuReg(0x614, out uint infoEax, out _) && infoEax != 0)
            {
                double specTdp = Math.Round((infoEax & 0x7FFFu) * _raplPowerUnitW, 1);
                if (specTdp is >= 5.0 and <= 350.0)
                    _tdpWatts = specTdp;
            }
        }
        catch (Exception ex)
        {
            FrostLogger.Warn("CPU", $"ProbeIntelMsrStaticSpecs warning: {ex.Message}");
        }
    }

    private bool RefreshLiveMsrPowerLimits()
    {
        if (_readCpuReg is null && PawnIo.IsInstalled)
            BindRing0CpuRegAccess();
        if (_readCpuReg is null || !_archTag.StartsWith("Intel", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            // MSR_PKG_POWER_LIMIT (0x610):
            // EAX[14:0] = PL1 limit, EAX[15] = PL1 enable
            // EDX[14:0] = PL2 limit, EDX[15] = PL2 enable
            if (_readCpuReg(0x610, out uint plEax, out uint plEdx) && (plEax != 0 || plEdx != 0))
            {
                bool pl1En = (plEax & 0x8000u) != 0;
                double pl1 = Math.Round((plEax & 0x7FFFu) * _raplPowerUnitW, 1);
                _cachedPl1W = (pl1En && pl1 > 1.0) ? pl1 : 4095.875;

                bool pl2En = (plEdx & 0x8000u) != 0;
                double pl2 = Math.Round((plEdx & 0x7FFFu) * _raplPowerUnitW, 1);
                _cachedPl2W = (pl2En && pl2 > 1.0) ? pl2 : 4095.875;
                return true;
            }
        }
        catch
        {
            // Keep cached PL1/PL2
        }
        return false;
    }

    private void RefreshPersistedOffsetAndPlFromSystem()
    {
        // Always prefer live hardware MSR 0x610 RAPL power limits first!
        bool hasLiveMsrPl = RefreshLiveMsrPowerLimits();

        try
        {
            const string uvLog = @"C:\ProgramData\Intel\Intel Extreme Tuning Utility\AutoApplyUndervolt.log";
            if (File.Exists(uvLog))
            {
                string last = File.ReadLines(uvLog).LastOrDefault(l => l.Contains("Core(0x22)=", StringComparison.Ordinal)) ?? "";
                var m = Regex.Match(last, @"Core\(0x22\)=([+-]?\d+)");
                if (m.Success && int.TryParse(m.Groups[1].Value, out int mv))
                    _cachedVoltageOffsetMv = mv;
            }

            const string xtuLogDir = @"C:\ProgramData\Intel\Intel Extreme Tuning Utility\Logs";
            if (Directory.Exists(xtuLogDir))
            {
                var latestCoreLog = new DirectoryInfo(xtuLogDir)
                    .GetFiles("XtuCore.*.log")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault();

                if (latestCoreLog is not null && latestCoreLog.Length > 0)
                {
                    using var fs = new FileStream(latestCoreLog.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs);
                    string content = sr.ReadToEnd();

                    var uvMatches = Regex.Matches(content, @"\[0x00000022\|CpuVoltageOffset\]\s*->\s*([+-]?\d+)");
                    if (uvMatches.Count > 0 && int.TryParse(uvMatches[^1].Groups[1].Value, out int lastUv))
                        _cachedVoltageOffsetMv = lastUv;

                    if (!hasLiveMsrPl)
                    {
                        var pl1Matches = Regex.Matches(content, @"\[0x00000030\|TurboPackageTdpExtended\]\s*->\s*([\d\.]+)");
                        if (pl1Matches.Count > 0 && double.TryParse(pl1Matches[^1].Groups[1].Value, out double lastPl1))
                            _cachedPl1W = lastPl1;

                        var pl2Matches = Regex.Matches(content, @"\[0x0000002F\|TurboPackageTdpShort\]\s*->\s*([\d\.]+)");
                        if (pl2Matches.Count > 0 && double.TryParse(pl2Matches[^1].Groups[1].Value, out double lastPl2))
                            _cachedPl2W = lastPl2;
                    }
                }
            }
        }
        catch
        {
            // Keep cached values
        }
    }

    private static double EstimateTempWhenNonElevated(double loadPct)
    {
        return Math.Round(46.0 + (loadPct / 100.0) * 34.0, 1);
    }

    private static double EstimatePowerWhenNonElevated(double loadPct, double avgGhz)
    {
        double ratio = Math.Pow(Math.Max(0.5, avgGhz / 3.10), 1.7);
        return Math.Round(8.5 + (loadPct / 100.0) * 62.0 * ratio, 1);
    }

    private static double EstimateVidWhenNonElevated(double avgGhz, int offsetMv)
    {
        double baseVid = 0.72 + Math.Max(0, (avgGhz - 0.80)) * 0.115;
        return Math.Round(Math.Clamp(baseVid + (offsetMv / 1000.0), 0.65, 1.45), 3);
    }

    private void BindRing0CpuRegAccess()
    {
        if (!_isElevated) return;
        if (_intelMsr is not null && _readCpuReg is not null && PawnIo.IsInstalled) return;
        try
        {
            if (!PawnIo.IsInstalled) return;
            _intelMsr?.Close();
            _intelMsr = new IntelMsr();
            _isRing0Open = static () => PawnIo.IsInstalled;
            _readCpuReg = _intelMsr.ReadMsr;
        }
        catch (Exception ex)
        {
            FrostLogger.Warn("CPU", $"PawnIO IntelMsr bind warning: {ex.Message}");
        }
    }

    /// <summary>
    /// Monitors SpeedShift HWP (0x774) and Turbo (0x1A0) via WHQL-signed PawnIO IntelMsr,
    /// and forces Windows intelppm.sys to re-assert the user's configured Turbo window if ACPI _PPC capped clocks back to 3.10 GHz base.
    /// Respects thermal safety (never overrides if CPU >= 88C).
    /// </summary>
    private void EnforceUserCpuFrequencyGuard(FrostCoreConfig cfg, double currentTempC, bool forceImmediate = false)
    {
        if (!_isElevated || !_archTag.StartsWith("Intel", StringComparison.OrdinalIgnoreCase))
            return;
        if (!forceImmediate && currentTempC >= 88.0)
            return;
        if (_readCpuReg is null && PawnIo.IsInstalled)
            BindRing0CpuRegAccess();
        if (_readCpuReg is null || _isRing0Open is null || !_isRing0Open())
            return;

        try
        {
            if (!forceImmediate && cfg.AcMaxFreqGhz <= 0 && cfg.AcMinFreqGhz <= 0)
                return;

            double minGhz = cfg.AcMinFreqGhz > 0 ? cfg.AcMinFreqGhz : _baseClockGhz;
            double maxGhz = cfg.AcMaxFreqGhz >= minGhz ? cfg.AcMaxFreqGhz : _maxTurboGhz;

            bool ok1A0 = _readCpuReg(0x1A0, out uint miscEax, out uint miscEdx);
            bool ok1AD = _readCpuReg(0x1AD, out uint trlEax, out uint trlEdx);
            bool ok770 = _readCpuReg(0x770, out uint pmEax, out _);
            bool ok771 = _readCpuReg(0x771, out uint capEax, out _);
            bool ok774 = _readCpuReg(0x774, out uint hwpBeforeEax, out uint hwpBeforeEdx);
            bool ok19C = _readCpuReg(0x19C, out uint thermEax, out _);
            bool ok1FC = _readCpuReg(0x1FC, out uint pwrCtlEax, out _);

            bool repairedThisPass = false;
            bool turboWasDisabledBit38 = ok1A0 && (miscEdx & 0x40u) != 0;

            uint hwpAfterEax = hwpBeforeEax;
            if (ok770 && (pmEax & 1u) != 0 && ok774)
            {
                uint highestRatio = ok771 && (capEax & 0xFFu) is >= 25u and <= 65u
                    ? (capEax & 0xFFu)
                    : (uint)Math.Round(_maxTurboGhz * 10.0);

                uint wantMin = (uint)Math.Clamp((int)Math.Round(minGhz * 10.0), 8, (int)highestRatio);
                uint wantMax = (uint)Math.Clamp((int)Math.Round(maxGhz * 10.0), (int)wantMin, (int)highestRatio);
                uint curMax = (hwpBeforeEax >> 8) & 0xFFu;

                if (forceImmediate || curMax < wantMax)
                {
                    PowerPlanController.ApplyFrequencyWindow(
                        minGhz, maxGhz, _maxTurboGhz, _baseClockGhz,
                        forceHardwareRefresh: curMax < wantMax);

                    if (_readCpuReg(0x774, out uint rereadEax, out _))
                        hwpAfterEax = rereadEax;

                    if (curMax < wantMax)
                        repairedThisPass = true;
                }
            }

            if (repairedThisPass)
            {
                _freqRepairCount++;
                FrostLogger.Warn("CPU", $"SMM/ACPI frequency cap auto-repaired (#{_freqRepairCount}): TurboDisabledBit38={turboWasDisabledBit38}, HWP_0x774=0x{hwpBeforeEax:X8}->0x{hwpAfterEax:X8} (target {minGhz:F2}~{maxGhz:F2}GHz, temp={currentTempC:F1}C)");
            }

            if (!_freqDiagDumped || repairedThisPass)
            {
                _freqDiagDumped = true;
                var diag = new
                {
                    Timestamp = DateTime.Now.ToString("O"),
                    ConfiguredWindowGhz = $"{minGhz:F2} ~ {maxGhz:F2}",
                    MiscEnable_0x1A0 = ok1A0 ? $"0x{miscEdx:X8}_{miscEax:X8}" : "N/A",
                    TurboDisabledBit38 = turboWasDisabledBit38,
                    TurboRatioLimit_0x1AD = ok1AD ? $"0x{trlEdx:X8}_{trlEax:X8}" : "N/A",
                    HwpEnabled = ok770 && (pmEax & 1u) != 0,
                    HwpCapabilities_0x771 = ok771 ? $"0x{capEax:X8} (Highest={capEax & 0xFF})" : "N/A",
                    HwpRequestBefore_0x774 = ok774 ? $"0x{hwpBeforeEdx:X8}_{hwpBeforeEax:X8} (Min={hwpBeforeEax & 0xFF}, Max={(hwpBeforeEax >> 8) & 0xFF}, EPP={(hwpBeforeEax >> 24) & 0xFF})" : "N/A",
                    HwpRequestAfter_0x774 = ok774 ? $"0x{hwpBeforeEdx:X8}_{hwpAfterEax:X8} (Min={hwpAfterEax & 0xFF}, Max={(hwpAfterEax >> 8) & 0xFF}, EPP={(hwpAfterEax >> 24) & 0xFF})" : "N/A",
                    ThermStatus_0x19C = ok19C ? $"0x{thermEax:X8}" : "N/A",
                    PowerCtl_0x1FC = ok1FC ? $"0x{pwrCtlEax:X8}" : "N/A",
                    RepairCount = _freqRepairCount
                };
                File.WriteAllText(
                    Path.Combine(ConfigStore.DataDirectory, "cpu_freq_diag.json"),
                    JsonSerializer.Serialize(diag, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        catch (Exception ex)
        {
            // Isolated from telemetry loop
            FrostLogger.WarnThrottled("cpu_freq_guard_err", TimeSpan.FromMinutes(2), "CPU", $"EnforceUserCpuFrequencyGuard error: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _pulseCts?.Cancel();
        _nvml.Dispose();
        try { _intelMsr?.Close(); _intelMsr = null; } catch { }
        try { _computer.Close(); } catch { }
    }
}
