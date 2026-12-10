using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using FrostCore.FanControl;
using FrostCore.Hardware;
using FrostCore.Shared;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace FrostCore.App;

/// <summary>
/// Lightweight zero-WPF borderless dark host for FrostCore WebView2 UI &amp; system tray.
/// Eliminates ~65 MB of unused WPF engine binaries, avoids duplicate in-process sensor loading when --worker is connected,
/// eliminates periodic background SSD writes, and automatically hibernates/disposes WebView2 child processes (~410 MB -> 0 MB)
/// after 12 seconds hidden in the system tray (or from second 0 on silent boot autostart).
/// </summary>
public sealed class MainForm : Form
{
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;
    private const int HTCLIENT = 1;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;

    private static readonly Color DarkBgColor = Color.FromArgb(12, 14, 18);     // #0C0E12
    private static readonly Color DarkBorderColor = Color.FromArgb(30, 35, 45); // #1E232D

    // Low-footprint Chromium options: single renderer, no background SmartScreen/Translate/Audio utility processes
    private const string LowMemoryBrowserArgs =
        "--renderer-process-limit=1 --process-per-site " +
        "--disable-features=msSmartScreenProtection,TranslateUI,SpareRendererForSitePerProcess,AudioServiceOutOfProcess " +
        "--disable-background-networking --no-first-run";

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static readonly JsonSerializerOptions JsonCamel = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly FrostCoreConfig _config;
    private readonly CrashGuardManager _crashGuard = new();
    private readonly HardwareWorkerClient _worker = new();
    private readonly System.Windows.Forms.Timer _timer;
    private readonly System.Windows.Forms.Timer _trayHibernateTimer;
    private readonly SemaphoreSlim _webInitLock = new(1, 1);

    // Lazy fallback: ONLY allocated if the user explicitly declines UAC (never touched while --worker is active or warming up!)
    private HardwareTelemetryService? _localFallbackHw;
    private FanControlEngine? _localFallbackFans;

    private WebView2? _webView;
    private CoreWebView2Environment? _sharedWebEnv;
    private NotifyIcon? _trayIcon;
    private Icon? _generatedIcon;
    private EventWaitHandle? _showWindowEvent;
    private RegisteredWaitHandle? _showWindowWaitReg;
    private uint _wmTaskbarCreated;
    private TelemetrySnapshot? _latestSnapshot;
    private string _lastTrayTipText = "";
    private bool _webReady;
    private bool _tickBusy;
    private bool _exitingCleanly;
    private bool _trayHintShown;
    private bool _suppressInitialShow;
    private bool _coreBootstrapped;
    private DateTime _lastWorkerReconnectUtc = DateTime.MinValue;

    public MainForm(bool isAutoStartLaunch = false)
    {
        _config = ConfigStore.Load();
        _suppressInitialShow = isAutoStartLaunch && _config.StartMinimizedToTray;

        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = DarkBgColor;
        ForeColor = Color.White;
        Text = "FrostCore 冰核";
        ClientSize = new Size(1120, 740);
        MinimumSize = new Size(860, 580);
        Padding = new Padding(4);
        DoubleBuffered = true;
        ShowInTaskbar = !_suppressInitialShow;

        _timer = new System.Windows.Forms.Timer
        {
            Interval = _suppressInitialShow ? 4000 : Math.Clamp(_config.PollingIntervalMs, 400, 3000)
        };
        _timer.Tick += async (_, _) => await PushTickAsync();

        // Automatically releases all msedgewebview2.exe processes (~410 MB -> 0 MB) after 12s closed in system tray
        _trayHibernateTimer = new System.Windows.Forms.Timer { Interval = 12_000 };
        _trayHibernateTimer.Tick += (_, _) =>
        {
            _trayHibernateTimer.Stop();
            if (!Visible)
            {
                ReleaseWebViewMemory();
            }
        };

        // Ensure Handle exists immediately even when starting hidden in tray so Invoke & TaskbarCreated work from second 0
        _ = Handle;
        InitializeSystemTray();
        _ = BootstrapRuntimeAsync();
    }

    protected override void SetVisibleCore(bool value)
    {
        if (_suppressInitialShow && value)
        {
            base.SetVisibleCore(false);
            return;
        }
        base.SetVisibleCore(value);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);

