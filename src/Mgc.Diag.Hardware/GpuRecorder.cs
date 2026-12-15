using System.Diagnostics;
using System.Runtime.Versioning;
using Mgc.Diag.Checks;
using Mgc.Diag.Pc;

namespace Mgc.Diag.Hardware;

/// <summary>
/// The fast GPU recorder: reads the NVIDIA card ten times a second through NVML and keeps the last
/// 60 seconds. Hot spot, memory temperature and the 12V-2x6 pins come from the slower sensor
/// reader (<see cref="UpdateSlow"/>), about once a second.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class GpuRecorder : IDisposable
{
    private readonly Nvml _nvml;
    private readonly Thread _thread;
    private volatile bool _stop;
    private float? _hot, _mem, _pinV, _pinAmax, _pinAmin, _rail;

    public GpuTrace Trace { get; } = new(600);
    public string CardName => _nvml.Name;
    public Nvml Nvml => _nvml;

    private GpuRecorder(Nvml nvml)
    {
        _nvml = nvml;
        _thread = new Thread(Loop) { IsBackground = true, Name = "GPU recorder", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Starts recording, or returns null without an NVIDIA card.</summary>
    public static GpuRecorder? Start() => Nvml.Open() is { } n ? new GpuRecorder(n) : null;

    private void Loop()
    {
        var clock = Stopwatch.StartNew();
        long tick = 0;
        while (!_stop)
        {
            try
            {
                Trace.Add(new GpuSample(DateTimeOffset.Now, _nvml.PowerW, _nvml.PowerLimitW, _nvml.ClockMhz, _nvml.MemClockMhz, _nvml.Load,
                    _nvml.TempC, _hot, _mem, _nvml.MemUsedMb, _nvml.Reasons, _pinV, _pinAmax, _pinAmin, _rail));
            }
            catch (Exception ex)
            {
                if (tick % 50 == 0)
                {
                    CrashLog.Step($"GPU recorder: reading failed: {ex.GetType().Name}: {ex.Message}");
                }
                // the driver is resetting; keep trying
            }
            tick++;
            var wait = tick * 100 - clock.ElapsedMilliseconds;
            if (wait > 0)
            {
                Thread.Sleep((int)wait);
            }
            else if (wait < -1000)
            {
                tick = clock.ElapsedMilliseconds / 100; // fell behind (e.g. during a driver reset): skip ahead
            }
        }
    }

    /// <summary>Takes the slow values from a sensor reading.</summary>
    public void UpdateSlow(IReadOnlyList<SensorReading> r)
    {
        float? Get(string kind, params string[] names) =>
            r.FirstOrDefault(s => s.HardwareKind == "Gpu" && s.Kind == kind && names.Any(n => s.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) && s.Value > 0)?.Value;
        _hot = Get("Temperature", "GPU Hot Spot") ?? _hot;
        _mem = Get("Temperature", "GPU Memory Junction") ?? _mem;
        var pinV = r.Where(s => s.HardwareKind == "Gpu" && s.Kind == "Voltage" && s.Name.StartsWith("12VHPWR Pin", StringComparison.Ordinal) && s.Value > 1).Select(s => s.Value!.Value).ToList();
        var pinA = r.Where(s => s.HardwareKind == "Gpu" && s.Kind == "Current" && s.Name.StartsWith("12VHPWR Pin", StringComparison.Ordinal) && s.Value is not null).Select(s => s.Value!.Value).ToList();
        _pinV = pinV.Count > 0 ? pinV.Min() : null;
        _pinAmax = pinA.Count > 0 ? pinA.Max() : null;
        _pinAmin = pinA.Count > 0 ? pinA.Min() : null;
        _rail = r.Where(s => s.HardwareKind is "Motherboard" or "SuperIO" or "Lpc" && s.Kind == "Voltage" && s.Name.Contains("12V", StringComparison.OrdinalIgnoreCase) && s.Value is > 9 and < 15)
            .Select(s => s.Value).FirstOrDefault() ?? _rail;
    }

    public void Dispose()
    {
        _stop = true;
        // During a driver reset an NVML call can hang for seconds. Never shut NVML down while the
        // recorder thread may still be inside a call: that crashes the program.
        if (_thread.Join(10_000))
        {
            _nvml.Dispose();
        }
        else
        {
            CrashLog.Step("GPU recorder: thread did not stop; NVML left open");
        }
    }
}
