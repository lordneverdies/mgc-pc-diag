using System.Diagnostics;

namespace Mgc.Diag.Testing;

/// <summary>
/// Fills as much free memory as it safely can with changing patterns and checks it reads back the
/// same. Windows itself and running programs keep some memory that cannot be tested from inside
/// Windows; for a complete test use Windows Memory Diagnostic (mdsched.exe) or MemTest86 from USB.
/// </summary>
public sealed class RamTest
{
    private const int ChunkLongs = 8 * 1024 * 1024; // 64 MB per chunk

    /// <summary>How much to test; the caller works this out from free memory.</summary>
    public long Bytes { get; init; } = 1L << 30;

    public async Task<TestResult> RunAsync(TimeSpan duration, IProgress<TestProgress>? progress = null, CancellationToken cancel = default)
    {
        var clock = Stopwatch.StartNew();
        var chunks = new List<ulong[]>();
        var wanted = (int)Math.Max(1, Bytes / (ChunkLongs * 8L));
        try
        {
            for (var i = 0; i < wanted && !cancel.IsCancellationRequested; i++)
            {
                chunks.Add(GC.AllocateUninitializedArray<ulong>(ChunkLongs));
                if (i % 8 == 0)
                {
                    progress?.Report(new TestProgress("RAM", 0, $"Reserving memory: {(i + 1) * 64} MB"));
                }
            }
        }
        catch (OutOfMemoryException)
        {
            // test what we got
        }

        long errors = 0, passes = 0;
        var firstError = "";
        var testedMb = chunks.Count * 64L;
        await Task.Run(() =>
        {
            for (var pass = 0; clock.Elapsed < duration && !cancel.IsCancellationRequested; pass++)
            {
                var invert = pass % 2 == 1 ? ulong.MaxValue : 0UL;
                Parallel.For(0, chunks.Count, new ParallelOptions { CancellationToken = CancellationToken.None }, c => Fill(chunks[c], Seed(c, pass), invert));
                Parallel.For(0, chunks.Count, c =>
                {
                    var bad = Check(chunks[c], Seed(c, pass), invert);
                    if (bad >= 0 && Interlocked.Increment(ref errors) == 1)
                    {
                        firstError = $"pass {pass + 1}, at {(c * 64L * 1024 * 1024 + bad * 8) / 1048576.0:0.0} MB into the tested area";
                    }
                });
                passes++;
                progress?.Report(new TestProgress("RAM", Math.Min(1, clock.Elapsed / duration), $"{testedMb} MB, pass {passes} done, {Interlocked.Read(ref errors)} errors"));
            }
        }, CancellationToken.None).ConfigureAwait(false);

        chunks.Clear();
        GC.Collect();

        var details = new List<string>
        {
            $"Tested {testedMb / 1024.0:0.0} GB in {passes} passes ({clock.Elapsed.TotalSeconds:0} s).",
            "Memory used by Windows and open programs cannot be tested from inside Windows. For a full test run mdsched.exe (Windows Memory Diagnostic) or MemTest86.",
        };
        if (errors > 0)
        {
            details.Add($"First error: {firstError}.");
            return new TestResult("RAM", TestStatus.Fail,
                $"RAM errors found ({errors}). Turn off XMP/EXPO in the BIOS and test again; if errors remain, test the RAM sticks one at a time.",
                details, clock.Elapsed, []);
        }
        if (passes == 0)
        {
            return new TestResult("RAM", TestStatus.Skipped, "Stopped before one full pass.", details, clock.Elapsed, []);
        }
        return new TestResult("RAM", TestStatus.Pass, "No errors in the memory that could be tested.", details, clock.Elapsed, []);
    }

    private static ulong Seed(int chunk, int pass) => ((ulong)chunk << 32) ^ (ulong)(pass * 2654435761L) ^ 0x5DEECE66DUL;

    private static void Fill(ulong[] a, ulong seed, ulong invert)
    {
        var x = seed | 1;
        for (var i = 0; i < a.Length; i++)
        {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            a[i] = x ^ invert;
        }
    }

    /// <summary>Index of the first wrong value, or -1.</summary>
    private static long Check(ulong[] a, ulong seed, ulong invert)
    {
        var x = seed | 1;
        for (var i = 0; i < a.Length; i++)
        {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            if (a[i] != (x ^ invert))
            {
                return i;
            }
        }
        return -1;
    }
}
