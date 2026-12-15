using Mgc.Diag.Pc;

namespace Mgc.Diag.Testing;

public enum TestStatus
{
    Pass,
    Warning,
    Fail,
    Skipped,
}

/// <summary>Result of one component test, in plain words.</summary>
public sealed record TestResult(
    string Component,
    TestStatus Status,
    string Summary,
    IReadOnlyList<string> Details,
    TimeSpan Duration,
    IReadOnlyList<SensorPeak> Peaks);

/// <summary>The highest value a sensor reached during a test.</summary>
public sealed record SensorPeak(string Hardware, string Name, string Kind, float Max, string Unit);

/// <summary>Progress shown while a test runs.</summary>
public sealed record TestProgress(string Component, double Fraction, string Message);

/// <summary>
/// Gives the tests live sensor values, so they can watch temperatures and stop when something gets
/// too hot. Null-object friendly: <see cref="None"/> reads nothing.
/// </summary>
public interface ISensorFeed
{
    IReadOnlyList<SensorReading> Read();

    public static ISensorFeed None { get; } = new NoSensors();

    private sealed class NoSensors : ISensorFeed
    {
        public IReadOnlyList<SensorReading> Read() => [];
    }
}

/// <summary>Limits at which a test stops itself early to protect the hardware.</summary>
public sealed record SafetyLimits(float CpuMaxC = 98, float GpuMaxC = 90, float GpuHotspotMaxC = 105)
{
    /// <summary>A reason to stop, or null.</summary>
    public string? Check(IReadOnlyList<SensorReading> readings)
    {
        foreach (var r in readings.Where(r => r.Kind == "Temperature" && r.Value is > 0 && !r.IsLimit))
        {
            var hot = r.HardwareKind switch
            {
                "Cpu" when r.Value >= CpuMaxC => true,
                "Gpu" when (r.Name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase) || r.Name.Contains("Junction", StringComparison.OrdinalIgnoreCase)) => r.Value >= GpuHotspotMaxC,
                "Gpu" when !r.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase) && r.Value >= GpuMaxC => true,
                _ => false,
            };
            if (hot)
            {
                return $"{r.Hardware} {r.Name} reached {r.Value:0} °C";
            }
        }
        return null;
    }
}

/// <summary>Watches sensors in the background during a test: peak values, and a stop signal when too hot.</summary>
public sealed class SensorWatch : IDisposable
{
    private readonly ISensorFeed _feed;
    private readonly SafetyLimits _limits;
    private readonly string _hardwareKind;
    private readonly Dictionary<(string, string, string), SensorPeak> _peaks = [];
    private readonly List<(DateTime Time, float? Clock, float? Temp)> _cpuSamples = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public SensorWatch(ISensorFeed feed, SafetyLimits limits, string hardwareKind, CancellationToken outer, TimeSpan? every = null)
    {
        _feed = feed;
        _limits = limits;
        _hardwareKind = hardwareKind;
        TooHot = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var interval = every ?? TimeSpan.FromSeconds(1);
        _loop = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                Sample();
                try
                {
                    await Task.Delay(interval, _stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });
    }

    /// <summary>Cancelled when the user cancels or a safety limit is reached.</summary>
    public CancellationTokenSource TooHot { get; }

    public string? StopReason { get; private set; }

    private void Sample()
    {
        IReadOnlyList<SensorReading> readings;
        try
        {
            readings = _feed.Read();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return;
        }
        lock (_peaks)
        {
            foreach (var r in readings.Where(r => r.HardwareKind == _hardwareKind && r.Value is > 0 && !r.IsLimit && r.Kind is "Temperature" or "Power" or "Clock" or "Load"))
            {
                var key = (r.Hardware, r.Name, r.Kind);
                if (!_peaks.TryGetValue(key, out var p) || r.Value > p.Max)
                {
                    _peaks[key] = new SensorPeak(r.Hardware, r.Name, r.Kind, r.Value!.Value, r.Unit);
                }
            }
            if (_hardwareKind == "Cpu")
            {
                var clock = readings.Where(r => r.HardwareKind == "Cpu" && r.Kind == "Clock" && r.Name.StartsWith("Core", StringComparison.Ordinal) && r.Value > 0).Select(r => r.Value).DefaultIfEmpty().Average();
                var temp = readings.Where(r => r.HardwareKind == "Cpu" && r.Kind == "Temperature" && r.Value > 0).Select(r => r.Value).DefaultIfEmpty().Max();
                _cpuSamples.Add((DateTime.UtcNow, clock, temp));
            }
        }
        if (StopReason is null && _limits.Check(readings) is { } why)
        {
            StopReason = why;
            TooHot.Cancel();
        }
    }

    public IReadOnlyList<SensorPeak> Peaks()
    {
        lock (_peaks)
        {
            // The interesting ones: temperatures and power first, then the top clock and load.
            return _peaks.Values
                .GroupBy(p => p.Kind)
                .SelectMany(g => g.Key is "Temperature" or "Power" ? g.OrderByDescending(p => p.Max).Take(4) : g.OrderByDescending(p => p.Max).Take(1))
                .OrderBy(p => p.Kind switch { "Temperature" => 0, "Power" => 1, "Clock" => 2, _ => 3 })
                .ToList();
        }
    }

    /// <summary>
    /// True when the average core clock in the last third of the test is well below the first third
    /// while the CPU is hot: the CPU slowed itself down because of heat or power limits.
    /// </summary>
    public bool CpuThrottled(out float drop)
    {
        drop = 0;
        lock (_peaks)
        {
            var s = _cpuSamples.Where(x => x.Clock > 0).ToList();
            if (s.Count < 9)
            {
                return false;
            }
            var third = s.Count / 3;
            var early = s.Take(third).Average(x => x.Clock!.Value);
            var late = s.Skip(2 * third).Average(x => x.Clock!.Value);
            var hot = s.Skip(2 * third).Max(x => x.Temp ?? 0) >= 90;
            drop = early > 0 ? 1 - late / early : 0;
            return drop > 0.25 && hot;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
            // the loop only ends by cancellation
        }
        _stop.Dispose();
        TooHot.Dispose();
    }
}
