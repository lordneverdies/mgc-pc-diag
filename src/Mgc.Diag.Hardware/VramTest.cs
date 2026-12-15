using System.Diagnostics;
using System.Runtime.Versioning;
using Mgc.Diag.Checks;

namespace Mgc.Diag.Hardware;

/// <summary>
/// Video memory test: fills almost all free video memory with a known pattern, reads it back and
/// counts every word that changed, with several patterns and passes. Like a RAM test, but for the
/// graphics card's own memory (VRAM). Needs an NVIDIA card (CUDA).
/// </summary>
[SupportedOSPlatform("windows")]
public static class VramTest
{
    private const long Chunk = 512L * 1024 * 1024;
    private const long KeepFree = 600L * 1024 * 1024;

    public static Task<(CheckSection Section, List<CauseHint> Hints)> RunAsync(int passes = 3, IProgress<string>? progress = null, CancellationToken cancel = default)
        => Task.Run(() => Run(Math.Clamp(passes, 1, 20), progress, cancel), CancellationToken.None);

    private static (CheckSection, List<CauseHint>) Run(int passes, IProgress<string>? progress, CancellationToken cancel)
    {
        using var recorder = GpuRecorder.Start();
        using var cuda = Cuda.Open(recorder?.CardName, out var problem);
        if (cuda is null)
        {
            return (new CheckSection("vram", "Video memory (VRAM) test",
                [new CheckItem("Result", "not run: needs an NVIDIA card (CUDA)", CheckState.Info)], [problem]), []);
        }

        CrashLog.Step("VRAM test: start");
        var fill = cuda.Function("vram_fill");
        var check = cuda.Function("vram_check");
        var chunks = new List<ulong>();
        var result = cuda.Alloc(16);
        var clock = Stopwatch.StartNew();
        long errors = 0;
        var bad = new List<string>();
        string? failure = null;
        var (_, total) = cuda.MemInfo();
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                var (free, _) = cuda.MemInfo();
                if (free - Chunk < KeepFree)
                {
                    break;
                }
                var p = cuda.Alloc(Chunk);
                if (p == 0)
                {
                    break;
                }
                chunks.Add(p);
            }
            if (chunks.Count == 0 || result == 0)
            {
                return (new CheckSection("vram", "Video memory (VRAM) test",
                    [new CheckItem("Result", "not run: not enough free video memory (close games and AI programs first)", CheckState.Info)], []), []);
            }

            const ulong words = (ulong)(Chunk / 4);
            var blocks = cuda.Multiprocessors * 8;
            uint[] seeds = [0x13579BDF, 0xECA86420, 0x00000000, 0xFFFFFFFF, 0x5A5A5A5A, 0xA5A5A5A5];
            var tested = chunks.Count * Chunk;
            for (var pass = 0; pass < passes && failure is null && !cancel.IsCancellationRequested; pass++)
            {
                var seed = seeds[pass % seeds.Length] ^ (uint)(pass / seeds.Length * 0x01010101);
                progress?.Report($"VRAM test: pass {pass + 1} of {passes}, writing {tested / 1073741824.0:0.0} GB...");
                foreach (var c in chunks)
                {
                    var r = cuda.Launch(fill, blocks, 256, c, words, seed);
                    if (r != 0 || (r = cuda.Synchronize()) != 0)
                    {
                        failure = Cuda.Describe(r);
                        break;
                    }
                }
                if (failure is not null)
                {
                    break;
                }
                // Let the memory sit a moment: weak cells lose their value over time.
                Thread.Sleep(500);
                progress?.Report($"VRAM test: pass {pass + 1} of {passes}, checking...");
                for (var i = 0; i < chunks.Count && failure is null; i++)
                {
                    var reset = new ulong[] { 0, ulong.MaxValue };
                    cuda.CopyToDevice(result, reset);
                    var r = cuda.Launch(check, blocks, 256, chunks[i], words, seed, result);
                    if (r != 0 || (r = cuda.Synchronize()) != 0)
                    {
                        failure = Cuda.Describe(r);
                        break;
                    }
                    var got = new ulong[2];
                    cuda.CopyToHost(got, result);
                    var count = (long)(got[0] & 0xFFFFFFFF);
                    if (count > 0)
                    {
                        errors += count;
                        var at = (i * Chunk + (long)got[1] * 4) / 1073741824.0;
                        if (bad.Count < 8)
                        {
                            bad.Add($"pass {pass + 1}: {count:N0} wrong words in the block at {at:0.00} GB");
                        }
                    }
                }
            }

            var items = new List<CheckItem>();
            var hints = new List<CauseHint>();
            var tGb = tested / 1073741824.0;
            items.Add(new CheckItem("Memory tested", $"{tGb:0.0} GB of {total / 1073741824.0:0.0} GB ({passes} passes, {VramFmt(clock.Elapsed)})"));
            if (failure is not null)
            {
                items.Add(new CheckItem("Result", $"the card failed during the test: {failure}", CheckState.Problem,
                    "The driver or card crashed while only memory was used. Run it again; if it repeats at stock settings, the card is faulty."));
                hints.Add(new CauseHint(GpuCause.Vram, 3, $"The card crashed during the video memory test ({failure})."));
            }
            else if (errors > 0)
            {
                items.Add(new CheckItem("Result", $"{errors:N0} memory errors found", CheckState.Problem,
                    "The video memory returns wrong values. Remove any memory overclock (MSI Afterburner, NVIDIA app) and test again. At stock settings this is a hardware fault: the card should go back under warranty."));
                hints.Add(new CauseHint(GpuCause.Vram, 6, $"The video memory test found {errors:N0} errors."));
            }
            else if (cancel.IsCancellationRequested)
            {
                items.Add(new CheckItem("Result", "stopped by you, no errors until then", CheckState.Info));
            }
            else
            {
                items.Add(new CheckItem("Result", "no errors", CheckState.Ok));
                hints.Add(new CauseHint(GpuCause.Vram, -2, $"The video memory test found no errors in {tGb:0.0} GB."));
            }
            var mem = recorder?.Trace.Snapshot().Select(s => s.MemJunctionC).Where(v => v is not null).DefaultIfEmpty().Max();
            if (mem is > 0)
            {
                items.Add(new CheckItem("Memory temperature", $"{mem:0} °C", mem >= 100 ? CheckState.Warning : CheckState.Ok));
            }
            var notes = new List<string> { $"Card: {cuda.Name}. About 600 MB stays free for Windows, so that part is not tested." };
            notes.AddRange(bad);
            return (new CheckSection("vram", "Video memory (VRAM) test", items, notes), hints);
        }
        finally
        {
            foreach (var c in chunks)
            {
                cuda.Free(c);
            }
            cuda.Free(result);
        }
    }

    private static string VramFmt(TimeSpan t) => GpuStress.Fmt(t);
}
