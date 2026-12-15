using System.Globalization;
using System.Text.Json;
using Mgc.Diag.Analysis;
using Mgc.Diag.Pc;

namespace Mgc.Diag.Checks;

/// <summary>One thing the user can do to fix the problem, in the order to try them.</summary>
/// <param name="Detect">How the program notices it was done: bios, driver or powercap; manual means the user clicks "I did this".</param>
public sealed record FixStep(string Id, string Title, string HowTo, string Detect);

/// <summary>A fix that was done, found by the program or marked by the user.</summary>
public sealed record FixRecord(DateTimeOffset Time, string Id, string Title, string Detail, bool Auto);

/// <summary>What the PC looked like at the last check, to notice changes (a new BIOS, driver or power cap).</summary>
public sealed record FixSnapshot(DateTimeOffset Time, string? Bios, string? GraphicsDriver, int? PowerCapPercent);

public sealed record FixState(List<FixRecord> Fixes, FixSnapshot? Last)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static FixState Empty => new([], null);

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static FixState FromJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<FixState>(json) is { } s ? s with { Fixes = s.Fixes ?? [] } : Empty;
        }
        catch (JsonException)
        {
            return Empty;
        }
    }
}

public enum FixOutcome
{
    TooEarly,
    Worked,
    DidNotWork,
}

/// <summary>Whether a fix worked: problems after it compared with how often they came before it.</summary>
public sealed record FixResult(FixRecord Fix, FixOutcome Outcome, int ProblemsSince, double HoursSince, double? HoursBetweenBefore, string Text);

/// <summary>
/// The fix loop: which fix to do next, noticing when it was done, and saying in plain words
/// whether the problems stopped since then.
/// </summary>
public static class FixTracker
{
    /// <summary>Problems this close together count as one episode (one black screen writes several events).</summary>
    public static readonly TimeSpan Episode = TimeSpan.FromMinutes(3);

    public static IReadOnlyList<FixStep> Plan(GpuCause? cause) => cause switch
    {
        GpuCause.Power =>
        [
            new("reseat_cable", "Reseat the 12V-2x6 power cable", "Turn the PC off and switch off the power supply. Unplug the 12V-2x6 cable at the card and at the power supply, check the pins, then push it in fully at both ends until it clicks (no gap). If the power supply has two 12V-2x6 sockets, use the other one.", "manual"),
            new("powercap", "Cap the graphics card's power at 80 %", "GPU (AI load) tab > Power cap: 80 %, Apply, and tick \"Keep after restart\" (run as administrator).", "powercap"),
            new("other_cable", "Try another 12V-2x6 cable", "Use a different 12V-2x6 cable straight from the power supply (no adapter, no extension).", "manual"),
            new("bios", "Update the motherboard BIOS", "Install the newest BIOS from the motherboard maker's support page.", "bios"),
            new("warranty", "Have the card or power supply checked under warranty", "If the black screens keep coming after all of the above, the card or the power supply is likely faulty.", "manual"),
        ],
        GpuCause.Heat =>
        [
            new("clean", "Clean the dust and improve the airflow", "Clean the card's cooler and the case filters, check that all fans spin, and keep the case sides clear.", "manual"),
            new("powercap", "Cap the graphics card's power at 80 %", "GPU (AI load) tab > Power cap: 80 %, Apply, and tick \"Keep after restart\".", "powercap"),
            new("warranty", "Have the card checked under warranty", "Hot spot above 105 °C or memory above 100 °C at stock settings means the cooler needs service.", "manual"),
        ],
        GpuCause.Vram =>
        [
            new("no_oc", "Remove any overclock", "Reset MSI Afterburner or the NVIDIA app performance settings to default (core and memory).", "manual"),
            new("powercap", "Cap the graphics card's power at 80 %", "GPU (AI load) tab > Power cap: 80 %, Apply.", "powercap"),
            new("warranty", "Have the card replaced under warranty", "Video memory errors at stock settings mean a faulty card.", "manual"),
        ],
        GpuCause.Other =>
        [
            new("reseat_card", "Reseat the graphics card", "Turn the PC off, take the card out and put it back firmly in the top slot (no riser cable).", "manual"),
            new("bios", "Update the motherboard BIOS", "Install the newest BIOS from the motherboard maker's support page.", "bios"),
            new("pcie_gen4", "Set the graphics slot to PCIe Gen 4 in the BIOS", "In the BIOS, set the PCIe slot speed from Auto/Gen 5 to Gen 4 as a test.", "manual"),
        ],
        _ =>
        [
            new("driver", "Clean reinstall of the graphics driver", "Remove the driver with DDU in Safe Mode, then install the newest (or the previous stable) NVIDIA driver; for AI work the Studio driver is a good choice.", "driver"),
            new("bios", "Update the motherboard BIOS", "Install the newest BIOS from the motherboard maker's support page.", "bios"),
            new("powercap", "Cap the graphics card's power at 80 %", "GPU (AI load) tab > Power cap: 80 %, Apply.", "powercap"),
            new("warranty", "Have the card checked under warranty", "If it keeps failing on two drivers with everything at stock, the card is likely faulty.", "manual"),
        ],
    };

