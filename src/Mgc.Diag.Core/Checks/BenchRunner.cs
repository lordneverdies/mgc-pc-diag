using System.Diagnostics;
using Mgc.Diag.Testing;

namespace Mgc.Diag.Checks;

/// <summary>The parts of the benchmark that need no graphics card: CPU, RAM and disk.</summary>
public static class BenchRunner
{
    /// <summary>CPU score: blocks of the CPU test's mixed work per second, times 100.</summary>
    public static double Cpu(int threads, TimeSpan duration, CancellationToken cancel = default)
    {
        long blocks = 0;
        var clock = Stopwatch.StartNew();
        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
        {
            ulong seed = (ulong)t;
            while (clock.Elapsed < duration && !cancel.IsCancellationRequested)
            {
                CpuTest.Work(seed++);
                Interlocked.Increment(ref blocks);
            }
        });
        return blocks / clock.Elapsed.TotalSeconds * 100;
    }

    /// <summary>RAM copy speed in GB/s, copying a block much bigger than the CPU caches.</summary>
    public static double Ram(long bytes = 256L << 20, int rounds = 8, CancellationToken cancel = default)
    {
        var a = GC.AllocateUninitializedArray<byte>((int)bytes);
        var b = GC.AllocateUninitializedArray<byte>((int)bytes);
        a.AsSpan().Fill(0x5A);
        b.AsSpan().Clear();
        a.AsSpan().CopyTo(b); // warm up and page in
        var threads = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));
        var chunk = bytes / threads;
        var clock = Stopwatch.StartNew();
        var done = 0;
        for (var r = 0; r < rounds && !cancel.IsCancellationRequested; r++)
        {
            Parallel.For(0, threads, t => a.AsSpan((int)(t * chunk), (int)chunk).CopyTo(b.AsSpan((int)(t * chunk), (int)chunk)));
            done++;
        }
        return done * (double)bytes / clock.Elapsed.TotalSeconds / 1e9;
    }

    /// <summary>Sequential disk speed in MB/s on the disk that holds <paramref name="folder"/>.</summary>
    public static (double Write, double Read) Disk(string folder, long bytes = 512L << 20, CancellationToken cancel = default)
    {
        var test = new DiskTest { Folder = folder, Bytes = bytes };
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
        var size = Math.Min(bytes, free / 10) / (4 << 20) * (4 << 20);
        if (size < 64L << 20)
        {
            return (0, 0);
        }
        var (w, r, _) = test.SpeedTest(size, null, cancel);
        return (w, r);
    }
}
