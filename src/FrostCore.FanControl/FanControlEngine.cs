using System.Reflection;
using System.Text.Json;
using FrostCore.Shared;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace FrostCore.FanControl;

/// <summary>
/// Bounded Ring-0 Clevo EC (ports 0x62/0x66) &amp; multi-vendor fan controller.
/// Avoids root\WMI:CLEVO_GET DSDT AML loops that can deadlock WmiPrvSE/acpi.sys under concurrent EC polling.
/// </summary>
public sealed class FanControlEngine : IDisposable
{
    private const uint EcDataPort = 0x62;
    private const uint EcCmdPort = 0x66;
    private static readonly int[] CpuCurveTempsC = [55, 65, 74, 82, 90];
    private static readonly int[] GpuCurveTempsC = [52, 62, 70, 78, 85];

    private readonly object _snapshotLock = new();
    private FanTelemetry _cachedSnapshot = new();

    private bool _probed;
    private bool _isClevoBoard;
    private bool _hasDirectEc;
    private bool _probeDumped;
    private bool _gpuUsesFan3;

    // Fast pre-bound delegates into LibreHardwareMonitor's signed Ring0 driver
    private Func<bool>? _isRing0Open;
    private Func<uint, byte>? _readPort;
    private Action<uint, byte>? _writePort;
    private Mutex? _globalEcMutex;

    private string _boardModel = "Standard PC";
    private string _biosVersion = "--";
    private string _ecVersion = "--";

    private bool _maxCoolActive;
    private bool _emergencyActive;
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
    private DateTime _lastEc9EVerifyUtc = DateTime.MinValue;

    // Anti-collision glitch filter state
    private int _lastValidCpuRpm;
    private int _lastValidGpuRpm;
    private int _lastValidCpuDuty;
    private int _lastValidGpuDuty;
    private int _missedCpuReads;
    private int _missedGpuReads;
    private int _pendingCpuSpikeRpm;
    private int _pendingGpuSpikeRpm;

    public bool HasClevoWmi => _hasDirectEc;
    public string BoardModel => _boardModel;

