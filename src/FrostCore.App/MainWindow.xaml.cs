using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using FrostCore.FanControl;
using FrostCore.Hardware;
using FrostCore.Lighting;
using FrostCore.Shared;
using Microsoft.Web.WebView2.Core;
using Forms = System.Windows.Forms;

namespace FrostCore.App;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    private static readonly JsonSerializerOptions JsonCamel = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly FrostCoreConfig _config;
    private readonly CrashGuardManager _crashGuard = new();
    private readonly HardwareWorkerClient _worker = new();
    private readonly HardwareTelemetryService _localFallbackHw = new();
    private readonly FanControlEngine _localFallbackFans = new();
    private readonly DispatcherTimer _timer;

    private Forms.NotifyIcon? _trayIcon;
    private System.Drawing.Icon? _generatedIcon;
    private EventWaitHandle? _showWindowEvent;
    private RegisteredWaitHandle? _showWindowWaitReg;
    private uint _wmTaskbarCreated;
    private TelemetrySnapshot? _latestSnapshot;
    private bool _webReady;
    private bool _tickBusy;
    private bool _exitingCleanly;
    private bool _trayHintShown;
    private bool _localFallbackInitialized;
    private bool _startSilentlyInTray;
    private int _tickCounter;
    private DateTime _lastWorkerReconnectUtc = DateTime.MinValue;

    public MainWindow(bool isAutoStartLaunch = false)
    {
        InitializeComponent();

        _config = ConfigStore.Load();
        if (isAutoStartLaunch && _config.StartMinimizedToTray)
        {
            _startSilentlyInTray = true;
            Opacity = 0;
            ShowInTaskbar = false;
            ShowActivated = false;
        }

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Clamp(_config.PollingIntervalMs, 400, 2000))
        };
        _timer.Tick += async (_, _) => await PushTickAsync();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1;
        _ = DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));

        _wmTaskbarCreated = RegisterWindowMessage("TaskbarCreated");
        if (HwndSource.FromHwnd(hwnd) is HwndSource src)
        {
            src.AddHook(WndProc);
        }

        // Listen for re-launch wakeup signals so double-clicking FrostCore always restores & focuses the window
        try
        {
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, App.ShowWindowEventName);
            _showWindowWaitReg = ThreadPool.RegisterWaitForSingleObject(
                _showWindowEvent,
                (_, _) => Dispatcher.BeginInvoke(RestoreFromSystemTray),
                null,
                -1,
                false);
        }
        catch { }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_wmTaskbarCreated != 0 && (uint)msg == _wmTaskbarCreated && _trayIcon is not null)
        {
            // Re-assert tray icon if Explorer restarts
            _trayIcon.Visible = false;
            _trayIcon.Visible = true;
        }
        return IntPtr.Zero;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            FrostLogger.Info("UI", "OnWindowLoaded start");
            InitializeSystemTray();

            // 1. Initialize WebView2 in normal Medium-Integrity user context (with automatic fallback if an orphaned browser holds cache lock 0x800700AA)
            string userDataFolder = System.IO.Path.Combine(ConfigStore.DataDirectory, "WebView2Cache_User");
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
                await WebView.EnsureCoreWebView2Async(env);
            }
            catch (COMException ex)
            {
                FrostLogger.Warn("WebView2", $"Primary cache folder busy (0x{ex.HResult:X8}); switching to per-session cache.");
                string fallbackFolder = System.IO.Path.Combine(ConfigStore.DataDirectory, $"WebView2Cache_Session_{Environment.ProcessId}");
                var env2 = await CoreWebView2Environment.CreateAsync(null, fallbackFolder);
                await WebView.EnsureCoreWebView2Async(env2);
            }
            FrostLogger.Info("WebView2", $"WebView2 initialized cleanly (BrowserVersion={WebView.CoreWebView2.Environment.BrowserVersionString})");

            WebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            WebView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            WebView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            WebView.CoreWebView2.Settings.IsZoomControlEnabled = false;
            WebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

            string htmlDir = System.IO.Path.Combine(AppContext.BaseDirectory, "wwwroot");
            WebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "frostcore.local", htmlDir, CoreWebView2HostResourceAccessKind.Allow);

            // 2. Connect or spawn elevated headless hardware guardian worker BEFORE initial page push
            bool workerOk = await _worker.TryConnectOrSpawnAsync(promptElevationIfNeeded: true);
            FrostLogger.Info("UI", $"HardwareWorker connected={workerOk}");

            if (workerOk)
            {
                JsonNode? asNode = await _worker.SendAsync(new { op = "queryAutoStart" });
                if (asNode?["registered"] is JsonNode regVal)
                {
                    _config.AutoStartWithWindows = regVal.GetValue<bool>();
                    ConfigStore.Save(_config);
                }
            }
            else
            {
                _config.AutoStartWithWindows = AutoStartManager.IsRegistered();
                await EnsureLocalFallbackInitializedAsync();
            }

            WebView.CoreWebView2.NavigationCompleted += async (_, navArgs) =>
            {
                FrostLogger.Info("WebView2", $"NavigationCompleted Success={navArgs.IsSuccess}");
                _webReady = true;
                await PushTickAsync();
            };

            WebView.Source = new Uri("https://frostcore.local/index.html");

            if (_crashGuard.CheckAndArmOnBoot(_config) && _config.AutoApplyOnBoot)
            {
                await DispatchCpuApplyAsync(
                    _config.AcMinFreqGhz, _config.AcMaxFreqGhz,
                    _config.CpuVoltageOffsetMv, _config.CpuPl1Watts, _config.CpuPl2Watts);

                if (_worker.IsConnected)
                {
                    if (_config.GpuCoreOffsetEnabled || _config.GpuMemOffsetEnabled || _config.GpuPowerLimitEnabled || _config.GpuTempLimitEnabled)
                    {
                        await _worker.SendAsync(new { op = "applyGpu", cfg = _config });
                    }
                    if (string.Equals(_config.FanControlMode, "manual", StringComparison.OrdinalIgnoreCase))
                    {
                        await _worker.SendAsync(new { op = "applyManualFan", cpuPct = _config.ManualCpuFanPercent, gpuPct = _config.ManualGpuFanPercent });
                    }
                    else
                    {
                        bool curveEn = !string.Equals(_config.FanControlMode, "auto", StringComparison.OrdinalIgnoreCase) && _config.CustomFanCurveEnabled;
                        await _worker.SendAsync(new { op = "applyFanCurve", enabled = curveEn, duties = _config.FanCurveDuties, gpuDuties = _config.GpuFanCurveDuties });
                    }
                }
            }

            _timer.Start();

            if (_startSilentlyInTray)
            {
                _startSilentlyInTray = false;
                Hide();
                Opacity = 1.0;
                _timer.Interval = TimeSpan.FromMilliseconds(2500);
            }
        }
        catch (Exception ex)
        {
            FrostLogger.Error("UI", "OnWindowLoaded fatal error", ex);
        }
    }

    private async Task PushTickAsync()
    {
        if (_tickBusy) return;
        _tickBusy = true;
        try
        {
            TelemetrySnapshot? snap = null;
            bool pulseRunning = false;
            string pulseStatus = "";

            if (!_worker.IsConnected && (DateTime.UtcNow - _lastWorkerReconnectUtc).TotalSeconds >= 3.0)
            {
                _lastWorkerReconnectUtc = DateTime.UtcNow;
                await _worker.TryConnectOrSpawnAsync(promptElevationIfNeeded: false);
            }

            if (_worker.IsConnected)
            {
                JsonNode? resp = await _worker.SendAsync(new { op = "tick", cfg = _config });
                if (resp?["snapshot"] is JsonNode sNode)
                {
                    snap = sNode.Deserialize<TelemetrySnapshot>();
                    pulseRunning = resp["pulseRunning"]?.GetValue<bool>() ?? false;
                    pulseStatus = resp["pulseStatus"]?.GetValue<string>() ?? "";
                }
            }

            if (snap is null)
            {
                await EnsureLocalFallbackInitializedAsync();
                snap = _localFallbackHw.CaptureSnapshot(_config);
                _localFallbackFans.CopyCachedTelemetryTo(snap.Fans);
                pulseRunning = _localFallbackHw.IsPulseTestRunning;
                pulseStatus = _localFallbackHw.PulseTestStatus;
            }

            snap.ProcessWorkingSetMb = Math.Round(Environment.WorkingSet / 1048576.0, 1);
            snap.Health.CrashGuardTrippedLastBoot = _crashGuard.TrippedOnStartup;
            snap.Health.CrashGuardVerified = _crashGuard.IsVerified;

            _latestSnapshot = snap;
            UpdateTrayTooltip(snap);

            _tickCounter++;
            if (_tickCounter == 1 || _tickCounter % 8 == 0)
            {
                string snapPath = System.IO.Path.Combine(ConfigStore.DataDirectory, "latest_snapshot.json");
                System.IO.File.WriteAllText(snapPath, JsonSerializer.Serialize(snap, new JsonSerializerOptions { WriteIndented = true }));
            }

            if (_webReady && IsVisible && WindowState != WindowState.Minimized)
            {
                SendToWeb(new
                {
                    type = "telemetry",
                    snapshot = snap,
                    config = _config,
                    configPath = ConfigStore.ConfigPath,
                    pulseRunning,
                    pulseStatus
                });
            }
        }
        catch (Exception ex)
        {
            FrostLogger.ErrorThrottled("ui_pushtick", TimeSpan.FromMinutes(1), "UI", "PushTickAsync error", ex);
        }
        finally
        {
            _tickBusy = false;
        }
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            JsonNode? msg = JsonNode.Parse(e.WebMessageAsJson);
            string cmd = msg?["cmd"]?.GetValue<string>() ?? "";

            switch (cmd)
            {
                case "windowDrag":
                    IntPtr hwnd = new WindowInteropHelper(this).Handle;
                    ReleaseCapture();
                    SendMessage(hwnd, 0x00A1, 2, 0);
                    break;

                case "windowControl":
                    await HandleWindowControlAsync(msg?["action"]?.GetValue<string>() ?? "");
                    break;

                case "setPreset":
                    await ApplyPresetModeAsync(msg?["mode"]?.GetValue<string>() ?? "frost");
                    await PushTickAsync();
                    break;

                case "toggleMaxCool":
                {
                    bool next = !(_latestSnapshot?.Fans.MaxCoolActive ?? false);
                    if (_worker.IsConnected)
                    {
                        JsonNode? r = await _worker.SendAsync(new { op = "maxCool", enabled = next });
                        SendToast(r?["ok"]?.GetValue<bool>() ?? false, r?["message"]?.GetValue<string>() ?? "");
                    }
                    else
                    {
                        SendToast(false, "控制风扇需允许后台硬件守护引擎的管理员权限");
                    }
                    await PushTickAsync();
                    break;
                }

                case "applyCpu":
                {
                    double minG = msg?["minGhz"]?.GetValue<double>() ?? _config.AcMinFreqGhz;
                    double maxG = msg?["maxGhz"]?.GetValue<double>() ?? _config.AcMaxFreqGhz;
                    int uv = msg?["uvMv"]?.GetValue<int>() ?? _config.CpuVoltageOffsetMv;
                    double pl1 = msg?["pl1W"]?.GetValue<double>() ?? 0;
                    double pl2 = msg?["pl2W"]?.GetValue<double>() ?? 0;
                    if (msg?["autoBoot"] is JsonNode abNode)
                        _config.AutoApplyOnBoot = abNode.GetValue<bool>();
                    await DispatchCpuApplyAsync(minG, maxG, uv, pl1, pl2);
                    await PushTickAsync();
                    break;
                }

                case "togglePulseTest":
                {
                    if (_worker.IsConnected)
                    {
                        JsonNode? r = await _worker.SendAsync(new { op = "togglePulse" });
                        SendToast(true, r?["message"]?.GetValue<string>() ?? "已切换脉冲测试");
                    }
                    else
                    {
                        _localFallbackHw.StartTransientPulseTest(txt => Dispatcher.BeginInvoke(() => SendToast(true, txt)));
                    }
                    break;
                }

                case "applyGpu":
                {
                    _config.GpuCoreOffsetEnabled = msg?["coreEnabled"]?.GetValue<bool>() ?? false;
                    _config.GpuMemOffsetEnabled = msg?["memEnabled"]?.GetValue<bool>() ?? false;
                    _config.GpuPowerLimitEnabled = msg?["powerEnabled"]?.GetValue<bool>() ?? false;
                    _config.GpuTempLimitEnabled = msg?["tempEnabled"]?.GetValue<bool>() ?? false;
                    _config.GpuCoreOffsetMhz = msg?["coreOffset"]?.GetValue<int>() ?? 0;
                    _config.GpuMemOffsetMhz = msg?["memOffset"]?.GetValue<int>() ?? 0;
                    _config.GpuTargetPowerWatts = msg?["powerW"]?.GetValue<double>() ?? 0;
                    _config.GpuTargetTempC = msg?["tempC"]?.GetValue<int>() ?? 78;
                    ConfigStore.Save(_config);

                    if (_worker.IsConnected)
                    {
                        JsonNode? r = await _worker.SendAsync(new { op = "applyGpu", cfg = _config });
                        SendToast(r?["ok"]?.GetValue<bool>() ?? false, r?["message"]?.GetValue<string>() ?? "");
                    }
                    else
                    {
                        var (ok, text) = _localFallbackHw.ApplyGpuTuning(_config);
                        SendToast(ok, text);
                    }
                    await PushTickAsync();
                    break;
                }

                case "resetGpu":
                {
                    _config.GpuCoreOffsetEnabled = false;
                    _config.GpuMemOffsetEnabled = false;
                    _config.GpuPowerLimitEnabled = false;
                    _config.GpuTempLimitEnabled = false;
                    _config.GpuCoreOffsetMhz = 0;
                    _config.GpuMemOffsetMhz = 0;
                    _config.GpuTargetPowerWatts = 0;
                    _config.GpuTargetTempC = 78;
                    ConfigStore.Save(_config);

                    if (_worker.IsConnected)
                    {
                        JsonNode? r = await _worker.SendAsync(new { op = "resetGpu" });
                        SendToast(r?["ok"]?.GetValue<bool>() ?? false, r?["message"]?.GetValue<string>() ?? "");
                    }
                    else
                    {
                        var (ok, text) = _localFallbackHw.ResetGpuDefaults(_config);
                        SendToast(ok, text);
                    }
                    await PushTickAsync();
                    break;
                }

                case "applyThermal":
                {
                    int cOff = Math.Clamp(msg?["cpuOffset"]?.GetValue<int>() ?? 0, -20, 25);
                    int gOff = Math.Clamp(msg?["gpuOffset"]?.GetValue<int>() ?? 0, -20, 25);
                    JsonArray? arr = msg?["duties"]?.AsArray();
                    JsonArray? gArr = msg?["gpuDuties"]?.AsArray();
                    int[] duties = arr is { Count: 5 }
                        ? arr.Select(x => x?.GetValue<int>() ?? 50).ToArray()
                        : _config.FanCurveDuties;
                    int[] gpuDuties = gArr is { Count: 5 }
                        ? gArr.Select(x => x?.GetValue<int>() ?? 50).ToArray()
                        : _config.GpuFanCurveDuties;

                    _config.FanControlMode = "curve";
                    _config.CustomFanCurveEnabled = true;
                    _config.CpuFanOffsetPercent = cOff;
                    _config.GpuFanOffsetPercent = gOff;
                    _config.FanCurveDuties = duties;
                    _config.GpuFanCurveDuties = gpuDuties;
                    ConfigStore.Save(_config);

                    if (_worker.IsConnected)
                    {
                        JsonNode? r = await _worker.SendAsync(new
                        {
                            op = "applyThermal",
                            cpuOffset = cOff,
                            gpuOffset = gOff,
                            duties,
                            gpuDuties
                        });
                        SendToast(r?["ok"]?.GetValue<bool>() ?? false, r?["message"]?.GetValue<string>() ?? "风道与偏移配置已应用");
                    }
                    else
                    {
                        SendToast(false, "控制风扇需允许守护进程管理员权限");
                    }
                    await PushTickAsync();
                    break;
                }

                case "applyFanCurve":
                {
                    bool enabled = msg?["enabled"]?.GetValue<bool>() ?? true;
                    JsonArray? arr = msg?["duties"]?.AsArray();
                    JsonArray? gArr = msg?["gpuDuties"]?.AsArray();
                    int[] duties = arr is { Count: 5 }
                        ? arr.Select(x => x?.GetValue<int>() ?? 50).ToArray()
                        : _config.FanCurveDuties;
                    int[] gpuDuties = gArr is { Count: 5 }
                        ? gArr.Select(x => x?.GetValue<int>() ?? 50).ToArray()
                        : _config.GpuFanCurveDuties;
                    _config.CustomFanCurveEnabled = enabled;
                    _config.FanControlMode = enabled ? "curve" : "auto";
                    _config.FanCurveDuties = duties;
                    _config.GpuFanCurveDuties = gpuDuties;
                    ConfigStore.Save(_config);

                    if (_worker.IsConnected)
                    {
                        JsonNode? r = await _worker.SendAsync(new { op = "applyFanCurve", enabled, duties, gpuDuties });
                        if (r?["cpuPct"] is JsonNode cN) _config.ManualCpuFanPercent = cN.GetValue<int>();
                        if (r?["gpuPct"] is JsonNode gN) _config.ManualGpuFanPercent = gN.GetValue<int>();
                        ConfigStore.Save(_config);
                        SendToast(r?["ok"]?.GetValue<bool>() ?? false, r?["message"]?.GetValue<string>() ?? "");
                    }
                    else
                    {
                        SendToast(false, "自定义曲线已保存；控制风扇需允许守护进程管理员权限");
                    }
                    await PushTickAsync();
                    break;
                }

                case "applyFanOffset":
                {
                    int cOff = Math.Clamp(msg?["cpuOffset"]?.GetValue<int>() ?? 0, -20, 25);
                    int gOff = Math.Clamp(msg?["gpuOffset"]?.GetValue<int>() ?? 0, -20, 25);
                    _config.FanControlMode = "curve";
                    _config.CustomFanCurveEnabled = true;
                    _config.CpuFanOffsetPercent = cOff;
                    _config.GpuFanOffsetPercent = gOff;
                    ConfigStore.Save(_config);

                    if (_worker.IsConnected)
                    {
                        JsonNode? r = await _worker.SendAsync(new { op = "applyFanOffset", cpuOffset = cOff, gpuOffset = gOff });
                        SendToast(r?["ok"]?.GetValue<bool>() ?? false, r?["message"]?.GetValue<string>() ?? "");
                    }
                    else
                    {
                        SendToast(false, "调节转速偏移需允许管理员权限");
                    }
                    await PushTickAsync();
                    break;
                }

                case "applyManualFan":
                {
                    int cpuPct = Math.Clamp(msg?["cpuPct"]?.GetValue<int>() ?? _config.ManualCpuFanPercent, 20, 100);
                    int gpuPct = Math.Clamp(msg?["gpuPct"]?.GetValue<int>() ?? _config.ManualGpuFanPercent, 20, 100);
                    _config.FanControlMode = "manual";
                    _config.CustomFanCurveEnabled = false;
                    _config.ManualCpuFanPercent = cpuPct;
                    _config.ManualGpuFanPercent = gpuPct;
                    ConfigStore.Save(_config);

                    if (_worker.IsConnected)
                    {
                        JsonNode? r = await _worker.SendAsync(new { op = "applyManualFan", cpuPct, gpuPct });
                        SendToast(r?["ok"]?.GetValue<bool>() ?? false, r?["message"]?.GetValue<string>() ?? "");
                    }
                    else
                    {
                        SendToast(false, "手动转速需允许守护进程管理员权限");
                    }
                    await PushTickAsync();
                    break;
                }

                case "applyLighting":
                {
                    _config.LightingMode = msg?["mode"]?.GetValue<string>() ?? "thermal";
                    _config.ZoneLeftHex = msg?["left"]?.GetValue<string>() ?? _config.ZoneLeftHex;
                    _config.ZoneMidHex = msg?["mid"]?.GetValue<string>() ?? _config.ZoneMidHex;
                    _config.ZoneRightHex = msg?["right"]?.GetValue<string>() ?? _config.ZoneRightHex;
                    _config.BrightnessPercent = msg?["brightness"]?.GetValue<int>() ?? 85;
                    _config.AutoOffOnIdle = msg?["idleOff"]?.GetValue<bool>() ?? true;
                    _config.AutoOffOnBattery = msg?["batOff"]?.GetValue<bool>() ?? true;
                    ConfigStore.Save(_config);

                    if (_worker.IsConnected)
                    {
                        JsonNode? r = await _worker.SendAsync(new { op = "applyLighting", cfg = _config });
                        SendToast(r?["ok"]?.GetValue<bool>() ?? false, r?["message"]?.GetValue<string>() ?? "");
                    }
                    else
                    {
                        SendToast(false, "灯效配置已保存；控制键盘背光需允许守护进程管理员权限");
                    }
                    await PushTickAsync();
                    break;
                }

                case "requestElevation":
                {
                    bool ok = await _worker.TryConnectOrSpawnAsync(promptElevationIfNeeded: true);
                    SendToast(ok, ok ? "已连接管理员 EC 硬件守护引擎，实时风扇与温控已激活" : "未授予管理员权限，风扇转速暂处于受限模式");
                    await PushTickAsync();
                    break;
                }

                case "applySystemSettings":
                {
                    bool wantAutoStart = msg?["autoStart"]?.GetValue<bool>() ?? _config.AutoStartWithWindows;
                    bool wantStartMin = msg?["startMinimized"]?.GetValue<bool>() ?? _config.StartMinimizedToTray;
                    bool wantAutoBoot = msg?["autoBoot"]?.GetValue<bool>() ?? _config.AutoApplyOnBoot;
                    int wantPollMs = Math.Clamp(msg?["pollingMs"]?.GetValue<int>() ?? _config.PollingIntervalMs, 400, 3000);

                    _config.StartMinimizedToTray = wantStartMin;
                    _config.AutoApplyOnBoot = wantAutoBoot;
                    _config.PollingIntervalMs = wantPollMs;
                    _timer.Interval = TimeSpan.FromMilliseconds(wantPollMs);

                    string toastMsg = $"系统设置已应用 (采样 {wantPollMs}ms)";
                    bool ok = true;

                    if (wantAutoStart != _config.AutoStartWithWindows)
                    {
                        if (!_worker.IsConnected)
                            await _worker.TryConnectOrSpawnAsync(promptElevationIfNeeded: true);

                        if (_worker.IsConnected)
                        {
                            string exePath = Environment.ProcessPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "FrostCore.exe");
                            string userId = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
                            JsonNode? r = await _worker.SendAsync(new { op = "setAutoStart", enabled = wantAutoStart, exePath, userId }, timeoutMs: 6000);
                            ok = r?["ok"]?.GetValue<bool>() ?? false;
                            _config.AutoStartWithWindows = r?["registered"]?.GetValue<bool>() ?? AutoStartManager.IsRegistered();
                            toastMsg = r?["message"]?.GetValue<string>() ?? toastMsg;
                        }
                        else
                        {
                            ok = false;
                            toastMsg = "开启免 UAC 开机自启任务计划需要允许管理员权限";
                        }
                    }

                    ConfigStore.Save(_config);
                    SendToast(ok, toastMsg);
                    await PushTickAsync();
                    break;
                }

                case "setAutoBoot":
                {
                    _config.AutoApplyOnBoot = msg?["enabled"]?.GetValue<bool>() ?? false;
                    ConfigStore.Save(_config);
                    SendToast(true, _config.AutoApplyOnBoot
                        ? "已开启启动自动应用全套调校 (受 60 秒 boot.lock 崩溃熔断器保护)"
                        : "已关闭启动自动应用调校");
                    await PushTickAsync();
                    break;
                }

                case "setAutoStart":
                {
                    bool wantEnable = msg?["enabled"]?.GetValue<bool>() ?? false;
                    if (!_worker.IsConnected)
                    {
                        await _worker.TryConnectOrSpawnAsync(promptElevationIfNeeded: true);
                    }

                    if (_worker.IsConnected)
                    {
                        string exePath = Environment.ProcessPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "FrostCore.exe");
                        string userId = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
                        JsonNode? r = await _worker.SendAsync(new { op = "setAutoStart", enabled = wantEnable, exePath, userId }, timeoutMs: 6000);
                        bool ok = r?["ok"]?.GetValue<bool>() ?? false;
                        bool reg = r?["registered"]?.GetValue<bool>() ?? AutoStartManager.IsRegistered();
                        _config.AutoStartWithWindows = reg;
                        ConfigStore.Save(_config);
                        SendToast(ok, r?["message"]?.GetValue<string>() ?? (reg ? "已开启开机自启动" : "已关闭开机自启动"));
                    }
                    else
                    {
                        SendToast(false, "配置免 UAC 开机自启任务计划需要允许管理员权限");
                    }
                    await PushTickAsync();
                    break;
                }

                case "setStartMinimized":
                {
                    _config.StartMinimizedToTray = msg?["enabled"]?.GetValue<bool>() ?? true;
                    ConfigStore.Save(_config);
                    SendToast(true, _config.StartMinimizedToTray
                        ? "已设置：开机自启时自动静默驻留系统托盘"
                        : "已设置：开机自启时直接展开主控窗口");
                    await PushTickAsync();
                    break;
                }

                case "setPollingInterval":
                {
                    int ms = Math.Clamp(msg?["ms"]?.GetValue<int>() ?? 600, 400, 3000);
                    _config.PollingIntervalMs = ms;
                    ConfigStore.Save(_config);
                    _timer.Interval = TimeSpan.FromMilliseconds(ms);
                    SendToast(true, $"前端遥测刷新周期已切换为 {ms} ms");
                    await PushTickAsync();
                    break;
                }

                case "openConfigDir":
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = ConfigStore.DataDirectory,
                        UseShellExecute = true
                    });
                    SendToast(true, $"已打开配置与日志目录: {ConfigStore.DataDirectory}");
                    break;
                }

                case "exportDiagnostics":
                {
                    ExportDiagnosticBundleInteractive();
                    break;
                }

                case "resetSafeDefaults":
                {
                    bool keepAutoStart = _config.AutoStartWithWindows;
                    bool keepTray = _config.StartMinimizedToTray;
                    _config.ActiveMode = PerformanceMode.Frost;
                    _config.PollingIntervalMs = 600;
                    _config.AcMinFreqGhz = 0;
                    _config.AcMaxFreqGhz = 0;
                    _config.CpuVoltageOffsetMv = 0;
                    _config.CpuPl1Watts = 0;
                    _config.CpuPl2Watts = 0;
                    _config.GpuCoreOffsetEnabled = false;
                    _config.GpuMemOffsetEnabled = false;
                    _config.GpuPowerLimitEnabled = false;
                    _config.GpuTempLimitEnabled = false;
                    _config.GpuCoreOffsetMhz = 0;
                    _config.GpuMemOffsetMhz = 0;
                    _config.GpuTargetPowerWatts = 0;
                    _config.GpuTargetTempC = 78;
                    _config.FanControlMode = "curve";
                    _config.CustomFanCurveEnabled = true;
                    _config.CpuFanOffsetPercent = 0;
                    _config.GpuFanOffsetPercent = 0;
                    _config.FanCurveDuties = [22, 34, 54, 76, 100];
                    _config.GpuFanCurveDuties = [22, 35, 56, 78, 100];
                    _config.AutoStartWithWindows = keepAutoStart;
                    _config.StartMinimizedToTray = keepTray;
                    ConfigStore.Save(_config);
                    _timer.Interval = TimeSpan.FromMilliseconds(600);
                    await ApplyPresetModeAsync("frost");
                    if (_worker.IsConnected)
                        await _worker.SendAsync(new { op = "resetGpu" });
                    SendToast(true, "已恢复冰核安全均衡默认参数");
                    await PushTickAsync();
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            FrostLogger.Error("UI", "OnWebMessageReceived error", ex);
            SendToast(false, $"操作异常: {ex.Message}");
        }
    }

    private async Task EnsureLocalFallbackInitializedAsync()
    {
        if (_localFallbackInitialized) return;
        _localFallbackInitialized = true;
        await Task.Run(() =>
        {
            _localFallbackHw.Initialize();
            _localFallbackFans.Initialize();
        });
    }

    private async Task DispatchCpuApplyAsync(double minG, double maxG, int uv, double pl1, double pl2)
    {
        _config.AcMinFreqGhz = minG;
        _config.AcMaxFreqGhz = maxG;
        _config.CpuVoltageOffsetMv = uv;
        _config.CpuPl1Watts = pl1;
        _config.CpuPl2Watts = pl2;
        ConfigStore.Save(_config);

        if (_worker.IsConnected)
        {
            JsonNode? r = await _worker.SendAsync(new { op = "applyCpu", minGhz = minG, maxGhz = maxG, uvMv = uv, pl1W = pl1, pl2W = pl2 });
            SendToast(r?["ok"]?.GetValue<bool>() ?? false, r?["message"]?.GetValue<string>() ?? "");
        }
        else
        {
            var (ok, text) = _localFallbackHw.ApplyCpuTuning(minG, maxG, uv, pl1, pl2, _config);
            SendToast(ok, text);
        }
    }

    private async Task ApplyPresetModeAsync(string mode)
    {
        // Presets ONLY switch fan cooling curves and NEVER alter user-configured CPU/GPU frequencies!
        _config.CpuFanOffsetPercent = 0;
        _config.GpuFanOffsetPercent = 0;
        switch (mode.ToLowerInvariant())
        {
            case "eco":
                _config.ActiveMode = PerformanceMode.Eco;
                _config.FanControlMode = "curve";
                _config.CustomFanCurveEnabled = true;
                _config.FanCurveDuties = [20, 30, 46, 68, 100];
                _config.GpuFanCurveDuties = [20, 30, 48, 70, 100];
                SendToast(true, "已切换至【静音风道】：待机低转静音曲线（CPU/GPU 频率保持您的设定不变）");
                break;

            case "apex":
                _config.ActiveMode = PerformanceMode.Apex;
                _config.FanControlMode = "curve";
                _config.CustomFanCurveEnabled = true;
                _config.FanCurveDuties = [36, 54, 74, 90, 100];
                _config.GpuFanCurveDuties = [36, 56, 76, 92, 100];
                SendToast(true, "已切换至【极速风道】：强效散热曲线（CPU/GPU 频率保持您的设定不变）");
                break;

            default:
                _config.ActiveMode = PerformanceMode.Frost;
                _config.FanControlMode = "curve";
                _config.CustomFanCurveEnabled = true;
                _config.FanCurveDuties = [22, 34, 54, 76, 100];
                _config.GpuFanCurveDuties = [22, 35, 56, 78, 100];
                SendToast(true, "已切换至【冰核风道】：待机静音 + 均衡散热曲线（CPU/GPU 频率保持您的设定不变）");
                break;
        }

        if (_worker.IsConnected)
        {
            await _worker.SendAsync(new { op = "applyFanOffset", cpuOffset = 0, gpuOffset = 0 });
            JsonNode? r = await _worker.SendAsync(new
            {
                op = "applyFanCurve",
                enabled = true,
                duties = _config.FanCurveDuties,
                gpuDuties = _config.GpuFanCurveDuties
            });
            if (r?["cpuPct"] is JsonNode cN) _config.ManualCpuFanPercent = cN.GetValue<int>();
            if (r?["gpuPct"] is JsonNode gN) _config.ManualGpuFanPercent = gN.GetValue<int>();
        }
        ConfigStore.Save(_config);
    }

    private async Task HandleWindowControlAsync(string action)
    {
        switch (action)
        {
            case "min":
                WindowState = WindowState.Minimized;
                break;
            case "max":
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                break;
            case "tray":
                HideToSystemTray();
                break;
            case "quit":
                await QuitApplicationCleanlyAsync();
                break;
        }
    }

    private void HideToSystemTray()
    {
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = true;
        }
        ShowInTaskbar = false;
        Hide();
        _timer.Interval = TimeSpan.FromMilliseconds(2500);
        if (!_trayHintShown && _trayIcon is not null)
        {
            _trayHintShown = true;
            _trayIcon.ShowBalloonTip(2200, "FrostCore 冰核仍在后台守护", "单击托盘 FC 图标或再次运行启动脚本即可呼出主控台（若被折叠可在任务栏右下角 ^ 箭头内找到）。", Forms.ToolTipIcon.Info);
        }
    }

    private async void RestoreFromSystemTray()
    {
        Opacity = 1.0;
        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Topmost = true;
        Activate();
        Topmost = false;
        Focus();
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_config.PollingIntervalMs, 500, 3000));
        await PushTickAsync();
    }

    private void InitializeSystemTray()
    {
        _generatedIcon = CreatePrecisionTrayIcon();
        try
        {
            using var iconStream = CreatePrecisionIconStream();
            Icon = System.Windows.Media.Imaging.BitmapFrame.Create(iconStream);
        }
        catch { }
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 FrostCore 冰核主控台", null, (_, _) => Dispatcher.Invoke(RestoreFromSystemTray));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("风道：静音模式", null, (_, _) => Dispatcher.Invoke(async () => await ApplyPresetModeAsync("eco")));
        menu.Items.Add("风道：冰核均衡", null, (_, _) => Dispatcher.Invoke(async () => await ApplyPresetModeAsync("frost")));
        menu.Items.Add("风道：极速散热", null, (_, _) => Dispatcher.Invoke(async () => await ApplyPresetModeAsync("apex")));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("开关一键强冷 (100% 风扇)", null, (_, _) => Dispatcher.Invoke(async () =>
        {
            bool next = !(_latestSnapshot?.Fans.MaxCoolActive ?? false);
            if (_worker.IsConnected) await _worker.SendAsync(new { op = "maxCool", enabled = next });
            await PushTickAsync();
        }));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("导出诊断日志包 (.zip)", null, (_, _) => Dispatcher.Invoke(ExportDiagnosticBundleInteractive));
        menu.Items.Add("打开配置与日志目录", null, (_, _) => Dispatcher.Invoke(() =>
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = ConfigStore.DataDirectory,
                UseShellExecute = true
            });
        }));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("彻底退出 (自动归还主板 EC)", null, (_, _) => Dispatcher.Invoke(async () => await QuitApplicationCleanlyAsync()));

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _generatedIcon,
            Text = "FrostCore 冰核硬件控制台",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                Dispatcher.BeginInvoke(RestoreFromSystemTray);
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(RestoreFromSystemTray);
    }

    private void UpdateTrayTooltip(TelemetrySnapshot s)
    {
        if (_trayIcon is null) return;
        try
        {
            string fanTxt = s.Fans.CpuFanRpm > 0 ? $" | Fan {s.Fans.CpuFanRpm}/{s.Fans.GpuFanRpm}" : "";
            string tip = $"FrostCore | CPU {s.Cpu.PackageTempC:F0}°C | GPU {s.Gpu.TempC:F0}°C{fanTxt}";
            if (tip.Length > 62) tip = tip[..62];
            _trayIcon.Text = tip;
        }
        catch { }
    }

    private static System.IO.MemoryStream CreatePrecisionIconStream()
    {
        using var bmp = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(255, 14, 18, 26));
            using var borderPen = new Pen(Color.FromArgb(255, 124, 231, 255), 2.2f);
            g.FillEllipse(bgBrush, 1, 1, 29, 29);
            g.DrawEllipse(borderPen, 1, 1, 29, 29);

            using var font = new Font("Consolas", 11f, System.Drawing.FontStyle.Bold);
            using var textBrush = new SolidBrush(Color.FromArgb(255, 124, 231, 255));
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("FC", font, textBrush, new RectangleF(0, 1, 32, 32), sf);
        }

        using var pngMs = new System.IO.MemoryStream();
        bmp.Save(pngMs, System.Drawing.Imaging.ImageFormat.Png);
        byte[] pngBytes = pngMs.ToArray();

        // Wrap PNG payload inside a standard Win32 .ICO container (supported natively by Shell_NotifyIcon on Vista/Win10/Win11)
        var icoMs = new System.IO.MemoryStream();
        using (var bw = new System.IO.BinaryWriter(icoMs, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            bw.Write((ushort)0);   // Reserved
            bw.Write((ushort)1);   // Type 1 = ICO
            bw.Write((ushort)1);   // Count = 1 image
            bw.Write((byte)32);    // Width = 32
            bw.Write((byte)32);    // Height = 32
            bw.Write((byte)0);     // Palette = 0
            bw.Write((byte)0);     // Reserved = 0
            bw.Write((ushort)1);   // Color planes = 1
            bw.Write((ushort)32);  // Bits per pixel = 32
            bw.Write(pngBytes.Length); // Size of PNG data
            bw.Write(22);          // Offset of PNG data (6 + 16 = 22)
            bw.Write(pngBytes);
        }
        icoMs.Position = 0;
        return icoMs;
    }

    private static System.Drawing.Icon CreatePrecisionTrayIcon()
    {
        using var icoMs = CreatePrecisionIconStream();
        return new System.Drawing.Icon(icoMs);
    }

    private void ExportDiagnosticBundleInteractive()
    {
        try
        {
            string defaultDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(defaultDir) || !System.IO.Directory.Exists(defaultDir))
                defaultDir = ConfigStore.DataDirectory;

            using var dlg = new Forms.SaveFileDialog
            {
                Title = "导出 FrostCore 冰核诊断日志压缩包（自动脱敏系统用户名）",
                Filter = "ZIP 诊断压缩包 (*.zip)|*.zip",
                InitialDirectory = defaultDir,
                FileName = $"FrostCore-Diag-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
                OverwritePrompt = true
            };

            if (dlg.ShowDialog() != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dlg.FileName))
                return;

            string osDesc = ReadWindowsOsDescription();
            string wv2Ver = "Unknown";
            try { wv2Ver = CoreWebView2Environment.GetAvailableBrowserVersionString(); } catch { }

            DiagnosticBundleExporter.ExportToZip(
                dlg.FileName,
                _config,
                _latestSnapshot,
                _worker.IsConnected,
                osDesc,
                wv2Ver);

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{dlg.FileName}\"",
                    UseShellExecute = true
                });
            }
            catch { }

            SendToast(true, $"诊断日志包已导出（已自动脱敏用户名，可直接发送排查）");
        }
        catch (Exception ex)
        {
            FrostLogger.Error("DiagExport", "Failed to export diagnostic bundle", ex);
            SendToast(false, $"导出诊断包失败: {ex.Message}");
        }
    }

    private static string ReadWindowsOsDescription()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key is not null)
            {
                string prod = key.GetValue("ProductName")?.ToString() ?? "Windows";
                string disp = key.GetValue("DisplayVersion")?.ToString() ?? "";
                string build = key.GetValue("CurrentBuild")?.ToString() ?? "";
                string ubr = key.GetValue("UBR")?.ToString() ?? "";
                if (int.TryParse(build, out int bNum) && bNum >= 22000 && prod.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
                {
                    prod = prod.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);
                }
                string buildFull = string.IsNullOrEmpty(ubr) ? build : $"{build}.{ubr}";
                return $"{prod} {disp} (Build {buildFull})".Trim();
            }
        }
        catch { }
        return Environment.OSVersion.ToString();
    }

    private void SendToast(bool ok, string message)
    {
        if (!_webReady) return;
        SendToWeb(new { type = "toast", ok, message });
    }

    private void SendToWeb(object payload)
    {
        if (!_webReady || WebView.CoreWebView2 is null) return;
        string json = JsonSerializer.Serialize(payload, JsonCamel);
        WebView.CoreWebView2.PostWebMessageAsJson(json);
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_exitingCleanly)
        {
            e.Cancel = true;
            HideToSystemTray();
        }
    }

    private async Task QuitApplicationCleanlyAsync()
    {
        _exitingCleanly = true;
        _timer.Stop();
        try { _showWindowWaitReg?.Unregister(null); } catch { }
        try { _showWindowEvent?.Dispose(); } catch { }
        CrashGuardManager.TryClearLock();
        if (_worker.IsConnected)
        {
            await _worker.SendAsync(new { op = "shutdown" });
        }
        _worker.Dispose();
        _localFallbackFans.Dispose();
        _localFallbackHw.Dispose();
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _generatedIcon?.Dispose();
        System.Windows.Application.Current.Shutdown();
    }
}
