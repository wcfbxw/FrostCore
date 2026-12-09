using System.Runtime.InteropServices;
using System.Text;
using FrostCore.Shared;

namespace FrostCore.Hardware;

public sealed class NvmlGpuService : IDisposable
{
    private const string NvmlLib = "nvml";
    private static bool _resolverRegistered;
    private static readonly object ResolverLock = new();

    private bool _initialized;
    private IntPtr _device;
    private string _name = "";
    private string _driverVersion = "--";
    private string _vbios = "--";
    private double _defaultLimitW;
    private double _minLimitW;
    private double _maxLimitW;
    private int _maxCoreMhz;
    private int _maxMemMhz;
    private int _idleP0Ticks;
    private int _closedLoopClockCapMhz;
    private bool _directPowerSupported = true;
    private bool _nvApiReady;
    private IntPtr _nvApiGpuHandle;
    private NvApiSetPstates20Delegate? _nvApiSetPstates20;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiInitDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiEnumGpusDelegate([Out] IntPtr[] handles, out uint count);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiSetPstates20Delegate(IntPtr gpuHandle, IntPtr pstatesInfo);

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr NvApiQueryInterface(uint interfaceId);

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [DllImport(NvmlLib, EntryPoint = "nvmlInit_v2")]
    private static extern int NvmlInit();

    [DllImport(NvmlLib, EntryPoint = "nvmlShutdown")]
    private static extern int NvmlShutdown();

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    private static extern int NvmlDeviceGetHandleByIndex(uint index, out IntPtr device);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetName")]
    private static extern int NvmlDeviceGetName(IntPtr device, byte[] name, uint length);

