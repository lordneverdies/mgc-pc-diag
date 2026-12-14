using System.Runtime.Versioning;
using Mgc.Diag.Testing;

namespace Mgc.Diag.Hardware;

/// <summary>How long each test runs. Quick is for a first look; Thorough catches faults that need heat to show.</summary>
public sealed record TestPlan(TimeSpan Cpu, TimeSpan Ram, TimeSpan Gpu, long DiskBytes)
{
    public static TestPlan Quick { get; } = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 1L << 30);
    public static TestPlan Thorough { get; } = new(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15), 4L << 30);
}

/// <summary>Runs the component tests on this PC, one after another, with live sensor watching.</summary>
[SupportedOSPlatform("windows")]
public static class TestSuite
{
    public static readonly string[] Components = ["cpu", "ram", "disk", "gpu"];

    public static async Task<IReadOnlyList<TestResult>> RunAsync(IEnumerable<string> components, TestPlan plan, ISensorFeed sensors,
        IProgress<TestProgress>? progress = null, CancellationToken cancel = default)
    {
        var limits = new SafetyLimits();
        var results = new List<TestResult>();
        foreach (var c in components.Select(c => c.ToLowerInvariant()).Distinct())
        {
            if (cancel.IsCancellationRequested)
            {
                break;
            }
            results.Add(await RunOneAsync(c, plan, sensors, limits, progress, cancel).ConfigureAwait(false));
        }
        return results;
    }

    public static async Task<TestResult> RunOneAsync(string component, TestPlan plan, ISensorFeed sensors, SafetyLimits limits,
        IProgress<TestProgress>? progress, CancellationToken cancel)
    {
        try
        {
            return component switch
            {
                "cpu" => await new CpuTest().RunAsync(plan.Cpu, sensors, limits, progress, cancel).ConfigureAwait(false),
                "ram" => await new RamTest { Bytes = RamToTest() }.RunAsync(plan.Ram, progress, cancel).ConfigureAwait(false),
                "disk" => await new DiskTest { Bytes = plan.DiskBytes }.RunAsync(DiskHealthReader.Read(), progress, cancel).ConfigureAwait(false),
                "gpu" => await RunGpuAsync(plan.Gpu, sensors, limits, progress, cancel).ConfigureAwait(false),
                _ => new TestResult(component, TestStatus.Skipped, "Unknown test.", [], TimeSpan.Zero, []),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or DllNotFoundException or OutOfMemoryException)
        {
            return new TestResult(component.ToUpperInvariant(), TestStatus.Skipped, $"The test could not run: {ex.Message}", [], TimeSpan.Zero, []);
        }
    }

    /// <summary>The GPU test, with nvidia-smi readings on the side: PCIe speed and what limits the card under load.</summary>
    private static async Task<TestResult> RunGpuAsync(TimeSpan duration, ISensorFeed sensors, SafetyLimits limits, IProgress<TestProgress>? progress, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var sampling = NvidiaSmiReader.SampleUntilAsync(TimeSpan.FromSeconds(2), stop.Token);
        var result = await new GpuTest().RunAsync(duration, sensors, limits, progress, cancel).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        var samples = await sampling.ConfigureAwait(false);
        // Skip the first readings: the card is still speeding up.
        var loaded = samples.Count > 3 ? samples.Skip(2).ToList() : samples;
        if (loaded.Count == 0)
        {
            return result;
        }
        NvidiaSmiReader.LastUnderLoad = loaded;
        var details = result.Details.ToList();
        var all = loaded.Aggregate(0UL, (m, s) => m | s.Reasons);
        if (loaded.Max(s => s.PcieGen) is { } gen)
        {
            details.Add($"PCIe link under load: Gen {gen} x{loaded.Max(s => s.LinkWidth)}.");
        }
        details.Add("What limited the card's speed: " + (all == 0 ? "nothing." : string.Join(", ", Mgc.Diag.Checks.NvidiaSmi.ReasonNames(all)) + "."));
        if (Mgc.Diag.Checks.NvidiaSmi.HasBadReason(all) && result.Status == TestStatus.Pass)
        {
            return result with { Status = TestStatus.Warning, Summary = result.Summary + " But the card slowed itself down because of heat or a power brake signal: check cooling, the power supply and GPU cables.", Details = details };
        }
        return result with { Details = details };
    }

    /// <summary>Most of the free memory, leaving 1.5 GB so Windows stays responsive.</summary>
    public static long RamToTest() => Math.Max(256L << 20, (long)((MemoryStatus.AvailableBytes() - (1536L << 20)) * 0.9));
}
