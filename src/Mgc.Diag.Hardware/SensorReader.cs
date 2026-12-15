using System.Runtime.Versioning;
using LibreHardwareMonitor.Hardware;
using Mgc.Diag.Pc;
using Mgc.Diag.Testing;

namespace Mgc.Diag.Hardware;

/// <summary>
/// Live sensors through LibreHardwareMonitor. GPU sensors work without admin rights; CPU
/// temperatures and some motherboard sensors need the program to run as administrator.
/// Keep one instance open while watching, so min and max values build up.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SensorReader : ISensorFeed, IDisposable
{
    private static readonly HashSet<SensorType> Shown =
    [
        SensorType.Temperature, SensorType.Load, SensorType.Clock, SensorType.Fan, SensorType.Power,
        SensorType.Data, SensorType.SmallData, SensorType.Level, SensorType.Voltage, SensorType.Current,
    ];

    // One LibreHardwareMonitor instance for the whole program. Two open at the same time (for
    // example the live sensors view and a GPU test) talk to the same drivers from two threads,
    // which can crash the program, so every SensorReader shares this one, one reader at a time.
    private static readonly object Gate = new();
    private static Computer? _shared;
    private static int _users;
    private bool _disposed;

    public SensorReader()
    {
        lock (Gate)
        {
            if (_shared is null)
            {
                var c = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsMemoryEnabled = true,
                    IsMotherboardEnabled = true,
                    IsStorageEnabled = true,
                    IsBatteryEnabled = true,
                    IsControllerEnabled = true,
                };
                c.Open();
                _shared = c;
            }
            _users++;
        }
    }

    /// <summary>Updates every sensor and returns the readings.</summary>
    public IReadOnlyList<SensorReading> Read()
    {
        // If another reading hangs inside a driver (it happens around graphics driver resets),
        // give up after a few seconds instead of waiting forever: the black box must keep going.
        if (!Monitor.TryEnter(Gate, TimeSpan.FromSeconds(4)))
        {
            if (Environment.TickCount64 - _lastBusyLog > 60_000)
            {
                _lastBusyLog = Environment.TickCount64;
                CrashLog.Step("sensors: busy for more than 4 s (a reading is stuck in a driver); skipped");
            }
            return [];
        }
        try
        {
            var list = new List<SensorReading>();
            if (_disposed || _shared is null)
            {
                return list;
            }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            foreach (var hw in _shared.Hardware)
            {
                Collect(hw, hw.Name, list);
            }
            if (clock.ElapsedMilliseconds > 3000)
            {
                CrashLog.Step($"sensors: a reading took {clock.ElapsedMilliseconds} ms");
            }
            return list;
        }
        finally
        {
            Monitor.Exit(Gate);
        }
    }

    private static long _lastBusyLog;

    private static void Collect(IHardware hw, string topName, List<SensorReading> list)
    {
        try
        {
            hw.Update();
        }
        catch (Exception ex)
        {
            // One device that cannot be read (for example a graphics card in the middle of a driver
            // reset) must not stop the rest, or close the program.
            CrashLog.Step($"sensor update failed for {hw.Name}: {ex.GetType().Name}: {ex.Message}");
            return;
        }
        foreach (var sub in hw.SubHardware)
        {
            Collect(sub, topName, list);
        }
        var kind = hw.HardwareType.ToString().StartsWith("Gpu", StringComparison.Ordinal) ? "Gpu" : hw.HardwareType.ToString();
        foreach (var s in hw.Sensors)
        {
            // Motherboard voltage lists are long and mean little to most people; keep CPU and GPU ones.
            // ...except the +12V rail, which shows whether the power supply sags under GPU load.
            if (Shown.Contains(s.SensorType) && !(s.SensorType == SensorType.Voltage && kind is not ("Gpu" or "Cpu") && !s.Name.Contains("12V", StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(new SensorReading(topName, kind, s.SensorType.ToString(), s.Name, s.Value, s.Min, s.Max));
            }
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (--_users == 0 && _shared is not null)
            {
                _shared.Close();
                _shared = null;
            }
        }
    }
}
