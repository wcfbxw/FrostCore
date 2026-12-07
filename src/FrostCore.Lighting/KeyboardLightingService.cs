using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using FrostCore.Shared;

namespace FrostCore.Lighting;

public sealed class KeyboardLightingService : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);

    private bool _probed;
    private bool _hasClevoKbWmi;
    private bool _wmiCircuitOpen;
    private bool _manualActivated;
    private ManagementObject? _clevoInstance;
    private uint _lastSentLeft;
    private uint _lastSentMid;
    private uint _lastSentRight;
    private uint _lastSentBrightness = uint.MaxValue;
    private bool _isCurrentlyDimmedOff;
    private double _lastThermalTempC = -999;
    private DateTime _lastThermalWriteUtc = DateTime.MinValue;

    public bool IsSupported => _hasClevoKbWmi;

    public void Initialize()
    {
        if (_probed) return;
        _probed = true;

        // Detect Clevo support from BIOS registry in 0ms without blocking on WmiPrvSE at startup
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            if (key is not null)
            {
                string vendor = (key.GetValue("BaseBoardManufacturer")?.ToString() ?? "").Trim();
                string prod = (key.GetValue("BaseBoardProduct")?.ToString() ?? "").Trim();
                _hasClevoKbWmi = vendor.Contains("CLEVO", StringComparison.OrdinalIgnoreCase) ||
                                 (string.Equals(vendor, "Notebook", StringComparison.OrdinalIgnoreCase) &&
                                  (prod.StartsWith("P7", StringComparison.OrdinalIgnoreCase) ||
                                   prod.StartsWith("P8", StringComparison.OrdinalIgnoreCase) ||
                                   prod.StartsWith("PB", StringComparison.OrdinalIgnoreCase) ||
                                   prod.StartsWith("NH", StringComparison.OrdinalIgnoreCase)));
            }
        }
        catch
        {
            _hasClevoKbWmi = false;
        }
    }

    public void Tick(double hotspotTempC, bool onAcPower, FrostCoreConfig cfg)
    {
        if (!_probed) Initialize();
        if (!_hasClevoKbWmi || _wmiCircuitOpen || !_manualActivated) return;

        bool batterySleep = cfg.AutoOffOnBattery && !onAcPower;
        bool idleSleep = cfg.AutoOffOnIdle && GetIdleSeconds() >= Math.Max(15, cfg.IdleTimeoutSeconds);
        bool explicitOff = string.Equals(cfg.LightingMode, "off", StringComparison.OrdinalIgnoreCase);

        if (batterySleep || idleSleep || explicitOff)
        {
            if (!_isCurrentlyDimmedOff)
            {
                SendKbLedCommand(0xF4000000u); // Brightness 0
                _isCurrentlyDimmedOff = true;
            }
            return;
        }

        if (_isCurrentlyDimmedOff)
        {
            _isCurrentlyDimmedOff = false;
            _lastSentBrightness = uint.MaxValue;
            _lastSentLeft = _lastSentMid = _lastSentRight = 0;
            _lastThermalTempC = -999;
        }

        byte brightByte = (byte)Math.Clamp((int)Math.Round(cfg.BrightnessPercent * 255.0 / 100.0), 0, 255);
        if (_lastSentBrightness != brightByte)
        {
            SendKbLedCommand(0x10000000u); // Custom static color mode
            SendKbLedCommand(0xF4000000u | brightByte);
            _lastSentBrightness = brightByte;
        }

        if (string.Equals(cfg.LightingMode, "thermal", StringComparison.OrdinalIgnoreCase))
        {
            // Quantize & throttle thermal LED writes (>=2.5C change and >=3.0s interval) to prevent EC bus saturation
            DateTime now = DateTime.UtcNow;
            if (Math.Abs(hotspotTempC - _lastThermalTempC) < 2.5 ||
                (now - _lastThermalWriteUtc).TotalSeconds < 3.0)
            {
                return;
            }

            _lastThermalTempC = hotspotTempC;
            _lastThermalWriteUtc = now;
            var (r, g, b) = ComputeThermalColor(hotspotTempC);
            ApplyThreeZonesRgb(r, g, b, r, g, b, r, g, b);
        }
        else
        {
            var (lr, lg, lb) = ParseHex(cfg.ZoneLeftHex);
            var (mr, mg, mb) = ParseHex(cfg.ZoneMidHex);
            var (rr, rg, rb) = ParseHex(cfg.ZoneRightHex);
            ApplyThreeZonesRgb(lr, lg, lb, mr, mg, mb, rr, rg, rb);
        }
    }

    public (bool ok, string message) ApplyManualSettings(FrostCoreConfig cfg, double currentHotspotC, bool onAcPower)
    {
        if (!_probed) Initialize();
        ConfigStore.Save(cfg);
        _lastSentLeft = _lastSentMid = _lastSentRight = 0;
        _lastSentBrightness = uint.MaxValue;
        _lastThermalTempC = -999;
        _lastThermalWriteUtc = DateTime.MinValue;

        if (!_hasClevoKbWmi)
            return (false, "灯效配置已保存；需授予管理员权限方可直控蓝天 WMI 键盘背光");

        _manualActivated = true;
        Tick(currentHotspotC, onAcPower, cfg);
        return _wmiCircuitOpen
            ? (false, "灯效配置已保存；当前系统 WMI 服务正忙（建议关闭其他蓝天 EC 工具后重试）")
            : (true, "键盘背光配置已实时下发");
    }

    public static (byte r, byte g, byte b) ComputeThermalColor(double tempC)
    {
        if (tempC <= 55) return (124, 231, 255);
        if (tempC < 68) return Lerp((124, 231, 255), (50, 215, 75), (tempC - 55) / 13.0);
        if (tempC < 79) return Lerp((50, 215, 75), (255, 176, 32), (tempC - 68) / 11.0);
        if (tempC < 86) return Lerp((255, 176, 32), (255, 69, 58), (tempC - 79) / 7.0);
        return (255, 69, 58);
    }

    private void ApplyThreeZonesRgb(
        byte lr, byte lg, byte lb,
        byte mr, byte mg, byte mb,
        byte rr, byte rg, byte rb)
    {
        uint codeL = 0xF0000000u | ((uint)lb << 16) | ((uint)lr << 8) | lg;
        uint codeM = 0xF1000000u | ((uint)mb << 16) | ((uint)mr << 8) | mg;
        uint codeR = 0xF2000000u | ((uint)rb << 16) | ((uint)rr << 8) | rg;

        if (codeL != _lastSentLeft)
        {
            SendKbLedCommand(codeL);
            _lastSentLeft = codeL;
        }
        if (codeM != _lastSentMid)
        {
            SendKbLedCommand(codeM);
            _lastSentMid = codeM;
        }
        if (codeR != _lastSentRight)
        {
            SendKbLedCommand(codeR);
            _lastSentRight = codeR;
        }
    }

    private void SendKbLedCommand(uint code)
    {
        if (_wmiCircuitOpen) return;

        // Time-boxed execution: if WmiPrvSE CLEVO_GET is stalled (>900ms), trip circuit breaker so worker never blocks
        var task = Task.Run(() =>
        {
            lock (EcBusSync.Gate)
            {
                try
                {
                    _clevoInstance ??= TryAcquireClevoInstance();
                    if (_clevoInstance is null) return;

                    using ManagementBaseObject inParams = _clevoInstance.GetMethodParameters("SetKBLED");
                    inParams["Data"] = code;
                    _clevoInstance.InvokeMethod("SetKBLED", inParams, null);
                }
                catch
                {
                    try { _clevoInstance?.Dispose(); } catch { }
                    _clevoInstance = null;
                }
            }
        });

        if (!task.Wait(900))
        {
            _wmiCircuitOpen = true;
        }
    }

    private static ManagementObject? TryAcquireClevoInstance()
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
            // Non-elevated or non-Clevo machine
        }
        return null;
    }

    private static double GetIdleSeconds()
    {
        var lii = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref lii)) return 0;
        uint elapsedMs = unchecked((uint)Environment.TickCount - lii.dwTime);
        return elapsedMs / 1000.0;
    }

    private static (byte r, byte g, byte b) Lerp((byte r, byte g, byte b) a, (byte r, byte g, byte b) b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return (
            (byte)Math.Round(a.r + (b.r - a.r) * t),
            (byte)Math.Round(a.g + (b.g - a.g) * t),
            (byte)Math.Round(a.b + (b.b - a.b) * t)
        );
    }

    private static (byte r, byte g, byte b) ParseHex(string hex)
    {
        string s = (hex ?? "").Trim().TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) &&
            byte.TryParse(s.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) &&
            byte.TryParse(s.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return (r, g, b);
        }
        return (124, 231, 255);
    }

    public void Dispose()
    {
        lock (EcBusSync.Gate)
        {
            try { _clevoInstance?.Dispose(); } catch { }
            _clevoInstance = null;
        }
    }
}