        try
        {
            int dark = 1;
            _ = DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            int roundCorner = 2;
            _ = DwmSetWindowAttribute(Handle, 33, ref roundCorner, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_ROUND
            int borderColorBgr = (DarkBorderColor.B << 16) | (DarkBorderColor.G << 8) | DarkBorderColor.R;
            _ = DwmSetWindowAttribute(Handle, 34, ref borderColorBgr, sizeof(int)); // DWMWA_BORDER_COLOR
        }
        catch { }

        _wmTaskbarCreated = RegisterWindowMessage("TaskbarCreated");

        try
        {
            _showWindowEvent ??= new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowWindowEventName);
            _showWindowWaitReg ??= ThreadPool.RegisterWaitForSingleObject(
                _showWindowEvent,
                (_, _) => BeginInvoke(RestoreFromSystemTray),
                null,
                -1,
                false);
        }
        catch { }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Padding = WindowState == FormWindowState.Maximized ? Padding.Empty : new Padding(4);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (WindowState != FormWindowState.Maximized)
        {
            using var pen = new Pen(DarkBorderColor, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (_wmTaskbarCreated != 0 && (uint)m.Msg == _wmTaskbarCreated && _trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Visible = true;
        }

        if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal)
        {
            base.WndProc(ref m);
            if ((int)m.Result == HTCLIENT)
            {
                Point pt = PointToClient(new Point(unchecked((short)(long)m.LParam), unchecked((short)((long)m.LParam >> 16))));
                int grip = Math.Max(6, (int)Math.Round(6.0 * DeviceDpi / 96.0));
                bool left = pt.X < grip;
                bool right = pt.X >= ClientSize.Width - grip;
                bool top = pt.Y < grip;
                bool bottom = pt.Y >= ClientSize.Height - grip;

                if (top && left) { m.Result = (IntPtr)HTTOPLEFT; return; }
                if (top && right) { m.Result = (IntPtr)HTTOPRIGHT; return; }
                if (bottom && left) { m.Result = (IntPtr)HTBOTTOMLEFT; return; }
                if (bottom && right) { m.Result = (IntPtr)HTBOTTOMRIGHT; return; }
                if (left) { m.Result = (IntPtr)HTLEFT; return; }
                if (right) { m.Result = (IntPtr)HTRIGHT; return; }
                if (top) { m.Result = (IntPtr)HTTOP; return; }
                if (bottom) { m.Result = (IntPtr)HTBOTTOM; return; }
            }
            return;
        }

        base.WndProc(ref m);
    }

    private async Task BootstrapRuntimeAsync()
    {
        if (_coreBootstrapped) return;
        _coreBootstrapped = true;

        try
        {
            FrostLogger.Info("UI", $"BootstrapRuntime start (silentTray={_suppressInitialShow})");

            // 1. Connect or spawn elevated headless hardware guardian worker FIRST
            bool workerOk = await _worker.TryConnectOrSpawnAsync(promptElevationIfNeeded: !_suppressInitialShow);
            FrostLogger.Info("UI", $"HardwareWorker connected={workerOk}");

            if (workerOk)
            {
                DisposeLocalFallback();
                JsonNode? asNode = await _worker.SendAsync(new { op = "queryAutoStart" });
                if (asNode?["registered"] is JsonNode regVal)
                {
                    _config.AutoStartWithWindows = regVal.GetValue<bool>();
                    ConfigStore.Save(_config);
                }
            }
            else if (!_suppressInitialShow)
            {
                _config.AutoStartWithWindows = AutoStartManager.IsRegistered();
                await EnsureLocalFallbackInitializedAsync();
            }

            // 2. Only initialize WebView2 if the window is actually visible (saves ~410 MB RAM on silent boot autostart!)
            if (!_suppressInitialShow)
            {
                await EnsureWebViewReadyAsync();
            }

            // 3. Apply persisted tuning on boot if armed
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
            MemoryOptimizer.TrimProcessWorkingSet(fullGc: true);
        }
        catch (Exception ex)
        {
            FrostLogger.Error("UI", "BootstrapRuntime fatal error", ex);
        }
    }

