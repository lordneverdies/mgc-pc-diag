using System.Globalization;

namespace Mgc.Diag.Checks;

/// <summary>Readings of the GPU power connector and the power supply's 12V, at idle and under load.</summary>
/// <param name="PinVolts">Per-pin voltage under load (only some cards report it, e.g. ASUS ROG Astral).</param>
/// <param name="PinAmps">Per-pin current under load, the highest seen for each pin.</param>
public sealed record ConnectorFacts(
    string Card,
    string Maker,
    IReadOnlyList<float> PinVolts,
    IReadOnlyList<float> PinAmps,
    float? Rail12VIdle,
    float? Rail12VLoadMin,
    float? PowerIdleW,
    float? PowerLoadMaxW,
    float? PowerLimitW,
    ulong ReasonsUnderLoad,
    bool LoadRan);

public static class ConnectorCheck
{
    /// <summary>The card maker from the PCI subsystem vendor id (low 16 bits of the subsystem id).</summary>
    public static string Maker(uint subsystem) => (subsystem & 0xFFFF) switch
    {
        0x1043 => "ASUS",
        0x1462 => "MSI",
        0x1458 => "Gigabyte",
        0x10DE => "NVIDIA (Founders Edition)",
        0x19DA => "Zotac",
        0x3842 => "EVGA",
        0x1569 => "Palit",
        0x10B0 => "Gainward",
        0x1B4C => "KFA2/Galax",
        0x7377 => "Colorful",
        0x196E => "PNY",
        0x1849 => "ASRock",
        0x148C => "PowerColor",
        0x1DA2 => "Sapphire",
        0x1682 => "XFX",
        0x0000 => "unknown",
        var v => "maker 0x" + v.ToString("X4", CultureInfo.InvariantCulture),
    };

    public static (CheckSection Section, List<CauseHint> Hints) Evaluate(ConnectorFacts f)
    {
        var items = new List<CheckItem>();
        var notes = new List<string>();
        var hints = new List<CauseHint>();
        items.Add(new CheckItem("Card", $"{f.Card} ({f.Maker})"));

        if (f.PinAmps.Count > 0)
        {
            var total = f.PinAmps.Sum();
            var avg = total / f.PinAmps.Count;
            var max = f.PinAmps.Max();
            var min = f.PinAmps.Min();
            var spread = avg > 0.5 ? max / avg : 1;
            for (var i = 0; i < f.PinAmps.Count; i++)
            {
                var v = i < f.PinVolts.Count ? $", {f.PinVolts[i]:0.00} V" : "";
                var a = f.PinAmps[i];
                var state = a > 9.2 ? CheckState.Problem : avg > 0.5 && a > avg * 1.5 ? CheckState.Warning : CheckState.Ok;
                items.Add(new CheckItem($"Pin {i + 1}", string.Create(CultureInfo.InvariantCulture, $"{a:0.0} A{v}"), state));
            }
            var unbalanced = f.LoadRan && avg > 2 && (spread > 1.5 || max > 9.2 || min < avg * 0.4);
            items.Add(new CheckItem("Pin balance under load", string.Create(CultureInfo.InvariantCulture, $"highest {max:0.0} A, lowest {min:0.0} A, average {avg:0.0} A"),
                unbalanced ? CheckState.Problem : CheckState.Ok,
                unbalanced ? "The current is not shared evenly between the 12V pins. A pin with much more current overheats, and a pin with almost none has a bad contact. Turn the PC off, unplug the 12V-2x6 at both ends, check for melted or brown pins, then plug it back in fully (it must click, no gap). If it stays uneven, replace the cable." : null));
            if (unbalanced)
            {
                hints.Add(new CauseHint(GpuCause.Power, 6, $"The 12V-2x6 pins share the current unevenly under load ({min:0.0}-{max:0.0} A)."));
            }
            if (f.PinVolts.Count > 0)
            {
                var vmin = f.PinVolts.Min();
                var vmax = f.PinVolts.Max();
                var sag = vmin < 11.4;
                items.Add(new CheckItem("Pin voltage under load", string.Create(CultureInfo.InvariantCulture, $"{vmin:0.00}-{vmax:0.00} V"),
                    sag ? CheckState.Problem : vmax - vmin > 0.15 ? CheckState.Warning : CheckState.Ok,
                    sag ? "The 12V at the card drops below 11.4 V under load: the power supply or cable cannot hold the voltage." : vmax - vmin > 0.15 ? "The pins show different voltages: one contact has more resistance than the others." : null));
                if (sag)
                {
                    hints.Add(new CauseHint(GpuCause.Power, 5, $"12V at the card's connector dropped to {vmin:0.00} V under load."));
                }
            }
        }
        else
        {
            items.Add(new CheckItem("Per-pin readings", "this card does not report them", CheckState.Info));
            notes.Add("Only a few cards (for example ASUS ROG Astral) measure each 12V-2x6 pin. For other cards, a clamp meter on each wire under load, or a WireView-type adapter, shows the same.");
        }

        if (f.Rail12VIdle is { } idle && f.Rail12VLoadMin is { } load)
        {
            var drop = idle - load;
            var bad = load < 11.4 || drop > 0.35;
            items.Add(new CheckItem("Power supply 12V (motherboard sensor)", string.Create(CultureInfo.InvariantCulture, $"{idle:0.00} V idle, {load:0.00} V lowest under load"),
                bad ? CheckState.Warning : CheckState.Ok,
                bad ? "The 12V from the power supply sags a lot under GPU load. The motherboard sensor is not very precise, but together with GPU resets this points to the power supply." : null));
            if (bad)
            {
                hints.Add(new CauseHint(GpuCause.Power, 3, $"The power supply's 12V dropped from {idle:0.00} V to {load:0.00} V under GPU load."));
            }
            notes.Add("The motherboard's 12V reading is approximate (±0.1-0.2 V), but a large drop under load is still a useful sign.");
        }
        else if (f.LoadRan)
        {
            notes.Add("The motherboard does not report the power supply's 12V here (run as administrator; some boards never show it).");
        }

        if (f.PowerLoadMaxW is { } pw)
        {
            items.Add(new CheckItem("GPU power under load", string.Create(CultureInfo.InvariantCulture, $"up to {pw:0} W") + (f.PowerLimitW is { } lim ? $" (limit {lim:0} W)" : "")));
        }
        if ((f.ReasonsUnderLoad & 0x80) != 0)
        {
            items.Add(new CheckItem("Power brake signal", "seen under load", CheckState.Problem,
                "The card received a power brake: the power supply or the connector's sense pins told it to cut power. Check the cable and plug, and the power supply."));
            hints.Add(new CauseHint(GpuCause.Power, 5, "The card received a power brake signal under load."));
        }
        if (!f.LoadRan)
        {
            notes.Add("Readings at idle only. Run the check with load to see what happens at full power.");
        }
        notes.Add("Always: plug the 12V-2x6 in fully at both ends (it clicks, no gap), no sharp bend within 3-4 cm of the plug, no adapters or extensions, and a cable that came with the power supply.");
        return (new CheckSection("gpu_connector", "12V-2x6 power connector", items, notes), hints);
    }
}
