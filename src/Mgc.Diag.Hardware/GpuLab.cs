using System.Runtime.Versioning;
using Mgc.Diag.Checks;

namespace Mgc.Diag.Hardware;

/// <summary>Keeps the GPU test results on disk so the verdict can use them in later checks.</summary>
[SupportedOSPlatform("windows")]
public static class GpuLab
{
    private static readonly Lock FileLock = new();

    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MGC PC Diagnostics");

    private static string FilePath => Path.Combine(Folder, "gpu-tests.json");

    public static List<GpuLabResult> Load()
    {
        lock (FileLock)
        {
            try
            {
                return File.Exists(FilePath) ? GpuLabResult.FromJson(File.ReadAllText(FilePath)) : [];
            }
            catch (IOException)
            {
                return [];
            }
        }
    }

    public static void Save(GpuLabResult result)
    {
        lock (FileLock)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var list = File.Exists(FilePath) ? GpuLabResult.FromJson(File.ReadAllText(FilePath)) : [];
                list.Add(result);
                File.WriteAllText(FilePath, GpuLabResult.ToJson(list.OrderByDescending(l => l.Time).Take(40).ToList()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
