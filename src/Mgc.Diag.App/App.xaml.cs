using System.Windows;

namespace Mgc.Diag.App;

public partial class App : Application
{
    private async void OnStartup(object sender, StartupEventArgs e)
    {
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
}
