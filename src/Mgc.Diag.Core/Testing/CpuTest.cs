using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;

namespace Mgc.Diag.Testing;

/// <summary>
/// Loads every CPU thread with integer, floating point, vector (AVX) and hashing work, and checks
/// every result against one computed before the load. A wrong result means the CPU made a
/// calculation error: an unstable overclock or undervolt, overheating or a failing CPU.
/// </summary>
public sealed class CpuTest
{
    private const int Seeds = 16;

    public int Threads { get; init; } = Environment.ProcessorCount;

    public async Task<TestResult> RunAsync(TimeSpan duration, ISensorFeed sensors, SafetyLimits limits,
        IProgress<TestProgress>? progress = null, CancellationToken cancel = default)
    {
        var clock = Stopwatch.StartNew();
        var reference = Enumerable.Range(0, Seeds).Select(s => Work((ulong)s)).ToArray();

        using var watch = new SensorWatch(sensors, limits, "Cpu", cancel);
        var stop = watch.TooHot.Token;
        long units = 0, errors = 0;
        var firstError = "";

        var workers = Enumerable.Range(0, Threads).Select(t => Task.Factory.StartNew(() =>
        {
            var i = t;
            while (clock.Elapsed < duration && !stop.IsCancellationRequested)
            {
                var seed = i++ % Seeds;
                if (Work((ulong)seed) != reference[seed])
                {
                    if (Interlocked.Increment(ref errors) == 1)
                    {
                        firstError = $"thread {t}, block {seed}";
                    }
                }
                Interlocked.Increment(ref units);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        while (!Task.WhenAll(workers).IsCompleted)
        {
            progress?.Report(new TestProgress("CPU", Math.Min(1, clock.Elapsed / duration), $"{Threads} threads at full load, {Interlocked.Read(ref units)} blocks checked, {Interlocked.Read(ref errors)} errors"));
            await Task.WhenAny(Task.WhenAll(workers), Task.Delay(500, CancellationToken.None)).ConfigureAwait(false);
        }

        var details = new List<string>
        {
            $"{Threads} threads for {clock.Elapsed.TotalSeconds:0} s, {units} blocks of work checked.",
        };
        var peaks = watch.Peaks();
        TestStatus status;
        string summary;
        if (errors > 0)
        {
            status = TestStatus.Fail;
            summary = $"CPU made {errors} calculation error(s). It is not stable: remove any CPU overclock or undervolt, set the BIOS to defaults, and check CPU temperature.";
            details.Add($"First error: {firstError}.");
        }
        else if (watch.StopReason is { } hot)
        {
            status = TestStatus.Fail;
            summary = $"Stopped early because the CPU got too hot ({hot}). Check the cooler, thermal paste, fans and dust.";
        }
        else if (cancel.IsCancellationRequested)
        {
            status = TestStatus.Skipped;
            summary = "Stopped by you before the end. No errors until then.";
        }
        else if (watch.CpuThrottled(out var drop))
        {
            status = TestStatus.Warning;
            summary = $"No calculation errors, but the CPU slowed down by {drop:P0} as it got hot. Cooling is not keeping up.";
        }
        else
        {
            status = TestStatus.Pass;
            summary = "No calculation errors at full load.";
        }
        if (!peaks.Any(p => p.Kind == "Temperature"))
        {
            details.Add("CPU temperature was not available (run as administrator to see it).");
        }
        return new TestResult("CPU", status, summary, details, clock.Elapsed, peaks);
    }

    /// <summary>One block of mixed work, about 20-50 ms on a modern core. Same seed, same answer.</summary>
    internal static ulong Work(ulong seed)
    {
        // Integer: xorshift and multiplies.
        var x = seed * 0x9E3779B97F4A7C15UL + 1;
        ulong acc = 0;
        for (var i = 0; i < 400_000; i++)
        {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            acc += x * (ulong)(i | 1);
        }

        // Floating point.
        var f = 0.5 + seed;
        for (var i = 1; i < 150_000; i++)
        {
            f = Math.Sqrt(f * f + i) + Math.Sin(f) * 0.001;
            f = Math.FusedMultiplyAdd(f, 1.0000001, -0.5) % 1_000_000;
        }
        acc ^= BitConverter.DoubleToUInt64Bits(f);

        // Vector (SSE/AVX) floating point.
        var v = new Vector<float>(1.0f + seed);
        var w = new Vector<float>(0.999f);
        var u = new Vector<float>(0.001f);
        for (var i = 0; i < 300_000; i++)
        {
            v = v * w + u;
        }
        for (var i = 0; i < Vector<float>.Count; i++)
        {
            acc += BitConverter.SingleToUInt32Bits(v[i]);
        }

        // Hashing (uses SHA extensions where the CPU has them).
        Span<byte> data = stackalloc byte[4096];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(acc >> (i % 8 * 8));
        }
        Span<byte> hash = stackalloc byte[32];
        for (var i = 0; i < 64; i++)
        {
            SHA256.HashData(data, hash);
            hash.CopyTo(data[(i % 100 * 32)..]);
        }
        return acc ^ BitConverter.ToUInt64(hash);
    }
}
