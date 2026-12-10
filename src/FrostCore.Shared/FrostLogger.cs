using System.Collections.Concurrent;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace FrostCore.Shared;

/// <summary>
/// Thread-safe &amp; multi-process safe rolling diagnostic logger with rate-limited throttling
/// and privacy-scrubbed one-click diagnostic ZIP exporter for issue troubleshooting.
/// </summary>
public static class FrostLogger
{
    private const long MaxLogBytes = 1_572_864; // 1.5 MB per file (max ~3 MB total with .prev)
    private static readonly object WriteGate = new();
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly ConcurrentDictionary<string, ThrottleEntry> ThrottleMap = new(StringComparer.Ordinal);
    private static string _processRole = "UI";

    private sealed class ThrottleEntry
    {
        public DateTime NextAllowedUtc;
        public int SuppressedCount;
    }

    public static string LogsDirectory
    {
        get
        {
            string dir = Path.Combine(ConfigStore.DataDirectory, "logs");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string ActiveLogPath => Path.Combine(LogsDirectory, "frostcore.log");
    public static string PreviousLogPath => Path.Combine(LogsDirectory, "frostcore.prev.log");

    public static void SetProcessRole(string role)
    {
        if (!string.IsNullOrWhiteSpace(role))
            _processRole = role.Trim();
    }

    public static void Info(string category, string message) => Write("INFO", category, message, null);
    public static void Warn(string category, string message) => Write("WARN", category, message, null);
    public static void Error(string category, string message, Exception? ex = null) => Write("ERROR", category, message, ex);

    public static void WarnThrottled(string key, TimeSpan cooldown, string category, string message)
        => WriteThrottled("WARN", key, cooldown, category, message, null);

    public static void ErrorThrottled(string key, TimeSpan cooldown, string category, string message, Exception? ex = null)
        => WriteThrottled("ERROR", key, cooldown, category, message, ex);

    private static void WriteThrottled(string level, string key, TimeSpan cooldown, string category, string message, Exception? ex)
    {
        DateTime now = DateTime.UtcNow;
        ThrottleEntry entry = ThrottleMap.GetOrAdd(key, _ => new ThrottleEntry { NextAllowedUtc = DateTime.MinValue });

        int suppressed;
        lock (entry)
        {
            if (now < entry.NextAllowedUtc)
            {
                entry.SuppressedCount++;
                return;
            }
            suppressed = entry.SuppressedCount;
            entry.SuppressedCount = 0;
            entry.NextAllowedUtc = now + cooldown;
        }

        string finalMsg = suppressed > 0
            ? $"{message} (+{suppressed} similar events suppressed)"
            : message;
        Write(level, category, finalMsg, ex);
    }

    private static void Write(string level, string category, string message, Exception? ex)
    {
        try
        {
            string ts = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz");
            int pid = Environment.ProcessId;
            var sb = new StringBuilder(256);
            sb.Append('[').Append(ts).Append("] [").Append(level).Append("] [")
              .Append(_processRole).Append('#').Append(pid).Append('/').Append(category).Append("] ")
              .AppendLine(message);

            if (ex is not null)
            {
                sb.Append("  Exception: ").Append(ex.GetType().FullName).Append(": ").AppendLine(ex.Message);
                if (!string.IsNullOrWhiteSpace(ex.StackTrace))
                {
                    sb.AppendLine(ex.StackTrace);
                }
            }

            byte[] payload = Utf8NoBom.GetBytes(sb.ToString());

            lock (WriteGate)
            {
                RotateIfNeeded();

                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        using var fs = new FileStream(
                            ActiveLogPath,
                            FileMode.Append,
                            FileAccess.Write,
                            FileShare.ReadWrite);
                        fs.Write(payload, 0, payload.Length);
                        break;
                    }
                    catch (IOException) when (attempt < 2)
                    {
                        Thread.Sleep(6);
                    }
                }
            }
        }
        catch
        {
            // Logging must never crash telemetry or hardware control
        }
    }