    private async Task EnsureWebViewReadyAsync()
    {
        if (_webView is not null && _webReady) return;

        await _webInitLock.WaitAsync();
        try
        {
            if (_webView is not null) return;

            var wv = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = DarkBgColor
            };
            Controls.Add(wv);
            _webView = wv;

            var envOpts = new CoreWebView2EnvironmentOptions(LowMemoryBrowserArgs);
            try
            {
                if (_sharedWebEnv is null)
                {
                    string userDataFolder = Path.Combine(ConfigStore.DataDirectory, "WebView2Cache_User");
                    _sharedWebEnv = await CoreWebView2Environment.CreateAsync(null, userDataFolder, envOpts);
                }
                await wv.EnsureCoreWebView2Async(_sharedWebEnv);
            }
            catch (COMException ex)
            {
                FrostLogger.Warn("WebView2", $"Primary cache folder busy (0x{ex.HResult:X8}); switching to per-session cache.");
                string fallbackFolder = Path.Combine(ConfigStore.DataDirectory, $"WebView2Cache_Session_{Environment.ProcessId}");
                _sharedWebEnv = await CoreWebView2Environment.CreateAsync(null, fallbackFolder, envOpts);
                await wv.EnsureCoreWebView2Async(_sharedWebEnv);
            }

            wv.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            wv.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            wv.CoreWebView2.Settings.AreDevToolsEnabled = false;
            wv.CoreWebView2.Settings.IsStatusBarEnabled = false;
            wv.CoreWebView2.Settings.IsZoomControlEnabled = false;
            wv.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

            string htmlDir = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            wv.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "frostcore.local", htmlDir, CoreWebView2HostResourceAccessKind.Allow);

            wv.CoreWebView2.NavigationCompleted += async (_, navArgs) =>
            {
                FrostLogger.Info("WebView2", $"NavigationCompleted Success={navArgs.IsSuccess}");
                _webReady = true;
                await PushTickAsync();
                MemoryOptimizer.TrimProcessWorkingSet(fullGc: false);
            };

