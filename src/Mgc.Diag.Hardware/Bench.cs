using System.Runtime.Versioning;
using Mgc.Diag.Checks;
using Mgc.Diag.Pc;
using Mgc.Diag.Testing;

namespace Mgc.Diag.Hardware;

/// <summary>The benchmark: about one minute, saved so later runs and other PCs can be compared.</summary>
[SupportedOSPlatform("windows")]
public static class Bench
{
    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MGC PC Diagnostics", "benchmarks");

    public static async Task<(BenchResult Result, CheckSection Section)> RunAsync(PcInfo? pc, IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        pc ??= await Task.Run(PcInfoReader.Read, cancel).ConfigureAwait(false);
        progress?.Report("Benchmark: CPU, one core (10 s)...");
        var single = await Task.Run(() => BenchRunner.Cpu(1, TimeSpan.FromSeconds(10), cancel), cancel).ConfigureAwait(false);
        progress?.Report("Benchmark: CPU, all cores (10 s)...");
        var multi = await Task.Run(() => BenchRunner.Cpu(Environment.ProcessorCount, TimeSpan.FromSeconds(10), cancel), cancel).ConfigureAwait(false);
        progress?.Report("Benchmark: RAM speed...");
        var ram = await Task.Run(() => BenchRunner.Ram(cancel: cancel), cancel).ConfigureAwait(false);
        progress?.Report("Benchmark: disk speed (512 MB)...");
        var (write, read) = await Task.Run(() => BenchRunner.Disk(Path.GetTempPath(), cancel: cancel), cancel).ConfigureAwait(false);
        progress?.Report("Benchmark: graphics card (15 s)...");
        var gpuTest = new GpuTest();
        var gpuResult = await gpuTest.RunAsync(TimeSpan.FromSeconds(15), ISensorFeed.None, new SafetyLimits(), null, cancel).ConfigureAwait(false);
        var gpuName = pc.Gpus.FirstOrDefault(g => g.IsNvidia)?.Name ?? pc.Gpus.FirstOrDefault()?.Name ?? "";
        var software = gpuResult.Details.Any(d => d.Contains("software renderer", StringComparison.Ordinal));

        var result = new BenchResult(BenchResult.CurrentVersion, Environment.MachineName, DateTimeOffset.Now, pc.Cpu?.Name ?? "", software ? "software renderer" : gpuName,
            Math.Round(single), Math.Round(multi), Math.Round(ram, 1), Math.Round(write), Math.Round(read), Math.Round(gpuTest.Score));

        var history = Load(Folder);
        Directory.CreateDirectory(Folder);
        await File.WriteAllTextAsync(Path.Combine(Folder, result.FileName), result.ToJson(), CancellationToken.None).ConfigureAwait(false);
        var section = BenchCompare.AgainstHistory(result, history);
        var notes = section.Notes.Append($"Saved to {Path.Combine(Folder, result.FileName)}. Copy the benchmark files of all club PCs into one folder and use \"Compare PCs\" to find the slow ones.").ToList();
        return (result, section with { Notes = notes });
    }

    public static List<BenchResult> Load(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder, "bench-*.json", SearchOption.AllDirectories)
                .Select(f =>
                {
                    try
                    {
                        return BenchResult.FromJson(File.ReadAllText(f));
                    }
                    catch (IOException)
                    {
                        return null;
                    }
                })
                .OfType<BenchResult>().ToList()
            : [];

    public static CheckSection Compare(string folder) => BenchCompare.AcrossPcs(Load(folder));
}
