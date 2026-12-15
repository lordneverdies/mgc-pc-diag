using System.Globalization;
using System.Text;
using Mgc.Diag.Online;
using Mgc.Diag.Pc;

namespace Mgc.Diag.Reports;

/// <summary>Text for the live hardware view and the online update check.</summary>
public static class HardwareWriter
{
    private static readonly string[] KindOrder = ["Temperature", "Load", "Clock", "Power", "Fan", "Level", "Data", "SmallData", "Voltage"];
    private static readonly string[] HardwareOrder = ["Gpu", "Cpu", "Memory", "Storage", "Motherboard", "SuperIO", "Battery"];

    public static string Sensors(IReadOnlyList<SensorReading> readings, bool showMinMax)
    {
        var sb = new StringBuilder();
        if (readings.Count == 0)
        {
            sb.AppendLine("No sensors could be read. Try running mgc-diag as administrator.");
            return sb.ToString();
        }
        foreach (var hw in readings.GroupBy(r => (r.Hardware, r.HardwareKind))
                     .OrderBy(g => Rank(HardwareOrder, g.Key.HardwareKind)).ThenBy(g => g.Key.Hardware))
        {
            sb.AppendLine($"{Label(hw.Key.HardwareKind)}: {hw.Key.Hardware}");
            foreach (var r in hw.Where(r => r.Value is not null && !(r.Kind == "Temperature" && r.Value <= 0) && !r.IsLimit).OrderBy(r => Rank(KindOrder, r.Kind)).ThenBy(r => r.Name))
            {
                var line = $"   {Kind(r.Kind),-12} {r.Name,-30} {Num(r.Value, r.Kind),9} {r.Unit,-4}";
                if (showMinMax && r.Min is not null && r.Max is not null)
                {
                    line += $"  (min {Num(r.Min, r.Kind)}, max {Num(r.Max, r.Kind)})";
                }
                sb.AppendLine(line);
            }
            sb.AppendLine();
        }
        var notes = Warnings(readings);
        if (notes.Count > 0)
        {
            sb.AppendLine("WARNINGS");
            foreach (var n in notes)
            {
                sb.AppendLine(" * " + n);
            }
        }
        if (!readings.Any(r => r.HardwareKind == "Cpu" && r.Kind == "Temperature" && r.Value is not null))
        {
            sb.AppendLine("CPU temperature needs administrator rights: right-click mgc-diag.exe > Run as administrator.");
        }
        return sb.ToString();
    }

