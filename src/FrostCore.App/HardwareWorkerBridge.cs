using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Management;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FrostCore.FanControl;
using FrostCore.Hardware;
using FrostCore.Lighting;
using FrostCore.Shared;

namespace FrostCore.App;

/// <summary>
/// Privileged headless Ring-0 / WMI / EC hardware worker server &amp; Named Pipe IPC client.
/// Decouples EC WMI polling onto a single-flight background thread so WMI contention can never stall IPC.
/// </summary>
public static class HardwareWorkerServer
{
    public const string PipeName = "FrostCore_HardwareWorker_v5";
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    private static void LogWorker(string msg, Exception? ex = null)
    {
        if (ex is not null)
            FrostLogger.Error("WorkerIPC", msg, ex);
        else
            FrostLogger.Info("WorkerIPC", msg);
    }

    private sealed class WorkerSharedState
    {
        public readonly object Sync = new();
        public FrostCoreConfig Config = ConfigStore.Load();
        public double LatestCpuTempC = 50.0;
        public double LatestGpuTempC = 45.0;
        public bool LatestOnAcPower = true;
        public DateTime LastCaptureUtc = DateTime.MinValue;
        public int EcPollInFlight;
        public volatile bool HwReady;
    }

    public static async Task RunHeadlessAsync(int parentUiPid = 0)
    {
        CleanupStaleWorkersAndOldBinaries(parentUiPid);

        using var mutex = new Mutex(true, @"Global\FrostCore_Worker_SingleInstance_v5", out bool isFirst);
        if (!isFirst)
        {
            LogWorker("Another v5 worker already holds mutex; exiting.");
            return;
        }

        LogWorker("Mutex v5 acquired; initializing hardware & Ring-0 EC...");
        var state = new WorkerSharedState();
        using var hardware = new HardwareTelemetryService();
        using var fans = new FanControlEngine();
        using var lighting = new KeyboardLightingService();

        // Check via Win32 device handle WITHOUT triggering LibreHardwareMonitor.PawnIo.PawnIo's static constructor before silent install!
        bool pawnAlreadyInstalled = PawnIoBootstrapper.IsDriverDevicePresent();

        var initDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() =>
        {
            try
            {
                PawnIoBootstrapper.EnsurePawnIoReady();

                // Initialize outside state.Sync so NamedPipe IPC 'tick' calls never block or time out during 3s sensor discovery!
                hardware.Initialize();
                fans.Initialize();
                lighting.Initialize();

                FrostCoreConfig cfgCopy;
                lock (state.Sync) { cfgCopy = state.Config; }

                TelemetrySnapshot initSnap = hardware.CaptureSnapshot(cfgCopy);
                lock (state.Sync)
                {
                    state.LatestCpuTempC = initSnap.Cpu.PackageTempC;
                    state.LatestGpuTempC = initSnap.Gpu.TempC;
                    state.LatestOnAcPower = initSnap.OnAcPower;
                    state.LastCaptureUtc = DateTime.UtcNow;
                }

                fans.PollHardwareAndControl(initSnap.Cpu.PackageTempC, initSnap.Gpu.TempC, cfgCopy);
                var probeFan = new FanTelemetry();
                fans.CopyCachedTelemetryTo(probeFan);
                if (probeFan.CpuFanRpm == 0 || probeFan.GpuFanRpm == 0)
                {
                    Thread.Sleep(60);
                    fans.PollHardwareAndControl(initSnap.Cpu.PackageTempC, initSnap.Gpu.TempC, cfgCopy);
                }
                state.HwReady = true;
                LogWorker($"Init & first PawnIO EC fan poll completed (HasDirectEc={fans.HasClevoWmi}).");
                MemoryOptimizer.TrimProcessWorkingSet(fullGc: true);
            }
            catch (Exception ex)
            {
                LogWorker("Init error during hardware/EC warm-up", ex);
                state.HwReady = true;
            }
            finally
            {
                initDone.TrySetResult();
            }
        });

        // Wait up to 950ms (or 4500ms on first-ever PawnIO silent install) so Tick #1 starts with verified non-zero fan RPMs
        await Task.WhenAny(initDone.Task, Task.Delay(pawnAlreadyInstalled ? 950 : 4500)).ConfigureAwait(false);

        using var cts = new CancellationTokenSource();

