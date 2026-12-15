using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;
using Mgc.Diag.Checks;
using Mgc.Diag.Testing;

namespace Mgc.Diag.Hardware;

/// <summary>The outcome of one GPU stress run.</summary>
public sealed record StressOutcome(
    CheckSection Section,
    List<CauseHint> Hints,
    bool Ran,
    bool Failed,
    bool WrongResults,
    TimeSpan Duration,
    TimeSpan? FailedAfter,
    float? MaxTempC,
    float? MaxPowerW,
    string? AtFailure);

/// <summary>
/// AI-style stress test: keeps the tensor cores busy with half-precision matrix math (the same
/// kind of work as AI training and image generation), alternating steady full load with on/off
/// pulses (the sudden power swings AI work makes), checks every result, and records the card
/// ten times a second. When the card fails it says after how long and what the readings were.
/// </summary>
[SupportedOSPlatform("windows")]
public static class GpuStress
{
    public static Task<StressOutcome> RunAsync(TimeSpan duration, IProgress<string>? progress = null, CancellationToken cancel = default, string label = "AI stress test")
        => Task.Run(() => Run(duration, progress, cancel, label), CancellationToken.None);

    private static StressOutcome Run(TimeSpan duration, IProgress<string>? progress, CancellationToken cancel, string label)
    {
        CrashLog.Step($"{label}: start, {duration}");
        using var recorder = GpuRecorder.Start();
        using var cuda = Cuda.Open(recorder?.CardName, out var problem);
        if (cuda is null)
        {
            CrashLog.Step($"{label}: no CUDA ({problem}), using Direct3D");
            return Fallback(duration, progress, cancel, label, problem);
        }

        SensorReader? sensors = null;
        try
        {
            sensors = new SensorReader();
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or TypeInitializationException or DllNotFoundException)
        {
        }

        var resetSeen = DateTimeOffset.MinValue;
        using var watcher = WatchResets(() => resetSeen = DateTimeOffset.Now);

        var kernel = cuda.Function("mma_stress");
        var blocks = cuda.Multiprocessors * 8;
        const int threads = 256;
        var outCount = blocks * threads;
        var output = cuda.Alloc(outCount * 4L);
        var details = new List<string> { $"Card: {cuda.Name}, {cuda.Multiprocessors} multiprocessors, tensor cores (CUDA, half precision)." };
        var clock = Stopwatch.StartNew();
        TimeSpan? failedAt = null;
        string? failure = null;
        var wrongRounds = 0;
        long launches = 0;
        try
        {
            // Calibrate: about 50 ms per launch, so Windows' 2-second watchdog never trips because of the test itself.
            uint iters = 256;
            for (var i = 0; i < 12; i++)
            {
                var t = Stopwatch.StartNew();
                var lr = cuda.Launch(kernel, blocks, threads, output, iters, 1u);
                var sr = cuda.Synchronize();
                if (lr != 0 || sr != 0)
                {
                    failure = Cuda.Describe(lr != 0 ? lr : sr);
                    failedAt = clock.Elapsed;
                    break;
                }
                var ms = t.Elapsed.TotalMilliseconds;
                if (ms >= 30 || iters >= 1 << 22)
                {
                    break;
                }
                iters = (uint)Math.Min(1 << 22, iters * Math.Clamp(50 / Math.Max(ms, 0.5), 1.5, 8));
            }

            var reference = new float[outCount];
            var got = new float[outCount];
            if (failure is null)
            {
                cuda.Launch(kernel, blocks, threads, output, iters, 7u);
                var sr = cuda.Synchronize();
                if (sr != 0 || cuda.CopyToHost(reference, output) != 0)
                {
                    failure = Cuda.Describe(sr);
                    failedAt = clock.Elapsed;
                }
            }

            CrashLog.Step($"{label}: calibrated to {iters} iterations per batch, {blocks} blocks; {failure ?? "ok"}");
            var lastSlow = TimeSpan.Zero;
            while (failure is null && clock.Elapsed < duration && !cancel.IsCancellationRequested)
            {
                // 50 s steady, then 10 s of on/off pulses (like AI work starting and stopping batches).
                var cycle = clock.Elapsed.TotalSeconds % 60;
                var pulse = cycle >= 50;
                var lr = cuda.Launch(kernel, blocks, threads, output, iters, 7u);
                var sr = lr == 0 ? cuda.Synchronize() : lr;
                launches++;
                if (sr != 0)
                {
                    failure = Cuda.Describe(sr);
                    failedAt = clock.Elapsed;
                    break;
                }
                if (launches % 10 == 0)
                {
                    if (cuda.CopyToHost(got, output) != 0)
                    {
                        failure = "could not read results back";
                        failedAt = clock.Elapsed;
                        break;
                    }
                    if (!got.AsSpan().SequenceEqual(reference))
                    {
                        wrongRounds++;
                    }
                }
                if (resetSeen != DateTimeOffset.MinValue)
                {
                    failure = "Windows reset the graphics driver (black screen)";
                    failedAt = clock.Elapsed;
                    break;
                }
                if (pulse)
                {
                    Thread.Sleep(60);
                }
                if (clock.Elapsed - lastSlow > TimeSpan.FromSeconds(1))
                {
                    lastSlow = clock.Elapsed;
                    if ((int)clock.Elapsed.TotalSeconds % 15 == 0)
                    {
                        CrashLog.Step($"{label}: running {clock.Elapsed:mm\\:ss}, {launches} batches, {wrongRounds} wrong");
                    }
                    if (sensors is not null && recorder is not null)
                    {
                        recorder.UpdateSlow(sensors.Read());
                    }
                    var last = recorder?.Trace.Snapshot().LastOrDefault();
                    progress?.Report($"{label}: {clock.Elapsed:mm\\:ss} of {duration:mm\\:ss}{(pulse ? " (pulsing)" : "")}" +
                                     (last is null ? "" : $" · {last.PowerW:0} W, {last.TempC:0} °C, {last.ClockMhz:0} MHz") +
                                     (wrongRounds > 0 ? $" · {wrongRounds} wrong results" : ""));
                }
            }
        }
        finally
        {
            cuda.Free(output);
            sensors?.Dispose();
        }
        CrashLog.Step($"{label}: finished after {clock.Elapsed:mm\\:ss}: {failure ?? "no failure"}, {wrongRounds} wrong");
        return Finish(label, duration, clock.Elapsed, failure, failedAt, wrongRounds, launches, details, recorder, cancel.IsCancellationRequested);
    }

