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
    private string _vbios = "--";
    private double _defaultLimitW;
    private double _minLimitW;
    private double _maxLimitW;
    private int _maxCoreMhz;
    private int _maxMemMhz;
    private int _idleP0Ticks;
    private int _closedLoopClockCapMhz;
    private bool _directPowerSupported = true;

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
            if (NvmlInit() != 0) return false;
            if (NvmlDeviceGetHandleByIndex(0, out _device) != 0 || _device == IntPtr.Zero)
                return false;

            _name = ReadString((buf, len) => NvmlDeviceGetName(_device, buf, len), "NVIDIA GPU");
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
            _initialized = true;
            return true;
        }
        catch
        {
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
        return (true, $"当前 VBIOS 锁定直接改瓦数，已自动启用闭环动态锁频限功 (目标 {targetWatts:F0} W)");
    }

    private void RunClosedLoopThermalPowerControl(GpuTelemetry gpu, FrostCoreConfig config)
    {
        bool hasPowerTarget = config.GpuTargetPowerWatts > 30 &&
                              (gpu.MaxVbiosPowerLimitWatts <= 0 || config.GpuTargetPowerWatts < gpu.MaxVbiosPowerLimitWatts);
        bool overTemp = config.GpuTargetTempC >= 60 && gpu.TempC > config.GpuTargetTempC;

        if ((!hasPowerTarget || _directPowerSupported) && !overTemp)
            return;

        int maxAllowed = _maxCoreMhz > 0 ? _maxCoreMhz : 1911;
        bool overPower = hasPowerTarget && !_directPowerSupported && gpu.PowerWatts > config.GpuTargetPowerWatts + 2.5;
        bool underBudget = (!hasPowerTarget || gpu.PowerWatts < config.GpuTargetPowerWatts - 6.0) &&
                           gpu.TempC <= config.GpuTargetTempC - 2;

        if (overPower || overTemp)
        {
            _closedLoopClockCapMhz = Math.Max(900, _closedLoopClockCapMhz - 45);
            NvmlDeviceSetGpuLockedClocks(_device, 139, (uint)_closedLoopClockCapMhz);
        }
        else if (underBudget && _closedLoopClockCapMhz < maxAllowed)
        {
            _closedLoopClockCapMhz = Math.Min(maxAllowed, _closedLoopClockCapMhz + 30);
            if (_closedLoopClockCapMhz >= maxAllowed)
                NvmlDeviceResetGpuLockedClocks(_device);
            else
                NvmlDeviceSetGpuLockedClocks(_device, 139, (uint)_closedLoopClockCapMhz);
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
