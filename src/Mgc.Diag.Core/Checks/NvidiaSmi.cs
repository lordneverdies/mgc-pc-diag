using System.Globalization;

namespace Mgc.Diag.Checks;

/// <summary>What <c>nvidia-smi -q</c> says about one NVIDIA card.</summary>
public sealed record NvidiaGpuState(
    string Name,
    string? Driver,
    int? PcieGenMax,
    int? PcieGenCurrent,
    int? LinkWidthMax,
    int? LinkWidthCurrent,
    IReadOnlyList<string> ActiveLimits,
    float? TempC,
    float? SlowdownTempC,
    float? PowerW,
    float? PowerLimitW,
    float? GraphicsClockMhz,
    float? MaxGraphicsClockMhz);

/// <summary>One quick reading from <c>nvidia-smi --query-gpu</c>, taken during the GPU test.</summary>
public sealed record NvidiaSample(DateTimeOffset Time, float? TempC, float? PowerW, float? ClockMhz, int? PcieGen, int? LinkWidth, ulong Reasons);

/// <summary>
/// Reads NVIDIA's own tool, nvidia-smi, which comes with every NVIDIA driver. It is the only place
/// that says WHY the card is slowing down (heat, power limit, power brake) and how fast its PCIe
/// link really runs.
/// </summary>
public static class NvidiaSmi
{
    /// <summary>The query used for samples. Keep in this order; see <see cref="ParseSample"/>.</summary>
    public const string SampleQuery = "temperature.gpu,power.draw,clocks.sm,pcie.link.gen.current,pcie.link.width.current,clocks_throttle_reasons.active";

    // Bits of clocks_event_reasons (nvml.h): which limit is holding the clock down right now.
    private static readonly (ulong Bit, string Name, bool Bad)[] ReasonBits =
    [
        (0x1, "Idle", false),
        (0x2, "Application clock setting", false),
        (0x4, "Power limit (software)", false),
        (0x8, "Hardware slowdown", true),
        (0x10, "Sync boost", false),
        (0x20, "Heat limit (software)", true),
        (0x40, "Overheating (hardware)", true),
        (0x80, "Power brake (power supply signal)", true),
        (0x100, "Display clock setting", false),
    ];

    public static IReadOnlyList<string> ReasonNames(ulong mask) =>
        ReasonBits.Where(r => (mask & r.Bit) != 0).Select(r => r.Name).ToList();

    public static bool HasBadReason(ulong mask) => ReasonBits.Any(r => r.Bad && (mask & r.Bit) != 0);

    /// <summary>Parses the full <c>nvidia-smi -q</c> text; one entry per card.</summary>
    public static IReadOnlyList<NvidiaGpuState> ParseQuery(string text)
    {
        var result = new List<NvidiaGpuState>();
        string? driver = null;
        Dictionary<string, string>? gpu = null;
        var path = new List<(int Indent, string Name)>();

        void Flush()
        {
            if (gpu is not null)
            {
                result.Add(Build(gpu, driver));
            }
        }

        foreach (var raw in text.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            if (raw.Trim().Length == 0)
            {
                continue;
            }
            var indent = raw.Length - raw.TrimStart().Length;
            var line = raw.Trim();
            if (indent == 0 && line.StartsWith("GPU ", StringComparison.Ordinal))
            {
                Flush();
                gpu = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                path.Clear();
                continue;
            }
            var colon = line.IndexOf(" : ", StringComparison.Ordinal);
            string key, value;
            if (colon >= 0)
            {
                key = line[..colon].Trim();
                value = line[(colon + 3)..].Trim();
            }
            else if (line.EndsWith(':'))
            {
                key = line.TrimEnd(':').Trim();
                value = "";
            }
            else
            {
                key = line;
                value = "";
            }
            while (path.Count > 0 && path[^1].Indent >= indent)
            {
                path.RemoveAt(path.Count - 1);
            }
            var full = string.Join("/", path.Select(p => p.Name).Append(key));
            if (value.Length == 0)
            {
                path.Add((indent, key));
            }
            else if (gpu is null)
            {
                if (key.Equals("Driver Version", StringComparison.OrdinalIgnoreCase))
                {
                    driver = value.Split('[')[0].Trim(); // newer drivers add "[Deprecated; ...]"
                }
            }
            else
            {
                gpu[full] = value;
            }
        }
        Flush();
        return result;
    }

