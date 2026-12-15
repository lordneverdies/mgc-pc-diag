using System.Runtime.Versioning;
using Mgc.Diag.Checks;

namespace Mgc.Diag.Hardware;

/// <summary>Finds and reads the crash dumps Windows saved: bluescreens and live kernel (GPU hang) reports.</summary>
[SupportedOSPlatform("windows")]
public static class CrashDumpReader
{
    private const int ReadBytes = 8 << 20;

    public static CheckSection Check(int days = 30, Mgc.Diag.Pc.GpuInfo? graphicsCard = null)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var since = DateTime.Now.AddDays(-days);
        var files = new List<(string Path, string Kind)>();
        var denied = false;

        void Collect(string folder, string? kind)
        {
            try
            {
                if (!Directory.Exists(folder))
                {
                    return;
                }
                foreach (var f in Directory.EnumerateFiles(folder, "*.dmp", SearchOption.AllDirectories))
                {
                    var k = kind ?? new DirectoryInfo(Path.GetDirectoryName(f)!).Name;
                    files.Add((f, k));
                }
            }
            catch (UnauthorizedAccessException)
            {
                denied = true;
            }
        }

        Collect(Path.Combine(windows, "Minidump"), "Bluescreen");
        Collect(Path.Combine(windows, "LiveKernelReports"), null);
        if (File.Exists(Path.Combine(windows, "MEMORY.DMP")))
        {
            files.Add((Path.Combine(windows, "MEMORY.DMP"), "Bluescreen"));
        }

        var dumps = new List<DumpInfo>();
        foreach (var (path, kind) in files
                     .Select(f => (f, Time: SafeTime(f.Path)))
                     .Where(x => x.Time >= since)
                     .OrderByDescending(x => x.Time)
                     .Take(60)
                     .Select(x => x.f))
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var buffer = new byte[(int)Math.Min(ReadBytes, fs.Length)];
                fs.ReadExactly(buffer);
                if (CrashDumps.Parse(buffer, path, kind == "LiveKernelReports" ? "Hang report" : kind, File.GetLastWriteTime(path)) is { } d)
                {
                    dumps.Add(d);
                }
            }
            catch (UnauthorizedAccessException)
            {
                denied = true;
            }
            catch (IOException)
            {
                // in use or removed
            }
        }

        var problem = denied && dumps.Count == 0
            ? "Windows keeps crash dumps private. Click \"Restart as administrator\" (or run the console app as administrator) to read them."
            : denied ? "Some dumps could not be read without administrator rights." : null;
        return CrashDumps.Evaluate(dumps, problem, null, graphicsCard);
    }

    private static DateTime SafeTime(string path)
    {
        try
        {
            return File.GetLastWriteTime(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }
}
