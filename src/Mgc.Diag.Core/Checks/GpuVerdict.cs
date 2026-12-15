using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Mgc.Diag.Events;
using Mgc.Diag.Pc;
using Mgc.Diag.Rules;

namespace Mgc.Diag.Checks;

/// <summary>The four usual causes of a graphics card that keeps resetting.</summary>
public enum GpuCause
{
    Power,
    Heat,
    Vram,
    Driver,

    /// <summary>Everything else: the PCIe slot or riser, the motherboard, or the program that makes the load.</summary>
    Other,
}

/// <summary>One piece of evidence for a cause. Weight 1 is a hint, 5 or more is strong.</summary>
public sealed record CauseHint(GpuCause Cause, int Weight, string Why);

/// <summary>The result of one GPU test, kept on disk so the verdict can use it later.</summary>
public sealed record GpuLabResult(string Test, DateTimeOffset Time, CheckSection Section, IReadOnlyList<CauseHint> Hints)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string ToJson(IReadOnlyList<GpuLabResult> list) => JsonSerializer.Serialize(list, Json);

    public static List<GpuLabResult> FromJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<GpuLabResult>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary>What Event Viewer says about the graphics cards: which one fails, and any NVIDIA Xid error codes.</summary>
public sealed partial record GpuEvidence(
    GpuInfo? Card,
    string Why,
    int NvidiaErrors,
    int AmdErrors,
    int IntelErrors,
    int GraphicsHangs,
    int PowerCuts,
    IReadOnlyDictionary<int, int> Xids,
    IReadOnlyList<CauseHint> Hints)
{
    /// <summary>NVIDIA Xid codes: the driver's own error numbers, and what they usually mean.</summary>
    public static readonly IReadOnlyDictionary<int, (string Meaning, GpuCause Cause, int Weight)> XidTable = new Dictionary<int, (string, GpuCause, int)>
    {
        [79] = ("the card fell off the PCIe bus (it stopped answering completely)", GpuCause.Power, 6),
        [48] = ("uncorrectable video memory error", GpuCause.Vram, 6),
        [63] = ("video memory page retired after errors", GpuCause.Vram, 5),
        [64] = ("video memory page could not be retired", GpuCause.Vram, 5),
        [92] = ("high rate of corrected video memory errors", GpuCause.Vram, 4),
        [94] = ("contained video memory error", GpuCause.Vram, 5),
        [95] = ("uncontained video memory error", GpuCause.Vram, 6),
        [62] = ("the card's internal controller stopped (often heat or power)", GpuCause.Heat, 2),
        [61] = ("internal controller breakpoint (driver or firmware)", GpuCause.Driver, 2),
        [119] = ("the card's GSP firmware did not answer in time", GpuCause.Driver, 3),
        [120] = ("error in the card's GSP firmware", GpuCause.Driver, 3),
        [109] = ("context switch timeout (the card got stuck on a job)", GpuCause.Driver, 2),
        [8] = ("the card stopped processing (hang)", GpuCause.Driver, 1),
        [43] = ("a program's GPU job stopped (hang)", GpuCause.Driver, 1),
        [45] = ("GPU work cleaned up after an error", GpuCause.Driver, 1),
        [13] = ("graphics engine exception (driver or program error, or an unstable card)", GpuCause.Driver, 1),
        [31] = ("GPU memory page fault (usually driver or program)", GpuCause.Driver, 1),
        [32] = ("bad data sent to the card", GpuCause.Driver, 1),
        [154] = ("the card needs a reset or a restart to recover", GpuCause.Power, 2),
    };

    [GeneratedRegex(@"Xid\s*(?:\(PCI:[0-9A-Fa-f:.]+\))?\s*:?\s*(\d{1,3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex XidPattern();

    private static string Text(DiagEvent e) => e.Message + " " + string.Join(" ", e.Values);

    public static GpuEvidence FromEvents(IEnumerable<DiagEvent> events, PcInfo? pc)
    {
        var list = events.ToList();
        int nvidia = 0, amd = 0, intel = 0, hangs = 0, powerCuts = 0;
        var xids = new Dictionary<int, int>();
        var crashModulesNvidia = 0;
        foreach (var e in list)
        {
            var p = e.Provider.ToLowerInvariant();
            var text = Text(e);
            if (p == "nvlddmkm")
            {
                if (e.Level <= EventLevel.Warning)
                {
                    nvidia++;
                }
                // Once per event: the message often repeats the event's own data.
                foreach (var x in XidPattern().Matches(text).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Distinct())
                {
                    xids[x] = xids.GetValueOrDefault(x) + 1;
                }
            }
            else if (p.StartsWith("amdkm", StringComparison.Ordinal) || p.StartsWith("amdwddm", StringComparison.Ordinal) || p.StartsWith("atikmdag", StringComparison.Ordinal))
            {
                amd += e.Level <= EventLevel.Warning ? 1 : 0;
            }
            else if (p.StartsWith("igfx", StringComparison.Ordinal) || p.StartsWith("igdkmd", StringComparison.Ordinal))
            {
                intel += e.Level <= EventLevel.Warning ? 1 : 0;
            }
            else if (p == "display" && e.EventId == 4101)
            {
                hangs++;
                if (text.Contains("nvlddmkm", StringComparison.OrdinalIgnoreCase))
                {
                    nvidia++;
                }
                else if (text.Contains("amdkm", StringComparison.OrdinalIgnoreCase) || text.Contains("amdwddm", StringComparison.OrdinalIgnoreCase))
                {
                    amd++;
                }
                else if (text.Contains("igfx", StringComparison.OrdinalIgnoreCase))
                {
                    intel++;
                }
            }
            else if (RuleCatalog.Match(e) is { } rule)
            {
                if (rule.Area == Area.Graphics && rule.Code is "gpu_hang_report")
                {
                    hangs++;
                }
                else if (rule.Code == "power_cut")
                {
                    powerCuts++;
                }
                else if (rule.Code == "app_crash" && Regex.IsMatch(e.Value(3), @"^(nv|nvml)", RegexOptions.IgnoreCase))
                {
                    crashModulesNvidia++;
                }
            }
        }

        GpuInfo? card = null;
        var why = "";
        var gpus = pc?.Gpus ?? [];
        var nvCard = gpus.Where(g => g.IsNvidia).MaxBy(g => g.MemoryBytes ?? 0);
        var amdCard = gpus.Where(g => g.IsAmd && !g.IsNvidia).OrderBy(g => g.IsIntegrated).FirstOrDefault();
        var intelCard = gpus.FirstOrDefault(g => g.IsIntel);
        var reasons = new List<string>();
        if (nvidia > 0 && nvidia >= amd && nvidia >= intel)
        {
            card = nvCard ?? new GpuInfo("NVIDIA graphics card", "", null, null);
            reasons.Add($"{nvidia} error{(nvidia == 1 ? "" : "s")} from the NVIDIA driver (nvlddmkm)");
            if (crashModulesNvidia > 0)
            {
                reasons.Add($"{crashModulesNvidia} program crash(es) inside NVIDIA files");
            }
        }
        else if (amd > 0 && amd >= intel)
        {
            card = amdCard ?? new GpuInfo("AMD graphics", "", null, null);
            reasons.Add($"{amd} error{(amd == 1 ? "" : "s")} from the AMD driver");
        }
        else if (intel > 0)
        {
            card = intelCard ?? new GpuInfo("Intel graphics", "", null, null);
            reasons.Add($"{intel} error{(intel == 1 ? "" : "s")} from the Intel graphics driver");
        }
        else if (hangs > 0)
        {
            // Hang reports do not name the card; the one doing the heavy work is the separate card.
            card = gpus.Where(g => !g.IsIntegrated).MaxBy(g => g.MemoryBytes ?? 0) ?? gpus.FirstOrDefault();
            if (card is not null)
            {
                reasons.Add("it is the separate graphics card, which does the heavy work; the hang reports themselves do not name a card");
            }
        }
        if (card is not null && hangs > 0 && reasons.Count > 0 && !reasons[0].StartsWith("it is", StringComparison.Ordinal))
        {
            reasons.Add($"{hangs} graphics hangs recorded by Windows");
        }
        if (xids.Count > 0)
        {
            reasons.Add("NVIDIA error codes " + string.Join(", ", xids.OrderByDescending(x => x.Value).Select(x => $"Xid {x.Key} (x{x.Value})")));
        }
        why = string.Join("; ", reasons);

        var hints = new List<CauseHint>();
        foreach (var (x, n) in xids)
        {
            if (XidTable.TryGetValue(x, out var info))
            {
                hints.Add(new CauseHint(info.Cause, info.Weight, $"NVIDIA error Xid {x} ({n} times): {info.Meaning}."));
            }
        }
        if (powerCuts > 0 && hangs + nvidia + amd > 0)
        {
            hints.Add(new CauseHint(GpuCause.Power, Math.Min(6, 2 + powerCuts * 2),
                $"The PC also lost power or froze completely {powerCuts} time(s). Together with GPU hangs this points to the power supply or the GPU power cable."));
        }
        if (hangs + nvidia + amd > 0)
        {
            hints.Add(new CauseHint(GpuCause.Driver, 1, "Graphics hangs alone can be the driver, power or heat; the GPU tests tell them apart."));
        }
        if (crashModulesNvidia > 0)
        {
            hints.Add(new CauseHint(GpuCause.Driver, 1, $"{crashModulesNvidia} program crash(es) inside NVIDIA files."));
        }
        return new GpuEvidence(card, why, nvidia, amd, intel, hangs, powerCuts, xids, hints);
    }
}

/// <summary>Puts everything together: which card fails, and whether power, heat, video memory or the driver is most likely.</summary>
public static class GpuVerdict
{
    public static string Name(GpuCause c) => c switch
    {
        GpuCause.Power => "Power (power supply, 12V-2x6 cable or connector)",
        GpuCause.Heat => "Heat (GPU core, hot spot or video memory too hot)",
        GpuCause.Vram => "Video memory (VRAM) or an unstable card",
        GpuCause.Driver => "Graphics driver or firmware",
        _ => "Something else (PCIe slot or riser, motherboard, or the AI program itself)",
    };

    /// <summary>Short names for the chances list.</summary>
    public static string ShortName(GpuCause c) => c switch
    {
        GpuCause.Power => "Power (PSU, 12V-2x6 cable)",
        GpuCause.Heat => "Heat",
        GpuCause.Vram => "Video memory / unstable card",
        GpuCause.Driver => "Driver or firmware",
        _ => "Other (PCIe slot, motherboard, the program)",
    };

    /// <summary>
    /// Turns the evidence into a chance for each cause, adding up to 100 %. Every cause starts with
    /// the same small share, so with little evidence the chances stay close together and only real
    /// evidence (tests, recorder readings, Xid codes) moves one far ahead.
    /// </summary>
    public static IReadOnlyList<(GpuCause Cause, int Percent)> Chances(IEnumerable<CauseHint> hints)
    {
        const double prior = 1.5;
        var list = hints.ToList();
        var raw = Enum.GetValues<GpuCause>()
            .Select(c => (Cause: c, Score: prior + Math.Max(0, list.Where(h => h.Cause == c).Sum(h => h.Weight))))
            .ToList();
        var total = raw.Sum(r => r.Score);
        var exact = raw.Select(r => (r.Cause, Value: r.Score * 100 / total)).ToList();
        var floor = exact.Select(e => (e.Cause, Percent: (int)Math.Floor(e.Value), Remainder: e.Value - Math.Floor(e.Value))).ToList();
        var left = 100 - floor.Sum(f => f.Percent);
        foreach (var f in floor.OrderByDescending(f => f.Remainder).Take(left).ToList())
        {
            var i = floor.IndexOf(f);
            floor[i] = (f.Cause, f.Percent + 1, f.Remainder);
        }
        return floor.OrderByDescending(f => f.Percent).ThenBy(f => f.Cause).Select(f => (f.Cause, f.Percent)).ToList();
    }

    private static string Next(GpuCause c, bool psuBigEnough = false) => c == GpuCause.Power && psuBigEnough
        ? "Your power supply is big enough for this card, so look at the path from it to the card: push the 12V-2x6 plug in fully at both ends (the latch must click, no gap), use the other 12V-2x6 socket on the power supply if it has two, and do not bend the cable within 3-4 cm of the plug. Cap the card's power (GPU tab, for example 80 %): if the black screens stop, it is confirmed. If they keep coming with a good cable, the power supply or the card's own power stage may be faulty (warranty)."
        : c switch
    {
        GpuCause.Power =>
            "Check that the 12V-2x6 plug is pushed in fully at both ends (no gap, the latch clicked), that the cable is not bent sharply within 3-4 cm of the plug, and that it comes straight from the power supply. " +
            "Run the power-limit A/B test: if the card is stable at 75% power, a weak power supply or cable is very likely. Try another 12V-2x6 cable or power supply if you can. " +
            "A lower power limit (for example 80% in MSI Afterburner) is a safe workaround meanwhile.",
        GpuCause.Heat =>
            "Clean the card's cooler and case filters, improve case airflow, and check the fan curve. Hot spot above 105 °C or memory above 100 °C is too hot. A repaste or warranty claim may be needed.",
        GpuCause.Vram =>
            "Remove any memory overclock (MSI Afterburner, NVIDIA app). Run the VRAM test again; if it finds errors at stock settings, the card is faulty: contact the seller for a warranty replacement.",
        GpuCause.Other =>
            "Reseat the card in the top PCIe slot (no riser cable), set the slot to PCIe Gen 4 in the BIOS as a test, update the BIOS, and try another AI program or version to see if only one program triggers it.",
        _ =>
            "Clean reinstall of the driver with DDU in Safe Mode, then try the previous stable driver (and the NVIDIA Studio driver for AI work). Turn off GPU overclocking tools. If it stays the same on two drivers and the tests pass, the program you use may be the trigger.",
    };

    /// <summary>The power supply size the card maker asks for (whole-PC watts).</summary>
    public static int RecommendedPsuWatts(string? card) => card switch
    {
        null => 850,
        _ when card.Contains("5090", StringComparison.Ordinal) => 1000,
        _ when card.Contains("4090", StringComparison.Ordinal) || card.Contains("5080", StringComparison.Ordinal) || card.Contains("3090", StringComparison.Ordinal) => 850,
        _ when card.Contains("4080", StringComparison.Ordinal) || card.Contains("5070 Ti", StringComparison.Ordinal) => 750,
        _ => 650,
    };

    public static CheckSection Evaluate(GpuEvidence events, IReadOnlyList<GpuLabResult> lab, DateTimeOffset now, int? psuWatts = null, string? psuName = null)
    {
        var items = new List<CheckItem>();
        var notes = new List<string>();
        if (events.Card is null && lab.Count == 0)
        {
            return new CheckSection("gpu_verdict", "GPU verdict", [new CheckItem("Graphics problems", "none found in Event Viewer", CheckState.Ok)], []);
        }
        items.Add(new CheckItem("Failing card", events.Card?.Name ?? "not identified from Event Viewer", events.Card is null ? CheckState.Info : CheckState.Problem,
            events.Card is null ? null : "Because " + events.Why + "."));

        var hints = events.Hints.ToList();
        var psuBigEnough = false;
        if (psuWatts is > 0 && events.Card is not null)
        {
            var need = RecommendedPsuWatts(events.Card.Name);
            var label = string.IsNullOrWhiteSpace(psuName) ? $"{psuWatts} W" : $"{psuName} ({psuWatts} W)";
            psuBigEnough = psuWatts >= need;
            if (psuBigEnough)
            {
                hints.Add(new CauseHint(GpuCause.Power, -2, $"The power supply is {label}, more than the {need} W asked for this card, so its size is not the problem; a power fault would be the cable, the plug or a faulty unit."));
            }
            else
            {
                hints.Add(new CauseHint(GpuCause.Power, 3, $"The power supply is {label}, less than the {need} W asked for this card."));
            }
            items.Add(new CheckItem("Power supply (you entered)", label + (psuBigEnough ? $": big enough (needs {need} W)" : $": smaller than the {need} W this card needs"),
                psuBigEnough ? CheckState.Ok : CheckState.Warning));
        }
        var recent = lab.Where(l => now - l.Time < TimeSpan.FromDays(30)).GroupBy(l => l.Test).Select(g => g.MaxBy(l => l.Time)!).ToList();
        foreach (var l in recent)
        {
            hints.AddRange(l.Hints);
            items.Add(new CheckItem($"Test: {l.Section.Title}", $"{CheckWriter.Label(l.Section.State).ToLowerInvariant()} on {l.Time:yyyy-MM-dd HH:mm}: {l.Section.Headline}", l.Section.State));
        }

        var scores = Enum.GetValues<GpuCause>().ToDictionary(c => c, c => hints.Where(h => h.Cause == c).Sum(h => h.Weight));
        var ranked = scores.OrderByDescending(kv => kv.Value).ToList();
        var top = ranked[0];
        var second = ranked[1];
        var sure = top.Value >= 6 && top.Value >= second.Value * 2;
        var lean = top.Value >= 3 && top.Value > second.Value;
        if (top.Value == 0 || !lean)
        {
            items.Add(new CheckItem("Most likely cause", "not clear yet", CheckState.Warning,
                "Run the GPU tests in this order: AI stress test (with the GPU recorder), power-limit A/B test, VRAM test. Each one points at a different cause."));
        }
        else
        {
            items.Add(new CheckItem("Most likely cause", Name(top.Key) + (sure ? "" : " (likely, not certain)"), CheckState.Problem, Next(top.Key, psuBigEnough)));
            if (second.Value > 0)
            {
                items.Add(new CheckItem("Second possibility", Name(second.Key), CheckState.Warning, Next(second.Key, psuBigEnough)));
            }
        }
        if (events.Card is not null || recent.Count > 0)
        {
            // Right under the failing card, so the chances are the first thing you read.
            items.InsertRange(1, Chances(hints).Select(c => new CheckItem($"Chance: {ShortName(c.Cause)}", $"{c.Percent} %  {new string('█', (c.Percent + 4) / 5)}")));
            notes.Insert(0, "The chances are based on the evidence listed here. The more GPU tests you run, the more certain they become.");
        }
        foreach (var h in hints.OrderByDescending(h => h.Weight).Take(8))
        {
            notes.Add($"{h.Cause}: {h.Why}");
        }
        if (recent.Count == 0)
        {
            notes.Add("No GPU tests have been run yet. The tests give much stronger evidence than Event Viewer alone.");
        }
        return new CheckSection("gpu_verdict", "GPU verdict", items, notes);
    }
}