        // Dedicated non-blocking 500ms high-rate EC fan closed-loop controller
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, cts.Token).ConfigureAwait(false);
                    if (state.HwReady)
                        _ = TriggerSingleFlightEcPoll(state, hardware, fans, lighting);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Keep guardian loop alive
                }
            }
        }, cts.Token);

        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        // Multi-client concurrent NamedPipe accept loop
        LogWorker($"NamedPipe '{PipeName}' listening.");
        while (!cts.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    65536,
                    65536,
                    ps);

                await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
                NamedPipeServerStream accepted = server;
                server = null; // Ownership transferred to client session task

                _ = ServeClientAsync(accepted, state, hardware, fans, lighting, cts);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    private static Task TriggerSingleFlightEcPoll(
        WorkerSharedState state,
        HardwareTelemetryService hardware,
        FanControlEngine fans,
        KeyboardLightingService lighting)
    {
        if (Interlocked.CompareExchange(ref state.EcPollInFlight, 1, 0) != 0)
            return Task.CompletedTask;

        return Task.Run(() =>
        {
            try
            {
                FrostCoreConfig cfgSnap;
                double cpuT, gpuT;
                bool onAc;
                lock (state.Sync)
                {
                    if ((DateTime.UtcNow - state.LastCaptureUtc).TotalMilliseconds >= 950)
                    {
                        TelemetrySnapshot bgSnap = hardware.CaptureSnapshot(state.Config);
                        state.LatestCpuTempC = bgSnap.Cpu.PackageTempC;
                        state.LatestGpuTempC = bgSnap.Gpu.TempC;
                        state.LatestOnAcPower = bgSnap.OnAcPower;
                        state.LastCaptureUtc = DateTime.UtcNow;
                    }
                    cfgSnap = state.Config;
                    cpuT = state.LatestCpuTempC;
                    gpuT = state.LatestGpuTempC;
                    onAc = state.LatestOnAcPower;
                }

                fans.PollHardwareAndControl(cpuT, gpuT, cfgSnap);
                lighting.Tick(Math.Max(cpuT, gpuT), onAc, cfgSnap);
            }
            catch (Exception ex)
            {
                // Isolated from IPC threads
                FrostLogger.ErrorThrottled("worker_ec_poll", TimeSpan.FromMinutes(1), "WorkerLoop", "Error in background 500ms EC/telemetry poll", ex);
            }
            finally
            {
                Interlocked.Exchange(ref state.EcPollInFlight, 0);
            }
        });
    }

    private static async Task ServeClientAsync(
        NamedPipeServerStream server,
        WorkerSharedState state,
        HardwareTelemetryService hardware,
        FanControlEngine fans,
        KeyboardLightingService lighting,
        CancellationTokenSource cts)
    {
        using (server)
        {
            try
            {
                using var reader = new StreamReader(server, Utf8NoBom, false, 8192, leaveOpen: true);
                using var writer = new StreamWriter(server, Utf8NoBom, 8192, leaveOpen: true) { AutoFlush = true };

                while (server.IsConnected && !cts.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(line)) break;

                    string responseJson = HandleCommand(line, state, hardware, fans, lighting, cts);
                    await writer.WriteLineAsync(responseJson).ConfigureAwait(false);
                }
            }
            catch
            {
                // Client disconnected cleanly
            }
        }
    }

    private static string HandleCommand(
        string jsonLine,
        WorkerSharedState state,
        HardwareTelemetryService hardware,
        FanControlEngine fans,
        KeyboardLightingService lighting,
        CancellationTokenSource cts)
    {
        try
        {
            JsonNode? req = JsonNode.Parse(jsonLine);
            string op = req?["op"]?.GetValue<string>() ?? "tick";

            switch (op)
            {
                case "tick":
                {
                    if (!state.HwReady)
                    {
                        lock (state.Sync)
                        {
                            if (req?["cfg"] is JsonNode cfgWarm)
                            {
                                var incoming = cfgWarm.Deserialize<FrostCoreConfig>();
                                if (incoming is not null) state.Config = incoming;
                            }
                        }
                        return JsonSerializer.Serialize(new
                        {
                            ok = true,
                            warmingUp = true,
                            snapshot = new TelemetrySnapshot { IsElevated = true },
                            pulseRunning = false,
                            pulseStatus = ""
                        });
                    }

                    TelemetrySnapshot snap;
                    lock (state.Sync)
                    {
                        if (req?["cfg"] is JsonNode cfgNode)
                        {
                            var incoming = cfgNode.Deserialize<FrostCoreConfig>();
                            if (incoming is not null) state.Config = incoming;
                        }

                        snap = hardware.CaptureSnapshot(state.Config);
                        state.LatestCpuTempC = snap.Cpu.PackageTempC;
                        state.LatestGpuTempC = snap.Gpu.TempC;
                        state.LatestOnAcPower = snap.OnAcPower;
                        state.LastCaptureUtc = DateTime.UtcNow;
                    }

                    // Non-blocking lock-free-style copy of latest EC fan telemetry!
                    fans.CopyCachedTelemetryTo(snap.Fans);

                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        warmingUp = false,
                        snapshot = snap,
                        pulseRunning = hardware.IsPulseTestRunning,
                        pulseStatus = hardware.PulseTestStatus
                    });
                }

                case "maxCool":
                {
                    bool en = req?["enabled"]?.GetValue<bool>() ?? false;
                    FrostCoreConfig cfgRef;
                    double cTemp, gTemp;
                    lock (state.Sync)
                    {
                        cfgRef = state.Config;
                        cTemp = state.LatestCpuTempC;
                        gTemp = state.LatestGpuTempC;
                    }
                    var task = Task.Run(() => fans.SetMaxCool(en, cfgRef, cTemp, gTemp));
                    if (task.Wait(1500))
                    {
                        var (ok, message) = task.Result;
                        return JsonSerializer.Serialize(new { ok, message });
                    }
                    return JsonSerializer.Serialize(new { ok = true, message = en ? "强冷指令已排队下发至 EC" : "恢复温控指令已排队下发至 EC" });
                }

                case "applyCpu":
                {
                    lock (state.Sync)
                    {
                        double minG = req?["minGhz"]?.GetValue<double>() ?? state.Config.AcMinFreqGhz;
                        double maxG = req?["maxGhz"]?.GetValue<double>() ?? state.Config.AcMaxFreqGhz;
                        int uv = req?["uvMv"]?.GetValue<int>() ?? state.Config.CpuVoltageOffsetMv;
                        double pl1 = req?["pl1W"]?.GetValue<double>() ?? 0;
                        double pl2 = req?["pl2W"]?.GetValue<double>() ?? 0;
                        var (ok, message) = hardware.ApplyCpuTuning(minG, maxG, uv, pl1, pl2, state.Config);
                        return JsonSerializer.Serialize(new { ok, message });
                    }
                }

                case "togglePulse":
                {
                    hardware.StartTransientPulseTest(_ => { });
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        message = hardware.IsPulseTestRunning ? "已启动 2 分钟高低载脉冲快测" : "已停止脉冲快测"
                    });
                }

                case "applyGpu":
                {
                    lock (state.Sync)
                    {
                        if (req?["cfg"] is JsonNode cfgNode)
                        {
                            var incoming = cfgNode.Deserialize<FrostCoreConfig>();
                            if (incoming is not null) state.Config = incoming;
                        }
                        var (ok, message) = hardware.ApplyGpuTuning(state.Config);
                        return JsonSerializer.Serialize(new { ok, message });
                    }
                }

                case "resetGpu":
                {
                    lock (state.Sync)
                    {
                        var (ok, message) = hardware.ResetGpuDefaults(state.Config);
                        return JsonSerializer.Serialize(new { ok, message });
                    }
                }

                case "applyThermal":
                {
                    int cOff = req?["cpuOffset"]?.GetValue<int>() ?? 0;
                    int gOff = req?["gpuOffset"]?.GetValue<int>() ?? 0;
                    int[] duties;
                    int[] gpuDuties;
                    FrostCoreConfig cfgRef;
                    double cTemp, gTemp;
                    lock (state.Sync)
                    {
                        duties = req?["duties"]?.Deserialize<int[]>() ?? state.Config.FanCurveDuties;
                        gpuDuties = req?["gpuDuties"]?.Deserialize<int[]>() ?? state.Config.GpuFanCurveDuties;
                        state.Config.FanControlMode = "curve";
                        state.Config.CustomFanCurveEnabled = true;
                        state.Config.CpuFanOffsetPercent = cOff;
                        state.Config.GpuFanOffsetPercent = gOff;
                        state.Config.FanCurveDuties = duties;
                        state.Config.GpuFanCurveDuties = gpuDuties;
                        cfgRef = state.Config;
                        cTemp = state.LatestCpuTempC;
                        gTemp = state.LatestGpuTempC;
                    }
                    _ = fans.ApplyFanOffsets(cOff, gOff, cfgRef, cTemp, gTemp);
                    var (ok, message) = fans.ApplyCustomCurve(true, duties, gpuDuties, cfgRef, cTemp, gTemp);
                    string offNote = (cOff != 0 || gOff != 0)
                        ? $" · 偏移 CPU {(cOff >= 0 ? "+" : "")}{cOff}% / GPU {(gOff >= 0 ? "+" : "")}{gOff}%"
                        : "";
                    return JsonSerializer.Serialize(new { ok, message = message + offNote });
                }

                case "applyFanCurve":
                {
                    bool en = req?["enabled"]?.GetValue<bool>() ?? true;
                    int[] duties;
                    int[] gpuDuties;
                    FrostCoreConfig cfgRef;
                    double cTemp, gTemp;
                    lock (state.Sync)
                    {
                        duties = req?["duties"]?.Deserialize<int[]>() ?? state.Config.FanCurveDuties;
                        gpuDuties = req?["gpuDuties"]?.Deserialize<int[]>() ?? state.Config.GpuFanCurveDuties;
                        state.Config.CustomFanCurveEnabled = en;
                        state.Config.FanControlMode = en ? "curve" : "auto";
                        state.Config.FanCurveDuties = duties;
                        state.Config.GpuFanCurveDuties = gpuDuties;
                        cfgRef = state.Config;
                        cTemp = state.LatestCpuTempC;
                        gTemp = state.LatestGpuTempC;
                    }
                    var (ok, message) = fans.ApplyCustomCurve(en, duties, gpuDuties, cfgRef, cTemp, gTemp);
                    return JsonSerializer.Serialize(new
                    {
                        ok,
                        message,
                        cpuPct = cfgRef.ManualCpuFanPercent,
                        gpuPct = cfgRef.ManualGpuFanPercent
                    });
                }

                case "applyFanOffset":
                {
                    int cOff = req?["cpuOffset"]?.GetValue<int>() ?? 0;
                    int gOff = req?["gpuOffset"]?.GetValue<int>() ?? 0;
                    FrostCoreConfig cfgRef;
                    double cTemp, gTemp;
                    lock (state.Sync)
                    {
                        state.Config.FanControlMode = "curve";
                        state.Config.CustomFanCurveEnabled = true;
                        state.Config.CpuFanOffsetPercent = cOff;
                        state.Config.GpuFanOffsetPercent = gOff;
                        cfgRef = state.Config;
                        cTemp = state.LatestCpuTempC;
                        gTemp = state.LatestGpuTempC;
                    }
                    var (ok, message) = fans.ApplyFanOffsets(cOff, gOff, cfgRef, cTemp, gTemp);
                    return JsonSerializer.Serialize(new { ok, message });
                }

                case "applyManualFan":
                {
                    int cpuPct = req?["cpuPct"]?.GetValue<int>() ?? 65;
                    int gpuPct = req?["gpuPct"]?.GetValue<int>() ?? 65;
                    FrostCoreConfig cfgRef;
                    lock (state.Sync)
                    {
                        state.Config.FanControlMode = "manual";
                        state.Config.CustomFanCurveEnabled = false;
                        state.Config.ManualCpuFanPercent = cpuPct;
                        state.Config.ManualGpuFanPercent = gpuPct;
                        cfgRef = state.Config;
                    }
                    var (ok, message) = fans.ApplyManualFanSpeeds(cpuPct, gpuPct, cfgRef);
                    return JsonSerializer.Serialize(new { ok, message });
                }

                case "applyLighting":
                {
                    FrostCoreConfig cfgRef;
                    double hot;
                    bool onAc;
                    lock (state.Sync)
                    {
                        var incoming = req?["cfg"]?.Deserialize<FrostCoreConfig>();
                        if (incoming is not null) state.Config = incoming;
                        cfgRef = state.Config;
                        hot = Math.Max(state.LatestCpuTempC, state.LatestGpuTempC);
                        onAc = state.LatestOnAcPower;
                    }
                    var task = Task.Run(() => lighting.ApplyManualSettings(cfgRef, hot, onAc));
                    if (task.Wait(1500))
                    {
                        var (ok, message) = task.Result;
                        return JsonSerializer.Serialize(new { ok, message });
                    }
                    return JsonSerializer.Serialize(new { ok = true, message = "背光配置已提交至 EC 队列" });
                }

                case "setAutoStart":
                {
                    bool en = req?["enabled"]?.GetValue<bool>() ?? false;
                    string exePath = req?["exePath"]?.GetValue<string>() ?? (Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "FrostCore.exe"));
                    string userId = req?["userId"]?.GetValue<string>() ?? "";
                    var (ok, message) = AutoStartManager.SetEnabled(en, exePath, userId);
                    bool registered = AutoStartManager.IsRegistered();
                    LogWorker($"setAutoStart(enabled={en}) -> ok={ok}, registered={registered}, msg={message}");
                    return JsonSerializer.Serialize(new { ok, registered, message });
                }

                case "queryAutoStart":
                {
                    bool registered = AutoStartManager.IsRegistered();
                    return JsonSerializer.Serialize(new { ok = true, registered });
                }

                case "shutdown":
                {
                    LogWorker("Shutdown command received; restoring EC auto control and exiting worker.");
                    _ = Task.Run(() =>
                    {
                        try { fans.RestoreEcAutoControl(); } catch { }
                    });
                    cts.CancelAfter(120);
                    return JsonSerializer.Serialize(new { ok = true, message = "守护引擎已安全退出并归还 EC" });
                }

                default:
                    return JsonSerializer.Serialize(new { ok = false, message = $"未知指令: {op}" });
            }
        }
        catch (Exception ex)
        {
            LogWorker("HandleCommand exception", ex);
            return JsonSerializer.Serialize(new { ok = false, message = ex.Message });
        }
    }

    private static void CleanupStaleWorkersAndOldBinaries(int parentUiPid)
    {
        int selfPid = Environment.ProcessId;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'FrostCore.exe'");
            foreach (ManagementObject mo in searcher.Get())
            {
                try
                {
                    int pid = Convert.ToInt32(mo["ProcessId"] ?? 0);
                    if (pid <= 0 || pid == selfPid || (parentUiPid > 0 && pid == parentUiPid))
                        continue;

                    string cmdLine = mo["CommandLine"]?.ToString() ?? "";
                    // Strictly target ONLY headless --worker processes; NEVER touch a tray-hidden UI process (whose MainWindowHandle is also 0)!
                    if (!cmdLine.Contains("--worker", StringComparison.OrdinalIgnoreCase))
                        continue;

                    using Process p = Process.GetProcessById(pid);
                    p.Kill();
                }
                catch
                {
                    // Ignore already-exited processes
                }
            }
        }
        catch
        {
            // Ignore WMI enumeration errors
        }

        try
        {
            foreach (string oldFile in Directory.GetFiles(AppContext.BaseDirectory, "*.prev.*"))
            {
                try { File.Delete(oldFile); } catch { }
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }
}