    private static NvidiaGpuState Build(Dictionary<string, string> g, string? driver)
    {
        string? Get(params string[] keys)
        {
            foreach (var k in keys)
            {
                if (g.TryGetValue(k, out var v))
                {
                    return v;
                }
            }
            return null;
        }

        // Newer drivers say "Clocks Event Reasons", older ones "Clocks Throttle Reasons".
        var limits = g.Where(kv => (kv.Key.StartsWith("Clocks Event Reasons/", StringComparison.OrdinalIgnoreCase)
                                    || kv.Key.StartsWith("Clocks Throttle Reasons/", StringComparison.OrdinalIgnoreCase))
                                   && kv.Value.Equals("Active", StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key[(kv.Key.LastIndexOf('/') + 1)..])
            .Where(n => n.Length > 0 && !n.Contains("Counters", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToList();

        return new NvidiaGpuState(
            Get("Product Name") ?? "NVIDIA GPU",
            driver,
            Int(Get("PCI/GPU Link Info/PCIe Generation/Max", "PCI/GPU Link Info/PCIe Generation/Device Max")),
            Int(Get("PCI/GPU Link Info/PCIe Generation/Current", "PCI/GPU Link Info/PCIe Generation/Device Current")),
            Int(Get("PCI/GPU Link Info/Link Width/Max", "PCI/GPU Link Info/Link Width/Device Max")),
            Int(Get("PCI/GPU Link Info/Link Width/Current", "PCI/GPU Link Info/Link Width/Device Current")),
            limits,
            Num(Get("Temperature/GPU Current Temp")),
            Num(Get("Temperature/GPU Slowdown Temp")),
            Num(Get("GPU Power Readings/Power Draw", "GPU Power Readings/Average Power Draw", "Power Readings/Power Draw", "GPU Power Readings/Instantaneous Power Draw")),
            Num(Get("GPU Power Readings/Current Power Limit", "Power Readings/Power Limit", "GPU Power Readings/Enforced Power Limit")),
            Num(Get("Clocks/Graphics")),
            Num(Get("Max Clocks/Graphics")));
    }

    /// <summary>One CSV line from <see cref="SampleQuery"/> with noheader,nounits.</summary>
    public static NvidiaSample? ParseSample(string line, DateTimeOffset time)
    {
        var p = line.Split(',').Select(s => s.Trim()).ToArray();
        if (p.Length < 6)
        {
            return null;
        }
        var reasons = p[5].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(p[5].AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var m) ? m : 0;
        return new NvidiaSample(time, Num(p[0]), Num(p[1]), Num(p[2]), Int(p[3]), Int(p[4]), reasons);
    }

    /// <summary>Turns a snapshot and (optionally) samples taken under load into a check section.</summary>
    public static CheckSection Evaluate(IReadOnlyList<NvidiaGpuState> gpus, IReadOnlyList<NvidiaSample>? underLoad = null)
    {
        var items = new List<CheckItem>();
        var notes = new List<string>();
        foreach (var g in gpus)
        {
            items.Add(new CheckItem("Card", g.Name + (g.Driver is { } d ? $", driver {d}" : "")));
            if (g.TempC is { } t)
            {
                items.Add(new CheckItem("Temperature now", $"{t:0} °C" + (g.SlowdownTempC is { } s ? $" (slows down at {s:0} °C)" : "")));
            }
            if (g.PowerW is { } pw)
            {
                items.Add(new CheckItem("Power now", $"{pw:0} W" + (g.PowerLimitW is { } pl ? $" of {pl:0} W limit" : "")));
            }
            if (g.LinkWidthMax is { } wm && g.LinkWidthCurrent is { } wc)
            {
                var narrow = wc < wm;
                items.Add(new CheckItem("PCIe link width", $"x{wc} (card supports x{wm})", narrow ? CheckState.Warning : CheckState.Ok,
                    narrow ? "The card runs on fewer PCIe lanes than it supports. On a desktop: reseat the card in the top x16 slot and check that no other card or M.2 SSD shares its lanes. Some laptops are built with fewer lanes on purpose." : null));
            }
            if (g.PcieGenMax is { } gm && g.PcieGenCurrent is { } gc)
            {
                items.Add(new CheckItem("PCIe generation now", $"Gen {gc} (card supports Gen {gm})", CheckState.Info));
            }
            items.Add(new CheckItem("Speed limits active now", g.ActiveLimits.Count == 0 ? "none" : string.Join(", ", g.ActiveLimits)));
            if (g.ActiveLimits.Count > 0)
            {
                items.RemoveAt(items.Count - 1);
                var bad = g.ActiveLimits.Where(l => l.Contains("Thermal", StringComparison.OrdinalIgnoreCase) || l.Contains("Brake", StringComparison.OrdinalIgnoreCase) || l.Equals("HW Slowdown", StringComparison.OrdinalIgnoreCase)).ToList();
                items.Add(new CheckItem("Speed limits active now", string.Join(", ", g.ActiveLimits), bad.Count > 0 ? CheckState.Warning : CheckState.Info,
                    bad.Count > 0 ? "The card is being slowed down by heat or by a power brake signal. Check cooling, and for a power brake, the power supply and GPU power cables." : null));
            }
        }

        if (underLoad is { Count: > 0 })
        {
            var gens = underLoad.Where(s => s.PcieGen is not null).Select(s => s.PcieGen!.Value).ToList();
            var widths = underLoad.Where(s => s.LinkWidth is not null).Select(s => s.LinkWidth!.Value).ToList();
            var maxGen = gpus.FirstOrDefault()?.PcieGenMax;
            if (gens.Count > 0 && maxGen is { } mg)
            {
                var top = gens.Max();
                items.Add(new CheckItem("PCIe generation under load", $"Gen {top} (card supports Gen {mg})", top < mg ? CheckState.Warning : CheckState.Ok,
                    top < mg ? "Under load the link should go up to the card's top speed. Check the BIOS PCIe slot setting (Auto), reseat the card, and update the BIOS and chipset driver. A riser cable can also cause this." : null));
            }
            if (widths.Count > 0)
            {
                items.Add(new CheckItem("PCIe width under load", $"x{widths.Max()}"));
            }
            var all = underLoad.Aggregate(0UL, (m, s) => m | s.Reasons);
            var badShare = underLoad.Count(s => HasBadReason(s.Reasons)) * 100 / underLoad.Count;
            items.Add(new CheckItem("What limited the speed under load", all == 0 ? "nothing" : string.Join(", ", ReasonNames(all)),
                badShare >= 20 ? CheckState.Problem : badShare > 0 ? CheckState.Warning : CheckState.Ok,
                badShare > 0 ? $"For {badShare}% of the test the card slowed down because of heat or a power brake. Clean the cooler and fans, give it more airflow (on a laptop, raise the back and use a cooling pad), and check the power supply and cables." : null));
            if (underLoad.Max(s => s.TempC) is { } maxT)
            {
                items.Add(new CheckItem("Highest temperature under load", $"{maxT:0} °C", maxT >= 87 ? CheckState.Warning : CheckState.Ok,
                    maxT >= 87 ? "High for a graphics card. Improve cooling." : null));
            }
            if (underLoad.Max(s => s.PowerW) is { } maxP)
            {
                items.Add(new CheckItem("Highest power under load", $"{maxP:0} W"));
            }
            if (underLoad.Max(s => s.ClockMhz) is { } maxC)
            {
                items.Add(new CheckItem("Highest clock under load", $"{maxC:0} MHz"));
            }
        }
        else
        {
            notes.Add("PCIe speed drops at idle to save power, which is normal. Run the GPU test to see the speed and limits under load.");
        }
        return new CheckSection("gpu_link", "Graphics card limits and PCIe link (NVIDIA)", items, notes);
    }

    private static int? Int(string? s)
    {
        if (s is null)
        {
            return null;
        }
        var digits = new string(s.TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static float? Num(string? s)
    {
        if (s is null)
        {
            return null;
        }
        var part = s.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
