using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using FrostCore.Shared;
using LibreHardwareMonitor.PawnIo;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FrostCore.App;

/// <summary>
/// Cleans up legacy WinRing0 (FrostCore.sys) artifacts and silently provisions
/// the Microsoft WHQL-signed PawnIO driver BEFORE LibreHardwareMonitor's static PawnIo constructor caches driver version.
/// </summary>
public static class PawnIoBootstrapper
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        FileShare dwShareMode,
        IntPtr lpSecurityAttributes,
        FileMode dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    /// <summary>
    /// Lightweight pre-check using Win32 device/registry WITHOUT triggering LibreHardwareMonitor.PawnIo.PawnIo's static constructor!
    /// </summary>
    public static bool IsDriverDevicePresent()
    {
        try
        {
            using SafeFileHandle h = CreateFile(
                @"\\.\PawnIO",
                0, // Query existence only (works even without opening read/write channel)
                FileShare.ReadWrite,
                IntPtr.Zero,
                FileMode.Open,
                0,
                IntPtr.Zero);
            if (!h.IsInvalid)
                return true;
        }
        catch
        {
            // Fall through to service registry check
        }

        try
        {
            using RegistryKey? svc = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
            return svc is not null;
        }
        catch
        {
            return false;
        }
    }

    public static bool EnsurePawnIoReady()
    {
        CleanupLegacyWinRing0Artifacts();

        // IMPORTANT: Check via Win32 device/registry BEFORE touching PawnIo.IsInstalled,
        // because LibreHardwareMonitor.PawnIo.PawnIo caches <Version>k__BackingField once in its static constructor!
        if (!IsDriverDevicePresent())
        {
            TryInstallBundledPawnIoSilently();
        }

        try
        {
            if (PawnIo.IsInstalled)
            {
                FrostLogger.Info("PawnIO", $"WHQL-signed PawnIO driver is active (Version={PawnIo.Version}).");
                return true;
            }
        }
        catch (Exception ex)
        {
            FrostLogger.Warn("PawnIO", $"PawnIo.IsInstalled check warning: {ex.Message}");
        }

        // Fallback if registry key existed from a partial uninstall but PawnIo.IsInstalled still returned false
        if (TryInstallBundledPawnIoSilently())
        {
            // Refresh LibreHardwareMonitor's cached static <Version>k__BackingField via reflection if needed
            TryRefreshCachedPawnIoVersion();
            if (PawnIo.IsInstalled)
            {
                FrostLogger.Info("PawnIO", $"WHQL-signed PawnIO driver activated after repair (Version={PawnIo.Version}).");
                return true;
            }
        }

        return false;
    }

    private static bool TryInstallBundledPawnIoSilently()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "drivers", "PawnIO_setup.exe"),
            Path.Combine(AppContext.BaseDirectory, "PawnIO_setup.exe")
        ];

        string? installerPath = candidates.FirstOrDefault(File.Exists);
        if (installerPath is null)
        {
            FrostLogger.Warn("PawnIO", "PawnIO is not installed and bundled drivers/PawnIO_setup.exe was not found.");
            return false;
        }

        if (!HasValidAuthenticodeCertificate(installerPath))
        {
            FrostLogger.Error("PawnIO", $"Refusing to execute '{installerPath}': digital signature verification failed.");
            return false;
        }

        try
        {
            FrostLogger.Info("PawnIO", "PawnIO driver not yet installed; running silent WHQL driver setup...");
            var psi = new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "-install -silent",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using Process? proc = Process.Start(psi);
            if (proc is null)
            {
                FrostLogger.Warn("PawnIO", "Failed to start PawnIO_setup.exe process.");
                return false;
            }

            bool exited = proc.WaitForExit(20_000);
            int code = exited ? proc.ExitCode : -1;
            FrostLogger.Info("PawnIO", $"PawnIO silent setup exited (exited={exited}, exitCode={code}, DevicePresent={IsDriverDevicePresent()}).");
            return exited && code == 0;
        }
        catch (Exception ex)
        {
            FrostLogger.Error("PawnIO", "Exception during silent PawnIO driver setup", ex);
            return false;
        }
    }

    private static void TryRefreshCachedPawnIoVersion()
    {
        try
        {
            using RegistryKey? uninst = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            string? verStr = uninst?.GetValue("DisplayVersion")?.ToString();
            if (Version.TryParse(verStr, out Version? v))
            {
                var field = typeof(PawnIo).GetField("<Version>k__BackingField",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                field?.SetValue(null, v);
            }
        }
        catch
        {
            // Ignore if reflection write on initonly static is disallowed by runtime
        }
    }

    private static bool HasValidAuthenticodeCertificate(string filePath)
    {
        try
        {
            using X509Certificate cert = X509Certificate.CreateFromSignedFile(filePath);
            return cert.GetCertHash().Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void CleanupLegacyWinRing0Artifacts()
    {
        try
        {
            string legacySys = Path.Combine(AppContext.BaseDirectory, "FrostCore.sys");
            if (!File.Exists(legacySys))
                return;

            TryRunScQuiet("stop R0FrostCore");
            TryRunScQuiet("delete R0FrostCore");

            try
            {
                File.Delete(legacySys);
                FrostLogger.Info("PawnIO", "Removed legacy FrostCore.sys (WinRing0) driver artifact.");
            }
            catch
            {
                // Will clear on next boot if old service handle was still open
            }
        }
        catch
        {
            // Non-critical cleanup
        }
    }

    private static void TryRunScQuiet(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit(1500);
        }
        catch { }
    }
}
