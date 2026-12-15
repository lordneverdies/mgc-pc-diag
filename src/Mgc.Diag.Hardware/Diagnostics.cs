using System.Runtime.Versioning;
using System.Diagnostics;
using Mgc.Diag.Analysis;
using Mgc.Diag.Checks;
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

    /// <summary>The quick extra checks: gaming setup, disk health, crash dumps, reliability, GPU limits, and network when online.</summary>
    public bool Extras { get; init; } = true;
}

/// <summary>Settings for the GPU tests.</summary>
public sealed record GpuTestOptions
{
    public double Minutes { get; init; } = 10;
    public int Passes { get; init; } = 3;
    public int Percent { get; init; } = 75;
    public bool WithLoad { get; init; } = true;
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
        var (events, evidence) = await Task.Run(() =>
        {
            var until = DateTimeOffset.UtcNow;
            var since = until.AddDays(-options.Days);
            var list = new WindowsEventSource().Read(since, cancel).ToList();
            return (new Analyzer().Analyze(list, since, until, Environment.MachineName, pc), GpuEvidence.FromEvents(list, pc));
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
        var extras = new List<CheckSection>();
        if (options.Extras)
        {
            // The GPU verdict goes first: it names the failing card and the likely cause.
            var settings = UserSettings.Load();
            extras.Add(GpuVerdict.Evaluate(evidence, GpuLab.Load(), DateTimeOffset.Now, settings.PsuWatts, settings.PsuName));
            foreach (var id in QuickChecks)
            {
                if (id == "network" && !options.Online)
                {
                    continue;
                }
                Say($"Checking: {Titles[id]}...");
                if (await ExtraAsync(id, pc, null, cancel).ConfigureAwait(false) is { } section)
                {
                    extras.Add(section);
                }
            }
        }
        try
        {
            var (plain, history, _) = FixStore.Update(events, extras.FirstOrDefault(x => x.Id == "gpu_verdict"), pc);
            if (history is not null)
            {
                extras.Insert(0, history);
            }
            extras.Insert(0, plain);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CrashLog.Write("plain summary", ex);
        }
                return new FullReport(DateTimeOffset.Now, pc, events, updates, sensors, tests, extras);
    }

    /// <summary>The extra checks a full check runs. The stutter check and the benchmark take longer and run only on request.</summary>
    public static readonly string[] QuickChecks = ["setup", "smart", "dumps", "reliability", "gpu_link", "network"];

    public static readonly IReadOnlyDictionary<string, string> Titles = new Dictionary<string, string>
    {
        ["setup"] = "gaming setup",
        ["smart"] = "disk health (SMART)",
        ["dumps"] = "crash dumps",
        ["reliability"] = "reliability history",
        ["gpu_link"] = "graphics card limits and PCIe link",
        ["network"] = "network",
        ["stutter"] = "stutter check (driver latency)",
        ["bench"] = "benchmark",
        ["gpu_verdict"] = "GPU verdict",
        ["gpu_stress"] = "AI stress test",
        ["vram"] = "video memory (VRAM) test",
        ["gpu_ab"] = "power-limit A/B test",
        ["gpu_connector"] = "12V-2x6 power connector",
    };

    /// <summary>The dedicated graphics card (an NVIDIA one first); never the processor's built-in graphics when there is another.</summary>
    public static GpuInfo? MainCard(PcInfo pc) =>
        pc.Gpus.FirstOrDefault(g => g.IsNvidia && !g.IsIntegrated) ?? pc.Gpus.FirstOrDefault(g => !g.IsIntegrated) ?? pc.Gpus.FirstOrDefault();

    /// <summary>The GPU verdict on its own: reads Event Viewer and the saved GPU test results.</summary>
    public static Task<CheckSection> VerdictAsync(int days = 14, PcInfo? pc = null, CancellationToken cancel = default) => Task.Run(() =>
    {
        pc ??= PcInfoReader.Read();
        var list = new WindowsEventSource().Read(DateTimeOffset.UtcNow.AddDays(-days), cancel).ToList();
        var settings = UserSettings.Load();
        return GpuVerdict.Evaluate(GpuEvidence.FromEvents(list, pc), GpuLab.Load(), DateTimeOffset.Now, settings.PsuWatts, settings.PsuName);
    }, cancel);

    /// <summary>
    /// Runs one of the GPU tests and saves its result for the verdict:
    /// gpu_stress (minutes), vram (passes), gpu_ab (minutes per run, percent), gpu_connector (load or not).
    /// </summary>
    public static async Task<CheckSection> GpuTestAsync(string id, GpuTestOptions options, IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        CheckSection section;
        IReadOnlyList<CauseHint> hints;
        try
        {
            switch (id)
            {
                case "gpu_stress":
                    var o = await GpuStress.RunAsync(TimeSpan.FromMinutes(options.Minutes), progress, cancel).ConfigureAwait(false);
                    (section, hints) = (o.Section, o.Hints);
                    break;
                case "vram":
                    (section, hints) = await VramTest.RunAsync(options.Passes, progress, cancel).ConfigureAwait(false);
                    break;
                case "gpu_ab":
                    (section, hints) = await PowerAbTest.RunAsync(options.Percent, TimeSpan.FromMinutes(options.Minutes), progress, cancel).ConfigureAwait(false);
                    break;
                case "gpu_connector":
                    (section, hints) = await ConnectorReader.RunAsync(options.WithLoad, progress, cancel).ConfigureAwait(false);
                    break;
                default:
                    throw new ArgumentException("unknown GPU test " + id, nameof(id));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ArgumentException)
        {
            var title = Titles.GetValueOrDefault(id, id);
            return CheckSection.Failed(id, char.ToUpperInvariant(title[0]) + title[1..], "The test failed: " + ex.Message);
        }
        // Only results that say something are kept for the verdict.
        if (section.Items.Any(i => i.Name == "Result" && i.State != CheckState.Info) || hints.Count > 0)
        {
            GpuLab.Save(new GpuLabResult(id, DateTimeOffset.Now, section, hints));
        }
        return section;
    }

    /// <summary>Runs one extra check by id. Returns null when it does not apply (gpu_link without an NVIDIA card).</summary>
    public static async Task<CheckSection?> ExtraAsync(string id, PcInfo? pc = null, IProgress<string>? progress = null, CancellationToken cancel = default, TimeSpan? stutterTime = null)
    {
        try
        {
            return id switch
            {
                "setup" => await Task.Run(() => SetupReader.Check(pc), cancel).ConfigureAwait(false),
                "smart" => await Task.Run(SmartReader.Check, cancel).ConfigureAwait(false),
                "dumps" => await Task.Run(() => CrashDumpReader.Check(30, MainCard(pc ?? PcInfoReader.Read())), cancel).ConfigureAwait(false),
                "gpu_verdict" => await VerdictAsync(14, pc, cancel).ConfigureAwait(false),
                "reliability" => await Task.Run(() => ReliabilityReader.Check(), cancel).ConfigureAwait(false),
                "gpu_link" => await Task.Run(NvidiaSmiReader.Check, cancel).ConfigureAwait(false),
                "network" => await NetworkReader.CheckAsync(pc?.IsLaptop ?? PcInfoReader.Read().IsLaptop, cancel: cancel).ConfigureAwait(false),
                "stutter" => await LatencyMonitor.RunAsync(stutterTime ?? TimeSpan.FromSeconds(60), progress, cancel).ConfigureAwait(false),
                "bench" => (await Bench.RunAsync(pc, progress, cancel).ConfigureAwait(false)).Section,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return CheckSection.Failed(id, char.ToUpperInvariant(Titles.GetValueOrDefault(id, id)[0]) + Titles.GetValueOrDefault(id, id)[1..], "The check failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Starts Windows Memory Diagnostic (mdsched.exe), which asks to restart and then tests all of
    /// the RAM before Windows starts. The result shows in the Event Viewer check afterwards.
    /// </summary>
    public static bool StartMemoryTest()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mdsched.exe")) { UseShellExecute = true });
            return p is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The short health message for the PC client / Hub.</summary>
    public static async Task<HealthSummary> HealthAsync(CheckOptions options, CancellationToken cancel = default) =>
        HealthSummary.From(await RunAsync(options, null, cancel).ConfigureAwait(false), Environment.MachineName);
}
