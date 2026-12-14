using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Mgc.Diag.Cli;

/// <summary>Helpers for people who double-click the exe instead of running it in a terminal.</summary>
internal static class Launch
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

    /// <summary>
    /// True when Windows made a new console window just for this program (double-click in Explorer),
    /// which closes the moment the program ends. In a terminal the console is shared with the shell.
    /// </summary>
    public static bool StartedByDoubleClick()
    {
        if (!OperatingSystem.IsWindows() || Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            return false;
        }
        try
        {
            return GetConsoleProcessList(new uint[4], 4) == 1;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Saves next to the exe, or in Documents when that folder is read-only. Null when both fail.</summary>
    public static string? SaveText(string text, string fileName)
    {
        foreach (var dir in new[] { AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) })
        {
            if (string.IsNullOrEmpty(dir))
            {
                continue;
            }
            try
            {
                var path = Path.Combine(dir, fileName);
                File.WriteAllText(path, text);
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // try the next folder
            }
        }
        return null;
    }

    /// <summary>Opens a file with its usual program (a browser for .html).</summary>
    public static void Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // optional
        }
    }

    public static void OpenInNotepad(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Notepad is optional; the report is in the window and the file anyway.
        }
    }
}
