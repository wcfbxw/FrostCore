using System.Threading;

namespace FrostCore.App;

public partial class App : System.Windows.Application
{
    public const string ShowWindowEventName = @"Local\FrostCore_UI_ShowWindow_v6";
    private Mutex? _singleInstanceMutex;

    protected override async void OnStartup(System.Windows.StartupEventArgs e)
    {
        string logFile = System.IO.Path.Combine(FrostCore.Shared.ConfigStore.DataDirectory, "runtime.log");
        DispatcherUnhandledException += (_, args) =>
        {
            System.IO.File.AppendAllText(logFile, $"[{DateTime.Now:O}] DispatcherEx: {args.Exception}\r\n");
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            System.IO.File.AppendAllText(logFile, $"[{DateTime.Now:O}] DomainEx: {args.ExceptionObject}\r\n");
        };

        // Headless elevated hardware guardian worker mode (no UI / no WebView2)
        if (e.Args.Any(a => string.Equals(a, "--worker", StringComparison.OrdinalIgnoreCase)))
        {
            int parentPid = 0;
            for (int i = 0; i < e.Args.Length - 1; i++)
            {
                if (string.Equals(e.Args[i], "--parent-pid", StringComparison.OrdinalIgnoreCase))
                    _ = int.TryParse(e.Args[i + 1], out parentPid);
            }

            System.IO.File.AppendAllText(logFile, $"[{DateTime.Now:O}] Starting elevated --worker daemon (parentPid={parentPid})\r\n");
            await HardwareWorkerServer.RunHeadlessAsync(parentPid);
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
