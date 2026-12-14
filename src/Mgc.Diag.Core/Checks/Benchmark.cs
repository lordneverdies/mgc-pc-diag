using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mgc.Diag.Checks;

/// <summary>
/// One benchmark run. Scores are "higher is better" and stay comparable between versions of this
/// program as long as <see cref="Version"/> is the same.
/// </summary>
public sealed record BenchResult(
    int Version,
    string Computer,
    DateTimeOffset Time,
    string Cpu,
    string Gpu,
    double CpuSingle,
    double CpuMulti,
    double RamGBps,
    double DiskWriteMBps,
    double DiskReadMBps,
    double GpuScore)
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static BenchResult? FromJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<BenchResult>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string FileName => $"bench-{Safe(Computer)}-{Time.UtcDateTime:yyyyMMdd-HHmmss}.json";

    private static string Safe(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    internal static readonly (string Name, Func<BenchResult, double> Get, string Unit)[] Scores =
    [
        ("CPU single core", b => b.CpuSingle, "points"),
        ("CPU all cores", b => b.CpuMulti, "points"),
        ("RAM speed", b => b.RamGBps, "GB/s"),
        ("Disk write", b => b.DiskWriteMBps, "MB/s"),
        ("Disk read", b => b.DiskReadMBps, "MB/s"),
        ("Graphics card", b => b.GpuScore, "points"),
    ];
}

public static class BenchCompare
{
    /// <summary>This run against this PC's earlier runs: is it slower than it used to be?</summary>
    public static CheckSection AgainstHistory(BenchResult now, IReadOnlyList<BenchResult> earlier)
    {
        var items = new List<CheckItem>();
        var same = earlier.Where(e => e.Version == now.Version && e.Computer == now.Computer && e.Time < now.Time).ToList();
        foreach (var (name, get, unit) in BenchResult.Scores)
        {
            var v = get(now);
            if (v <= 0)
            {
                items.Add(new CheckItem(name, "not measured"));
                continue;
            }
            var best = same.Select(get).Where(x => x > 0).DefaultIfEmpty(0).Max();
            if (best <= 0)
            {
                items.Add(new CheckItem(name, Fmt(v, unit)));
                continue;
            }
            var pct = (v - best) / best * 100;
            var state = pct <= -25 ? CheckState.Problem : pct <= -12 ? CheckState.Warning : CheckState.Ok;
            items.Add(new CheckItem(name, $"{Fmt(v, unit)} ({pct:+0;-0;0}% vs this PC's best {Fmt(best, unit)})", state,
                state == CheckState.Ok ? null : Why(name)));
        }
        var notes = new List<string>
        {
            same.Count == 0
                ? "This is the first run on this PC. Later runs are compared with it, so a PC that gets slower over time shows up."
                : $"Compared with {same.Count} earlier run(s) on this PC.",
            "Close games and big programs before running, and keep laptops on the charger, or the numbers will be lower.",
        };
        return new CheckSection("bench", "Benchmark", items, notes);
    }

    /// <summary>
    /// The newest run of each PC in a folder (for example a shared folder that all club PCs save to):
    /// which PCs are slower than the others with the same parts.
    /// </summary>
    public static CheckSection AcrossPcs(IReadOnlyList<BenchResult> all)
    {
        var latest = all.Where(b => b.Version == BenchResult.CurrentVersion)
            .GroupBy(b => b.Computer, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(b => b.Time).First())
            .OrderBy(b => b.Computer, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var items = new List<CheckItem>();
        var notes = new List<string>();
        foreach (var group in latest.GroupBy(b => (b.Cpu, b.Gpu)))
        {
            var list = group.ToList();
            foreach (var b in list)
            {
                var worst = new List<string>();
                var state = CheckState.Ok;
                foreach (var (name, get, unit) in BenchResult.Scores)
                {
                    var others = list.Where(o => o != b).Select(get).Where(x => x > 0).ToList();
                    if (others.Count == 0 || get(b) <= 0)
                    {
                        continue;
                    }
                    var median = Median(others);
                    var pct = (get(b) - median) / median * 100;
                    if (pct <= -15)
                    {
                        worst.Add($"{name} {pct:0}%");
                        state = (CheckState)Math.Max((int)state, (int)(pct <= -30 ? CheckState.Problem : CheckState.Warning));
                    }
                }
                var line = string.Create(CultureInfo.InvariantCulture,
                    $"CPU {b.CpuSingle:0}/{b.CpuMulti:0}, RAM {b.RamGBps:0.0} GB/s, disk {b.DiskReadMBps:0} MB/s, GPU {b.GpuScore:0} ({b.Time:yyyy-MM-dd})");
                items.Add(new CheckItem(b.Computer, worst.Count == 0 ? line : line + " - slower: " + string.Join(", ", worst), list.Count < 2 ? CheckState.Info : state,
                    worst.Count == 0 ? null : "Slower than the other PCs with the same parts. Check temperatures and dust, XMP/EXPO, power plan, background programs and the disk health on this PC."));
            }
            if (list.Count > 1)
            {
                notes.Add($"{list.Count} PCs with {group.Key.Cpu} and {group.Key.Gpu} were compared with each other.");
            }
        }
        if (latest.Count == 0)
        {
            notes.Add("No benchmark files found in this folder. Run the benchmark on each PC and save it to the same folder.");
        }
        return new CheckSection("bench_compare", "Benchmark: PCs compared", items, notes);
    }

    private static double Median(List<double> v)
    {
        v.Sort();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
    }

    private static string Fmt(double v, string unit) => string.Create(CultureInfo.InvariantCulture, $"{v:0.#} {unit}");

    private static string Why(string name) => name switch
    {
        var n when n.StartsWith("CPU", StringComparison.Ordinal) => "Slower than before: check CPU temperature and cooler dust, the power plan and background programs.",
        "RAM speed" => "Slower than before: check that XMP/EXPO is still on in the BIOS (a BIOS update often turns it off).",
        var n when n.StartsWith("Disk", StringComparison.Ordinal) => "Slower than before: a nearly full disk or a worn SSD is slower. Check free space and disk health.",
        _ => "Slower than before: check GPU temperature and dust, that the laptop is on the charger, and the graphics driver.",
    };
}