    /// <summary>
    /// Compares the PC now with the last check and records what changed. A change found after a
    /// restart is dated at the restart (BIOS and driver changes take effect then).
    /// </summary>
    public static FixState Detect(FixState state, FixSnapshot now, DateTimeOffset? lastBoot)
    {
        var fixes = state.Fixes.ToList();
        if (state.Last is { } before)
        {
            var when = lastBoot is { } boot && boot > before.Time && boot <= now.Time ? boot : now.Time;
            if (!string.IsNullOrWhiteSpace(now.Bios) && !string.IsNullOrWhiteSpace(before.Bios) && now.Bios != before.Bios)
            {
                fixes.Add(new FixRecord(when, "bios", "BIOS update", $"BIOS {before.Bios} -> {now.Bios}", true));
            }
            if (!string.IsNullOrWhiteSpace(now.GraphicsDriver) && !string.IsNullOrWhiteSpace(before.GraphicsDriver) && now.GraphicsDriver != before.GraphicsDriver)
            {
                fixes.Add(new FixRecord(when, "driver", "Graphics driver change", $"driver {before.GraphicsDriver} -> {now.GraphicsDriver}", true));
            }
            if (now.PowerCapPercent is { } cap && cap <= 90 && (before.PowerCapPercent is null || before.PowerCapPercent > 90))
            {
                fixes.Add(new FixRecord(now.Time, "powercap", "Power cap", $"power limit set to {cap} %", true));
            }
            else if (before.PowerCapPercent is <= 90 && (now.PowerCapPercent is null or > 90))
            {
                fixes.Add(new FixRecord(now.Time, "powercap_off", "Power cap removed", $"power limit back to {now.PowerCapPercent ?? 100} %", true));
            }
        }
        return new FixState(fixes, now);
    }

    public static FixState Mark(FixState state, FixStep step, DateTimeOffset time) =>
        state with { Fixes = [.. state.Fixes, new FixRecord(time, step.Id, step.Title, "marked as done", false)] };

    /// <summary>Episodes: problems closer together than <see cref="Episode"/> count once.</summary>
    public static List<DateTimeOffset> Episodes(IEnumerable<DateTimeOffset> times)
    {
        var list = new List<DateTimeOffset>();
        foreach (var t in times.Order())
        {
            if (list.Count == 0 || t - list[^1] > Episode)
            {
                list.Add(t);
            }
        }
        return list;
    }

    /// <summary>
    /// Did the fix work? Uses how often the problem came in the checked period before the fix:
    /// no problems for as long as about three would normally have come means fixed.
    /// </summary>
    public static FixResult Judge(FixRecord fix, IReadOnlyList<DateTimeOffset> episodes, DateTimeOffset since, DateTimeOffset until)
    {
        var before = episodes.Where(t => t >= since && t < fix.Time).ToList();
        var after = episodes.Where(t => t >= fix.Time && t <= until).ToList();
        var hoursBefore = Math.Max(1, (fix.Time - since).TotalHours);
        var hoursSince = Math.Max(0, (until - fix.Time).TotalHours);
        double? gap = before.Count > 0 ? hoursBefore / before.Count : null;
        var label = $"Since \"{fix.Title}\" ({fix.Time.ToLocalTime():d MMM HH:mm}, {Ago(hoursSince)})";
        if (after.Count > 0)
        {
            return new FixResult(fix, FixOutcome.DidNotWork, after.Count, hoursSince, gap,
                $"{label}: {after.Count} black screen(s) or crash(es), the last at {after[^1].ToLocalTime():d MMM HH:mm}. It did not fix the problem.");
        }
        if (gap is null)
        {
            return new FixResult(fix, FixOutcome.Worked, 0, hoursSince, null, $"{label}: no problems.");
        }
        var needed = gap.Value * 3;
        if (hoursSince >= needed)
        {
            return new FixResult(fix, FixOutcome.Worked, 0, hoursSince, gap,
                $"{label}: 0 black screens. Before, one came about every {Hours(gap.Value)}. Looks fixed.");
        }
        return new FixResult(fix, FixOutcome.TooEarly, 0, hoursSince, gap,
            $"{label}: 0 black screens so far. Before, one came about every {Hours(gap.Value)}, so use the PC as usual (also under AI load) for about {Hours(needed - hoursSince)} more to be sure.");
    }

    /// <summary>The next fix to do: the first one in the plan that was not tried yet, or that was tried and did not work.</summary>
    public static FixStep? Next(IReadOnlyList<FixStep> plan, IReadOnlyList<FixRecord> fixes) =>
        plan.FirstOrDefault(step => !fixes.Any(f => f.Id == step.Id));

    private static string Ago(double hours) => hours < 1 ? $"{hours * 60:0} min ago" : hours < 48 ? $"{hours:0.#} h ago" : $"{hours / 24:0} days ago";

    private static string Hours(double hours) => hours < 1 ? $"{Math.Max(1, hours * 60):0} min" : hours < 48 ? string.Create(CultureInfo.InvariantCulture, $"{hours:0.#} h") : $"{hours / 24:0} days";
}