    private static void RotateIfNeeded()
    {
        try
        {
            var fi = new FileInfo(ActiveLogPath);
            if (!fi.Exists || fi.Length < MaxLogBytes)
                return;

            File.Move(ActiveLogPath, PreviousLogPath, overwrite: true);
        }
        catch
        {
            // Ignore if the sibling process has the file open during rotation check
        }
    }

    /// <summary>
    /// Redacts Windows username &amp; machine name from paths/identifiers so users can safely share diagnostic bundles on public GitHub Issues.
    /// </summary>
    public static string ScrubSensitiveText(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;

        string result = input;
        string user = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(user) && user.Length >= 2)
        {
            result = ReplaceIgnoreCase(result, $@"Users\{user}", @"Users\<USER>");
            result = ReplaceIgnoreCase(result, $"Users/{user}", "Users/<USER>");
            result = ReplaceIgnoreCase(result, $@"\{user}\", @"\_USER_\");
        }

        string machine = Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(machine) && machine.Length >= 3)
        {
            result = ReplaceIgnoreCase(result, machine, "<PC>");
        }

        return result;
    }

    private static string ReplaceIgnoreCase(string source, string oldValue, string newValue)
    {
        int idx = source.IndexOf(oldValue, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return source;

        var sb = new StringBuilder(source.Length);
        int last = 0;
        while (idx >= 0)
        {
            sb.Append(source, last, idx - last);
            sb.Append(newValue);
            last = idx + oldValue.Length;
            idx = source.IndexOf(oldValue, last, StringComparison.OrdinalIgnoreCase);
        }
        sb.Append(source, last, source.Length - last);
        return sb.ToString();
    }
}

