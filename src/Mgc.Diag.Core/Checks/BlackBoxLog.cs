using System.Globalization;
using System.Text;

namespace Mgc.Diag.Checks;

/// <summary>One second of the black box: the key numbers that explain most crashes.</summary>
public sealed record BlackBoxSample(
    DateTimeOffset Time,
    float? CpuLoad,
    float? CpuTemp,
    float? CpuPower,
    float? GpuLoad,
    float? GpuTemp,
    float? GpuHotspot,
    float? GpuPower,
    float? GpuClock,
    float? GpuMemUsedMb,
    float? RamUsedPercent,
    string? GpuLimits,
    float? GpuPowerLimit = null)
{
    /// <summary>
    /// Fills what the sensor reader left empty from the fast NVIDIA recorder (when it is fresh), and always
    /// takes the power limit from it, so the file shows whether the power cap was on.
    /// </summary>
    public BlackBoxSample WithGpu(GpuSample? g)
    {
        if (g is null || (Time - g.Time).Duration() > TimeSpan.FromSeconds(5))
        {
            return this;
        }
        return this with
        {
            GpuLoad = GpuLoad ?? g.Load,
            GpuTemp = GpuTemp ?? g.TempC,
            GpuHotspot = GpuHotspot ?? g.HotspotC,
            GpuPower = GpuPower ?? g.PowerW,
            GpuClock = GpuClock ?? g.ClockMhz,
            GpuMemUsedMb = GpuMemUsedMb ?? g.MemUsedMb,
            GpuPowerLimit = g.PowerLimitW ?? GpuPowerLimit,
        };
    }
}

/// <summary>
/// The black box: keeps the last few minutes of readings in memory and can write them out as CSV,
/// so after a black screen or a crash you can see what the PC was doing just before it.
/// </summary>
public sealed class BlackBoxLog
{
    private readonly BlackBoxSample[] _ring;
    private int _next;
    private int _count;
    private readonly Lock _lock = new();

    public BlackBoxLog(int capacity = 600)
    {
        _ring = new BlackBoxSample[capacity];
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _count;
            }
        }
    }

    public void Add(BlackBoxSample s)
    {
        lock (_lock)
        {
            _ring[_next] = s;
            _next = (_next + 1) % _ring.Length;
            _count = Math.Min(_count + 1, _ring.Length);
        }
    }

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<BlackBoxSample> Snapshot()
    {
        lock (_lock)
        {
            var list = new List<BlackBoxSample>(_count);
            var start = (_next - _count + _ring.Length) % _ring.Length;
            for (var i = 0; i < _count; i++)
            {
                list.Add(_ring[(start + i) % _ring.Length]);
            }
            return list;
        }
    }

    public const string Header = "time,cpu_load_%,cpu_temp_c,cpu_power_w,gpu_load_%,gpu_temp_c,gpu_hotspot_c,gpu_power_w,gpu_clock_mhz,gpu_mem_used_mb,ram_used_%,gpu_power_limit_w,gpu_limits";

    public static string ToCsv(IEnumerable<BlackBoxSample> samples, string? title = null)
    {
        var sb = new StringBuilder();
        if (title is not null)
        {
            sb.Append("# ").AppendLine(title);
        }
        sb.AppendLine(Header);
        foreach (var s in samples)
        {
            static string F(float? v) => v is { } x ? x.ToString("0.#", CultureInfo.InvariantCulture) : "";
            sb.Append(s.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(',')
              .Append(F(s.CpuLoad)).Append(',').Append(F(s.CpuTemp)).Append(',').Append(F(s.CpuPower)).Append(',')
              .Append(F(s.GpuLoad)).Append(',').Append(F(s.GpuTemp)).Append(',').Append(F(s.GpuHotspot)).Append(',')
              .Append(F(s.GpuPower)).Append(',').Append(F(s.GpuClock)).Append(',').Append(F(s.GpuMemUsedMb)).Append(',')
              .Append(F(s.RamUsedPercent)).Append(',').Append(F(s.GpuPowerLimit)).Append(',').Append((s.GpuLimits ?? "").Replace(',', ';'))
              .AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>
    /// The window's line about the black box. live.csv is written every 10 seconds, so a file older
    /// than 60 seconds means the recording has stopped even if the process is still there.
    /// </summary>
    public static (bool Healthy, string Text) Status(bool running, DateTime? lastWrite, DateTime now)
    {
        var age = lastWrite is { } t ? now - t : (TimeSpan?)null;
        if (running && age is { } a && a <= TimeSpan.FromSeconds(60))
        {
            return (true, $"Recording in the background. Last readings saved {Math.Max(0, (int)a.TotalSeconds)} s ago.");
        }
        if (running)
        {
            return (false, lastWrite is { } lw
                ? $"NOT recording: the black box is running but has saved nothing since {lw:HH:mm:ss}."
                : "Starting...");
        }
        return (false, lastWrite is { } last
            ? $"Not recording. Last recording ended {last:dd MMM HH:mm}."
            : "Not recording.");
    }

    /// <summary>The time of the last sample in a black box CSV, or null.</summary>
    public static DateTimeOffset? LastTime(string csv)
    {
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var first = lines[i].Split(',')[0];
            if (DateTime.TryParseExact(first, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t))
            {
                return new DateTimeOffset(t);
            }
        }
        return null;
    }

    /// <summary>A short plain-words summary of the last minute before an event.</summary>
    public static string Summarize(IReadOnlyList<BlackBoxSample> samples)
    {
        if (samples.Count == 0)
        {
            return "No readings recorded.";
        }
        var last = samples[^1].Time;
        var minute = samples.Where(s => s.Time >= last.AddSeconds(-60)).ToList();
        static string M(IEnumerable<float?> v, string unit) => v.Where(x => x is not null).Select(x => x!.Value).DefaultIfEmpty(float.NaN).Max() is var m && !float.IsNaN(m)
            ? m.ToString("0", CultureInfo.InvariantCulture) + unit : "n/a";
        return $"Last minute before {last:HH:mm:ss}: GPU load up to {M(minute.Select(s => s.GpuLoad), "%")}, GPU temp up to {M(minute.Select(s => s.GpuTemp), " °C")}" +
               $" (hotspot {M(minute.Select(s => s.GpuHotspot), " °C")}), GPU power up to {M(minute.Select(s => s.GpuPower), " W")}, CPU temp up to {M(minute.Select(s => s.CpuTemp), " °C")}, RAM up to {M(minute.Select(s => s.RamUsedPercent), "%")}.";
    }
}
