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

    private readonly Computer _computer;

    public SensorReader()
    {
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsMotherboardEnabled = true,
            IsStorageEnabled = true,
            IsBatteryEnabled = true,
            IsControllerEnabled = true,
        };
        _computer.Open();
    }

    /// <summary>Updates every sensor and returns the readings.</summary>
    public IReadOnlyList<SensorReading> Read()
    {
        lock (_computer)
        {
            var list = new List<SensorReading>();
            foreach (var hw in _computer.Hardware)
            {
                Collect(hw, hw.Name, list);
            }
            return list;
        }
    }

    private static void Collect(IHardware hw, string topName, List<SensorReading> list)
    {
        try
        {
            hw.Update();
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException)
        {
            return; // one device that cannot be read must not stop the rest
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

    public void Dispose() => _computer.Close();
}
