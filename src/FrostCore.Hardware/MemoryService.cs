using System.Management;
using System.Runtime.InteropServices;
using FrostCore.Shared;

namespace FrostCore.Hardware;

public sealed class MemoryService
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus sps);

    private bool _staticLoaded;
    private int _speedMhz = 2400;
    private double _voltageV = 1.20;
    private string _channelMode = "Single";
    private string _casLatency = "CL17";
    private readonly List<DimmSlotInfo> _slots = [];

    public static bool IsOnAcPower()
    {
        if (GetSystemPowerStatus(out SystemPowerStatus sps))
            return sps.ACLineStatus != 0; // 1 = Online, 255 = Desktop/Unknown (treat as AC)
        return true;
    }

    public void EnsureStaticHardwareInfo()
    {
        if (_staticLoaded) return;
        _staticLoaded = true;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT BankLabel, DeviceLocator, PartNumber, Capacity, ConfiguredClockSpeed, Speed, ConfiguredVoltage FROM Win32_PhysicalMemory");
            var channels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (ManagementObject mo in searcher.Get())
            {
                ulong cap = Convert.ToUInt64(mo["Capacity"] ?? 0UL);
                int cfgSpeed = Convert.ToInt32(mo["ConfiguredClockSpeed"] ?? mo["Speed"] ?? 0);
                int cfgVoltMv = Convert.ToInt32(mo["ConfiguredVoltage"] ?? 1200);
                string locator = (mo["DeviceLocator"]?.ToString() ?? mo["BankLabel"]?.ToString() ?? "DIMM").Trim();
                string part = (mo["PartNumber"]?.ToString() ?? "DRAM").Trim();

                if (cfgSpeed > 0) _speedMhz = cfgSpeed;
                if (cfgVoltMv > 500 && cfgVoltMv < 3000) _voltageV = Math.Round(cfgVoltMv / 1000.0, 2);

                if (locator.Contains("ChannelA", StringComparison.OrdinalIgnoreCase) || locator.Contains("A", StringComparison.OrdinalIgnoreCase))
                    channels.Add("A");
                if (locator.Contains("ChannelB", StringComparison.OrdinalIgnoreCase) || locator.Contains("B", StringComparison.OrdinalIgnoreCase))
                    channels.Add("B");

                _slots.Add(new DimmSlotInfo
                {
                    Locator = locator,
                    PartNumber = part,
                    SizeGb = Math.Round(cap / 1073741824.0, 1),
                    SpeedMhz = cfgSpeed
                });
            }

            _channelMode = (_slots.Count >= 2 || channels.Count >= 2) ? "Dual" : "Single";
            _casLatency = EstimateStandardJedecCas(_speedMhz, _voltageV);
        }
        catch
        {
            // Keep safe defaults if WMI service is busy
        }
    }

    public void Update(MemoryTelemetry mem)
    {
        EnsureStaticHardwareInfo();

        var st = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(ref st) && st.ullTotalPhys > 0)
        {
            double totalGb = st.ullTotalPhys / 1073741824.0;
            double availGb = st.ullAvailPhys / 1073741824.0;
            double usedGb = Math.Max(0, totalGb - availGb);
            mem.TotalGb = Math.Round(totalGb, 1);
            mem.UsedGb = Math.Round(usedGb, 2);
            mem.LoadPercent = Math.Round((usedGb / totalGb) * 100.0, 1);
        }

        mem.SpeedMhz = _speedMhz;
        mem.VoltageVolts = _voltageV;
        mem.ChannelMode = _channelMode;
        mem.EstimatedCasLatency = _casLatency;
        mem.Slots = _slots;
    }

    private static string EstimateStandardJedecCas(int mhz, double volts)
    {
        if (volts >= 1.33 && mhz >= 3000) return "CL16";
        return mhz switch
        {
            <= 2133 => "CL15",
            <= 2400 => "CL17",
            <= 2667 => "CL19",
            <= 2933 => "CL21",
            <= 3200 => "CL22",
            <= 4800 => "CL40",
            <= 5600 => "CL46",
            _ => "CL48"
        };
    }
}
