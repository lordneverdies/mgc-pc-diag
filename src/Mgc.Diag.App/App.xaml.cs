using System.IO;
using System.Windows;
using Mgc.Diag.Hardware;

namespace Mgc.Diag.App;

public partial class App : Application
{
    private async void OnStartup(object sender, StartupEventArgs e)
    {
        // Any error that would close the program is written to crash.log first. Errors in the
        // window's own work are shown and the program keeps running.
        AppDomain.CurrentDomain.UnhandledException += (_, a) => CrashLog.Write("background thread", a.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, a) =>
        {
            CrashLog.Write("background task", a.Exception);
            a.SetObserved();
        };
        DispatcherUnhandledException += (_, a) =>
        {
            var file = CrashLog.Write("window", a.Exception);
            a.Handled = true;
            if (MainWindow is { IsLoaded: true } w)
            {
                MessageBox.Show(w, $"Something went wrong, but the program keeps running:\n\n{a.Exception.Message}\n\nDetails were saved to:\n{file}\n\nPlease send that file to the MGC team.",
                    "MGC PC Diagnostics", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        CrashLog.Step($"start, version {typeof(App).Assembly.GetName().Version?.ToString(3)}, args: {string.Join(' ', e.Args)}");

        // --blackbox: no window; record in the background until Windows signs out (started by the logon task).
        if (e.Args.Contains("--blackbox"))
        {
            await RunBlackBoxAsync();
            return;
        }

        // --powercap W: set the graphics card power limit and exit (started at sign-in by the power cap task).
        var cap = Array.IndexOf(e.Args, "--powercap");
        if (cap >= 0 && cap + 1 < e.Args.Length && float.TryParse(e.Args[cap + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var watts))
        {
            var (ok, message) = PowerCap.Set(watts);
            CrashLog.Step("start-up power cap: " + message);
            Shutdown(ok ? 0 : 1);
            return;
        }

        var window = new MainWindow();
        // --screenshot file.png: draw the window with sample data to a picture and exit (used by CI to check the layout).
        var i = Array.IndexOf(e.Args, "--screenshot");
        if (i >= 0 && i + 1 < e.Args.Length)
        {
            await window.ScreenshotAsync(e.Args[i + 1]);
            Shutdown(0);
            return;
        }
        window.Show();
    }

    private async Task RunBlackBoxAsync()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        using var single = new Mutex(true, @"Local\MGC-PC-Diagnostics-BlackBox", out var first);
        if (!first)
        {
            Shutdown(0);
            return;
        }
        using var stop = new CancellationTokenSource();
        SessionEnding += (_, _) => stop.Cancel();
        try
        {
            using var box = new BlackBox();
            await box.RunAsync(null, stop.Token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
        }
        Shutdown(0);
    }
}
