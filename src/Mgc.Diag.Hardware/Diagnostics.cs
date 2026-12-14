using System.Runtime.Versioning;
using Mgc.Diag.Analysis;
using Mgc.Diag.Health;
using Mgc.Diag.Online;
using Mgc.Diag.Pc;
using Mgc.Diag.Sources;
using Mgc.Diag.Testing;

namespace Mgc.Diag.Hardware;

/// <summary>What a check should include.</summary>
public sealed record CheckOptions
{
    public int Days { get; init; } = 14;
    public bool Online { get; init; } = true;
    public bool Sensors { get; init; } = true;
    public IReadOnlyList<string> Tests { get; init; } = [];
    public TestPlan Plan { get; init; } = TestPlan.Quick;
}

/// <summary>
/// The one entry point that runs a full check on this PC and returns a <see cref="FullReport"/>.
/// The console app, the window app and (later) the MGC PC client all call this, so they agree.
/// </summary>
[SupportedOSPlatform("windows")]
public static class Diagnostics
{
    public static async Task<FullReport> RunAsync(CheckOptions options, IProgress<TestProgress>? progress = null, CancellationToken cancel = default)
    {
        void Say(string m) => progress?.Report(new TestProgress("Check", 0, m));

        Say("Reading PC details...");
        var pc = await Task.Run(PcInfoReader.Read, cancel).ConfigureAwait(false);

        Say($"Reading Event Viewer, last {options.Days} days...");
        var events = await Task.Run(() =>
        {
            var until = DateTimeOffset.UtcNow;
            var since = until.AddDays(-options.Days);
            var list = new WindowsEventSource().Read(since, cancel).ToList();
            return new Analyzer().Analyze(list, since, until, Environment.MachineName, pc);
        }, cancel).ConfigureAwait(false);

        UpdateReport? updates = null;
        if (options.Online)
        {
            Say("Checking online for driver and BIOS updates (Windows Update can take a minute)...");
            updates = await OnlineChecks.RunAsync(pc, cancel).ConfigureAwait(false);
        }

        IReadOnlyList<SensorReading> sensors = [];
        IReadOnlyList<TestResult> tests = [];
        if (options.Sensors || options.Tests.Count > 0)
        {
            SensorReader? reader = null;
            try
            {
                Say("Reading sensors...");
                reader = new SensorReader();
                reader.Read();
                await Task.Delay(1000, cancel).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or TypeInitializationException or DllNotFoundException)
            {
                reader?.Dispose();
                reader = null;
            }
            using (reader)
            {
                ISensorFeed feed = reader is null ? ISensorFeed.None : reader;
                if (options.Tests.Count > 0)
                {
                    tests = await TestSuite.RunAsync(options.Tests, options.Plan, feed, progress, cancel).ConfigureAwait(false);
                }
                sensors = feed.Read();
            }
        }
        return new FullReport(DateTimeOffset.Now, pc, events, updates, sensors, tests);
    }

    /// <summary>The short health message for the PC client / Hub.</summary>
    public static async Task<HealthSummary> HealthAsync(CheckOptions options, CancellationToken cancel = default) =>
        HealthSummary.From(await RunAsync(options, null, cancel).ConfigureAwait(false), Environment.MachineName);
}
