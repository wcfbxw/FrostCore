using System.Reflection;
using System.Windows.Forms;
using FrostCore.Shared;

namespace FrostCore.App;

internal static class Program
{
    public const string ShowWindowEventName = @"Local\FrostCore_UI_ShowWindow_v6";

    [STAThread]
    private static int Main(string[] args)
    {
        bool isWorker = args.Any(a => string.Equals(a, "--worker", StringComparison.OrdinalIgnoreCase));
        FrostLogger.SetProcessRole(isWorker ? "Worker" : "UI");

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            FrostLogger.Error("UnhandledDomain", $"AppDomain UnhandledException (IsTerminating={e.IsTerminating}): {e.ExceptionObject}", e.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            FrostLogger.Error("UnobservedTask", "TaskScheduler UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        string ver = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.7";

        // Pure headless elevated hardware guardian worker mode (zero WinForms / zero WebView2 initialized!)
        if (isWorker)
        {
            int parentPid = 0;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--parent-pid", StringComparison.OrdinalIgnoreCase))
                    _ = int.TryParse(args[i + 1], out parentPid);
            }

            FrostLogger.Info("Startup", $"Starting FrostCore v{ver} elevated --worker daemon (parentPid={parentPid}, OS={Environment.OSVersion})");
            try
            {
                HardwareWorkerServer.RunHeadlessAsync(parentPid).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                FrostLogger.Error("WorkerFatal", "Fatal exception in --worker daemon", ex);
            }
            return 0;
        }

        using var singleInstanceMutex = new Mutex(true, @"Local\FrostCore_UI_SingleInstance_v6", out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ShowWindowEventName);
                evt.Set();
                FrostLogger.Info("Startup", "Secondary UI launch detected; signaled existing instance to restore from tray.");
            }
            catch
            {
                // Ignore if first instance is still starting up
            }
            return 0;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.ThreadException += (_, e) =>
        {
            FrostLogger.Error("UnhandledUI", "WinForms ThreadException", e.Exception);
        };

        bool isAutoStart = args.Any(a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase));
        FrostLogger.Info("Startup", $"Starting FrostCore v{ver} lightweight UI host (autoStart={isAutoStart}, OS={Environment.OSVersion})");

        using var mainForm = new MainForm(isAutoStart);
        Application.Run(mainForm);
        return 0;
    }
}