            FrostLogger.Info("WebView2", $"WebView2 mounted (BrowserVersion={wv.CoreWebView2.Environment.BrowserVersionString})");
            wv.Source = new Uri("https://frostcore.local/index.html");
        }
        finally
        {
            _webInitLock.Release();
        }
    }

    private void ReleaseWebViewMemory()
    {
        if (_webView is null) return;
        try
        {
            _webReady = false;
            WebView2 old = _webView;
            _webView = null;
            Controls.Remove(old);
            old.Dispose();
            FrostLogger.Info("WebView2", "Hibernated and released WebView2 child processes while idle in system tray.");
            MemoryOptimizer.TrimProcessWorkingSet(fullGc: true);
        }
        catch (Exception ex)
        {
            FrostLogger.Warn("WebView2", $"ReleaseWebViewMemory warning: {ex.Message}");
        }
    }

    private async Task PushTickAsync()
    {
        if (_tickBusy || _exitingCleanly) return;
        _tickBusy = true;
        try
        {
            TelemetrySnapshot? snap = null;
            bool pulseRunning = false;
            string pulseStatus = "";
            bool workerWarmingUp = false;

            if (!_worker.IsConnected && (DateTime.UtcNow - _lastWorkerReconnectUtc).TotalSeconds >= 3.0)
            {
                _lastWorkerReconnectUtc = DateTime.UtcNow;
                if (await _worker.TryConnectOrSpawnAsync(promptElevationIfNeeded: false))
                {
                    DisposeLocalFallback();
                }
            }

            if (_worker.IsConnected)
            {
                DisposeLocalFallback();
                JsonNode? resp = await _worker.SendAsync(new { op = "tick", cfg = _config });
                if (resp is not null)
                {
                    workerWarmingUp = resp["warmingUp"]?.GetValue<bool>() ?? false;
                    if (!workerWarmingUp && resp["snapshot"] is JsonNode sNode)
                    {
                        snap = sNode.Deserialize<TelemetrySnapshot>();
                        pulseRunning = resp["pulseRunning"]?.GetValue<bool>() ?? false;
                        pulseStatus = resp["pulseStatus"]?.GetValue<string>() ?? "";
                    }
                }
            }

            if (workerWarmingUp)
                return;

            // ONLY initialize in-process fallback if --worker is genuinely disconnected (e.g. user declined UAC)
            if (snap is null && !_worker.IsConnected)
            {
                await EnsureLocalFallbackInitializedAsync();
                if (_localFallbackHw is not null && _localFallbackFans is not null)
                {
                    snap = _localFallbackHw.CaptureSnapshot(_config);
                    _localFallbackFans.CopyCachedTelemetryTo(snap.Fans);
                    pulseRunning = _localFallbackHw.IsPulseTestRunning;
                    pulseStatus = _localFallbackHw.PulseTestStatus;
                }
            }

            if (snap is null) return;

            snap.ProcessWorkingSetMb = Math.Round(Environment.WorkingSet / 1048576.0, 1);
            snap.Health.CrashGuardTrippedLastBoot = _crashGuard.TrippedOnStartup;
            snap.Health.CrashGuardVerified = _crashGuard.IsVerified;

            _latestSnapshot = snap;
            UpdateTrayTooltip(snap);

            // Zero periodic disk writes here (latest_snapshot.json is generated in-memory on demand during diagnostic ZIP export!)

            if (_webReady && Visible && WindowState != FormWindowState.Minimized)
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
                    ReleaseCapture();
                    SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, 0);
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
                    else if (_localFallbackHw is not null)
                    {
                        _localFallbackHw.StartTransientPulseTest(txt => BeginInvoke(() => SendToast(true, txt)));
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
                    else if (_localFallbackHw is not null)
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
                    else if (_localFallbackHw is not null)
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
                    if (ok) DisposeLocalFallback();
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
                    if (Visible) _timer.Interval = wantPollMs;

                    string toastMsg = $"系统设置已应用 (采样 {wantPollMs}ms)";
                    bool ok = true;

                    if (wantAutoStart != _config.AutoStartWithWindows)
                    {
                        if (!_worker.IsConnected)
                            await _worker.TryConnectOrSpawnAsync(promptElevationIfNeeded: true);

                        if (_worker.IsConnected)
                        {
                            DisposeLocalFallback();
                            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "FrostCore.exe");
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
                        DisposeLocalFallback();
                        string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "FrostCore.exe");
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
                    if (Visible) _timer.Interval = ms;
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
                    ExportDiagnosticBundleInteractive();
                    break;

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
                    if (Visible) _timer.Interval = 600;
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
        if (_localFallbackHw is not null) return;
        var hw = new HardwareTelemetryService();
        var fans = new FanControlEngine();
        await Task.Run(() =>
        {
            hw.Initialize();
            fans.Initialize();
        });
        _localFallbackHw = hw;
        _localFallbackFans = fans;
    }

    private void DisposeLocalFallback()
    {
        if (_localFallbackHw is null && _localFallbackFans is null) return;
        try { _localFallbackFans?.Dispose(); } catch { }
        try { _localFallbackHw?.Dispose(); } catch { }
        _localFallbackFans = null;
        _localFallbackHw = null;
        MemoryOptimizer.TrimProcessWorkingSet(fullGc: true);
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
        else if (_localFallbackHw is not null)
        {
            var (ok, text) = _localFallbackHw.ApplyCpuTuning(minG, maxG, uv, pl1, pl2, _config);
            SendToast(ok, text);
        }
    }

    private async Task ApplyPresetModeAsync(string mode)
    {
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
                WindowState = FormWindowState.Minimized;
                break;
            case "max":
                if (WindowState == FormWindowState.Maximized)
                {
                    WindowState = FormWindowState.Normal;
                }
                else
                {
                    MaximizedBounds = Screen.FromControl(this).WorkingArea;
                    WindowState = FormWindowState.Maximized;
                }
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
        _timer.Interval = 4000;

        if (_webView?.CoreWebView2 is CoreWebView2 core)
        {
            try
            {
                core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                _ = core.TrySuspendAsync();
            }
            catch { }
        }
        _trayHibernateTimer.Stop();
        _trayHibernateTimer.Start();

        if (!_trayHintShown && _trayIcon is not null)
        {
            _trayHintShown = true;
            _trayIcon.ShowBalloonTip(2200, "FrostCore 冰核仍在后台低内存守护", "后台自动释放渲染引擎内存；单击托盘 FC 图标即可秒开主控台。", ToolTipIcon.Info);
        }

        MemoryOptimizer.TrimProcessWorkingSet(fullGc: false);
    }

    private async void RestoreFromSystemTray()
    {
        _trayHibernateTimer.Stop();
        _suppressInitialShow = false;
        ShowInTaskbar = true;
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;

        _ = SetForegroundWindow(Handle);
        Activate();
        Focus();

        _timer.Interval = Math.Clamp(_config.PollingIntervalMs, 400, 3000);

        if (!_worker.IsConnected)
        {
            bool ok = await _worker.TryConnectOrSpawnAsync(promptElevationIfNeeded: true);
            if (ok) DisposeLocalFallback();
        }

        await EnsureWebViewReadyAsync();
        await PushTickAsync();
    }

    private void InitializeSystemTray()
    {
        _generatedIcon = CreatePrecisionTrayIcon();
        Icon = _generatedIcon;

        var menu = new ContextMenuStrip();
        menu.Items.Add("打开 FrostCore 冰核主控台", null, (_, _) => BeginInvoke(RestoreFromSystemTray));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("风道：静音模式", null, (_, _) => BeginInvoke(async () => await ApplyPresetModeAsync("eco")));
        menu.Items.Add("风道：冰核均衡", null, (_, _) => BeginInvoke(async () => await ApplyPresetModeAsync("frost")));
        menu.Items.Add("风道：极速散热", null, (_, _) => BeginInvoke(async () => await ApplyPresetModeAsync("apex")));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("开关一键强冷 (100% 风扇)", null, (_, _) => BeginInvoke(async () =>
        {
            bool next = !(_latestSnapshot?.Fans.MaxCoolActive ?? false);
            if (_worker.IsConnected) await _worker.SendAsync(new { op = "maxCool", enabled = next });
            await PushTickAsync();
        }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("导出诊断日志包 (.zip)", null, (_, _) => BeginInvoke(ExportDiagnosticBundleInteractive));
        menu.Items.Add("打开配置与日志目录", null, (_, _) => BeginInvoke(() =>
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = ConfigStore.DataDirectory,
                UseShellExecute = true
            });
        }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("彻底退出 (自动归还主板 EC)", null, (_, _) => BeginInvoke(async () => await QuitApplicationCleanlyAsync()));

        _trayIcon = new NotifyIcon
        {
            Icon = _generatedIcon,
            Text = "FrostCore 冰核硬件控制台",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == MouseButtons.Left)
                BeginInvoke(RestoreFromSystemTray);
        };
        _trayIcon.DoubleClick += (_, _) => BeginInvoke(RestoreFromSystemTray);
    }

    private void UpdateTrayTooltip(TelemetrySnapshot s)
    {
        if (_trayIcon is null) return;
        try
        {
            string fanTxt = s.Fans.CpuFanRpm > 0 ? $" | Fan {s.Fans.CpuFanRpm}/{s.Fans.GpuFanRpm}" : "";
            string tip = $"FrostCore | CPU {s.Cpu.PackageTempC:F0}°C | GPU {s.Gpu.TempC:F0}°C{fanTxt}";
            if (tip.Length > 62) tip = tip[..62];
            if (!string.Equals(tip, _lastTrayTipText, StringComparison.Ordinal))
            {
                _lastTrayTipText = tip;
                _trayIcon.Text = tip;
            }
        }
        catch { }
    }

    private static MemoryStream CreatePrecisionIconStream()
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

            using var font = new Font("Consolas", 11f, FontStyle.Bold);
            using var textBrush = new SolidBrush(Color.FromArgb(255, 124, 231, 255));
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("FC", font, textBrush, new RectangleF(0, 1, 32, 32), sf);
        }

        using var pngMs = new MemoryStream();
        bmp.Save(pngMs, System.Drawing.Imaging.ImageFormat.Png);
        byte[] pngBytes = pngMs.ToArray();

        var icoMs = new MemoryStream();
        using (var bw = new BinaryWriter(icoMs, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)1);
            bw.Write((byte)32);
            bw.Write((byte)32);
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write(pngBytes.Length);
            bw.Write(22);
            bw.Write(pngBytes);
        }
        icoMs.Position = 0;
        return icoMs;
    }

    private static Icon CreatePrecisionTrayIcon()
    {
        using var icoMs = CreatePrecisionIconStream();
        return new Icon(icoMs);
    }

    private void ExportDiagnosticBundleInteractive()
    {
        try
        {
            string defaultDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(defaultDir) || !Directory.Exists(defaultDir))
                defaultDir = ConfigStore.DataDirectory;

            using var dlg = new SaveFileDialog
            {
                Title = "导出 FrostCore 冰核诊断日志压缩包（自动脱敏系统用户名）",
                Filter = "ZIP 诊断压缩包 (*.zip)|*.zip",
                InitialDirectory = defaultDir,
                FileName = $"FrostCore-Diag-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
                OverwritePrompt = true
            };

            if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.FileName))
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

            SendToast(true, "诊断日志包已导出（已自动脱敏用户名，可直接发送排查）");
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
        if (!_webReady || _webView?.CoreWebView2 is null) return;
        string json = JsonSerializer.Serialize(payload, JsonCamel);
        _webView.CoreWebView2.PostWebMessageAsJson(json);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exitingCleanly && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToSystemTray();
            return;
        }
        base.OnFormClosing(e);
    }

    private async Task QuitApplicationCleanlyAsync()
    {
        _exitingCleanly = true;
        _timer.Stop();
        _trayHibernateTimer.Stop();
        try { _showWindowWaitReg?.Unregister(null); } catch { }
        try { _showWindowEvent?.Dispose(); } catch { }
        CrashGuardManager.TryClearLock();

        if (_worker.IsConnected)
        {
            await _worker.SendAsync(new { op = "shutdown" });
        }

        _worker.Dispose();
        DisposeLocalFallback();
        ReleaseWebViewMemory();

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _generatedIcon?.Dispose();
        _webInitLock.Dispose();
        Application.Exit();
    }
}
