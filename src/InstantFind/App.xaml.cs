using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using InstantFind.Services;

namespace InstantFind;

public partial class App : Application
{
    static App()
    {
        // Earliest managed entry before OnStartup / MainWindow.
        StartupLog.AppendBootHeader("App.static_ctor");
        StartupLog.Append("StaticCtor.Begin");

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            ErrorLog.AppendUnhandled(
                "AppDomain.UnhandledException",
                e.ExceptionObject as Exception,
                isTerminating: e.IsTerminating);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ErrorLog.AppendUnhandled("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        StartupLog.Append("StaticCtor.ExceptionHooksRegistered");
    }

    private int _bringForwardAttempts;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Before StartupLog, the main window, and any index/DB/rebuild-file work.
        var acquired = false;
        try
        {
            acquired = SingleInstance.TryAcquire();
        }
        catch (Exception ex)
        {
            // Creating the mutex failed. Continue so a broken kernel object cannot brick startup.
            // A second copy is refused only when acquire returns false.
            ErrorLog.AppendFailure("OnStartup.SingleInstance", ex);
            StartupLog.Append("OnStartup.SingleInstance.Failed", ex.Message);
            acquired = true;
        }

        if (!acquired)
        {
            SingleInstance.SignalFirstInstance();
            // DoStartup runs after OnStartup and would construct MainWindow via StartupUri.
            // That ctor discards the primary process's index-rebuild files.
            StartupUri = null;
            Shutdown();
            return;
        }

        SingleInstance.StartListening(OnAnotherInstanceStarted);

        StartupLog.Append("OnStartup.Begin", $"args={e.Args.Length}");

        // Eco-friendly: documented BelowNormal priority — no undocumented efficiency APIs, no USN/MFT shortcuts.
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch { /* soft-fail on restricted hosts */ }

        DispatcherUnhandledException += App_DispatcherUnhandledException;

        StartupLog.Append("OnStartup.SingleInstance", "acquired=true");

        base.OnStartup(e);
        StartupLog.Append("OnStartup.BaseComplete", "StartupUri will construct MainWindow");
    }

    private void OnAnotherInstanceStarted()
    {
        Dispatcher.BeginInvoke(new Action(BringExistingWindowForward));
    }

    private void BringExistingWindowForward()
    {
        var window = MainWindow as MainWindow;
        if (window is null)
        {
            foreach (Window candidate in Windows)
            {
                if (candidate is MainWindow main)
                {
                    window = main;
                    break;
                }
            }
        }

        if (window is not null)
        {
            window.BringToForeground();
            return;
        }

        if (_bringForwardAttempts++ < 8)
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(BringExistingWindowForward));
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ErrorLog.AppendUnhandled("DispatcherUnhandledException", e.Exception);
        // Leave e.Handled=false so WPF still shuts down; log is already on disk.
    }
}
