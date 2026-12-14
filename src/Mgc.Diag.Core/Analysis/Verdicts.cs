using Mgc.Diag.Rules;

namespace Mgc.Diag.Analysis;

/// <summary>Turns the events of one crash into a likely cause, in plain words.</summary>
internal static class Verdicts
{
    internal sealed record Verdict(string Title, string Explanation, string WhatToCheck, Area Area);

    public static Verdict For(IReadOnlyList<(FlaggedEvent Event, CrashRule Rule)> flagged, IReadOnlyList<uint> stopCodes)
    {
        bool Has(string code) => flagged.Any(f => f.Rule.Code == code);
        var areas = flagged.Select(f => f.Rule.Area).ToHashSet();
        var stopAreas = stopCodes.Select(c => StopCodes.Find(c)?.Area).OfType<Area>().ToHashSet();

        if (Has("hardware_fatal") || stopAreas.Contains(Area.Hardware))
        {
            return new("Hardware error made Windows stop",
                "The CPU, memory or motherboard reported an error it could not fix. Unstable overclocks or undervolts are the most common cause, then overheating, then a failing part.",
                RuleCatalog.All.First(r => r.Code == "hardware_fatal").WhatToCheck, Area.Hardware);
        }

        var graphics = areas.Contains(Area.Graphics) || stopAreas.Contains(Area.Graphics);
        if (graphics && Has("power_cut"))
        {
            return new("Graphics card problem, then the PC lost power or froze",
                "The graphics card stopped responding and then the PC went down without a bluescreen. This pattern, especially under full GPU load, often means the GPU is not getting enough power (power supply or cables) or is overheating. A faulty driver or GPU overclock can also do it.",
                "First check the power supply and GPU power cables (separate cables, fully seated), then GPU temperatures under load, then do a clean driver reinstall and remove any GPU overclock.",
                Area.Graphics);
        }
        if (graphics)
        {
            var crashed = Has("bluescreen") || Has("bluescreen_restart");
            return new(crashed ? "Graphics card crash (bluescreen)" : "Graphics card stopped responding (black screen)",
                "The graphics card stopped responding. Windows tried to reset it" + (crashed ? " and failed, so it crashed." : ", which shows as a black screen or flicker.") +
                " Common causes: the graphics driver, GPU overheating, a GPU overclock or undervolt, or not enough power to the GPU.",
                RuleCatalog.All.First(r => r.Code == "gpu_driver_reset").WhatToCheck, Area.Graphics);
        }

        if (stopCodes.Count > 0)
        {
            var code = stopCodes[0];
            var known = StopCodes.Find(code);
            return new("Bluescreen: " + StopCodes.Describe(code),
                known is null ? "Windows crashed with a stop code this program does not know yet." : "Windows crashed because " + known.Meaning + ".",
                areaAdvice(known?.Area ?? Area.Bluescreen), known?.Area ?? Area.Bluescreen);
        }

        if (Has("power_cut"))
        {
            var rule = RuleCatalog.All.First(r => r.Code == "power_cut");
            return new("PC lost power or froze completely", rule.Explanation, rule.WhatToCheck, Area.Power);
        }

        return new("Unexpected restart",
            "Windows was not shut down properly, and nothing else was logged that says why.",
            "If it happens again, note what the PC was doing. Check temperatures and the power supply.", Area.Shutdown);

        static string areaAdvice(Area area) => area switch
        {
            Area.Memory => "Turn off XMP/EXPO in the BIOS to test, then test the RAM sticks one at a time. Update drivers.",
            Area.Disk => "Check the disk's health (SMART), reseat its cable or the M.2 SSD, and run chkdsk.",
            Area.Cpu => "Set the CPU back to default settings in the BIOS (no overclock or undervolt) and update the BIOS.",
            Area.Graphics => "Clean reinstall of the graphics driver; check GPU temperatures and power.",
            _ => "Update the driver the crash points to (chipset, graphics, network, storage) and check for Windows updates.",
        };
    }
}
