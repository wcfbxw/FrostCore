using System.Management;
using System.Security.Principal;
using System.Text.Json;
using FrostCore.Shared;
using Microsoft.Win32;

namespace FrostCore.FanControl;

/// <summary>
/// Kernel-synchronized Clevo ACPI-WMI (root\WMI:CLEVO_GET) dual-fan controller.
/// Routes 100% of EC transactions through Windows acpi.sys's internal EmbeddedControl lock,
/// completely eliminating raw 0x62/0x66 port race conditions (ACPI Event 15, phantom _Q54 Airplane Mode, and phantom _Q15 Sleep).
/// </summary>
public sealed class FanControlEngine : IDisposable
{
    private static readonly int[] CpuCurveTempsC = [55, 65, 74, 82, 90];
    private static readonly int[] GpuCurveTempsC = [52, 62, 70, 78, 85];

    private readonly object _snapshotLock = new();
    private FanTelemetry _cachedSnapshot = new();

    private bool _probed;
    private bool _isElevated;
    private bool _isClevoBoard;
    private bool _hasClevoEc;
    private bool _probeDumped;
    private bool _gpuUsesFan3;
    private bool? _supportsWmiH2RamMailbox;
    private ManagementObject? _clevoWmi;

    private string _boardModel = "Standard PC";
    private string _biosVersion = "--";
    private string _ecVersion = "--";

    private bool _maxCoolActive;
    private bool _emergencyActive;
    private DateTime _emergencyHoldUntilUtc = DateTime.MinValue;
    private bool _weTookManualControl;
    private double _filteredCpuTempC;
    private double _filteredGpuTempC;
    private int _stabilizedCpuDuty = -1;
    private int _stabilizedGpuDuty = -1;
    private DateTime _lastCpuRampUpUtc = DateTime.MinValue;
    private DateTime _lastGpuRampUpUtc = DateTime.MinValue;
    private int _lastAppliedCpuDutyPct = -1;
    private int _lastAppliedGpuDutyPct = -1;
    private DateTime _lastEcDutyWriteUtc = DateTime.MinValue;
    private DateTime _lastRpmPollUtc = DateTime.MinValue;

    // RPM glitch filter state
    private int _lastValidCpuRpm;
    private int _lastValidGpuRpm;
    private int _lastValidCpuDuty;
    private int _lastValidGpuDuty;
    private int _missedCpuReads;
    private int _missedGpuReads;
    private int _pendingCpuSpikeRpm;
    private int _pendingGpuSpikeRpm;

    public bool HasClevoWmi => _hasClevoEc;
    public string BoardModel => _boardModel;