    private static StressOutcome Finish(string label, TimeSpan planned, TimeSpan ran, string? failure, TimeSpan? failedAt, int wrongRounds, long launches,
        List<string> details, GpuRecorder? recorder, bool cancelled)
    {
        var trace = recorder?.Trace.Snapshot() ?? [];
        var items = new List<CheckItem>();
        var hints = new List<CauseHint>();
        float? maxT = trace.Where(s => s.TempC is not null).Select(s => s.TempC).DefaultIfEmpty().Max();
        float? maxP = trace.Where(s => s.PowerW is not null).Select(s => s.PowerW).DefaultIfEmpty().Max();
        string? at = null;
        var state = CheckState.Ok;
        if (failure is not null)
        {
            state = CheckState.Problem;
            var failTime = DateTimeOffset.Now - (ran - (failedAt ?? ran));
            var (summary, h) = GpuTrace.Explain(trace, failTime);
            at = summary;
            hints.AddRange(h);
            items.Add(new CheckItem("Result", $"FAILED after {Fmt(failedAt ?? ran)}: {failure}", CheckState.Problem,
                "The card failed under AI-type load: the same fault as the black screens, now reproducible. See the readings at the failure below."));
            items.Add(new CheckItem("At the failure", summary, CheckState.Problem));
        }
        else if (wrongRounds > 0)
        {
            state = CheckState.Problem;
            items.Add(new CheckItem("Result", $"wrong results in {wrongRounds} checks (no crash)", CheckState.Problem,
                "The card calculates wrongly under load: it is unstable. Remove any GPU core or memory overclock; at stock settings this means a faulty card."));
            hints.Add(new CauseHint(GpuCause.Vram, 4, $"The stress test got wrong results {wrongRounds} times (an unstable card or video memory)."));
        }
        else if (cancelled && ran < planned)
        {
            state = CheckState.Info;
            items.Add(new CheckItem("Result", $"stopped by you after {Fmt(ran)}, no errors until then"));
        }
        else
        {
            items.Add(new CheckItem("Result", $"passed {Fmt(ran)} of AI-type load with no errors", CheckState.Ok));
            hints.Add(new CauseHint(GpuCause.Driver, 1, $"The card survived {Fmt(ran)} of pure GPU load; if it still fails in your AI program, that program or the driver may be the trigger."));
        }
        if (maxP is > 0)
        {
            items.Add(new CheckItem("Highest power", $"{maxP:0} W"));
        }
        if (maxT is > 0)
        {
            items.Add(new CheckItem("Highest GPU temperature", $"{maxT:0} °C", maxT >= 88 ? CheckState.Warning : CheckState.Ok));
        }
        var hot = trace.Select(s => s.HotspotC).Where(v => v is not null).DefaultIfEmpty().Max();
        var mem = trace.Select(s => s.MemJunctionC).Where(v => v is not null).DefaultIfEmpty().Max();
        if (hot is > 0 || mem is > 0)
        {
            items.Add(new CheckItem("Hot spot / memory", $"{hot:0} °C / {mem:0} °C (last 60 s)", hot >= 105 || mem >= 100 ? CheckState.Warning : CheckState.Ok));
        }
        var reasons = trace.Aggregate(0UL, (m, s) => m | s.Reasons);
        if (reasons != 0)
        {
            items.Add(new CheckItem("What limited the card", string.Join(", ", NvidiaSmi.ReasonNames(reasons).Where(r => r != "Idle")),
                NvidiaSmi.HasBadReason(reasons) ? CheckState.Warning : CheckState.Info));
        }
        var notes = details.Append($"{launches:N0} batches of tensor-core work, every 10th checked against the first result.").ToList();
        if (failure is not null)
        {
            notes.Add("The fast GPU recorder's last 60 seconds were saved with the result (see the GPU tab, or the black box folder).");
            SaveTrace(trace, label, at);
        }
        var section = new CheckSection("gpu_stress", label, items, notes);
        _ = state;
        return new StressOutcome(section, hints, true, failure is not null, wrongRounds > 0, ran, failedAt, maxT, maxP, at);
    }

