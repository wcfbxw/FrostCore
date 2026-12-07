using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text;
using FrostCore.Shared;

namespace FrostCore.App;

/// <summary>
/// Registers/unregisters UAC-free dual-channel Windows Task Scheduler logon tasks:
/// 1. FrostCore_Worker_AutoStart (HighestAvailable): headless Ring-0 EC &amp; hardware guardian daemon (works on AC &amp; Battery).
/// 2. FrostCore_UI_AutoStart (LeastPrivilege): Medium-IL WebView2 UI (--autostart) connecting to the guardian pipe without UAC prompts.
/// </summary>
public static class AutoStartManager
{
    public const string WorkerTaskName = "FrostCore_Worker_AutoStart";
    public const string UiTaskName = "FrostCore_UI_AutoStart";

    public static bool IsRegistered()
    {
        var (code, _) = RunSchtasks($"/Query /TN \"{UiTaskName}\"");
        return code == 0;
    }

    public static (bool ok, string message) SetEnabled(bool enabled, string exePath, string interactiveUserId)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return (false, "未找到 FrostCore.exe 可执行文件路径");

        if (!enabled)
        {
            _ = RunSchtasks($"/Delete /TN \"{UiTaskName}\" /F");
            _ = RunSchtasks($"/Delete /TN \"{WorkerTaskName}\" /F");
            return (true, "已关闭开机自动启动（已清理 Windows 任务计划自启项）");
        }

        if (string.IsNullOrWhiteSpace(interactiveUserId))
            return (false, "无法识别当前登录的 Windows 账户名");

        string workerXmlPath = Path.Combine(ConfigStore.DataDirectory, "autostart_worker_task.xml");
        string uiXmlPath = Path.Combine(ConfigStore.DataDirectory, "autostart_ui_task.xml");
        string workDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

        try
        {
            string workerXml = BuildLogonTaskXml(
                userId: interactiveUserId,
                runLevel: "HighestAvailable",
                delayIso: null,
                exePath: exePath,
                arguments: "--worker",
                workingDirectory: workDir,
                description: "FrostCore 冰核后台 Ring-0 硬件与 EC 风道守护服务 (开机免 UAC 自启)");

            string uiXml = BuildLogonTaskXml(
                userId: interactiveUserId,
                runLevel: "LeastPrivilege",
                delayIso: "PT2S",
                exePath: exePath,
                arguments: "--autostart",
                workingDirectory: workDir,
                description: "FrostCore 冰核桌面与托盘主控界面");

            // Task Scheduler XML expects UTF-16 LE with BOM
            File.WriteAllText(workerXmlPath, workerXml, Encoding.Unicode);
            File.WriteAllText(uiXmlPath, uiXml, Encoding.Unicode);

            var (wCode, wOut) = RunSchtasks($"/Create /TN \"{WorkerTaskName}\" /XML \"{workerXmlPath}\" /F");
            var (uCode, uOut) = RunSchtasks($"/Create /TN \"{UiTaskName}\" /XML \"{uiXmlPath}\" /F");

            if (wCode == 0 && uCode == 0)
            {
                return (true, "已开启开机自启动（已注册免 UAC 双通道任务计划，支持插电与电池开机）");
            }

            string err = string.IsNullOrWhiteSpace(wOut) ? uOut : wOut;
            return (false, $"注册任务计划失败: {err.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, $"配置开机自启异常: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(workerXmlPath)) File.Delete(workerXmlPath); } catch { }
            try { if (File.Exists(uiXmlPath)) File.Delete(uiXmlPath); } catch { }
        }
    }

    private static string BuildLogonTaskXml(
        string userId,
        string runLevel,
        string? delayIso,
        string exePath,
        string arguments,
        string workingDirectory,
        string description)
    {
        string escUser = SecurityElement.Escape(userId) ?? userId;
        string escExe = SecurityElement.Escape(exePath) ?? exePath;
        string escArgs = SecurityElement.Escape(arguments) ?? arguments;
        string escDir = SecurityElement.Escape(workingDirectory) ?? workingDirectory;
        string escDesc = SecurityElement.Escape(description) ?? description;
        string delayTag = string.IsNullOrEmpty(delayIso) ? "" : $"<Delay>{delayIso}</Delay>";

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Author>{escUser}</Author>
                <Description>{escDesc}</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{escUser}</UserId>
                  {delayTag}
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{escUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>{runLevel}</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>6</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escExe}</Command>
                  <Arguments>{escArgs}</Arguments>
                  <WorkingDirectory>{escDir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static (int exitCode, string output) RunSchtasks(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using Process? proc = Process.Start(psi);
            if (proc is null) return (-1, "无法调用 schtasks.exe");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);
            return (proc.ExitCode, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