    public void Initialize()
    {
        if (_probed) return;
        _probed = true;

        ProbeBoardAndFirmware();
        BindRing0DirectEcIfAvailable();
        FrostLogger.Info("FanEC", $"Initialized FanControlEngine: Board='{_boardModel}', BIOS={_biosVersion}, EC={_ecVersion}, IsClevo={_isClevoBoard}, HasDirectRing0Ec={_hasDirectEc}, GpuUsesFan3={_gpuUsesFan3}");

        lock (_snapshotLock)
        {
            _cachedSnapshot = new FanTelemetry
            {
                BoardModel = _boardModel,
                BiosVersion = _biosVersion,
                EcVersion = _ecVersion,
                ProviderName = _hasDirectEc ? "Clevo Ring-0 EC" : "System Auto EC",
                CanControlFans = _hasDirectEc,
                ControlModeText = _hasDirectEc ? "主板 EC 自动温控" : "系统默认温控"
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

            if (_hasDirectEc || target.CpuFanRpm == 0)
            {
                target.CpuFanRpm = _cachedSnapshot.CpuFanRpm;
                target.CpuFanDutyPercent = _cachedSnapshot.CpuFanDutyPercent;
            }
            if (_hasDirectEc || target.GpuFanRpm == 0)
            {
                target.GpuFanRpm = _cachedSnapshot.GpuFanRpm;
                target.GpuFanDutyPercent = _cachedSnapshot.GpuFanDutyPercent;
            }
        }
    }

    public void PollHardwareAndControl(double cpuTempC, double gpuTempC, FrostCoreConfig config)
    {
        if (!_probed) Initialize();
        if (_isClevoBoard && !_hasDirectEc)
            BindRing0DirectEcIfAvailable();

        var next = new FanTelemetry
        {
            BoardModel = _boardModel,
            BiosVersion = _biosVersion,
            EcVersion = _ecVersion,
            ProviderName = _hasDirectEc ? "Clevo Ring-0 EC" : "System Auto EC",
            CanControlFans = _hasDirectEc
        };

        // Hardware Safety Law #1: >=90C CPU or >=85C GPU forces 100% emergency cooling
        if (cpuTempC >= 90.0 || gpuTempC >= 85.0)
        {
            if (!_emergencyActive)
                FrostLogger.Warn("FanEC", $"EMERGENCY 100% COOLING ACTIVATED (CPU={cpuTempC:F1}C, GPU={gpuTempC:F1}C)!");
            _emergencyActive = true;
        }
        else if (_emergencyActive && cpuTempC <= 82.0 && gpuTempC <= 78.0)
        {
            _emergencyActive = false;
            FrostLogger.Info("FanEC", $"Emergency cooling cleared (CPU={cpuTempC:F1}C, GPU={gpuTempC:F1}C); resuming normal control.");
        }

        next.MaxCoolActive = _maxCoolActive;
        next.EmergencyOverrideActive = _emergencyActive;

        if (!_hasDirectEc)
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
            _lastCpuRampUpUtc = DateTime.UtcNow;
            _lastGpuRampUpUtc = DateTime.UtcNow;
            ApplyIndependentEcFanDuties(100, 100, forceWrite: true);
            next.ControlModeText = "高温紧急满速保护 (100%)";
        }
        else if (_maxCoolActive)
        {
            _stabilizedCpuDuty = 100;
            _stabilizedGpuDuty = 100;
            _lastCpuRampUpUtc = DateTime.UtcNow;
            _lastGpuRampUpUtc = DateTime.UtcNow;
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
                snapImmediate: false);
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

        ReadDirectEcFanTelemetry(next, gpuTempC);

        // Closed-loop anti-hijack check: if Clevo EC internally reset PWM duty away from our active target, re-assert immediately!
        // Note: Clevo EC firmware clamps its minimum spinning floor around 26% (~1700-1780 RPM) when commanded 18-26%; do not treat hardware floor clamping as drift.
        if (_weTookManualControl && !_emergencyActive && !_maxCoolActive)
        {
            bool cpuAtFloor = _lastAppliedCpuDutyPct <= 26 && next.CpuFanDutyPercent <= 27;
            bool gpuAtFloor = _lastAppliedGpuDutyPct <= 26 && next.GpuFanDutyPercent <= 27;
            bool cpuDrifted = !cpuAtFloor && _lastAppliedCpuDutyPct > 0 && next.CpuFanDutyPercent > 0 && Math.Abs(next.CpuFanDutyPercent - _lastAppliedCpuDutyPct) >= 7;
            bool gpuDrifted = !gpuAtFloor && _lastAppliedGpuDutyPct > 0 && next.GpuFanDutyPercent > 0 && Math.Abs(next.GpuFanDutyPercent - _lastAppliedGpuDutyPct) >= 7;
            if (cpuDrifted || gpuDrifted)
            {
                FrostLogger.WarnThrottled("ec_duty_drift", TimeSpan.FromMinutes(1), "FanEC",
                    $"EC PWM duty drift detected (target={_lastAppliedCpuDutyPct}/{_lastAppliedGpuDutyPct}%, read={next.CpuFanDutyPercent}/{next.GpuFanDutyPercent}%); re-asserting.");
                ApplyIndependentEcFanDuties(_lastAppliedCpuDutyPct, _lastAppliedGpuDutyPct, forceWrite: true);
                if (!cpuAtFloor) next.CpuFanDutyPercent = _lastAppliedCpuDutyPct;
                if (!gpuAtFloor) next.GpuFanDutyPercent = _lastAppliedGpuDutyPct;
            }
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

    /// <summary>
    /// Thermal-mass asymmetric EMA filter + anti-hunting deadband + 4.5s cooldown hold + smooth slew-rate limiter.
    /// Eliminates rapid fan rev-up / brake oscillation from sub-second Intel DTS core spikes while guaranteeing instant 100% emergency cooling.
    /// </summary>
    private (int cpuPct, int gpuPct) ComputeStabilizedDualFanTargets(
        double cpuTempC,
        double gpuTempC,
        int[] cpuDuties,
        int[] gpuDuties,
        int cpuOffsetPct = 0,
        int gpuOffsetPct = 0,
        bool snapImmediate = false)
    {
        if (_filteredCpuTempC <= 10.0)
        {
            _filteredCpuTempC = cpuTempC;
        }
        else if (!snapImmediate)
        {
            double cpuAlpha = cpuTempC > _filteredCpuTempC
                ? (cpuTempC >= 85.0 ? 0.50 : 0.14)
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
                ? (gpuTempC >= 80.0 ? 0.50 : 0.20)
                : 0.10;
            _filteredGpuTempC += (gpuTempC - _filteredGpuTempC) * gpuAlpha;
        }
        else
        {
            _filteredGpuTempC = (_filteredGpuTempC * 0.5) + (gpuTempC * 0.5);
        }

        int cOff = Math.Clamp(cpuOffsetPct, -20, 25);
        int gOff = Math.Clamp(gpuOffsetPct, -20, 25);

        int desiredCpu = Math.Clamp(EvaluateCurvePercent(_filteredCpuTempC, CpuCurveTempsC, cpuDuties) + cOff, 18, 100);
        int desiredGpu = Math.Clamp(EvaluateCurvePercent(_filteredGpuTempC, GpuCurveTempsC, gpuDuties) + gOff, 18, 100);

        // Mandatory thermal safety ceiling cannot be lowered by negative offsets
        if (cpuTempC >= 90.0) desiredCpu = 100;
        if (gpuTempC >= 85.0) desiredGpu = 100;

        if (snapImmediate)
        {
            _stabilizedCpuDuty = desiredCpu;
            _stabilizedGpuDuty = desiredGpu;
            _lastCpuRampUpUtc = DateTime.UtcNow;
            _lastGpuRampUpUtc = DateTime.UtcNow;
            return (desiredCpu, desiredGpu);
        }

        int outCpu = StabilizeChannel(desiredCpu, cpuTempC, fastThresholdC: 85.0, emergencyThresholdC: 90.0, ref _stabilizedCpuDuty, ref _lastCpuRampUpUtc);
        int outGpu = StabilizeChannel(desiredGpu, gpuTempC, fastThresholdC: 80.0, emergencyThresholdC: 85.0, ref _stabilizedGpuDuty, ref _lastGpuRampUpUtc);
        return (outCpu, outGpu);
    }

    private static int StabilizeChannel(
        int desired,
        double rawTemp,
        double fastThresholdC,
        double emergencyThresholdC,
        ref int currentDuty,
        ref DateTime lastRampUpUtc)
    {
        DateTime now = DateTime.UtcNow;
        if (rawTemp >= emergencyThresholdC)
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

        // Ramp up: require >= +2% deadband (unless reaching 100%), then glide smoothly (+2%/tick normal = +4%/s, +6%/tick hot = +12%/s)
        if (diff >= 2 || (desired == 100 && currentDuty < 100))
        {
            int maxStepUp = rawTemp >= fastThresholdC ? 6 : 2;
            currentDuty = Math.Min(desired, currentDuty + maxStepUp);
            lastRampUpUtc = now;
            return currentDuty;
        }

        // Ramp down: require >= 3% downward deadband AND 4.5s cooldown hold after last ramp-up, then glide down gently at -2%/tick (-4%/s)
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

        if (!_hasDirectEc)
            return (false, "当前未以管理员权限连接 EC 接口（请点击授权管理员权限以控制风扇）");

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

        // Turning off MaxCool: return seamlessly to whichever mode (curve / manual / auto) is currently configured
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
            return (true, "已切换回主板 EC 原生自动温控（手动滑块已自动解锁归位）");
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

        if (!_hasDirectEc)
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

        if (!_hasDirectEc)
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

        if (!_hasDirectEc)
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
                    ((string.Equals(vendor, "Notebook", StringComparison.OrdinalIgnoreCase) || _ecVersion.StartsWith("1.0", StringComparison.Ordinal)) &&
                     (prod.StartsWith("P7", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("P8", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("P6", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("PB", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("NH", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("NP", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("N8", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("N9", StringComparison.OrdinalIgnoreCase) ||
                      prod.StartsWith("X17", StringComparison.OrdinalIgnoreCase)));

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

    private void BindRing0DirectEcIfAvailable()
    {
        if (!_isClevoBoard) return;

        try
        {
            Assembly lhmAsm = typeof(Computer).Assembly;
            Type? ring0Type = lhmAsm.GetType("LibreHardwareMonitor.Hardware.Ring0");
            if (ring0Type is null) return;

            MethodInfo? isOpenMi = ring0Type.GetMethod("get_IsOpen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo? readMi = ring0Type.GetMethod("ReadIoPort", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, [typeof(uint)], null);
            MethodInfo? writeMi = ring0Type.GetMethod("WriteIoPort", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, [typeof(uint), typeof(byte)], null);

            if (isOpenMi is null || readMi is null || writeMi is null) return;

            _isRing0Open = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), isOpenMi);
            _readPort = (Func<uint, byte>)Delegate.CreateDelegate(typeof(Func<uint, byte>), readMi);
            _writePort = (Action<uint, byte>)Delegate.CreateDelegate(typeof(Action<uint, byte>), writeMi);

            try
            {
                _globalEcMutex ??= new Mutex(false, @"Global\Access_EC.Mutex");
            }
            catch
            {
                _globalEcMutex = null;
            }

            _hasDirectEc = _isRing0Open();
        }
        catch
        {
            _hasDirectEc = false;
        }
    }

    private void ReadDirectEcFanTelemetry(FanTelemetry fan, double gpuTempC)
    {
        if (_readPort is null || _writePort is null || _isRing0Open is null || !_isRing0Open())
            return;

        int rawCpuRpm = 0;
        int rawGpuRpm = 0;
        int? ecCpuDutyPct = null;
        int? ecGpuDutyPct = null;
        ushort d0d1 = 0, d2d3 = 0, d4d5 = 0;
        byte rawDuty1 = 0, rawDuty2 = 0;
        byte initStatus66 = 0;
        bool okD0 = false, okD2 = false, ok9E1 = false, ok9E2 = false;

        lock (EcBusSync.Gate)
        {
            bool hasMutex = TryWaitEcMutex(25);
            try
            {
                initStatus66 = _readPort(EcCmdPort);

                // 1. Read Fan 1 (CPU) 16-bit tach period at EC RAM 0xD0 (MSB) & 0xD1 (LSB)
                okD0 = TryReadEcRamWordVerified(0xD0, 0xD1, _lastValidCpuRpm, out d0d1);
                if (okD0) rawCpuRpm = RawTachToRpm(d0d1);

                // 2. Read Fan 2 (GPU1) 16-bit tach period at EC RAM 0xD2 (MSB) & 0xD3 (LSB)
                byte gpuHiAddr = _gpuUsesFan3 ? (byte)0xD4 : (byte)0xD2;
                byte gpuLoAddr = _gpuUsesFan3 ? (byte)0xD5 : (byte)0xD3;
                okD2 = TryReadEcRamWordVerified(gpuHiAddr, gpuLoAddr, _lastValidGpuRpm, out d2d3);
                if (okD2) rawGpuRpm = RawTachToRpm(d2d3);

                // 3. Check Fan 3 (0xD4/0xD5) if Fan 2 reads 0 while GPU is warm
                if (!_gpuUsesFan3 && rawGpuRpm == 0 && gpuTempC >= 54.0 && TryReadEcRamWordVerified(0xD4, 0xD5, 0, out d4d5))
                {
                    int fan3Rpm = RawTachToRpm(d4d5);
                    if (fan3Rpm > 0)
                    {
                        rawGpuRpm = fan3Rpm;
                        _gpuUsesFan3 = true;
                    }
                }

                // 4. Throttle 3-byte 0x9E duty readback to once every 5.0s under active control to avoid colliding with Windows acpi.sys
                DateTime nowUtc = DateTime.UtcNow;
                bool need9ERead = !_probeDumped || !_weTookManualControl || (nowUtc - _lastEc9EVerifyUtc).TotalSeconds >= 5.0;
                if (need9ERead)
                {
                    _lastEc9EVerifyUtc = nowUtc;
                    ok9E1 = TryReadEcCommand9EDutyVerified(1, out rawDuty1);
                    if (ok9E1 && rawDuty1 < 255)
                        ecCpuDutyPct = rawDuty1 == 0 ? 0 : Math.Clamp((int)Math.Round(rawDuty1 * 100.0 / 255.0), 1, 100);

                    byte gpuFanIdx = _gpuUsesFan3 ? (byte)3 : (byte)2;
                    ok9E2 = TryReadEcCommand9EDutyVerified(gpuFanIdx, out rawDuty2);
                    if (ok9E2 && rawDuty2 < 255)
                        ecGpuDutyPct = rawDuty2 == 0 ? 0 : Math.Clamp((int)Math.Round(rawDuty2 * 100.0 / 255.0), 1, 100);
                }
            }
            finally
            {
                if (hasMutex) ReleaseEcMutexSafe();
            }
        }

        if (!_probeDumped)
        {
            _probeDumped = true;
            try
            {
                var diag = new
                {
                    Provider = "Clevo Ring-0 Direct EC (0x62/0x66)",
                    Board = _boardModel,
                    Bios = _biosVersion,
                    Ec = _ecVersion,
                    InitStatusPort66 = $"0x{initStatus66:X2}",
                    OkD0 = okD0,
                    RawCpuTach_D0D1 = $"0x{d0d1:X4} ({d0d1}) -> {rawCpuRpm} RPM",
                    OkD2 = okD2,
                    RawGpuTach_D2D3 = $"0x{d2d3:X4} ({d2d3}) -> {rawGpuRpm} RPM",
                    RawFan3Tach_D4D5 = $"0x{d4d5:X4} ({d4d5})",
                    Ok9E1 = ok9E1,
                    RawEc9E_CpuDuty = $"0x{rawDuty1:X2} ({rawDuty1}/255) -> {ecCpuDutyPct}%",
                    Ok9E2 = ok9E2,
                    RawEc9E_GpuDuty = $"0x{rawDuty2:X2} ({rawDuty2}/255) -> {ecGpuDutyPct}%"
                };
                File.WriteAllText(
                    Path.Combine(ConfigStore.DataDirectory, "fan_probe.json"),
                    JsonSerializer.Serialize(diag, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        // 5. Filter transient port-contention glitches
        fan.CpuFanRpm = FilterRpm(rawCpuRpm, ref _lastValidCpuRpm, ref _missedCpuReads, ref _pendingCpuSpikeRpm);
        fan.GpuFanRpm = FilterRpm(rawGpuRpm, ref _lastValidGpuRpm, ref _missedGpuReads, ref _pendingGpuSpikeRpm);

        // 6. Assign true PWM Duty %
        if (_weTookManualControl && (_lastAppliedCpuDutyPct > 0 || _lastAppliedGpuDutyPct > 0))
        {
            fan.CpuFanDutyPercent = ecCpuDutyPct is > 0 and <= 100 ? ecCpuDutyPct.Value : _lastAppliedCpuDutyPct;
            fan.GpuFanDutyPercent = ecGpuDutyPct is > 0 and <= 100 ? ecGpuDutyPct.Value : _lastAppliedGpuDutyPct;
        }
        else
        {
            fan.CpuFanDutyPercent = ResolveDutyPercent(ecCpuDutyPct, fan.CpuFanRpm, ref _lastValidCpuDuty);
            fan.GpuFanDutyPercent = ResolveDutyPercent(ecGpuDutyPct, fan.GpuFanRpm, ref _lastValidGpuDuty);
        }
    }

    private static int ResolveDutyPercent(int? ec9EDutyPct, int rpm, ref int lastValidDuty)
    {
        if (rpm <= 0)
        {
            lastValidDuty = 0;
            return 0;
        }

        int est = EstimateDutyFromRpm(rpm);
        if (ec9EDutyPct is int d && d is > 0 and <= 100 && Math.Abs(d - est) <= 32)
        {
            lastValidDuty = d;
            return d;
        }

        if (lastValidDuty > 0 && Math.Abs(lastValidDuty - est) <= 18)
            return lastValidDuty;

        lastValidDuty = est;
        return est;
    }

    /// <summary>
    /// Fast low-traffic tach reader: accepts 1st read immediately when consistent with running RPM, only doing consensus retry on large jumps.
    /// </summary>
    private bool TryReadEcRamWordVerified(byte msbOffset, byte lsbOffset, int prevValidRpm, out ushort verifiedWord)
    {
        verifiedWord = 0;
        bool ok1 = TryReadEcRamWord(msbOffset, lsbOffset, out ushort w1);
        if (ok1 && prevValidRpm > 0)
        {
            int r1 = RawTachToRpm(w1);
            if (r1 > 0 && Math.Abs(r1 - prevValidRpm) <= 450)
            {
                verifiedWord = w1;
                return true;
            }
        }

        bool ok2 = TryReadEcRamWord(msbOffset, lsbOffset, out ushort w2);
        if (ok1 && ok2 && Math.Abs(w1 - w2) <= 24)
        {
            verifiedWord = w2;
            return true;
        }

        if (TryReadEcRamWord(msbOffset, lsbOffset, out ushort w3))
        {
            if (ok2 && Math.Abs(w2 - w3) <= 24)
            {
                verifiedWord = w3;
                return true;
            }
            if (ok1 && Math.Abs(w1 - w3) <= 24)
            {
                verifiedWord = w3;
                return true;
            }
        }
        return false;
    }

    private bool TryReadEcRamWord(byte msbOffset, byte lsbOffset, out ushort word)
    {
        word = 0;
        if (!TryReadEcRamByte(msbOffset, out byte hi)) return false;
        if (!TryReadEcRamByte(lsbOffset, out byte lo)) return false;
        word = (ushort)((hi << 8) | lo);
        return true;
    }

    private bool TryReadEcRamByte(byte offset, out byte value)
    {
        value = 0;
        if (_readPort is null || _writePort is null) return false;

        if (!WaitEcBusIdleForCommand()) return false;
        _writePort(EcCmdPort, 0x80); // RD_EC
        if (!WaitInputBufferEmpty()) return false;
        _writePort(EcDataPort, offset);
        if (!WaitOutputBufferFull()) return false;
        value = _readPort(EcDataPort);
        return true;
    }

    /// <summary>
    /// Verifies Clevo EC 0x9E 3-byte packet [ChipTemp, RemoteTemp, RawDuty255] via back-to-back consensus so shifted temp bytes are never misread as PWM duty.
    /// </summary>
    private bool TryReadEcCommand9EDutyVerified(byte fanIndex, out byte verifiedDuty255)
    {
        verifiedDuty255 = 0;
        bool ok1 = TryReadEcCommand9EPacket(fanIndex, out byte t1, out byte d1);
        bool ok2 = TryReadEcCommand9EPacket(fanIndex, out byte t2, out byte d2);

        static bool IsPlausibleTemp(byte t) => t is >= 18 and <= 112;

        if (ok1 && ok2 && IsPlausibleTemp(t1) && IsPlausibleTemp(t2) &&
            Math.Abs(t1 - t2) <= 2 && Math.Abs(d1 - d2) <= 3)
        {
            verifiedDuty255 = d2;
            return true;
        }

        if (TryReadEcCommand9EPacket(fanIndex, out byte t3, out byte d3) && IsPlausibleTemp(t3))
        {
            if (ok2 && IsPlausibleTemp(t2) && Math.Abs(t2 - t3) <= 2 && Math.Abs(d2 - d3) <= 3)
            {
                verifiedDuty255 = d3;
                return true;
            }
            if (ok1 && IsPlausibleTemp(t1) && Math.Abs(t1 - t3) <= 2 && Math.Abs(d1 - d3) <= 3)
            {
                verifiedDuty255 = d3;
                return true;
            }
        }
        return false;
    }

    private bool TryReadEcCommand9EPacket(byte fanIndex, out byte chipTemp, out byte rawDuty255)
    {
        chipTemp = 0;
        rawDuty255 = 0;
        if (_readPort is null || _writePort is null) return false;

        if (!WaitEcBusIdleForCommand()) return false;
        _writePort(EcCmdPort, 0x9E); // Clevo GetTempFanDuty
        if (!WaitInputBufferEmpty()) return false;
        _writePort(EcDataPort, fanIndex);

        if (!WaitOutputBufferFull()) return false;
        chipTemp = _readPort(EcDataPort); // byte 0: chip temp
        if (!WaitOutputBufferFull()) return false;
        _ = _readPort(EcDataPort);        // byte 1: remote temp
        if (!WaitOutputBufferFull()) return false;
        rawDuty255 = _readPort(EcDataPort); // byte 2: live PWM duty (0..255)
        return true;
    }

    private bool ApplyIndependentEcFanDuties(int cpuPct, int gpuPct, bool forceWrite)
    {
        cpuPct = Math.Clamp(cpuPct, 18, 100);
        gpuPct = Math.Clamp(gpuPct, 18, 100);
        DateTime now = DateTime.UtcNow;

        // Refresh EC at least every 3.5s as a calm keep-alive so Clevo EC internal trip points never override manual duty
        bool heartbeatDue = (now - _lastEcDutyWriteUtc).TotalSeconds >= 3.5;
        if (!forceWrite && !heartbeatDue && _weTookManualControl &&
            cpuPct == _lastAppliedCpuDutyPct && gpuPct == _lastAppliedGpuDutyPct)
        {
            return true;
        }

        if (_readPort is null || _writePort is null || _isRing0Open is null || !_isRing0Open())
            return false;

        byte rawCpuByte = (byte)Math.Clamp((int)Math.Round(cpuPct * 255.0 / 100.0), 42, 255);
        byte rawGpuByte = (byte)Math.Clamp((int)Math.Round(gpuPct * 255.0 / 100.0), 42, 255);
        byte gpuFanId = _gpuUsesFan3 ? (byte)3 : (byte)2;

        lock (EcBusSync.Gate)
        {
            bool hasMutex = TryWaitEcMutex(30);
            try
            {
                bool ok1 = WriteEcFanDutyCommand(1, rawCpuByte);
                bool ok2 = WriteEcFanDutyCommand(gpuFanId, rawGpuByte);
                if (ok1 || ok2)
                {
                    _weTookManualControl = true;
                    _lastAppliedCpuDutyPct = cpuPct;
                    _lastAppliedGpuDutyPct = gpuPct;
                    _lastValidCpuDuty = cpuPct;
                    _lastValidGpuDuty = gpuPct;
                    _lastEcDutyWriteUtc = now;
                    return true;
                }
            }
            finally
            {
                if (hasMutex) ReleaseEcMutexSafe();
            }
        }
        return false;
    }

    private bool WriteEcFanDutyCommand(byte fanId, byte rawDuty)
    {
        if (_writePort is null) return false;
        if (!WaitEcBusIdleForCommand()) return false;
        _writePort(EcCmdPort, 0x99);
        if (!WaitInputBufferEmpty()) return false;
        _writePort(EcDataPort, fanId);
        if (!WaitInputBufferEmpty()) return false;
        _writePort(EcDataPort, rawDuty);
        return true;
    }

    public void RestoreEcAutoControl()
    {
        if (!_hasDirectEc || _writePort is null || _isRing0Open is null || !_isRing0Open())
        {
            _weTookManualControl = false;
            _stabilizedCpuDuty = -1;
            _stabilizedGpuDuty = -1;
            _lastAppliedCpuDutyPct = -1;
            _lastAppliedGpuDutyPct = -1;
            return;
        }

        byte gpuFanId = _gpuUsesFan3 ? (byte)3 : (byte)2;
        lock (EcBusSync.Gate)
        {
            bool hasMutex = TryWaitEcMutex(30);
            try
            {
                // Clevo SetFanDutyAuto: cmd 0x99, data 0xFF, data fanId
                foreach (byte fanId in new byte[] { 1, gpuFanId })
                {
                    if (!WaitEcBusIdleForCommand()) continue;
                    _writePort(EcCmdPort, 0x99);
                    if (!WaitInputBufferEmpty()) continue;
                    _writePort(EcDataPort, 0xFF);
                    if (!WaitInputBufferEmpty()) continue;
                    _writePort(EcDataPort, fanId);
                }
            }
            finally
            {
                if (hasMutex) ReleaseEcMutexSafe();
            }
        }

        _weTookManualControl = false;
        _stabilizedCpuDuty = -1;
        _stabilizedGpuDuty = -1;
        _lastAppliedCpuDutyPct = -1;
        _lastAppliedGpuDutyPct = -1;
        FrostLogger.Info("FanEC", "Restored motherboard EC automatic fan control.");
    }

    /// <summary>
    /// Politely waits for Windows acpi.sys to finish any in-flight EC transaction (IBF=0 &amp; OBF=0) instead of stealing OBF bytes.
    /// </summary>
    private bool WaitEcBusIdleForCommand()
    {
        if (_readPort is null) return false;
        for (int i = 0; i < 1200; i++)
        {
            byte st = _readPort(EcCmdPort);
            if ((st & 0x03) == 0)
                return true;
            Thread.SpinWait(35);
        }
        return false;
    }

    private bool WaitInputBufferEmpty()
    {
        if (_readPort is null) return false;
        for (int i = 0; i < 2500; i++)
        {
            if ((_readPort(EcCmdPort) & 0x02) == 0)
                return true;
            Thread.SpinWait(25);
        }
        return false;
    }

    private bool WaitOutputBufferFull()
    {
        if (_readPort is null) return false;
        for (int i = 0; i < 2500; i++)
        {
            if ((_readPort(EcCmdPort) & 0x01) != 0)
                return true;
            Thread.SpinWait(25);
        }
        return false;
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

    private bool TryWaitEcMutex(int timeoutMs)
    {
        if (_globalEcMutex is null) return false;
        try
        {
            return _globalEcMutex.WaitOne(timeoutMs);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ReleaseEcMutexSafe()
    {
        try { _globalEcMutex?.ReleaseMutex(); } catch { }
    }

    public void Dispose()
    {
        if (_weTookManualControl || _maxCoolActive || _emergencyActive)
        {
            RestoreEcAutoControl();
        }
        try { _globalEcMutex?.Dispose(); } catch { }
    }
}
