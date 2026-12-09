using System.Reflection;
using System.Threading;
using FrostCore.Shared;

namespace FrostCore.App;

public partial class App : System.Windows.Application
{
    public const string ShowWindowEventName = @"Local\FrostCore_UI_ShowWindow_v6";
    private Mutex? _singleInstanceMutex;

    protected override async void OnStartup(System.Windows.StartupEventArgs e)
    {
        bool isWorker = e.Args.Any(a => string.Equals(a, "--worker", StringComparison.OrdinalIgnoreCase));
        FrostLogger.SetProcessRole(isWorker ? "Worker" : "UI");

        DispatcherUnhandledException += (_, args) =>
        {
            FrostLogger.Error("UnhandledUI", "WPF DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            FrostLogger.Error("UnhandledDomain", $"AppDomain UnhandledException (IsTerminating={args.IsTerminating}): {args.ExceptionObject}", args.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            FrostLogger.Error("UnobservedTask", "TaskScheduler UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        string ver = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.1";

        // Headless elevated hardware guardian worker mode (no UI / no WebView2)
        if (isWorker)
        {
            int parentPid = 0;
            for (int i = 0; i < e.Args.Length - 1; i++)
            {
                if (string.Equals(e.Args[i], "--parent-pid", StringComparison.OrdinalIgnoreCase))
                    _ = int.TryParse(e.Args[i + 1], out parentPid);
            }

            FrostLogger.Info("Startup", $"Starting FrostCore v{ver} elevated --worker daemon (parentPid={parentPid}, OS={Environment.OSVersion})");
            try
            {
                await HardwareWorkerServer.RunHeadlessAsync(parentPid);
            }
            catch (Exception ex)
            {
                FrostLogger.Error("WorkerFatal", "Fatal exception in --worker daemon", ex);
            }
            Shutdown();
            return;
        }

        _singleInstanceMutex = new Mutex(true, @"Local\FrostCore_UI_SingleInstance_v6", out bool createdNew);
        if (!createdNew)
        {
            // Signal the running UI instance to immediately restore from tray and focus its window!
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ShowWindowEventName);
                evt.Set();
                FrostLogger.Info("Startup", "Secondary UI launch detected; signaled existing instance to restore from tray.");
            }
            catch
            {
                // Fallback if event isn't ready yet
            }
            Shutdown();
            return;
        }

        base.OnStartup(e);
        bool isAutoStart = e.Args.Any(a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase));
        FrostLogger.Info("Startup", $"Starting FrostCore v{ver} UI (autoStart={isAutoStart}, OS={Environment.OSVersion})");
        var win = new MainWindow(isAutoStart);
        MainWindow = win;
        win.Show();
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