    /// <summary>Plain-words warnings for values outside safe ranges, using the highest value seen.</summary>
    public static List<string> Warnings(IReadOnlyList<SensorReading> readings)
    {
        var notes = new List<string>();
        foreach (var r in readings.Where(r => r.Kind == "Temperature" && !r.IsLimit))
        {
            var t = r.Max ?? r.Value;
            if (t is null)
            {
                continue;
            }
            // A disk reports its own warning temperature; use it when it has one.
            var diskLimit = readings.FirstOrDefault(l => l.Hardware == r.Hardware && l.IsLimit && l.Name.Contains("Warning", StringComparison.OrdinalIgnoreCase) && l.Value is > 40 and < 120)?.Value;
            var (warn, what) = r.HardwareKind switch
            {
                "Gpu" when r.Name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase) || r.Name.Contains("Junction", StringComparison.OrdinalIgnoreCase) => (100f, "GPU hotspot"),
                "Gpu" when r.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase) => (100f, "GPU memory"),
                "Gpu" => (87f, "GPU"),
                "Cpu" => (95f, "CPU"),
                "Storage" => (diskLimit ?? 70f, "Disk"),
                _ => (float.MaxValue, ""),
            };
            if (t >= warn)
            {
                notes.Add($"{what} reached {t:0} °C ({r.Hardware}, {r.Name}). That is hot enough to throttle or crash; check cooling, fans and dust.");
            }
        }
        return notes;
    }

    public static string Updates(UpdateReport u, PcInfo pc)
    {
        var sb = new StringBuilder();
        sb.AppendLine("UPDATES (checked online)");
        foreach (var gpu in pc.Gpus.Where(g => g.IsNvidia))
        {
            var installed = gpu.FriendlyDriverVersion;
            if (u.Nvidia is { } latest)
            {
                var cmp = NvidiaFeed.CompareVersions(installed, latest.Version);
                var released = latest.Released is { } r ? $", released {r:yyyy-MM-dd}" : "";
                sb.AppendLine(cmp < 0
                    ? $" * {gpu.Name}: driver {installed} is OUT OF DATE. Newest is {latest.Version}{released}. Download: {latest.Url}"
                    : $" * {gpu.Name}: driver {installed} is the newest ({latest.Version}{released}).");
            }
            else
            {
                sb.AppendLine($" * {gpu.Name}: driver {installed}. Could not check the newest version. {u.NvidiaProblem}");
            }
        }

        if (u.WindowsUpdateProblem is { } wp)
        {
            sb.AppendLine($" * {wp}");
        }
        else if (u.WindowsUpdate.Count == 0)
        {
            sb.AppendLine(" * Windows Update has no driver or firmware updates waiting for this PC.");
        }
        else
        {
            sb.AppendLine($" * Windows Update offers {u.WindowsUpdate.Count} driver or firmware update(s) not installed yet. Install them in Settings > Windows Update > Advanced options > Optional updates > Driver updates:");
            foreach (var p in u.WindowsUpdate.OrderByDescending(p => p.Kind.Contains("Firmware", StringComparison.OrdinalIgnoreCase)))
            {
                var firmware = p.Kind.Contains("Firmware", StringComparison.OrdinalIgnoreCase) ? " [FIRMWARE/BIOS]" : "";
                sb.AppendLine($"     - {p.Title}{firmware}");
            }
        }

        if (pc.BiosDate is { } bd)
        {
            var age = DateTimeOffset.UtcNow - bd;
            sb.AppendLine(age > TimeSpan.FromDays(365)
                ? $" * BIOS {pc.Bios} is from {bd:yyyy-MM-dd}, more than a year old. Look for a newer one on the support page below."
                : $" * BIOS {pc.Bios} is from {bd:yyyy-MM-dd}.");
        }
        sb.AppendLine($" * {u.Support.Label}: {u.Support.Url}");
        if (!u.Support.IsDirect)
        {
            sb.AppendLine("   (Makers' sites have no common way to read the newest BIOS automatically, so compare the version above by hand.)");
        }
        return sb.ToString();
    }

    private static int Rank(string[] order, string key) => Array.IndexOf(order, key) is var i and >= 0 ? i : order.Length;

    private static string Label(string kind) => kind switch
    {
        "Gpu" => "GPU",
        "Cpu" => "CPU",
        "Memory" => "RAM",
        "Storage" => "Disk",
        "SuperIO" => "Motherboard chip",
        _ => kind,
    };

    private static string Kind(string kind) => kind switch
    {
        "SmallData" => "Memory",
        "Data" => "Data",
        "Level" => "Level",
        _ => kind,
    };

    private static string Num(float? v, string kind) =>
        v is null ? "-" : kind switch
        {
            "Voltage" => v.Value.ToString("0.000", CultureInfo.InvariantCulture),
            "Data" or "Power" => v.Value.ToString("0.0", CultureInfo.InvariantCulture),
            _ => v.Value.ToString("0", CultureInfo.InvariantCulture),
        };
}

/// <summary>Plain text of a whole <see cref="Mgc.Diag.Health.FullReport"/>.</summary>
public static class FullText
{
    public static string Build(Mgc.Diag.Health.FullReport r)
    {
        var sb = new StringBuilder();
        // Plain words first, for people who are not technical; the details follow.
        foreach (var c in r.Extra.Where(c => c.Id is "plain" or "fix_history"))
        {
            sb.Append(Mgc.Diag.Checks.CheckWriter.ToText(c)).AppendLine();
        }
        if (r.Events is { } ev)
        {
            sb.Append(ReportWriter.ToText(ev));
        }
        else if (r.Pc is { } pc)
        {
            ReportWriter.AppendPc(sb, pc);
        }
        if (r.Tests.Count > 0)
        {
            sb.AppendLine().Append(Mgc.Diag.Testing.TestWriter.ToText(r.Tests));
        }
        if (r.Updates is { } u && r.Pc is { } p)
        {
            sb.AppendLine().Append(HardwareWriter.Updates(u, p));
        }
        foreach (var c in r.Extra.Where(c => c.Id is not ("plain" or "fix_history")))
        {
            sb.AppendLine().Append(Mgc.Diag.Checks.CheckWriter.ToText(c));
        }
        if (r.Sensors.Count > 0)
        {
            sb.AppendLine().AppendLine("SENSORS AT THE TIME OF THE REPORT").Append(HardwareWriter.Sensors(r.Sensors, showMinMax: false));
        }
        return sb.ToString();
    }
}
