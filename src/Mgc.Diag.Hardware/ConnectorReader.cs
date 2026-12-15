using System.Diagnostics;
using System.Runtime.Versioning;
using Mgc.Diag.Checks;
using Mgc.Diag.Pc;

namespace Mgc.Diag.Hardware;

/// <summary>
/// Reads the 12V-2x6 connector and the power supply's 12V at idle and, optionally, during about
/// a minute of full tensor-core load.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ConnectorReader
{
    public static Task<(CheckSection Section, List<CauseHint> Hints)> RunAsync(bool withLoad, IProgress<string>? progress = null, CancellationToken cancel = default)
        => Task.Run(() => Run(withLoad, progress, cancel), CancellationToken.None);

    private static (CheckSection, List<CauseHint>) Run(bool withLoad, IProgress<string>? progress, CancellationToken cancel)
    {
        using var nvml = Nvml.Open();
        if (nvml is null)
        {
            return (new CheckSection("gpu_connector", "12V-2x6 power connector",
                [new CheckItem("Result", "not run: needs an NVIDIA card", CheckState.Info)], []), []);
        }
        SensorReader? sensors = null;
        try
        {
            sensors = new SensorReader();
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or TypeInitializationException or DllNotFoundException)
        {
        }
        try
        {
            progress?.Report("Connector check: reading at idle...");
            var idle = sensors?.Read() ?? [];
            var railIdle = Rail(idle);
            var powerIdle = nvml.PowerW;
            var pinV = new Dictionary<string, float>();
            var pinA = new Dictionary<string, float>();
            float? railMin = null;
            float? powerMax = null;
            ulong reasons = 0;
            var loadRan = false;

            void Take(IReadOnlyList<SensorReading> r)
            {
                foreach (var s in r.Where(s => s.HardwareKind == "Gpu" && s.Name.StartsWith("12VHPWR Pin", StringComparison.Ordinal) && s.Value is not null))
                {
                    if (s.Kind == "Voltage" && s.Value > 1)
                    {
                        pinV[s.Name] = pinV.TryGetValue(s.Name, out var v) ? Math.Min(v, s.Value!.Value) : s.Value!.Value;
                    }
                    else if (s.Kind == "Current")
                    {
                        pinA[s.Name] = pinA.TryGetValue(s.Name, out var a) ? Math.Max(a, s.Value!.Value) : s.Value!.Value;
                    }
                }
                if (Rail(r) is { } rail)
                {
                    railMin = railMin is null ? rail : Math.Min(railMin.Value, rail);
                }
            }

            if (withLoad)
            {
                using var cuda = Cuda.Open(nvml.Name, out var problem);
                if (cuda is null)
                {
                    progress?.Report($"Connector check: no load possible ({problem})");
                }
                else
                {
                    var kernel = cuda.Function("mma_stress");
                    var blocks = cuda.Multiprocessors * 8;
                    var output = cuda.Alloc(blocks * 256 * 4L);
                    var clock = Stopwatch.StartNew();
                    var lastRead = TimeSpan.Zero;
                    uint iters = 4096;
                    try
                    {
                        while (clock.Elapsed < TimeSpan.FromSeconds(60) && !cancel.IsCancellationRequested)
                        {
                            var t = Stopwatch.StartNew();
                            var r = cuda.Launch(kernel, blocks, 256, output, iters, 3u);
                            if (r != 0 || cuda.Synchronize() != 0)
                            {
                                break;
                            }
                            if (t.Elapsed.TotalMilliseconds < 30 && iters < 1 << 22)
                            {
                                iters *= 2;
                            }
                            loadRan = true;
                            if (nvml.PowerW is { } pw)
                            {
                                powerMax = powerMax is null ? pw : Math.Max(powerMax.Value, pw);
                            }
                            if (clock.Elapsed > TimeSpan.FromSeconds(5))
                            {
                                reasons |= nvml.Reasons;
                            }
                            if (sensors is not null && clock.Elapsed - lastRead > TimeSpan.FromSeconds(1))
                            {
                                lastRead = clock.Elapsed;
                                Take(sensors.Read());
                                progress?.Report($"Connector check: full load {clock.Elapsed.TotalSeconds:0} of 60 s, {nvml.PowerW:0} W");
                            }
                        }
                    }
                    finally
                    {
                        cuda.Free(output);
                    }
                }
            }
            if (!loadRan)
            {
                Take(idle);
                railMin = null;
            }

            static IReadOnlyList<float> Ordered(Dictionary<string, float> d) =>
                d.OrderBy(k => k.Key.Length).ThenBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Value).ToList();

            var facts = new ConnectorFacts(nvml.Name, ConnectorCheck.Maker(nvml.PciSubsystemId), Ordered(pinV), Ordered(pinA),
                railIdle, railMin, powerIdle, powerMax, nvml.PowerLimitW, reasons, loadRan);
            return ConnectorCheck.Evaluate(facts);
        }
        finally
        {
            sensors?.Dispose();
        }
    }

    private static float? Rail(IReadOnlyList<SensorReading> r) =>
        r.Where(s => s.HardwareKind is "Motherboard" or "SuperIO" or "Lpc" && s.Kind == "Voltage" && s.Name.Contains("12V", StringComparison.OrdinalIgnoreCase) && s.Value is > 9 and < 15)
            .Select(s => s.Value).FirstOrDefault();
}
