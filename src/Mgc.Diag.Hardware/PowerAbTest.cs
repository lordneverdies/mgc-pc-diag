using System.Runtime.Versioning;
using Mgc.Diag.Checks;

namespace Mgc.Diag.Hardware;

/// <summary>
/// Power-limit A/B test: runs the AI stress test at full power; if the card fails, lowers the
/// power limit (for example to 75 %) and runs the same test again, then always puts the limit
/// back. If the card only survives with less power, the fault is power delivery (cable, power
/// supply, or the card's own power stage).
/// </summary>
[SupportedOSPlatform("windows")]
public static class PowerAbTest
{
    public static Task<(CheckSection Section, List<CauseHint> Hints)> RunAsync(int percent, TimeSpan each, IProgress<string>? progress = null, CancellationToken cancel = default)
        => Task.Run(() => RunCore(Math.Clamp(percent, 50, 95), each, progress, cancel), CancellationToken.None);

    private static async Task<(CheckSection, List<CauseHint>)> RunCore(int percent, TimeSpan each, IProgress<string>? progress, CancellationToken cancel)
    {
        const string title = "Power-limit A/B test";
        if (!SmartReader.IsAdmin())
        {
            return (new CheckSection("gpu_ab", title, [new CheckItem("Result", "not run: start the program as administrator (needed to change the power limit)", CheckState.Info)], []), []);
        }
        using var nvml = Nvml.Open();
        var limits = nvml?.PowerLimits();
        if (nvml is null || limits is null)
        {
            return (new CheckSection("gpu_ab", title, [new CheckItem("Result", "not run: needs an NVIDIA card with a readable power limit", CheckState.Info)], []), []);
        }
        var (original, deflt, min, _) = limits.Value;
        var items = new List<CheckItem> { new("Card", nvml.Name), new("Power limit now", $"{original:0} W (default {deflt:0} W)") };
        var hints = new List<CauseHint>();
        var notes = new List<string>();

        PowerCap.Suspend(true);
        try
        {
            return await RunAb(nvml, percent, each, progress, cancel, original, deflt, min, items, hints, notes).ConfigureAwait(false);
        }
        finally
        {
            nvml.SetPowerLimit(original);
            PowerCap.Suspend(false);
        }
    }

    private static async Task<(CheckSection, List<CauseHint>)> RunAb(Nvml nvml, int percent, TimeSpan each, IProgress<string>? progress, CancellationToken cancel,
        float original, float deflt, float min, List<CheckItem> items, List<CauseHint> hints, List<string> notes)
    {
        const string title = "Power-limit A/B test";
        if (original < deflt - 1 && nvml.SetPowerLimit(deflt) == 0)
        {
            notes.Add($"Your {original:0} W cap was lifted to the default {deflt:0} W for part A, and put back afterwards.");
        }
        var full = await GpuStress.RunAsync(each, progress, cancel, "A: full power").ConfigureAwait(false);
        items.Add(new CheckItem("A: full power", full.Section.Items.FirstOrDefault(i => i.Name == "Result")?.Value ?? "?", full.Failed || full.WrongResults ? CheckState.Problem : CheckState.Ok));
        if (full.AtFailure is not null)
        {
            items.Add(new CheckItem("A: at the failure", full.AtFailure, CheckState.Problem));
        }
        if (!full.Ran || cancel.IsCancellationRequested)
        {
            return (new CheckSection("gpu_ab", title, items, ["Stopped before the comparison could run."]), full.Hints);
        }
        if (!full.Failed && !full.WrongResults)
        {
            items.Add(new CheckItem("Result", "could not reproduce the fault at full power, so there is nothing to compare", CheckState.Info,
                "Run it again with a longer time (20 or 30 minutes), or start the black box and use your AI program normally; it will record the next failure."));
            hints.AddRange(full.Hints);
            return (new CheckSection("gpu_ab", title, items, notes), hints);
        }

        var target = Math.Max(min, deflt * percent / 100f);
        CheckSection section;
        StressOutcome? reduced = null;
        try
        {
            CrashLog.Step($"A/B test: power limit {original:0} W -> {target:0} W");
            var set = nvml.SetPowerLimit(target);
            if (set != 0)
            {
                items.Add(new CheckItem("Result", $"could not lower the power limit (NVIDIA error {set})", CheckState.Info));
                return (new CheckSection("gpu_ab", title, items, notes), full.Hints);
            }
            progress?.Report($"Power limit lowered to {target:0} W ({percent} %). Waiting for the card to cool down...");
            await Task.Delay(TimeSpan.FromSeconds(30), cancel).ConfigureAwait(false);
            reduced = await GpuStress.RunAsync(each, progress, cancel, $"B: {percent} % power").ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            var back = nvml.SetPowerLimit(original);
            CrashLog.Step($"A/B test: power limit back to {original:0} W, result {back}");
            notes.Add(back == 0
                ? $"The power limit was put back to {original:0} W."
                : $"Could not put the power limit back (error {back}); it returns to {original:0} W at the next restart.");
        }

        if (reduced is null)
        {
            section = new CheckSection("gpu_ab", title, items, notes);
            return (section, full.Hints);
        }
        var bFailed = reduced.Failed || reduced.WrongResults;
        items.Add(new CheckItem($"B: {percent} % power ({target:0} W)", reduced.Section.Items.FirstOrDefault(i => i.Name == "Result")?.Value ?? "?", bFailed ? CheckState.Problem : CheckState.Ok));
        if (!bFailed && !reduced.Section.Items.Any(i => i.State == CheckState.Info && i.Name == "Result"))
        {
            var hot = full.MaxTempC is >= 85;
            items.Add(new CheckItem("Result", "the card fails at full power but is stable with less power", CheckState.Problem,
                hot
                    ? "Less power also means less heat, and the card was hot at the failure: clean the cooler and improve the case airflow; if it stays the same, check the 12V-2x6 cable and power supply."
                    : "The card was not hot, so the fault is the power delivery: check that the 12V-2x6 plug is fully in at both ends, try another cable straight from the power supply, and check the power supply (an RTX 5090 needs a good 1000 W+ ATX 3.1 unit). Until then, keeping the power limit at " + percent + " % is a safe workaround."));
            if (hot)
            {
                hints.Add(new CauseHint(GpuCause.Heat, 3, $"Stable at {percent} % power, crashed at full power while hot ({full.MaxTempC:0} °C)."));
                hints.Add(new CauseHint(GpuCause.Power, 3, $"Stable at {percent} % power, crashed at full power."));
            }
            else
            {
                hints.Add(new CauseHint(GpuCause.Power, 6, $"Stable at {percent} % power, crashed at full power with normal temperatures."));
            }
        }
        else if (bFailed)
        {
            items.Add(new CheckItem("Result", "the card fails even with less power", CheckState.Problem,
                "Power is probably not the cause. Do a clean driver install (DDU, then the newest or the previous NVIDIA driver), run the video memory test, and if it keeps failing at stock settings, the card should go back under warranty."));
            hints.Add(new CauseHint(GpuCause.Driver, 3, $"Crashed both at full power and at {percent} % power."));
            hints.Add(new CauseHint(GpuCause.Vram, 1, $"Crashed both at full power and at {percent} % power."));
        }
        notes.Add("A Windows restart always resets the power limit to the card's default.");
        return (new CheckSection("gpu_ab", title, items, notes), hints);
    }
}
