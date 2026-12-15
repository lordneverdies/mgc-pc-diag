using System.Globalization;
using System.Text;

namespace Mgc.Diag.Checks;

/// <summary>One fast reading of the graphics card (10 a second). Slow values (hot spot, memory, 12V) are repeated from the last slow reading.</summary>
public sealed record GpuSample(
    DateTimeOffset Time,
    float? PowerW,
    float? PowerLimitW,
    float? ClockMhz,
    float? MemClockMhz,
    float? Load,
    float? TempC,
    float? HotspotC,
    float? MemJunctionC,
    float? MemUsedMb,
    ulong Reasons,
    float? PinVoltMin,
    float? PinAmpsMax,
    float? PinAmpsMin,
    float? Rail12V);

/// <summary>The fast GPU recorder's memory: the last 60 seconds, and what they say just before a failure.</summary>
public sealed class GpuTrace
{
    private readonly GpuSample[] _ring;
    private int _next, _count;
    private readonly Lock _lock = new();

    public GpuTrace(int capacity = 600)
    {
        _ring = new GpuSample[capacity];
    }

    public void Add(GpuSample s)
    {
        lock (_lock)
        {
            _ring[_next] = s;
            _next = (_next + 1) % _ring.Length;
            _count = Math.Min(_count + 1, _ring.Length);
        }
    }

    /// <summary>The newest sample, or null.</summary>
    public GpuSample? Last
    {
        get
        {
            lock (_lock)
            {
                return _count == 0 ? null : _ring[(_next - 1 + _ring.Length) % _ring.Length];
            }
        }
    }

    public IReadOnlyList<GpuSample> Snapshot()
    {
        lock (_lock)
        {
            var list = new List<GpuSample>(_count);
            var start = (_next - _count + _ring.Length) % _ring.Length;
            for (var i = 0; i < _count; i++)
            {
                list.Add(_ring[(start + i) % _ring.Length]);
            }
            return list;
        }
    }

    public const string Header = "time,power_w,power_limit_w,clock_mhz,mem_clock_mhz,load_%,temp_c,hotspot_c,mem_junction_c,mem_used_mb,limits,pin_volt_min,pin_amps_max,pin_amps_min,rail_12v";