    public void Initialize()
    {
        if (_probed) return;
        _probed = true;

        using (WindowsIdentity id = WindowsIdentity.GetCurrent())
        {
            _isElevated = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        ProbeBoardAndFirmware();
        BindClevoAcpiWmiIfAvailable();
        FrostLogger.Info("FanEC", $"Initialized FanControlEngine: Board='{_boardModel}', BIOS={_biosVersion}, EC={_ecVersion}, IsClevo={_isClevoBoard}, Elevated={_isElevated}, HasKernelSyncedWmiEc={_hasClevoEc}");

        lock (_snapshotLock)
        {
            _cachedSnapshot = new FanTelemetry
            {
                BoardModel = _boardModel,
                BiosVersion = _biosVersion,
                EcVersion = _ecVersion,
                ProviderName = _hasClevoEc ? "Clevo ACPI-WMI EC" : "System Auto EC",
                CanControlFans = _hasClevoEc,
                ControlModeText = _hasClevoEc ? "主板 EC 自动温控" : "系统默认温控"
            };
        }
    }

    public void CopyCachedTelemetryTo(FanTelemetry target)
    {
        if (!_probed) Initialize();

        lock (_snapshotLock)
        {
            target.ProviderName = _cachedSnapshot.ProviderName;
            target.BoardModel = _cachedSnapshot.BoardModel;
            target.BiosVersion = _cachedSnapshot.BiosVersion;
            target.EcVersion = _cachedSnapshot.EcVersion;
            target.ControlModeText = _cachedSnapshot.ControlModeText;
            target.CanControlFans = _cachedSnapshot.CanControlFans;
            target.MaxCoolActive = _maxCoolActive;
            target.EmergencyOverrideActive = _emergencyActive;

            if (_hasClevoEc || target.CpuFanRpm == 0)
            {
                target.CpuFanRpm = _cachedSnapshot.CpuFanRpm;
                target.CpuFanDutyPercent = _cachedSnapshot.CpuFanDutyPercent;
            }
            if (_hasClevoEc || target.GpuFanRpm == 0)
            {
                target.GpuFanRpm = _cachedSnapshot.GpuFanRpm;
                target.GpuFanDutyPercent = _cachedSnapshot.GpuFanDutyPercent;
            }
        }
    }

    public void PollHardwareAndControl(double cpuTempC, double gpuTempC, FrostCoreConfig config)
    {
        if (!_probed) Initialize();
        if (_isClevoBoard && _isElevated && !_hasClevoEc)
            BindClevoAcpiWmiIfAvailable();

        FanTelemetry prev;
        lock (_snapshotLock) { prev = _cachedSnapshot; }

        var next = new FanTelemetry
        {
            BoardModel = _boardModel,
            BiosVersion = _biosVersion,
            EcVersion = _ecVersion,
            ProviderName = _hasClevoEc ? "Clevo ACPI-WMI EC" : "System Auto EC",
            CanControlFans = _hasClevoEc,
            CpuFanRpm = prev.CpuFanRpm,
            GpuFanRpm = prev.GpuFanRpm,
            CpuFanDutyPercent = prev.CpuFanDutyPercent,
            GpuFanDutyPercent = prev.GpuFanDutyPercent
        };

        UpdateFilteredTemperatures(cpuTempC, gpuTempC, snapImmediate: false);

        // Hardware Safety Law #1 with 15s minimum hold hysteresis so sub-second P-core spikes don't thrash EC writes every few seconds
        DateTime now = DateTime.UtcNow;
        if (_filteredCpuTempC >= 91.0 || cpuTempC >= 95.0 || _filteredGpuTempC >= 85.5 || gpuTempC >= 88.0)
        {
            if (!_emergencyActive)
                FrostLogger.Warn("FanEC", $"EMERGENCY 100% COOLING ACTIVATED (CPU={cpuTempC:F1}C [filt={_filteredCpuTempC:F1}C], GPU={gpuTempC:F1}C)!");
            _emergencyActive = true;
            _emergencyHoldUntilUtc = now.AddSeconds(15);
        }
        else if (_emergencyActive && now >= _emergencyHoldUntilUtc && _filteredCpuTempC <= 82.0 && cpuTempC <= 84.0 && _filteredGpuTempC <= 78.0 && gpuTempC <= 79.0)
        {
            _emergencyActive = false;
            FrostLogger.Info("FanEC", $"Emergency cooling cleared after cooldown hold (CPU={cpuTempC:F1}C, GPU={gpuTempC:F1}C); resuming normal control.");
        }

        next.MaxCoolActive = _maxCoolActive;
        next.EmergencyOverrideActive = _emergencyActive;

        if (!_hasClevoEc)
        {
            next.ControlModeText = "主板自动温控";
            lock (_snapshotLock) { _cachedSnapshot = next; }
            return;
        }

        string mode = ResolveActiveFanMode(config);

        if (_emergencyActive)
        {
            _stabilizedCpuDuty = 100;
            _stabilizedGpuDuty = 100;
            _lastCpuRampUpUtc = now;
            _lastGpuRampUpUtc = now;
            ApplyIndependentEcFanDuties(100, 100, forceWrite: false);
            next.ControlModeText = "高温紧急满速保护 (100%)";
        }
        else if (_maxCoolActive)
        {
            _stabilizedCpuDuty = 100;
            _stabilizedGpuDuty = 100;
            _lastCpuRampUpUtc = now;
            _lastGpuRampUpUtc = now;
            ApplyIndependentEcFanDuties(100, 100, forceWrite: false);
            next.ControlModeText = "强冷风暴满速 (100%)";
        }
        else if (string.Equals(mode, "manual", StringComparison.OrdinalIgnoreCase))
        {
            int cPct = Math.Clamp(config.ManualCpuFanPercent, 20, 100);
            int gPct = Math.Clamp(config.ManualGpuFanPercent, 20, 100);
            _stabilizedCpuDuty = cPct;
            _stabilizedGpuDuty = gPct;
            ApplyIndependentEcFanDuties(cPct, gPct, forceWrite: false);
            next.ControlModeText = $"双风扇独立直控 (CPU {cPct}% / GPU {gPct}%)";
        }
        else if (string.Equals(mode, "curve", StringComparison.OrdinalIgnoreCase))
        {
            var (targetCpuPct, targetGpuPct) = ComputeStabilizedDualFanTargets(
                cpuTempC, gpuTempC,
                config.FanCurveDuties, config.GpuFanCurveDuties,
                config.CpuFanOffsetPercent, config.GpuFanOffsetPercent,
                snapImmediate: false,
                alreadyFiltered: true);
            ApplyIndependentEcFanDuties(targetCpuPct, targetGpuPct, forceWrite: false);
            next.ControlModeText = FormatCurveModeText(config.CpuFanOffsetPercent, config.GpuFanOffsetPercent);
        }
        else
        {
            if (_weTookManualControl)
            {
                RestoreEcAutoControl();
            }
            next.ControlModeText = "主板 EC 自动温控";
        }

        // Calm 1.2s kernel-synchronized RPM poll (avoids hammering WMI/EC every 500ms while keeping UI RPM telemetry responsive)
        if (!_probeDumped || (now - _lastRpmPollUtc).TotalMilliseconds >= 1200)
        {
            _lastRpmPollUtc = now;
            ReadClevoWmiFanTelemetry(next, gpuTempC);
        }
        else if (_weTookManualControl && _lastAppliedCpuDutyPct > 0)
        {
            next.CpuFanDutyPercent = _lastAppliedCpuDutyPct;
            next.GpuFanDutyPercent = _lastAppliedGpuDutyPct;
        }

        if (_emergencyActive || _maxCoolActive)
        {
            next.CpuFanDutyPercent = 100;
            next.GpuFanDutyPercent = 100;
        }

        lock (_snapshotLock)
        {
            _cachedSnapshot = next;
        }
    }

    public void UpdateAndControl(FanTelemetry fan, double cpuTempC, double gpuTempC, FrostCoreConfig config)
    {
        PollHardwareAndControl(cpuTempC, gpuTempC, config);
        CopyCachedTelemetryTo(fan);
    }

    private static string ResolveActiveFanMode(FrostCoreConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.FanControlMode))
        {
            if (string.Equals(cfg.FanControlMode, "manual", StringComparison.OrdinalIgnoreCase))
                return "manual";
            if (string.Equals(cfg.FanControlMode, "auto", StringComparison.OrdinalIgnoreCase))
                return "auto";
            if (string.Equals(cfg.FanControlMode, "curve", StringComparison.OrdinalIgnoreCase))
                return cfg.CustomFanCurveEnabled ? "curve" : "auto";
        }
        return cfg.CustomFanCurveEnabled ? "curve" : "auto";
    }

    private static string FormatCurveModeText(int cOff, int gOff)
    {
        if (cOff == 0 && gOff == 0) return "冰核双线温控";
        string cs = cOff >= 0 ? $"+{cOff}%" : $"{cOff}%";
        string gs = gOff >= 0 ? $"+{gOff}%" : $"{gOff}%";
        return $"冰核温控 (偏移 {cs} / {gs})";
    }

    private void UpdateFilteredTemperatures(double cpuTempC, double gpuTempC, bool snapImmediate)
    {
        if (_filteredCpuTempC <= 10.0)
        {
            _filteredCpuTempC = cpuTempC;
        }
        else if (!snapImmediate)
        {
            double cpuAlpha = cpuTempC > _filteredCpuTempC
                ? (cpuTempC >= 85.0 ? 0.35 : 0.14)
                : 0.08;
            _filteredCpuTempC += (cpuTempC - _filteredCpuTempC) * cpuAlpha;
        }
        else
        {
            _filteredCpuTempC = (_filteredCpuTempC * 0.5) + (cpuTempC * 0.5);
        }

        if (_filteredGpuTempC <= 10.0)
        {
            _filteredGpuTempC = gpuTempC;
        }
        else if (!snapImmediate)
        {
            double gpuAlpha = gpuTempC > _filteredGpuTempC
                ? (gpuTempC >= 80.0 ? 0.40 : 0.20)
                : 0.10;
            _filteredGpuTempC += (gpuTempC - _filteredGpuTempC) * gpuAlpha;
        }
        else
        {
            _filteredGpuTempC = (_filteredGpuTempC * 0.5) + (gpuTempC * 0.5);
        }
    }

    private (int cpuPct, int gpuPct) ComputeStabilizedDualFanTargets(
        double cpuTempC,
        double gpuTempC,
        int[] cpuDuties,
        int[] gpuDuties,
        int cpuOffsetPct = 0,
        int gpuOffsetPct = 0,
        bool snapImmediate = false,
        bool alreadyFiltered = false)
    {
        if (!alreadyFiltered)
            UpdateFilteredTemperatures(cpuTempC, gpuTempC, snapImmediate);

        int cOff = Math.Clamp(cpuOffsetPct, -20, 25);
        int gOff = Math.Clamp(gpuOffsetPct, -20, 25);

        int desiredCpu = Math.Clamp(EvaluateCurvePercent(_filteredCpuTempC, CpuCurveTempsC, cpuDuties) + cOff, 18, 100);
        int desiredGpu = Math.Clamp(EvaluateCurvePercent(_filteredGpuTempC, GpuCurveTempsC, gpuDuties) + gOff, 18, 100);

        if (_filteredCpuTempC >= 90.0 || cpuTempC >= 94.0) desiredCpu = 100;
        if (_filteredGpuTempC >= 85.0 || gpuTempC >= 87.0) desiredGpu = 100;

        if (snapImmediate)
        {
            _stabilizedCpuDuty = desiredCpu;
            _stabilizedGpuDuty = desiredGpu;
            _lastCpuRampUpUtc = DateTime.UtcNow;
            _lastGpuRampUpUtc = DateTime.UtcNow;
            return (desiredCpu, desiredGpu);
        }

        int outCpu = StabilizeChannel(desiredCpu, _filteredCpuTempC, fastThresholdC: 85.0, emergencyThresholdC: 91.5, ref _stabilizedCpuDuty, ref _lastCpuRampUpUtc);
        int outGpu = StabilizeChannel(desiredGpu, _filteredGpuTempC, fastThresholdC: 80.0, emergencyThresholdC: 86.0, ref _stabilizedGpuDuty, ref _lastGpuRampUpUtc);
        return (outCpu, outGpu);
    }

    private static int StabilizeChannel(
        int desired,
        double filteredTemp,
        double fastThresholdC,
        double emergencyThresholdC,
        ref int currentDuty,
        ref DateTime lastRampUpUtc)
    {
        DateTime now = DateTime.UtcNow;
        if (filteredTemp >= emergencyThresholdC)
        {
            currentDuty = 100;
            lastRampUpUtc = now;
            return 100;
        }

        if (currentDuty < 18)
        {
            currentDuty = desired;
            lastRampUpUtc = now;
            return currentDuty;
        }

        int diff = desired - currentDuty;

        if (diff >= 2 || (desired == 100 && currentDuty < 100))
        {
            int maxStepUp = filteredTemp >= fastThresholdC ? 6 : 2;
            currentDuty = Math.Min(desired, currentDuty + maxStepUp);
            lastRampUpUtc = now;
            return currentDuty;
        }

        if (diff <= -3 && (now - lastRampUpUtc).TotalSeconds >= 4.5)
        {
            currentDuty = Math.Max(desired, currentDuty - 2);
            return currentDuty;
        }

        return currentDuty;
    }

    public (bool ok, string message) SetMaxCool(bool enabled, FrostCoreConfig? cfg = null, double liveCpuTempC = 65, double liveGpuTempC = 58)
    {
        if (!_probed) Initialize();
        _maxCoolActive = enabled;

        if (!_hasClevoEc)
            return (false, "当前未以管理员权限连接蓝天 ACPI-WMI 接口（请点击授权管理员权限以控制风扇）");

        if (enabled)
        {
            bool ok = ApplyIndependentEcFanDuties(100, 100, forceWrite: true);
            FrostLogger.Info("FanEC", $"SetMaxCool(true) -> ok={ok}");
            lock (_snapshotLock)
            {
                _cachedSnapshot.MaxCoolActive = true;
                _cachedSnapshot.CpuFanDutyPercent = 100;
                _cachedSnapshot.GpuFanDutyPercent = 100;
                _cachedSnapshot.ControlModeText = "强冷风暴满速 (100%)";
            }
            return (ok, ok ? "强冷风暴已开启 (双涡轮立即拉满 100%)" : "写入 EC 强冷指令失败");
        }

        if (cfg is not null)
        {
            string activeMode = ResolveActiveFanMode(cfg);
            if (string.Equals(activeMode, "curve", StringComparison.OrdinalIgnoreCase))
            {
                var (cPct, gPct) = ComputeStabilizedDualFanTargets(
                    liveCpuTempC, liveGpuTempC,
                    cfg.FanCurveDuties, cfg.GpuFanCurveDuties,
                    cfg.CpuFanOffsetPercent, cfg.GpuFanOffsetPercent,
                    snapImmediate: true);
                ApplyIndependentEcFanDuties(cPct, gPct, forceWrite: true);
                lock (_snapshotLock)
                {
                    _cachedSnapshot.MaxCoolActive = false;
                    _cachedSnapshot.CpuFanDutyPercent = cPct;
                    _cachedSnapshot.GpuFanDutyPercent = gPct;
                    _cachedSnapshot.ControlModeText = FormatCurveModeText(cfg.CpuFanOffsetPercent, cfg.GpuFanOffsetPercent);
                }
                return (true, $"已关闭强冷，恢复双线温控 (CPU {cPct}% / GPU {gPct}%)");
            }
            if (string.Equals(activeMode, "manual", StringComparison.OrdinalIgnoreCase))
            {
                int cPct = Math.Clamp(cfg.ManualCpuFanPercent, 20, 100);
                int gPct = Math.Clamp(cfg.ManualGpuFanPercent, 20, 100);
                ApplyIndependentEcFanDuties(cPct, gPct, forceWrite: true);
                lock (_snapshotLock)
                {
                    _cachedSnapshot.MaxCoolActive = false;
                    _cachedSnapshot.CpuFanDutyPercent = cPct;
                    _cachedSnapshot.GpuFanDutyPercent = gPct;
                    _cachedSnapshot.ControlModeText = $"双风扇独立直控 (CPU {cPct}% / GPU {gPct}%)";
                }
                return (true, "已关闭强冷，恢复手动设定转速");
            }
        }

        RestoreEcAutoControl();
        lock (_snapshotLock)
        {
            _cachedSnapshot.MaxCoolActive = false;
            _cachedSnapshot.ControlModeText = "主板 EC 自动温控";
        }
        return (true, "已关闭强冷并归还主板 EC 自动温控");
    }

    public (bool ok, string message) ApplyCustomCurve(
        bool enabled,
        int[] cpuDuties,
        int[]? gpuDuties,
        FrostCoreConfig cfg,
        double liveCpuTempC = 65,
        double liveGpuTempC = 58)
    {
        if (!_probed) Initialize();
        if (cpuDuties.Length == 5)
        {
            for (int i = 0; i < 4; i++)
                cfg.FanCurveDuties[i] = Math.Clamp(cpuDuties[i], 18, 100);
            cfg.FanCurveDuties[4] = 100;
        }
        if (gpuDuties is { Length: 5 })
        {
            for (int i = 0; i < 4; i++)
                cfg.GpuFanCurveDuties[i] = Math.Clamp(gpuDuties[i], 18, 100);
            cfg.GpuFanCurveDuties[4] = 100;
        }

        cfg.CustomFanCurveEnabled = enabled;
        cfg.FanControlMode = enabled ? "curve" : "auto";

        if (!enabled)
        {
            _maxCoolActive = false;
            ConfigStore.Save(cfg);
            RestoreEcAutoControl();
            lock (_snapshotLock)
            {
                _cachedSnapshot.MaxCoolActive = false;
                _cachedSnapshot.ControlModeText = "主板 EC 自动温控";
            }
            return (true, "已切换回主板 EC 原生自动温控");
        }

        _maxCoolActive = false;
        var (cPct, gPct) = ComputeStabilizedDualFanTargets(
            liveCpuTempC, liveGpuTempC,
            cfg.FanCurveDuties, cfg.GpuFanCurveDuties,
            cfg.CpuFanOffsetPercent, cfg.GpuFanOffsetPercent,
            snapImmediate: true);
        cfg.ManualCpuFanPercent = cPct;
        cfg.ManualGpuFanPercent = gPct;
        ConfigStore.Save(cfg);

        if (!_hasClevoEc)
            return (false, "双风扇曲线已保存；需授予管理员权限方可接管 EC 风扇调速");

        ApplyIndependentEcFanDuties(cPct, gPct, forceWrite: true);
        FrostLogger.Info("FanEC", $"ApplyCustomCurve: cpu=[{string.Join(",", cfg.FanCurveDuties)}], gpu=[{string.Join(",", cfg.GpuFanCurveDuties)}], offsets={cfg.CpuFanOffsetPercent}/{cfg.GpuFanOffsetPercent}% -> immediate={cPct}/{gPct}%");
        lock (_snapshotLock)
        {
            _cachedSnapshot.MaxCoolActive = false;
            _cachedSnapshot.CpuFanDutyPercent = cPct;
            _cachedSnapshot.GpuFanDutyPercent = gPct;
            _cachedSnapshot.ControlModeText = FormatCurveModeText(cfg.CpuFanOffsetPercent, cfg.GpuFanOffsetPercent);
        }
        return (true, $"曲线已生效 (CPU {cPct}% / GPU {gPct}%)");
    }

    public (bool ok, string message) ApplyFanOffsets(
        int cpuOffsetPct,
        int gpuOffsetPct,
        FrostCoreConfig cfg,
        double liveCpuTempC = 65,
        double liveGpuTempC = 58)
    {
        if (!_probed) Initialize();
        cfg.CpuFanOffsetPercent = Math.Clamp(cpuOffsetPct, -20, 25);
        cfg.GpuFanOffsetPercent = Math.Clamp(gpuOffsetPct, -20, 25);
        cfg.FanControlMode = "curve";
        cfg.CustomFanCurveEnabled = true;
        ConfigStore.Save(cfg);

        if (!_hasClevoEc)
            return (false, "偏移已保存；需管理员权限方可控制 EC");

        _maxCoolActive = false;
        var (cPct, gPct) = ComputeStabilizedDualFanTargets(
            liveCpuTempC, liveGpuTempC,
            cfg.FanCurveDuties, cfg.GpuFanCurveDuties,
            cfg.CpuFanOffsetPercent, cfg.GpuFanOffsetPercent,
            snapImmediate: true);
        bool ok = ApplyIndependentEcFanDuties(cPct, gPct, forceWrite: true);
        lock (_snapshotLock)
        {
            _cachedSnapshot.MaxCoolActive = false;
            _cachedSnapshot.CpuFanDutyPercent = cPct;
            _cachedSnapshot.GpuFanDutyPercent = gPct;
            _cachedSnapshot.ControlModeText = FormatCurveModeText(cfg.CpuFanOffsetPercent, cfg.GpuFanOffsetPercent);
        }
        string cs = cfg.CpuFanOffsetPercent >= 0 ? $"+{cfg.CpuFanOffsetPercent}%" : $"{cfg.CpuFanOffsetPercent}%";
        string gs = cfg.GpuFanOffsetPercent >= 0 ? $"+{cfg.GpuFanOffsetPercent}%" : $"{cfg.GpuFanOffsetPercent}%";
        return (ok, $"转速偏移已生效：CPU {cs} ({cPct}%) · GPU {gs} ({gPct}%)");
    }

    public (bool ok, string message) ApplyManualFanSpeeds(int cpuPercent, int gpuPercent, FrostCoreConfig cfg)
    {
        if (!_probed) Initialize();
        int cPct = Math.Clamp(cpuPercent, 20, 100);
        int gPct = Math.Clamp(gpuPercent, 20, 100);
        cfg.FanControlMode = "manual";
        cfg.CustomFanCurveEnabled = false;
        cfg.ManualCpuFanPercent = cPct;
        cfg.ManualGpuFanPercent = gPct;
        ConfigStore.Save(cfg);

        if (!_hasClevoEc)
            return (false, "手动转速已保存；需管理员权限方可控制 EC");

        _maxCoolActive = false;
        bool ok = ApplyIndependentEcFanDuties(cPct, gPct, forceWrite: true);
        lock (_snapshotLock)
        {
            _cachedSnapshot.MaxCoolActive = false;
            _cachedSnapshot.CpuFanDutyPercent = cPct;
            _cachedSnapshot.GpuFanDutyPercent = gPct;
            _cachedSnapshot.ControlModeText = $"双风扇独立直控 (CPU {cPct}% / GPU {gPct}%)";
        }
        return (ok, ok ? $"已即刻锁定转速：CPU 风扇 {cPct}% · GPU 风扇 {gPct}%" : "写入 EC 转速失败");
    }

    public static int EvaluateCurvePercent(double tempC, int[] curveTemps, int[] duties)
    {
        if (duties is not { Length: >= 5 }) duties = [22, 34, 54, 76, 100];
        int lastIdx = curveTemps.Length - 1;
        if (tempC >= curveTemps[lastIdx]) return 100;
        if (tempC <= curveTemps[0]) return Math.Clamp(duties[0], 18, 100);

        for (int i = 0; i < lastIdx; i++)
        {
            double t0 = curveTemps[i];
            double t1 = curveTemps[i + 1];
            if (tempC >= t0 && tempC <= t1)
            {
                double ratio = (tempC - t0) / (t1 - t0);
                int interp = (int)Math.Round(duties[i] + ratio * (duties[i + 1] - duties[i]));
                return Math.Clamp(interp, 18, 100);
            }
        }
        return 100;
    }

    private void ProbeBoardAndFirmware()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            if (key is not null)
            {
                string vendor = (key.GetValue("BaseBoardManufacturer")?.ToString() ?? "").Trim();
                string sysVendor = (key.GetValue("SystemManufacturer")?.ToString() ?? "").Trim();
                string prod = (key.GetValue("BaseBoardProduct")?.ToString() ?? "PC").Trim();
                _biosVersion = (key.GetValue("BIOSVersion")?.ToString() ?? "--").Trim();

                object? ecMaj = key.GetValue("ECFirmwareMajorRelease");
                object? ecMin = key.GetValue("ECFirmwareMinorRelease");
                if (ecMaj is not null && ecMin is not null)
                    _ecVersion = $"1.{Convert.ToInt32(ecMaj):D2}.{Convert.ToInt32(ecMin):D2}";

                _isClevoBoard =
                    vendor.Contains("CLEVO", StringComparison.OrdinalIgnoreCase) ||
                    sysVendor.Contains("CLEVO", StringComparison.OrdinalIgnoreCase) ||
                    sysVendor.Contains("Hasee", StringComparison.OrdinalIgnoreCase) ||
                    sysVendor.Contains("Terrans", StringComparison.OrdinalIgnoreCase) ||
                    sysVendor.Contains("Sager", StringComparison.OrdinalIgnoreCase) ||
                    sysVendor.Contains("MACHENIKE", StringComparison.OrdinalIgnoreCase) ||
                    sysVendor.Contains("Thunderobot", StringComparison.OrdinalIgnoreCase) ||
                    ((string.Equals(vendor, "Notebook", StringComparison.OrdinalIgnoreCase) || _ecVersion.StartsWith("1.0", StringComparison.Ordinal)) &&
                     (prod.StartsWith("P7", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("P8", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("P6", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("PB", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("NH", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("NP", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("N8", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("N9", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("NV", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("PD", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("X17", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("X37", StringComparison.OrdinalIgnoreCase)));

                if (_isClevoBoard && string.Equals(vendor, "Notebook", StringComparison.OrdinalIgnoreCase))
                    _boardModel = $"Clevo {prod}";
                else
                    _boardModel = $"{vendor} {prod}".Trim();
            }
        }
        catch
        {
            // Ignore registry errors
        }
    }

    private void BindClevoAcpiWmiIfAvailable()
    {
        if (!_isElevated) return;
        if (_hasClevoEc && _clevoWmi is not null) return;

        lock (EcBusSync.Gate)
        {
            try
            {
                _clevoWmi?.Dispose();
                _clevoWmi = AcquireClevoWmiInstance();
                if (_clevoWmi is not null)
                {
                    _isClevoBoard = true;
                    _hasClevoEc = true;
                }
            }
            catch (Exception ex)
            {
                FrostLogger.Warn("FanEC", $"CLEVO_GET WMI bind warning: {ex.Message}");
                _hasClevoEc = false;
            }
        }
    }

    private static ManagementObject? AcquireClevoWmiInstance()
    {
        try
        {
            var opts = new System.Management.EnumerationOptions
            {
                Timeout = TimeSpan.FromMilliseconds(1200),
                ReturnImmediately = false
            };
            using var searcher = new ManagementObjectSearcher(
                new ManagementScope(@"root\WMI"),
                new ObjectQuery("SELECT * FROM CLEVO_GET"),
                opts);

            foreach (ManagementObject inst in searcher.Get())
            {
                return inst;
            }
        }
        catch
        {
            // Not elevated or non-Clevo board
        }
        return null;
    }

    private bool TryInvokeClevoWmiGetter(string methodName, out uint data)
    {
        data = 0;
        lock (EcBusSync.Gate)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    _clevoWmi ??= AcquireClevoWmiInstance();
                    if (_clevoWmi is null) return false;

                    using ManagementBaseObject? outParams = _clevoWmi.InvokeMethod(methodName, null, null);
                    if (outParams?["Data"] is not null)
                    {
                        data = Convert.ToUInt32(outParams["Data"]);
                        return true;
                    }
                    return false;
                }
                catch
                {
                    try { _clevoWmi?.Dispose(); } catch { }
                    _clevoWmi = null;
                }
            }
        }
        return false;
    }

    private bool TryInvokeClevoWmiSetter(string methodName, uint argData, out ushort returnCode)
    {
        returnCode = 0xFFFF;
        lock (EcBusSync.Gate)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    _clevoWmi ??= AcquireClevoWmiInstance();
                    if (_clevoWmi is null) return false;

                    using ManagementBaseObject inParams = _clevoWmi.GetMethodParameters(methodName);
                    inParams["Data"] = argData;
                    using ManagementBaseObject? outParams = _clevoWmi.InvokeMethod(methodName, inParams, null);
                    if (outParams?["Data1"] is not null)
                    {
                        returnCode = Convert.ToUInt16(outParams["Data1"]);
                    }
                    return true;
                }
                catch
                {
                    try { _clevoWmi?.Dispose(); } catch { }
                    _clevoWmi = null;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Sends a single EC mailbox command (FCMD=0xF8, FDAT=0xF9, FBUF=0xFA) atomically via CLEVO_GET SetH2RAMIndex(0x6B) + WritetH2RAM(0x75).
    /// Avoids Clevo DSDT SCMD Case 0x68's back-to-back 4-fan overwrite bug where Fan 2 (GPU) duty gets clobbered before the EC 1ms loop latches it,
    /// while remaining 100% synchronized inside Windows acpi.sys's EmbeddedControl lock.
    /// </summary>
    private bool TryWriteEcMailboxViaWmiH2Ram(byte fcmd, byte fdat, byte fbuf)
    {
        if (_supportsWmiH2RamMailbox == false)
            return false;

        lock (EcBusSync.Gate)
        {
            // INDX = offset 0x00F8 (FCMD..FBF1), width code 0x0002 (1 << 2 = 4 bytes)
            if (!TryInvokeClevoWmiSetter("SetH2RAMIndex", 0x000200F8u, out ushort idxRc) || idxRc == 0xFF)
            {
                _supportsWmiH2RamMailbox = false;
                return false;
            }

            uint payload = fcmd | ((uint)fdat << 8) | ((uint)fbuf << 16);
            if (!TryInvokeClevoWmiSetter("WritetH2RAM", payload, out ushort wrRc) || wrRc == 0xFF)
            {
                _supportsWmiH2RamMailbox = false;
                return false;
            }

            _supportsWmiH2RamMailbox = true;
            return true;
        }
    }

    private void ReadClevoWmiFanTelemetry(FanTelemetry fan, double gpuTempC)
    {
        if (!_hasClevoEc) return;

        int rawCpuRpm = 0;
        int rawGpuRpm = 0;
        ushort raw1 = 0, raw2 = 0, raw3 = 0;
        uint rpm12 = 0, rpm34 = 0;

        bool ok12 = TryInvokeClevoWmiGetter("GetFan12RPM", out rpm12);
        if (ok12)
        {
            // Verified in Clevo DSDT GCMD Case 0x70: Bits 15:0 = Fan 1 (CPU), Bits 31:16 = Fan 2 (GPU1)
            raw1 = (ushort)(rpm12 & 0xFFFFu);
            raw2 = (ushort)((rpm12 >> 16) & 0xFFFFu);
            rawCpuRpm = RawTachToRpm(raw1);
            if (!_gpuUsesFan3)
                rawGpuRpm = RawTachToRpm(raw2);
        }

        if (_gpuUsesFan3 || (rawGpuRpm == 0 && gpuTempC >= 54.0))
        {
            if (TryInvokeClevoWmiGetter("GetFan34RPM", out rpm34))
            {
                raw3 = (ushort)(rpm34 & 0xFFFFu);
                int fan3Rpm = RawTachToRpm(raw3);
                if (fan3Rpm > 0)
                {
                    _gpuUsesFan3 = true;
                    rawGpuRpm = fan3Rpm;
                }
            }
        }

        int? startupCpuDutyPct = null;
        int? startupGpuDutyPct = null;

        if (!_probeDumped)
        {
            _probeDumped = true;
            // Read Fan1Info/Fan2Info ONCE at startup for diagnostic dump only (zero ongoing AML Sleep(5ms) polling!)
            if (TryInvokeClevoWmiGetter("Fan1Info", out uint f1Info))
            {
                byte d1 = (byte)(f1Info & 0xFFu);
                if (d1 < 255) startupCpuDutyPct = d1 == 0 ? 0 : Math.Clamp((int)Math.Round(d1 * 100.0 / 255.0), 1, 100);
            }
            if (TryInvokeClevoWmiGetter("Fan2Info", out uint f2Info))
            {
                byte d2 = (byte)(f2Info & 0xFFu);
                if (d2 < 255) startupGpuDutyPct = d2 == 0 ? 0 : Math.Clamp((int)Math.Round(d2 * 100.0 / 255.0), 1, 100);
            }

            try
            {
                var diag = new
                {
                    Provider = "Clevo Kernel-Synchronized ACPI-WMI (CLEVO_GET)",
                    DirectPort62_66Access = false,
                    SupportsWmiH2RamMailbox = _supportsWmiH2RamMailbox,
                    Board = _boardModel,
                    Bios = _biosVersion,
                    Ec = _ecVersion,
                    OkGetFan12Rpm = ok12,
                    RawGetFan12Rpm = $"0x{rpm12:X8} (Fan1=0x{raw1:X4}->{rawCpuRpm}RPM, Fan2=0x{raw2:X4}->{rawGpuRpm}RPM)",
                    RawFan3Tach = $"0x{raw3:X4}",
                    InitialCpuDutyPct = startupCpuDutyPct,
                    InitialGpuDutyPct = startupGpuDutyPct
                };
                File.WriteAllText(
                    Path.Combine(ConfigStore.DataDirectory, "fan_probe.json"),
                    JsonSerializer.Serialize(diag, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        fan.CpuFanRpm = FilterRpm(rawCpuRpm, ref _lastValidCpuRpm, ref _missedCpuReads, ref _pendingCpuSpikeRpm);
        fan.GpuFanRpm = FilterRpm(rawGpuRpm, ref _lastValidGpuRpm, ref _missedGpuReads, ref _pendingGpuSpikeRpm);

        if (_weTookManualControl && (_lastAppliedCpuDutyPct > 0 || _lastAppliedGpuDutyPct > 0))
        {
            fan.CpuFanDutyPercent = _lastAppliedCpuDutyPct;
            fan.GpuFanDutyPercent = _lastAppliedGpuDutyPct;
        }
        else
        {
            fan.CpuFanDutyPercent = ResolveDutyPercent(startupCpuDutyPct, fan.CpuFanRpm, ref _lastValidCpuDuty);
            fan.GpuFanDutyPercent = ResolveDutyPercent(startupGpuDutyPct, fan.GpuFanRpm, ref _lastValidGpuDuty);
        }
    }

    private static int ResolveDutyPercent(int? ecDutyPct, int rpm, ref int lastValidDuty)
    {
        if (rpm <= 0)
        {
            lastValidDuty = 0;
            return 0;
        }

        int est = EstimateDutyFromRpm(rpm);
        if (ecDutyPct is int d && d is > 0 and <= 100 && Math.Abs(d - est) <= 32)
        {
            lastValidDuty = d;
            return d;
        }

        if (lastValidDuty > 0 && Math.Abs(lastValidDuty - est) <= 18)
            return lastValidDuty;

        lastValidDuty = est;
        return est;
    }

    private bool ApplyIndependentEcFanDuties(int cpuPct, int gpuPct, bool forceWrite)
    {
        cpuPct = Math.Clamp(cpuPct, 18, 100);
        gpuPct = Math.Clamp(gpuPct, 18, 100);
        DateTime now = DateTime.UtcNow;

        // Calm 30s keep-alive (down from 3.5s) — only write to EC when duty actually changes!
        bool heartbeatDue = (now - _lastEcDutyWriteUtc).TotalSeconds >= 30.0;
        if (!forceWrite && !heartbeatDue && _weTookManualControl &&
            cpuPct == _lastAppliedCpuDutyPct && gpuPct == _lastAppliedGpuDutyPct)
        {
            return true;
        }

        if (!_hasClevoEc) return false;

        byte rawCpuByte = (byte)Math.Clamp((int)Math.Round(cpuPct * 255.0 / 100.0), 42, 255);
        byte rawGpuByte = (byte)Math.Clamp((int)Math.Round(gpuPct * 255.0 / 100.0), 42, 255);

        bool applied = false;

        // Primary path: single-fan paced CLEVO_GET H2RAM mailbox writes (18ms apart so EC 1ms firmware loop latches Fan 1 AND Fan 2 reliably)
        if (TryWriteEcMailboxViaWmiH2Ram(0xC1, 0x01, rawCpuByte))
        {
            Thread.Sleep(18);
            bool okFan2 = TryWriteEcMailboxViaWmiH2Ram(0xC1, 0x02, rawGpuByte);
            if (_gpuUsesFan3)
            {
                Thread.Sleep(18);
                _ = TryWriteEcMailboxViaWmiH2Ram(0xC1, 0x03, rawGpuByte);
            }
            applied = okFan2;
        }

        // Fallback path for eSPI-only Clevo BIOSes without H2RAM 0x75: CLEVO_GET SetFanDuty (SCMD Case 0x68)
        if (!applied)
        {
            uint packedDuty = rawCpuByte | ((uint)rawGpuByte << 8) | ((uint)rawGpuByte << 16) | ((uint)rawGpuByte << 24);
            applied = TryInvokeClevoWmiSetter("SetFanDuty", packedDuty, out _);
        }

        if (applied)
        {
            _weTookManualControl = true;
            _lastAppliedCpuDutyPct = cpuPct;
            _lastAppliedGpuDutyPct = gpuPct;
            _lastValidCpuDuty = cpuPct;
            _lastValidGpuDuty = gpuPct;
            _lastEcDutyWriteUtc = now;
            return true;
        }
        return false;
    }

    public void RestoreEcAutoControl()
    {
        if (_hasClevoEc)
        {
            if (_supportsWmiH2RamMailbox != false && TryWriteEcMailboxViaWmiH2Ram(0xC1, 0xFF, 0x01))
            {
                Thread.Sleep(18);
                _ = TryWriteEcMailboxViaWmiH2Ram(0xC1, 0xFF, 0x02);
                Thread.Sleep(18);
                _ = TryWriteEcMailboxViaWmiH2Ram(0xC1, 0xFF, 0x03);
            }
            // Also invoke SCMD Case 0x69 bitmask 0x0F as universal fallback
            _ = TryInvokeClevoWmiSetter("SetFanAutoDuty", 0x0Fu, out _);
            FrostLogger.Info("FanEC", "Restored motherboard EC automatic fan control via kernel-synced CLEVO_GET.");
        }

        _weTookManualControl = false;
        _stabilizedCpuDuty = -1;
        _stabilizedGpuDuty = -1;
        _lastAppliedCpuDutyPct = -1;
        _lastAppliedGpuDutyPct = -1;
    }

    private static int EstimateDutyFromRpm(int rpm)
    {
        if (rpm <= 0) return 0;
        return Math.Clamp((int)Math.Round(rpm / 46.0), 15, 100);
    }

    private static int FilterRpm(int measuredRpm, ref int lastValidRpm, ref int missedCount, ref int pendingSpikeRpm)
    {
        if (measuredRpm > 0)
        {
            if (lastValidRpm > 0 &&
                Math.Abs(measuredRpm - lastValidRpm) > 2400 &&
                Math.Abs(measuredRpm - pendingSpikeRpm) > 450)
            {
                pendingSpikeRpm = measuredRpm;
                return lastValidRpm;
            }

            lastValidRpm = measuredRpm;
            missedCount = 0;
            pendingSpikeRpm = 0;
            return measuredRpm;
        }

        if (lastValidRpm > 0 && missedCount < 3)
        {
            missedCount++;
            return lastValidRpm;
        }

        lastValidRpm = 0;
        pendingSpikeRpm = 0;
        return 0;
    }

    private static int RawTachToRpm(ushort raw)
    {
        if (raw is < 310 or > 16000) return 0;
        int rpm = (int)Math.Round(2156220.0 / raw);
        return rpm is >= 350 and <= 7000 ? rpm : 0;
    }

    public void Dispose()
    {
        if (_weTookManualControl || _maxCoolActive || _emergencyActive)
        {
            RestoreEcAutoControl();
        }
        lock (EcBusSync.Gate)
        {
            try { _clevoWmi?.Dispose(); } catch { }
            _clevoWmi = null;
        }
    }
}
