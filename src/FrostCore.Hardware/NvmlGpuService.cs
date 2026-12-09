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
    private uint _pciDeviceId;
    private uint _pciSubVendorId;
    private IntPtr _nvApiGpuHandle;
    private NvApiSetPstates20Delegate? _nvApiSetPstates20;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiInitDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiEnumGpusDelegate([Out] IntPtr[] handles, out uint count);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiSetPstates20Delegate(IntPtr gpuHandle, IntPtr pstatesInfo);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGetPciIdentifiersDelegate(IntPtr gpuHandle, out uint deviceId, out uint subSystemId, out uint revisionId, out uint extDeviceId);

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

    [DllImport(NvmlLib, EntryPoint = "nvmlDeviceGetPowerManagementLimit")]
    private static extern int NvmlDeviceGetPowerManagementLimit(IntPtr device, out uint limitMw);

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

            if (NvmlDeviceGetPowerManagementDefaultLimit(_device, out uint defMw) == 0 && defMw > 0)
                _defaultLimitW = Math.Round(defMw / 1000.0, 1);

            if (NvmlDeviceGetPowerManagementLimitConstraints(_device, out uint minMw, out uint maxMw) == 0 && maxMw > 0)
            {
                _minLimitW = Math.Round(minMw / 1000.0, 1);
                _maxLimitW = Math.Round(maxMw / 1000.0, 1);
            }
            else
            {
                // Many mobile / MXM VBIOSes (e.g. Clevo MXM GTX 1080 86.04.2A.00.2C) lock runtime power limit constraints in NVML
                _directPowerSupported = false;
            }

            if ((_defaultLimitW <= 0 || _maxLimitW <= 0) &&
                NvmlDeviceGetPowerManagementLimit(_device, out uint curLimitMw) == 0 && curLimitMw > 0)
            {
                double curW = Math.Round(curLimitMw / 1000.0, 1);
                if (_defaultLimitW <= 0) _defaultLimitW = curW;
                if (_maxLimitW <= 0) _maxLimitW = curW;
            }

            if ((_defaultLimitW <= 0 || _maxLimitW <= 0) &&
                NvmlDeviceGetEnforcedPowerLimit(_device, out uint initEnfMw) == 0 && initEnfMw > 0)
            {
                double enfW = Math.Round(initEnfMw / 1000.0, 1);
                if (_defaultLimitW <= 0) _defaultLimitW = enfW;
                if (_maxLimitW <= 0) _maxLimitW = enfW;
            }

            if (NvmlDeviceGetMaxClockInfo(_device, 0, out uint maxCore) == 0)
                _maxCoreMhz = (int)maxCore;
            if (NvmlDeviceGetMaxClockInfo(_device, 2, out uint maxMem) == 0)
                _maxMemMhz = (int)maxMem;

            _closedLoopClockCapMhz = _maxCoreMhz > 0 ? _maxCoreMhz : 1911;
            // Clear any leftover driver-level clock cap from previous sessions
            NvmlDeviceResetGpuLockedClocks(_device);
            TryInitializeNvApi();

            // Multi-tier VBIOS / PCI ID / Architecture TGP fallback for locked Mobile & MXM GPUs where NVML omits limit queries
            if (_maxLimitW <= 0 || _defaultLimitW <= 0)
            {
                var (estDefW, estMaxW) = EstimateMobileOrMxmVbiosTgpWatts(_name, _vbios, _pciDeviceId, _pciSubVendorId);
                if (_defaultLimitW <= 0) _defaultLimitW = estDefW;
                if (_maxLimitW <= 0) _maxLimitW = estMaxW;
                if (_minLimitW <= 0) _minLimitW = Math.Round(estMaxW * 0.45, 0);
            }

            _initialized = true;
            FrostLogger.Info("GPU", $"Initialized NVIDIA GPU: '{_name}' (PCI=0x{_pciDeviceId:X4}, SubVendor=0x{_pciSubVendorId:X4}), Driver={_driverVersion}, VBIOS={_vbios}, Power={_minLimitW}/{_defaultLimitW}/{_maxLimitW}W, DirectPower={_directPowerSupported}, MaxClocks={_maxCoreMhz}/{_maxMemMhz}MHz, NvApiOcReady={_nvApiReady}");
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
        {
            gpu.PowerWatts = Math.Round(pwrMw / 1000.0, 1);
            // Dynamically ratchet up MaxVbiosPowerLimitWatts if an unlocked/Prema MXM VBIOS draws higher real wattage under load
            if (gpu.PowerWatts > _maxLimitW + 2.5 && gpu.PowerWatts <= 650.0)
            {
                _maxLimitW = Math.Ceiling(gpu.PowerWatts / 5.0) * 5.0;
                gpu.MaxVbiosPowerLimitWatts = _maxLimitW;
            }
        }

        if (NvmlDeviceGetEnforcedPowerLimit(_device, out uint enfMw) == 0 && enfMw > 0)
            gpu.EnforcedPowerLimitWatts = Math.Round(enfMw / 1000.0, 1);
        else
            gpu.EnforcedPowerLimitWatts = config.GpuPowerLimitEnabled && config.GpuTargetPowerWatts > 30
                ? config.GpuTargetPowerWatts
                : (gpu.DefaultPowerLimitWatts > 0 ? gpu.DefaultPowerLimitWatts : gpu.MaxVbiosPowerLimitWatts);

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

        // Idle high-power diagnostic (catches P0, P2, and P3 high-clock idle states without resetting on P0<->P3 oscillation)
        bool isDeepSaveState = gpu.PState is "P8" or "P5";
        if (gpu.CoreLoadPercent <= 6 && !isDeepSaveState && gpu.PowerWatts >= 22.0)
        {
            _idleP0Ticks = Math.Min(30, _idleP0Ticks + 1);
            if (_idleP0Ticks >= 6)
            {
                health.GpuIdleP0Warning = true;
                health.GpuIdleDiagnosticText = $"空载驻留高频 ({gpu.PState} · {gpu.PowerWatts:F1}W)，检查高刷屏/后台占用或电源模式";
            }
            else
            {
                health.GpuIdleP0Warning = false;
                health.GpuIdleDiagnosticText = $"高频状态回落观察中 ({gpu.PState} · {gpu.PowerWatts:F1}W)";
            }
        }
        else
        {
            _idleP0Ticks = Math.Max(0, _idleP0Ticks - 2);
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

            IntPtr pGetPci = NvApiQueryInterface(0x2DDFB66E);
            if (pGetPci != IntPtr.Zero)
            {
                var pciFn = Marshal.GetDelegateForFunctionPointer<NvApiGetPciIdentifiersDelegate>(pGetPci);
                if (pciFn(_nvApiGpuHandle, out uint devId, out uint subSysId, out _, out uint extDevId) == 0)
                {
                    _pciDeviceId = extDevId != 0 ? extDevId : ((devId >> 16) & 0xFFFFu);
                    _pciSubVendorId = subSysId & 0xFFFFu;
                }
            }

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

    private static (double defaultW, double maxW) EstimateMobileOrMxmVbiosTgpWatts(
        string gpuName,
        string vbios,
        uint pciDevId,
        uint subVendorId)
    {
        string n = gpuName.ToUpperInvariant();
        string vb = vbios.ToUpperInvariant();
        bool isClevo = subVendorId == 0x1558;
        bool isMaxQ = n.Contains("MAX-Q", StringComparison.Ordinal);
        bool isLaptop = isMaxQ || n.Contains("LAPTOP", StringComparison.Ordinal) || n.Contains("MOBILE", StringComparison.Ordinal) || isClevo ||
                        pciDevId is 0x1BE0 or 0x1BA0 or 0x1BA1 or 0x1BA2 or 0x1BE1 or 0x1C20 or 0x1C60;

        // Clevo MXM / Pascal 10-series
        if (n.Contains("1080 TI", StringComparison.Ordinal)) return (250, 250);
        if (n.Contains("1080", StringComparison.Ordinal) || pciDevId is 0x1BE0 or 0x1BA0)
        {
            if (isMaxQ || pciDevId == 0x1BA0) return (110, 110);
            if (isClevo || vb.StartsWith("86.04.2A", StringComparison.Ordinal) || vb.StartsWith("86.04.53", StringComparison.Ordinal) || vb.StartsWith("86.04.6E", StringComparison.Ordinal))
                return (190, 200); // Clevo P870DM2/DM3 & P775DM3/TM1 MXM 3.0b GTX 1080 (190W~200W)
            return isLaptop ? (150, 165) : (180, 216);
        }
        if (n.Contains("1070", StringComparison.Ordinal) || pciDevId is 0x1BA1 or 0x1BE1 or 0x1BA2)
        {
            if (isMaxQ || pciDevId == 0x1BA2) return (90, 90);
            if (isClevo || vb.StartsWith("86.04.56", StringComparison.Ordinal) || vb.StartsWith("86.04.2B", StringComparison.Ordinal))
                return (125, 135);
            return isLaptop ? (115, 125) : (150, 180);
        }
        if (n.Contains("1060", StringComparison.Ordinal))
        {
            if (isMaxQ) return (70, 70);
            return isLaptop ? (80, isClevo ? 90 : 85) : (120, 140);
        }
        if (n.Contains("1050 TI", StringComparison.Ordinal)) return (75, 75);
        if (n.Contains("1050", StringComparison.Ordinal)) return (65, 75);

        // Maxwell 900M / MXM series
        if (n.Contains("980M", StringComparison.Ordinal)) return isClevo ? (115, 125) : (100, 100);
        if (n.Contains("980", StringComparison.Ordinal)) return isLaptop ? (180, 200) : (165, 195);
        if (n.Contains("970M", StringComparison.Ordinal)) return isClevo ? (80, 85) : (75, 75);
        if (n.Contains("965M", StringComparison.Ordinal)) return (60, 65);
        if (n.Contains("960M", StringComparison.Ordinal)) return (50, 55);

        // Turing 16 / 20-series
        if (n.Contains("1660 TI", StringComparison.Ordinal)) return isLaptop ? (80, 90) : (120, 135);
        if (n.Contains("1650", StringComparison.Ordinal)) return isLaptop ? (50, 60) : (75, 85);
        if (n.Contains("2080 TI", StringComparison.Ordinal)) return (250, 280);
        if (n.Contains("2080", StringComparison.Ordinal))
        {
            if (isMaxQ) return (90, 105);
            return isLaptop ? (150, isClevo ? 200 : 165) : (215, 250);
        }
        if (n.Contains("2070", StringComparison.Ordinal))
        {
            if (isMaxQ) return (90, 95);
            return isLaptop ? (115, 125) : (175, 215);
        }
        if (n.Contains("2060", StringComparison.Ordinal)) return isLaptop ? (90, 115) : (160, 180);

        // Ampere 30-series
        if (n.Contains("3080 TI", StringComparison.Ordinal)) return isLaptop ? (150, 175) : (350, 380);
        if (n.Contains("3080", StringComparison.Ordinal)) return isLaptop ? (150, 165) : (320, 350);
        if (n.Contains("3070 TI", StringComparison.Ordinal)) return isLaptop ? (125, 150) : (290, 310);
        if (n.Contains("3070", StringComparison.Ordinal)) return isLaptop ? (125, 140) : (220, 240);
        if (n.Contains("3060", StringComparison.Ordinal)) return isLaptop ? (115, 130) : (170, 185);
        if (n.Contains("3050", StringComparison.Ordinal)) return isLaptop ? (75, 95) : (130, 140);

        // Ada 40-series & Blackwell 50-series
        if (n.Contains("5090", StringComparison.Ordinal)) return isLaptop ? (150, 175) : (575, 600);
        if (n.Contains("5080", StringComparison.Ordinal)) return isLaptop ? (150, 175) : (360, 400);
        if (n.Contains("5070 TI", StringComparison.Ordinal)) return isLaptop ? (125, 140) : (300, 330);
        if (n.Contains("5070", StringComparison.Ordinal)) return isLaptop ? (100, 115) : (250, 275);
        if (n.Contains("5060", StringComparison.Ordinal)) return isLaptop ? (100, 115) : (150, 165);
        if (n.Contains("4090", StringComparison.Ordinal)) return isLaptop ? (150, 175) : (450, 480);
        if (n.Contains("4080", StringComparison.Ordinal)) return isLaptop ? (150, 175) : (320, 350);
        if (n.Contains("4070", StringComparison.Ordinal)) return isLaptop ? (115, 140) : (200, 220);
        if (n.Contains("4060", StringComparison.Ordinal)) return isLaptop ? (115, 140) : (115, 130);
        if (n.Contains("4050", StringComparison.Ordinal)) return (95, 115);

        return (115, 135);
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