    private static void SaveTrace(IReadOnlyList<GpuSample> trace, string label, string? summary)
    {
        try
        {
            Directory.CreateDirectory(BlackBox.Folder);
            File.WriteAllText(Path.Combine(BlackBox.Folder, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{label.Replace(' ', '-')}-failure_gpu-60s.csv"),
                GpuTrace.ToCsv(trace, $"{label} failure at {DateTime.Now:yyyy-MM-dd HH:mm:ss}: {summary}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Without CUDA (AMD, Intel, or no driver): the Direct3D compute test for the same time.</summary>
    private static StressOutcome Fallback(TimeSpan duration, IProgress<string>? progress, CancellationToken cancel, string label, string why)
    {
        progress?.Report($"{label}: CUDA not available ({why}) - using the Direct3D compute load instead.");
        var test = new GpuTest();
        var p = new Progress<TestProgress>(t => progress?.Report($"{label}: {t.Message}"));
        var r = test.RunAsync(duration, ISensorFeed.None, new SafetyLimits(), p, cancel).GetAwaiter().GetResult();
        var failed = r.Status == TestStatus.Fail;
        var section = new CheckSection("gpu_stress", label,
            [new CheckItem("Result", (failed ? "FAILED: " : r.Status == TestStatus.Pass ? "passed: " : "") + r.Summary, failed ? CheckState.Problem : r.Status == TestStatus.Pass ? CheckState.Ok : CheckState.Info)],
            [$"CUDA is not available ({why}), so the shader cores were loaded through Direct3D instead of the tensor cores.", .. r.Details]);
        return new StressOutcome(section, [], r.Status != TestStatus.Skipped, failed, false, r.Duration, failed ? r.Duration : null, null, null, null);
    }

    private static EventLogWatcher? WatchResets(Action onReset)
    {
        try
        {
            var w = new EventLogWatcher(new EventLogQuery("System", PathType.LogName, "*[System[Provider[@Name='Display'] and EventID=4101]]"));
            w.EventRecordWritten += (_, e) =>
            {
                e.EventRecord?.Dispose();
                onReset();
            };
            w.Enabled = true;
            return w;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string Fmt(TimeSpan t) => t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s" : $"{t.TotalSeconds:0} s";
}