public sealed class HardwareWorkerClient : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public bool IsConnected => _pipe is { IsConnected: true };

    public async Task<bool> TryConnectOrSpawnAsync(bool promptElevationIfNeeded)
    {
        if (IsConnected) return true;

        if (await TryConnectOnceAsync(250).ConfigureAwait(false))
            return true;

        if (!promptElevationIfNeeded)
            return false;

        try
        {
            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "FrostCore.exe");
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"--worker --parent-pid {Environment.ProcessId}",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);

            for (int i = 0; i < 24; i++)
            {
                await Task.Delay(250).ConfigureAwait(false);
                if (await TryConnectOnceAsync(250).ConfigureAwait(false))
                    return true;
            }
        }
        catch
        {
            // User declined UAC; caller will seamlessly use in-process standard telemetry
        }
        return false;
    }

    private async Task<bool> TryConnectOnceAsync(int timeoutMs)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_pipe is { IsConnected: true }) return true;

            _pipe?.Dispose();
            _pipe = new NamedPipeClientStream(".", HardwareWorkerServer.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await _pipe.ConnectAsync(timeoutMs).ConfigureAwait(false);
            _reader = new StreamReader(_pipe, Utf8NoBom, false, 8192, leaveOpen: true);
            _writer = new StreamWriter(_pipe, Utf8NoBom, 8192, leaveOpen: true) { AutoFlush = true };
            return true;
        }
        catch
        {
            _pipe?.Dispose();
            _pipe = null;
            _reader = null;
            _writer = null;
            return false;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<JsonNode?> SendAsync(object payload, int timeoutMs = 1800)
    {
        if (!IsConnected || _writer is null || _reader is null)
            return null;

        if (!await _lock.WaitAsync(timeoutMs).ConfigureAwait(false))
            return null;

        try
        {
            if (!IsConnected || _writer is null || _reader is null)
                return null;

            using var cts = new CancellationTokenSource(timeoutMs);
            string req = JsonSerializer.Serialize(payload);
            await _writer.WriteLineAsync(req.AsMemory(), cts.Token).ConfigureAwait(false);
            string? resp = await _reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            return string.IsNullOrEmpty(resp) ? null : JsonNode.Parse(resp);
        }
        catch
        {
            _pipe?.Dispose();
            _pipe = null;
            _reader = null;
            _writer = null;
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose()
    {
        try { _pipe?.Dispose(); } catch { }
        _lock.Dispose();
    }
}