public static class DiagnosticBundleExporter
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    public static void ExportToZip(
        string destinationZipPath,
        FrostCoreConfig currentConfig,
        TelemetrySnapshot? latestSnapshot,
        bool workerConnected,
        string osProductDescription,
        string webView2Version)
    {
        FrostLogger.Info("DiagExport", $"Exporting diagnostic bundle to '{FrostLogger.ScrubSensitiveText(destinationZipPath)}'");

        string appVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "1.0.1";
        var summary = new
        {
            ExportedAt = DateTimeOffset.Now.ToString("O"),
            FrostCoreVersion = appVersion,
            Environment = new
            {
                OS = string.IsNullOrWhiteSpace(osProductDescription) ? RuntimeInformation.OSDescription : osProductDescription,
                OSArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                DotNetRuntime = RuntimeInformation.FrameworkDescription,
                WebView2Runtime = webView2Version,
                WorkerPipeConnected = workerConnected,
                TelemetryElevated = latestSnapshot?.IsElevated ?? false,
                OnAcPower = latestSnapshot?.OnAcPower ?? true,
                ProcessWorkingSetMb = latestSnapshot?.ProcessWorkingSetMb ?? Math.Round(Environment.WorkingSet / 1048576.0, 1)
            },
            CrashGuard = new
            {
                BootLockPresentNow = File.Exists(ConfigStore.BootLockPath),
                TrippedOnLastStartup = latestSnapshot?.Health.CrashGuardTrippedLastBoot ?? false,
                StabilityWindowVerified = latestSnapshot?.Health.CrashGuardVerified ?? true
            },
            HardwareSummary = latestSnapshot is null ? null : new
            {
                BoardModel = latestSnapshot.Fans.BoardModel,
                BiosVersion = latestSnapshot.Fans.BiosVersion,
                EcVersion = latestSnapshot.Fans.EcVersion,
                FanProvider = latestSnapshot.Fans.ProviderName,
                CanControlFans = latestSnapshot.Fans.CanControlFans,
                FanMode = latestSnapshot.Fans.ControlModeText,
                Cpu = $"{latestSnapshot.Cpu.Name} [{latestSnapshot.Cpu.ArchitectureTag}] ({latestSnapshot.Cpu.PhysicalCores}C/{latestSnapshot.Cpu.LogicalProcessors}T, Base {latestSnapshot.Cpu.BaseClockGhz:F2}GHz, MaxTurbo {latestSnapshot.Cpu.MaxTurboGhz:F2}GHz)",
                Gpu = $"{latestSnapshot.Gpu.Name} (Driver {latestSnapshot.Gpu.DriverVersion}, VBIOS {latestSnapshot.Gpu.VbiosVersion}, Default {latestSnapshot.Gpu.DefaultPowerLimitWatts}W / Max {latestSnapshot.Gpu.MaxVbiosPowerLimitWatts}W / Enforced {latestSnapshot.Gpu.EnforcedPowerLimitWatts}W, DirectPowerSupported={latestSnapshot.Gpu.DirectPowerLimitSupported})",
                Memory = $"{latestSnapshot.Memory.TotalGb:F1} GB {latestSnapshot.Memory.ChannelMode} @ {latestSnapshot.Memory.SpeedMhz} MHz"
            }
        };

        Directory.CreateDirectory(Path.GetDirectoryName(destinationZipPath)!);
        if (File.Exists(destinationZipPath))
            File.Delete(destinationZipPath);

        using var zipStream = new FileStream(destinationZipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create);

        WriteScrubbedTextEntry(archive, "diagnostic_summary.json", JsonSerializer.Serialize(summary, IndentedJson));
        WriteScrubbedTextEntry(archive, "config.json", JsonSerializer.Serialize(currentConfig, IndentedJson));

        if (latestSnapshot is not null)
        {
            WriteScrubbedTextEntry(archive, "latest_snapshot.json", JsonSerializer.Serialize(latestSnapshot, IndentedJson));
        }
        else
        {
            TryAddExistingFileScrubbed(archive, Path.Combine(ConfigStore.DataDirectory, "latest_snapshot.json"), "latest_snapshot.json");
        }

        TryAddExistingFileScrubbed(archive, Path.Combine(ConfigStore.DataDirectory, "fan_probe.json"), "fan_probe.json");
        TryAddExistingFileScrubbed(archive, Path.Combine(ConfigStore.DataDirectory, "cpu_freq_diag.json"), "cpu_freq_diag.json");
        TryAddExistingFileScrubbed(archive, FrostLogger.ActiveLogPath, "logs/frostcore.log");
        TryAddExistingFileScrubbed(archive, FrostLogger.PreviousLogPath, "logs/frostcore.prev.log");
        TryAddExistingFileScrubbed(archive, Path.Combine(ConfigStore.DataDirectory, "runtime.log"), "logs/legacy_runtime.log", maxTailBytes: 262_144);
    }

    private static void TryAddExistingFileScrubbed(ZipArchive archive, string sourcePath, string entryName, int maxTailBytes = 0)
    {
        try
        {
            if (!File.Exists(sourcePath)) return;

            using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (maxTailBytes > 0 && fs.Length > maxTailBytes)
            {
                fs.Seek(-maxTailBytes, SeekOrigin.End);
            }
            using var sr = new StreamReader(fs, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
            string text = sr.ReadToEnd();
            WriteScrubbedTextEntry(archive, entryName, text);
        }
        catch (Exception ex)
        {
            WriteScrubbedTextEntry(archive, entryName + ".read_error.txt", $"Failed to read {Path.GetFileName(sourcePath)}: {ex.Message}");
        }
    }

    private static void WriteScrubbedTextEntry(ZipArchive archive, string entryName, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using Stream s = entry.Open();
        byte[] bytes = Utf8NoBom.GetBytes(FrostLogger.ScrubSensitiveText(content));
        s.Write(bytes, 0, bytes.Length);
    }
}

public static class MemoryOptimizer
{
    [System.Runtime.InteropServices.DllImport("psapi.dll", ExactSpelling = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    /// <summary>
    /// Compacts managed LOH/SOH heaps and releases unused cold pages back to the OS working set.
    /// </summary>
    public static void TrimProcessWorkingSet(bool fullGc = true)
    {
        try
        {
            if (fullGc)
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(1, GCCollectionMode.Forced, blocking: false);
            }
            _ = EmptyWorkingSet(System.Diagnostics.Process.GetCurrentProcess().Handle);
        }
        catch
        {
            // Ignore working-set trim errors
        }
    }
}
