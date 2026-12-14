using System.IO;
using System.Windows;
using Mgc.Diag.Hardware;

namespace Mgc.Diag.App;

public partial class App : Application
{
    private async void OnStartup(object sender, StartupEventArgs e)
    {
        // --blackbox: no window; record in the background until Windows signs out (started by the logon task).
        if (e.Args.Contains("--blackbox"))
        {
            await RunBlackBoxAsync();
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