    [DllImport(NvmlLib, EntryPoint = "nvmlSystemGetDriverVersion")]
    private static extern int NvmlSystemGetDriverVersion(byte[] version, uint length);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetVbiosVersion")]
    private static extern int NvmlDeviceGetVbiosVersion(IntPtr device, byte[] version, uint length);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetTemperature")]
    private static extern int NvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetPowerUsage")]
    private static extern int NvmlDeviceGetPowerUsage(IntPtr device, out uint powerMw);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetPowerManagementDefaultLimit")]
    private static extern int NvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint defaultLimitMw);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetPowerManagementLimitConstraints")]
    private static extern int NvmlDeviceGetPowerManagementLimitConstraints(IntPtr device, out uint minLimitMw, out uint maxLimitMw);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetEnforcedPowerLimit")]
    private static extern int NvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint limitMw);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceSetPowerManagementLimit")]
    private static extern int NvmlDeviceSetPowerManagementLimit(IntPtr device, uint limitMw);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceSetGpuLockedClocks")]
    private static extern int NvmlDeviceSetGpuLockedClocks(IntPtr device, uint minGpuClockMhz, uint maxGpuClockMhz);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceResetGpuLockedClocks")]
    private static extern int NvmlDeviceResetGpuLockedClocks(IntPtr device);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetClockInfo")]
    private static extern int NvmlDeviceGetClockInfo(IntPtr device, int clockType, out uint clockMhz);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetMaxClockInfo")]
    private static extern int NvmlDeviceGetMaxClockInfo(IntPtr device, int clockType, out uint clockMhz);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetMemoryInfo")]
    private static extern int NvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetUtilizationRates")]
    private static extern int NvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetPerformanceState")]
    private static extern int NvmlDeviceGetPerformanceState(IntPtr device, out int pState);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetMaxPcieLinkGeneration")]
    private static extern int NvmlDeviceGetMaxPcieLinkGeneration(IntPtr device, out uint maxLinkGen);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetCurrPcieLinkWidth")]
    private static extern int NvmlDeviceGetCurrPcieLinkWidth(IntPtr device, out uint currLinkWidth);

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetFanSpeed")]
    private static extern int NvmlDeviceGetFanSpeed(IntPtr device, out uint speedPercent);

    private static void EnsureResolver()
    {
        lock (ResolverLock)
        {
            if (_resolverRegistered) return;
            _resolverRegistered = true;
            NativeLibrary.SetDllImportResolver(typeof(NvmlGpuService).Assembly, (libraryName, _, _) =>
            {
                if (!string.Equals(libraryName, NvmlLib, StringComparison.OrdinalIgnoreCase))
                    return IntPtr.Zero;

                string[] candidates =
                [
                    Path.Combine(Environment.SystemDirectory, "nvml.dll"),
                    @"C:\Program Files\NVIDIA Corporation\NVSMI\nvml.dll",
                    "nvml.dll"
                ];

                foreach (string path in candidates)
                {
                    if (NativeLibrary.TryLoad(path, out IntPtr handle))
                        return handle;
                }
                return IntPtr.Zero;
            });
        }
    }

    public bool TryInitialize()
    {
        if (_initialized) return true;
        try
        {
            EnsureResolver();
            int initRc = NvmlInit();
            if (initRc != 0)
            {
                FrostLogger.Warn("GPU", $"NvmlInit returned non-zero code {initRc} (no NVIDIA GPU or NVML unavailable).");
                return false;
            }
            int devRc = NvmlDeviceGetHandleByIndex(0, out _device);
            if (devRc != 0 || _device == IntPtr.Zero)
            {
                FrostLogger.Warn("GPU", $"NvmlDeviceGetHandleByIndex(0) failed with code {devRc}.");
                return false;
            }

            _name = ReadString((buf, len) => NvmlDeviceGetName(_device, buf, len), "NVIDIA GPU");
            _driverVersion = ReadString((buf, len) => NvmlSystemGetDriverVersion(buf, len), "--");
            _vbios = ReadString((buf, len) => NvmlDeviceGetVbiosVersion(_device, buf, len), "--").ToUpperInvariant();

            if (NvmlDeviceGetPowerManagementDefaultLimit(_device, out uint defMw) == 0)
                _defaultLimitW = Math.Round(defMw / 1000.0, 1);

            if (NvmlDeviceGetPowerManagementLimitConstraints(_device, out uint minMw, out uint maxMw) == 0)
            {
                _minLimitW = Math.Round(minMw / 1000.0, 1);
                _maxLimitW = Math.Round(maxMw / 1000.0, 1);
            }

            if (NvmlDeviceGetMaxClockInfo(_device, 0, out uint maxCore) == 0)
                _maxCoreMhz = (int)maxCore;
            if (NvmlDeviceGetMaxClockInfo(_device, 2, out uint maxMem) == 0)
                _maxMemMhz = (int)maxMem;

            _closedLoopClockCapMhz = _maxCoreMhz > 0 ? _maxCoreMhz : 1911;
            // Clear any leftover driver-level clock cap from previous sessions
            NvmlDeviceResetGpuLockedClocks(_device);
            TryInitializeNvApi();
            _initialized = true;
            FrostLogger.Info("GPU", $"Initialized NVIDIA GPU: '{_name}', Driver={_driverVersion}, VBIOS={_vbios}, Power={_minLimitW}/{_defaultLimitW}/{_maxLimitW}W, MaxClocks={_maxCoreMhz}/{_maxMemMhz}MHz, NvApiOcReady={_nvApiReady}");
            return true;
        }
        catch (Exception ex)
        {
            FrostLogger.Warn("GPU", $"NVML initialization exception: {ex.Message}");
            return false;
        }
    }

    public bool Update(GpuTelemetry gpu, HealthDiagnostic health, FrostCoreConfig config)
    {
        if (!_initialized && !TryInitialize())
            return false;

        gpu.Available = true;
        gpu.Vendor = "NVIDIA";
        gpu.Name = _name;
        gpu.DriverVersion = _driverVersion;
        gpu.VbiosVersion = _vbios;
        gpu.DefaultPowerLimitWatts = _defaultLimitW;
        gpu.MinPowerLimitWatts = _minLimitW;
        gpu.MaxVbiosPowerLimitWatts = _maxLimitW > 0 ? _maxLimitW : _defaultLimitW;
        gpu.MaxCoreClockMhz = _maxCoreMhz;
        gpu.MaxMemoryClockMhz = _maxMemMhz;
        gpu.DirectPowerLimitSupported = _directPowerSupported;

        if (NvmlDeviceGetTemperature(_device, 0, out uint temp) == 0)
            gpu.TempC = temp;

        if (NvmlDeviceGetPowerUsage(_device, out uint pwrMw) == 0)
            gpu.PowerWatts = Math.Round(pwrMw / 1000.0, 1);

        if (NvmlDeviceGetEnforcedPowerLimit(_device, out uint enfMw) == 0)
            gpu.EnforcedPowerLimitWatts = Math.Round(enfMw / 1000.0, 1);
        else
            gpu.EnforcedPowerLimitWatts = gpu.DefaultPowerLimitWatts;

        if (NvmlDeviceGetClockInfo(_device, 0, out uint coreClk) == 0)
            gpu.CoreClockMhz = (int)coreClk;

        if (NvmlDeviceGetClockInfo(_device, 2, out uint memClk) == 0)
            gpu.MemoryClockMhz = (int)memClk;

        if (NvmlDeviceGetMemoryInfo(_device, out NvmlMemory mem) == 0)
        {
            gpu.VramTotalGb = Math.Round(mem.Total / 1073741824.0, 1);
            gpu.VramUsedGb = Math.Round(mem.Used / 1073741824.0, 2);
        }

        if (NvmlDeviceGetUtilizationRates(_device, out NvmlUtilization util) == 0)
            gpu.CoreLoadPercent = (int)util.Gpu;

        if (NvmlDeviceGetPerformanceState(_device, out int pState) == 0)
            gpu.PState = $"P{pState}";

        if (NvmlDeviceGetMaxPcieLinkGeneration(_device, out uint gen) == 0 &&
            NvmlDeviceGetCurrPcieLinkWidth(_device, out uint width) == 0)
        {
            gpu.BusInterface = $"PCIe Gen{gen} x{width}";
        }

        // Idle P0 high-power diagnostic
        if (gpu.CoreLoadPercent <= 6 && gpu.PState == "P0" && gpu.PowerWatts >= 25.0)
        {
            _idleP0Ticks++;
            if (_idleP0Ticks >= 8)
            {
                health.GpuIdleP0Warning = true;
                health.GpuIdleDiagnosticText = $"检测到空载卡死 P0 ({gpu.PowerWatts:F1}W)，建议将 NVIDIA 电源管理设为自适应/正常";
            }
        }
        else
        {
            _idleP0Ticks = 0;
            health.GpuIdleP0Warning = false;
            health.GpuIdleDiagnosticText = $"空载节能正常 ({gpu.PState} · {gpu.PowerWatts:F1}W)";
        }

        // Closed-loop fallback if user set a power or thermal cap on a locked-VBIOS laptop GPU
        RunClosedLoopThermalPowerControl(gpu, config);
        return true;
    }

    public bool TryGetFanSpeedPercent(out int percent)
    {
        percent = 0;
        if (!_initialized || _device == IntPtr.Zero) return false;
        if (NvmlDeviceGetFanSpeed(_device, out uint spd) == 0 && spd <= 100)
        {
            percent = (int)spd;
            return true;
        }
        return false;
    }

    private void TryInitializeNvApi()
    {
        if (_nvApiReady) return;
        try
        {
            IntPtr pInit = NvApiQueryInterface(0x0150E828);
            IntPtr pEnum = NvApiQueryInterface(0xE5AC921F);
            IntPtr pSet = NvApiQueryInterface(0x0F4DAE6B);
            if (pInit == IntPtr.Zero || pEnum == IntPtr.Zero || pSet == IntPtr.Zero)
                return;

            var initFn = Marshal.GetDelegateForFunctionPointer<NvApiInitDelegate>(pInit);
            if (initFn() != 0) return;

            var enumFn = Marshal.GetDelegateForFunctionPointer<NvApiEnumGpusDelegate>(pEnum);
            var handles = new IntPtr[64];
            if (enumFn(handles, out uint count) != 0 || count == 0 || handles[0] == IntPtr.Zero)
                return;

            _nvApiGpuHandle = handles[0];
            _nvApiSetPstates20 = Marshal.GetDelegateForFunctionPointer<NvApiSetPstates20Delegate>(pSet);
            _nvApiReady = true;
        }
        catch
        {
            _nvApiReady = false;
        }
    }

    private bool TryApplyNvApiClockOffsets(int coreOffsetMhz, int memOffsetMhz)
    {
        if (!_nvApiReady) TryInitializeNvApi();
        if (!_nvApiReady || _nvApiSetPstates20 is null || _nvApiGpuHandle == IntPtr.Zero)
            return false;

        // Verified NV_GPU_PERF_PSTATES20_INFO_V2 layout (ver=2, sizeof=7416)
        const int StructSize = 7416;
        IntPtr buf = Marshal.AllocHGlobal(StructSize);
        try
        {
            for (int k = 0; k < StructSize; k += 4)
                Marshal.WriteInt32(buf, k, 0);

            Marshal.WriteInt32(buf, 0, unchecked((int)((2u << 16) | StructSize))); // version
            Marshal.WriteInt32(buf, 8, 1);  // numPstates = 1 (P0)
            Marshal.WriteInt32(buf, 12, 2); // numClocks = 2 (Graphics + Memory)
            Marshal.WriteInt32(buf, 20, 0); // PState[0].pstateId = P0

            // Clock[0] @ offset 28: Domain 0 (Graphics Core), Type 1 (Range), Delta @ offset 40 (kHz)
            Marshal.WriteInt32(buf, 28, 0);
            Marshal.WriteInt32(buf, 32, 1);
            Marshal.WriteInt32(buf, 40, Math.Clamp(coreOffsetMhz, -200, 300) * 1000);

            // Clock[1] @ offset 72: Domain 4 (VRAM), Type 1 (Range), Delta @ offset 84 (kHz)
            Marshal.WriteInt32(buf, 72, 4);
            Marshal.WriteInt32(buf, 76, 1);
            Marshal.WriteInt32(buf, 84, Math.Clamp(memOffsetMhz, -500, 1000) * 1000);

            return _nvApiSetPstates20(_nvApiGpuHandle, buf) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    public (bool ok, string message) ApplyGpuTuning(FrostCoreConfig cfg)
    {
        if (!_initialized && !TryInitialize())
            return (false, "未检测到 NVIDIA 显卡驱动接口");

        int effCore = cfg.GpuCoreOffsetEnabled ? cfg.GpuCoreOffsetMhz : 0;
        int effMem = cfg.GpuMemOffsetEnabled ? cfg.GpuMemOffsetMhz : 0;
        bool ocOk = TryApplyNvApiClockOffsets(effCore, effMem);

        double effWatts = cfg.GpuPowerLimitEnabled ? cfg.GpuTargetPowerWatts : 0;
        var (pwrOk, _) = ApplyGpuPowerTarget(effWatts);

        if (!cfg.GpuPowerLimitEnabled && !cfg.GpuTempLimitEnabled)
        {
            NvmlDeviceResetGpuLockedClocks(_device);
            _closedLoopClockCapMhz = _maxCoreMhz > 0 ? _maxCoreMhz : 1911;
        }

        var parts = new List<string>();
        if (cfg.GpuCoreOffsetEnabled) parts.Add($"核心 {(effCore >= 0 ? "+" : "")}{effCore}MHz");
        if (cfg.GpuMemOffsetEnabled) parts.Add($"显存 +{effMem}MHz");
        if (cfg.GpuPowerLimitEnabled && effWatts > 0) parts.Add($"功耗上限 {effWatts:F0}W");
        if (cfg.GpuTempLimitEnabled) parts.Add($"温度墙 {cfg.GpuTargetTempC}°C");

        if (parts.Count == 0)
        {
            FrostLogger.Info("GPU", "ApplyGpuTuning: all items unchecked -> restored stock clocks and power limit.");
            return (true, "显卡配置已应用：已恢复出厂默认状态 (+0MHz · 默认最高功耗)");
        }

        FrostLogger.Info("GPU", $"ApplyGpuTuning: [{string.Join(", ", parts)}] -> nvapiOcOk={ocOk}, pwrOk={pwrOk}, directPowerSupported={_directPowerSupported}");
        return (ocOk || pwrOk, $"已应用勾选显卡配置：{string.Join(" · ", parts)}");
    }

    public (bool ok, string message) ResetGpuDefaults(FrostCoreConfig cfg)
    {
        cfg.GpuCoreOffsetEnabled = false;
        cfg.GpuMemOffsetEnabled = false;
        cfg.GpuPowerLimitEnabled = false;
        cfg.GpuTempLimitEnabled = false;
        cfg.GpuCoreOffsetMhz = 0;
        cfg.GpuMemOffsetMhz = 0;
        cfg.GpuTargetPowerWatts = 0;
        cfg.GpuTargetTempC = 78;

        if (!_initialized && !TryInitialize())
            return (false, "未检测到 NVIDIA 显卡接口");

        _ = TryApplyNvApiClockOffsets(0, 0);
        NvmlDeviceResetGpuLockedClocks(_device);
        if (_defaultLimitW > 0)
            NvmlDeviceSetPowerManagementLimit(_device, (uint)(_defaultLimitW * 1000));
        _closedLoopClockCapMhz = _maxCoreMhz > 0 ? _maxCoreMhz : 1911;
        _directPowerSupported = true;
        FrostLogger.Info("GPU", $"ResetGpuDefaults: restored +0/+0 MHz and default power limit ({_defaultLimitW:F0}W).");

        return (true, $"显卡已全部恢复出厂默认 (核心/显存 +0 MHz · 功耗上限 {_defaultLimitW:F0} W)");
    }

    public (bool ok, string message) ApplyGpuPowerTarget(double targetWatts)
    {
        if (!_initialized && !TryInitialize())
            return (false, "未检测到 NVIDIA NVML 接口");

        if (targetWatts <= 0 || (_maxLimitW > 0 && targetWatts >= _maxLimitW))
        {
            NvmlDeviceResetGpuLockedClocks(_device);
            if (_defaultLimitW > 0)
                NvmlDeviceSetPowerManagementLimit(_device, (uint)(_defaultLimitW * 1000));
            _closedLoopClockCapMhz = _maxCoreMhz > 0 ? _maxCoreMhz : 1911;
            return (true, $"已恢复 VBIOS 默认最高功耗上限 ({_defaultLimitW:F0} W)");
        }

        uint targetMw = (uint)Math.Round(targetWatts * 1000.0);
        int rc = NvmlDeviceSetPowerManagementLimit(_device, targetMw);
        if (rc == 0)
        {
            _directPowerSupported = true;
            return (true, $"已通过 NVML 原生设定显卡功耗墙: {targetWatts:F0} W");
        }

        // Fallback to closed-loop clock capping on locked laptop VBIOS
        _directPowerSupported = false;
        FrostLogger.Info("GPU", $"NVML SetPowerManagementLimit({targetWatts:F0}W) returned rc={rc}; activated closed-loop clock capping.");
        return (true, $"当前 VBIOS 锁定直接改瓦数，已自动启用闭环动态锁频限功 (目标 {targetWatts:F0} W)");
    }

    private void RunClosedLoopThermalPowerControl(GpuTelemetry gpu, FrostCoreConfig config)
    {
        bool hasPowerTarget = config.GpuPowerLimitEnabled &&
                              config.GpuTargetPowerWatts > 30 &&
                              (gpu.MaxVbiosPowerLimitWatts <= 0 || config.GpuTargetPowerWatts < gpu.MaxVbiosPowerLimitWatts);
        bool overTemp = config.GpuTempLimitEnabled && config.GpuTargetTempC >= 60 && gpu.TempC > config.GpuTargetTempC;

        if (!config.GpuPowerLimitEnabled && !config.GpuTempLimitEnabled)
        {
            int fullMax = _maxCoreMhz > 0 ? _maxCoreMhz : 1911;
            if (_closedLoopClockCapMhz < fullMax)
            {
                _closedLoopClockCapMhz = fullMax;
                NvmlDeviceResetGpuLockedClocks(_device);
            }
            return;
        }

        int maxAllowed = _maxCoreMhz > 0 ? _maxCoreMhz : 1911;
        bool needPowerLoop = hasPowerTarget && !_directPowerSupported;
        if (!needPowerLoop && !overTemp && _closedLoopClockCapMhz >= maxAllowed)
            return;

        bool overPower = needPowerLoop && gpu.PowerWatts > config.GpuTargetPowerWatts + 2.5;
        bool underBudget = (!needPowerLoop || gpu.PowerWatts < config.GpuTargetPowerWatts - 6.0) &&
                           (!config.GpuTempLimitEnabled || gpu.TempC <= config.GpuTargetTempC - 2);

        if (overPower || overTemp)
        {
            _closedLoopClockCapMhz = Math.Max(900, _closedLoopClockCapMhz - 45);
            NvmlDeviceSetGpuLockedClocks(_device, 139, (uint)_closedLoopClockCapMhz);
            FrostLogger.Info("GPU", $"Closed-loop cap engaged: maxClk={_closedLoopClockCapMhz}MHz (temp={gpu.TempC}C/{config.GpuTargetTempC}C, pwr={gpu.PowerWatts:F1}W/{config.GpuTargetPowerWatts:F0}W)");
        }
        else if (underBudget && _closedLoopClockCapMhz < maxAllowed)
        {
            _closedLoopClockCapMhz = Math.Min(maxAllowed, _closedLoopClockCapMhz + 30);
            if (_closedLoopClockCapMhz >= maxAllowed)
            {
                NvmlDeviceResetGpuLockedClocks(_device);
                FrostLogger.Info("GPU", $"Closed-loop cap fully unlocked back to max boost ({maxAllowed}MHz, temp={gpu.TempC}C).");
            }
            else
            {
                NvmlDeviceSetGpuLockedClocks(_device, 139, (uint)_closedLoopClockCapMhz);
            }
        }
    }

    private static string ReadString(Func<byte[], uint, int> getter, string fallback)
    {
        byte[] buffer = new byte[128];
        if (getter(buffer, (uint)buffer.Length) != 0)
            return fallback;
        int len = Array.IndexOf(buffer, (byte)0);
        if (len < 0) len = buffer.Length;
        string s = Encoding.ASCII.GetString(buffer, 0, len).Trim();
        return string.IsNullOrEmpty(s) ? fallback : s;
    }

    public void Dispose()
    {
        if (!_initialized) return;
        try
        {
            NvmlDeviceResetGpuLockedClocks(_device);
            NvmlShutdown();
        }
        catch
        {
            // Ignore shutdown errors
        }
        _initialized = false;
    }
}
