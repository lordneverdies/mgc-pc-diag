using System.Text;

namespace Mgc.Diag.Hardware;

/// <summary>
/// Leaves evidence when the program fails: <c>crash.log</c> gets every unhandled error with its
/// stack, and <c>last-steps.log</c> keeps the last steps the program took (GPU tests, driver calls),
/// written straight to disk, so even a crash inside a driver shows where it happened.
/// Both are in %LOCALAPPDATA%\MGC PC Diagnostics.
/// </summary>
public static class CrashLog
{
    private static readonly object Gate = new();

    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MGC PC Diagnostics");

    public static string CrashFile => Path.Combine(Folder, "crash.log");

    public static string StepsFile => Path.Combine(Folder, "last-steps.log");

    /// <summary>Notes one step. Keeps the file small (the last few hundred lines).</summary>
    public static void Step(string what)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                var info = new FileInfo(StepsFile);
                if (info.Exists && info.Length > 200_000)
                {
                    var keep = File.ReadAllLines(StepsFile).TakeLast(300).ToArray();
                    File.WriteAllLines(StepsFile, keep);
                }
                using var f = new FileStream(StepsFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.WriteThrough);
                var line = Encoding.UTF8.GetBytes($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}/{Environment.CurrentManagedThreadId}] {what}{Environment.NewLine}");
                f.Write(line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Writes an unhandled error to crash.log and returns the file's path.</summary>
    public static string Write(string where, Exception? ex)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                var version = typeof(CrashLog).Assembly.GetName().Version?.ToString(3);
                File.AppendAllText(CrashFile,
                    $"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} {where}, version {version}, {Environment.OSVersion}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        Step($"CRASH in {where}: {ex?.GetType().Name}: {ex?.Message}");
        return CrashFile;
    }
}
