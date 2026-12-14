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
                "gpu" => await new GpuTest().RunAsync(plan.Gpu, sensors, limits, progress, cancel).ConfigureAwait(false),
                _ => new TestResult(component, TestStatus.Skipped, "Unknown test.", [], TimeSpan.Zero, []),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or DllNotFoundException or OutOfMemoryException)
        {
            return new TestResult(component.ToUpperInvariant(), TestStatus.Skipped, $"The test could not run: {ex.Message}", [], TimeSpan.Zero, []);
        }
    }

    /// <summary>Most of the free memory, leaving 1.5 GB so Windows stays responsive.</summary>
    public static long RamToTest() => Math.Max(256L << 20, (long)((MemoryStatus.AvailableBytes() - (1536L << 20)) * 0.9));
}
