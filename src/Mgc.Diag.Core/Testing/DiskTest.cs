using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mgc.Diag.Testing;

/// <summary>Health of one disk as Windows reports it (Mgc.Diag.Hardware fills it).</summary>
public sealed record DiskHealth(
    string Name,
    string Kind,
    string Bus,
    string Health,
    string Status,
    int? TemperatureC,
    int? WearPercent,
    long? PowerOnHours,
    long? ReadErrors);

/// <summary>
/// Writes a test file, reads it back without the Windows cache, checks every byte, and measures
/// speed. Then deletes the file. Also turns the disks' health status into a result.
/// </summary>
public sealed class DiskTest
{
    private const int Block = 4 * 1024 * 1024;
    private const FileOptions NoBuffering = (FileOptions)0x20000000; // FILE_FLAG_NO_BUFFERING

    /// <summary>Folder on the disk to test.</summary>
    public string Folder { get; init; } = Path.GetTempPath();

    public long Bytes { get; init; } = 1L << 30;

    public async Task<TestResult> RunAsync(IReadOnlyList<DiskHealth> health, IProgress<TestProgress>? progress = null, CancellationToken cancel = default)
    {
        var clock = Stopwatch.StartNew();
        var details = new List<string>();
        var status = TestStatus.Pass;
        var problems = new List<string>();

        foreach (var d in health)
        {
            var extra = string.Join(", ", new[]
            {
                d.TemperatureC is { } t ? $"{t} °C" : null,
                d.WearPercent is { } w ? $"{w}% worn" : null,
                d.PowerOnHours is { } h ? $"{h} hours on" : null,
                d.ReadErrors is > 0 ? $"{d.ReadErrors} uncorrected read errors" : null,
            }.OfType<string>());
            details.Add($"{d.Name} ({d.Bus} {d.Kind}): health {d.Health}{(extra.Length > 0 ? ", " + extra : "")}");
            if (!d.Health.Equals("Healthy", StringComparison.OrdinalIgnoreCase) && d.Health != "Unknown")
            {
                problems.Add($"{d.Name} reports health \"{d.Health}\". Back up your data and plan to replace it.");
                status = TestStatus.Fail;
            }
            if (d.ReadErrors > 0 || d.WearPercent >= 90)
            {
                problems.Add($"{d.Name} has {(d.ReadErrors > 0 ? "read errors" : "almost no life left")}. Back up your data.");
                status = TestStatus.Fail;
            }
            if (d.TemperatureC >= 70 && status == TestStatus.Pass)
            {
                problems.Add($"{d.Name} is at {d.TemperatureC} °C, which is hot. Check airflow around it (an M.2 heatsink helps).");
                status = TestStatus.Warning;
            }
        }

        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Folder))!).AvailableFreeSpace;
        var size = Math.Min(Bytes, free / 10) / Block * Block;
        if (size < 64L * 1024 * 1024)
        {
            details.Add("Not enough free space for a speed test (needs 10 times the test size free).");
        }
        else
        {
            var (write, read, bad) = await Task.Run(() => SpeedTest(size, progress, cancel), CancellationToken.None).ConfigureAwait(false);
            details.Add($"Speed on {Path.GetPathRoot(Path.GetFullPath(Folder))} with a {size / 1048576} MB file: write {write:0} MB/s, read {read:0} MB/s.");
            if (bad > 0)
            {
                problems.Add($"{bad} block(s) read back different from what was written. The disk, its cable or the RAM is corrupting data.");
                status = TestStatus.Fail;
            }
            else if (write > 0 && (write < 30 || read < 50))
            {
                problems.Add("The disk is very slow. A full SSD, a failing hard disk, or a bad cable can cause this.");
                if (status == TestStatus.Pass)
                {
                    status = TestStatus.Warning;
                }
            }
        }

        var summary = problems.Count > 0 ? string.Join(" ", problems) : "Disks report healthy and the test file read back correctly.";
        return new TestResult("Disk", cancel.IsCancellationRequested && status == TestStatus.Pass ? TestStatus.Skipped : status, summary, details, clock.Elapsed, []);
    }

    private (double WriteMbs, double ReadMbs, int BadBlocks) SpeedTest(long size, IProgress<TestProgress>? progress, CancellationToken cancel)
    {
        var path = Path.Combine(Folder, $"mgc-diag-disktest-{Environment.ProcessId}.tmp");
        var blocks = (int)(size / Block);
        unsafe
        {
            var mem = (byte*)NativeMemory.AlignedAlloc(Block, 4096);
            try
            {
                var buffer = new Span<byte>(mem, Block);
                var sw = Stopwatch.StartNew();
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
                {
                    for (var b = 0; b < blocks && !cancel.IsCancellationRequested; b++)
                    {
                        FillBlock(buffer, b);
                        fs.Write(buffer);
                        progress?.Report(new TestProgress("Disk", 0.5 * b / blocks, $"Writing {b * 4} of {size / 1048576} MB"));
                    }
                    fs.Flush(flushToDisk: true);
                }
                var write = size / 1048576.0 / sw.Elapsed.TotalSeconds;

                var bad = 0;
                var expected = new byte[Block];
                sw.Restart();
                var options = OperatingSystem.IsWindows() ? NoBuffering : FileOptions.None;
                using (SafeFileHandle h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None, options))
                {
                    for (var b = 0; b < blocks && !cancel.IsCancellationRequested; b++)
                    {
                        var n = RandomAccess.Read(h, buffer, (long)b * Block);
                        FillBlock(expected, b);
                        if (n != Block || !buffer.SequenceEqual(expected))
                        {
                            bad++;
                        }
                        progress?.Report(new TestProgress("Disk", 0.5 + 0.5 * b / blocks, $"Reading and checking {b * 4} of {size / 1048576} MB"));
                    }
                }
                var read = size / 1048576.0 / sw.Elapsed.TotalSeconds;
                return (write, read, bad);
            }
            finally
            {
                NativeMemory.AlignedFree(mem);
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                    // left in the temp folder; Windows cleans it
                }
            }
        }
    }

    private static void FillBlock(Span<byte> buffer, int block)
    {
        var longs = MemoryMarshal.Cast<byte, ulong>(buffer);
        var x = (ulong)block * 0x9E3779B97F4A7C15UL + 12345;
        for (var i = 0; i < longs.Length; i++)
        {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            longs[i] = x;
        }
    }
}