    public static string ToCsv(IEnumerable<GpuSample> samples, string? title = null)
    {
        var sb = new StringBuilder();
        if (title is not null)
        {
            sb.Append("# ").AppendLine(title);
        }
        sb.AppendLine(Header);
        static string F(float? v) => v is { } x ? x.ToString("0.##", CultureInfo.InvariantCulture) : "";
        foreach (var s in samples)
        {
            sb.Append(s.Time.ToString("HH:mm:ss.f", CultureInfo.InvariantCulture)).Append(',')
              .Append(F(s.PowerW)).Append(',').Append(F(s.PowerLimitW)).Append(',').Append(F(s.ClockMhz)).Append(',')
              .Append(F(s.MemClockMhz)).Append(',').Append(F(s.Load)).Append(',').Append(F(s.TempC)).Append(',')
              .Append(F(s.HotspotC)).Append(',').Append(F(s.MemJunctionC)).Append(',').Append(F(s.MemUsedMb)).Append(',')
              .Append(string.Join("+", NvidiaSmi.ReasonNames(s.Reasons).Where(r => r != "Idle"))).Append(',')
              .Append(F(s.PinVoltMin)).Append(',').Append(F(s.PinAmpsMax)).Append(',').Append(F(s.PinAmpsMin)).Append(',').Append(F(s.Rail12V))
              .AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>
    /// What the last seconds before a failure show, in words, plus evidence for the verdict. Looks at
    /// the window that ends at <paramref name="until"/> (the failure), or the end of the trace.
    /// </summary>
    public static (string Summary, List<CauseHint> Hints) Explain(IReadOnlyList<GpuSample> trace, DateTimeOffset? until = null)
    {
        var hints = new List<CauseHint>();
        var end = until ?? (trace.Count > 0 ? trace[^1].Time : DateTimeOffset.MinValue);
        var window = trace.Where(s => s.Time <= end && s.Time >= end.AddSeconds(-20) && s.PowerW is not null).ToList();
        if (window.Count == 0)
        {
            return ("The GPU recorder has no readings from just before the failure.", hints);
        }
        static float Max(IEnumerable<float?> v) => v.Where(x => x is not null).Select(x => x!.Value).DefaultIfEmpty(float.NaN).Max();
        static float Min(IEnumerable<float?> v) => v.Where(x => x is not null).Select(x => x!.Value).DefaultIfEmpty(float.NaN).Min();
        var power = Max(window.Select(s => s.PowerW));
        var limit = Max(window.Select(s => s.PowerLimitW));
        var temp = Max(window.Select(s => s.TempC));
        var hot = Max(window.Select(s => s.HotspotC));
        var mem = Max(window.Select(s => s.MemJunctionC));
        var clock = Max(window.Select(s => s.ClockMhz));
        var reasons = window.Aggregate(0UL, (m, s) => m | s.Reasons);
        var pinV = Min(window.Select(s => s.PinVoltMin));
        var pinA = Max(window.Select(s => s.PinAmpsMax));
        var rail = Min(window.Select(s => s.Rail12V));

        // Power swings: the biggest jump between two readings 0.1 s apart.
        var jump = window.Zip(window.Skip(1), (a, b) => Math.Abs((b.PowerW ?? 0) - (a.PowerW ?? 0))).DefaultIfEmpty(0).Max();

        var parts = new List<string>();
        string N(float v, string unit) => float.IsNaN(v) ? "n/a" : v.ToString("0", CultureInfo.InvariantCulture) + unit;
        parts.Add($"in the last 20 s: power up to {N(power, " W")}" + (float.IsNaN(limit) ? "" : $" (limit {N(limit, " W")})") + $", biggest jump {N(jump, " W")} in 0.1 s");
        parts.Add($"GPU {N(temp, " °C")}, hot spot {N(hot, " °C")}, memory {N(mem, " °C")}, clock up to {N(clock, " MHz")}");
        var limits = NvidiaSmi.ReasonNames(reasons).Where(r => r != "Idle").ToList();
        parts.Add("limits: " + (limits.Count == 0 ? "none" : string.Join(", ", limits)));
        if (!float.IsNaN(pinV) || !float.IsNaN(pinA))
        {
            parts.Add($"12V-2x6 pins: lowest {N(pinV, " V")}" + (float.IsNaN(pinA) ? "" : $", highest {pinA:0.0} A on one pin"));
        }
        if (!float.IsNaN(rail))
        {
            parts.Add($"power supply 12V rail (motherboard) down to {rail:0.00} V");
        }

        if ((reasons & 0x80) != 0)
        {
            hints.Add(new CauseHint(GpuCause.Power, 5, "Just before the failure the card got a power brake signal (the power supply or cable asked it to slow down)."));
        }
        if ((reasons & 0x40) != 0 || hot >= 105 || mem >= 100 || temp >= 90)
        {
            hints.Add(new CauseHint(GpuCause.Heat, 4, $"Just before the failure the card was hot (GPU {N(temp, " °C")}, hot spot {N(hot, " °C")}, memory {N(mem, " °C")})."));
        }
        else if (!float.IsNaN(temp) && temp < 80 && (float.IsNaN(hot) || hot < 95))
        {
            hints.Add(new CauseHint(GpuCause.Heat, -2, $"Temperatures were normal just before the failure (GPU {N(temp, " °C")})."));
        }
        if (!float.IsNaN(pinV) && pinV < 11.4)
        {
            hints.Add(new CauseHint(GpuCause.Power, 5, $"A 12V-2x6 pin dropped to {pinV:0.00} V (should stay above 11.4 V)."));
        }
        if (!float.IsNaN(pinA) && pinA > 9.2)
        {
            hints.Add(new CauseHint(GpuCause.Power, 4, $"One 12V-2x6 pin carried {pinA:0.0} A (the pins are rated about 9.5 A): the load is not shared evenly."));
        }
        if (!float.IsNaN(rail) && rail < 11.4)
        {
            hints.Add(new CauseHint(GpuCause.Power, 3, $"The power supply's 12V rail dropped to {rail:0.00} V."));
        }
        if (!float.IsNaN(limit) && power >= limit * 0.97 && jump >= limit * 0.25)
        {
            hints.Add(new CauseHint(GpuCause.Power, 2, $"The card was at its power limit with big jumps ({jump:0} W in 0.1 s) just before the failure; such spikes trip weak power supplies."));
        }
        return (string.Join("; ", parts) + ".", hints);
    }
}
