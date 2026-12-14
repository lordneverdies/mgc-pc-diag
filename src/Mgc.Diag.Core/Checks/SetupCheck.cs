using System.Globalization;
using System.Text.RegularExpressions;

namespace Mgc.Diag.Checks;

public sealed record DisplayFacts(string Name, int Width, int Height, int CurrentHz, int MaxHz);

/// <summary>Facts about Windows settings that matter for gaming. Null means "could not read".</summary>
public sealed record SetupFacts(
    bool IsLaptop,
    IReadOnlyList<DisplayFacts> Displays,
    int RamGeneration,
    int RamMts,
    int RamModules,
    string? PowerPlan,
    bool? GameMode,
    bool? Hags,
    IReadOnlyList<string> PendingReboot,
    long? SystemDriveFreeBytes,
    long? SystemDriveBytes,
    TimeSpan Uptime,
    bool? OnBattery);

/// <summary>Turns <see cref="SetupFacts"/> into plain advice.</summary>
public static partial class SetupCheck
{
    /// <summary>Reads the plan name from <c>powercfg /getactivescheme</c> output.</summary>
    public static string? ParsePowerPlan(string output)
    {
        var m = PlanName().Match(output);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    [GeneratedRegex(@"\(([^()]+)\)\s*\*?\s*$", RegexOptions.Multiline)]
    private static partial Regex PlanName();

    /// <summary>Standard (JEDEC) speeds that RAM runs at when XMP/EXPO is off.</summary>
    public static bool LooksLikeDefaultSpeed(int generation, int mts) => generation switch
    {
        4 => mts is > 0 and <= 2666,
        5 => mts is > 0 and <= 4800,
        _ => false,
    };

    public static CheckSection Evaluate(SetupFacts f)
    {
        var items = new List<CheckItem>();
        foreach (var d in f.Displays)
        {
            var low = d.MaxHz > d.CurrentHz && d.MaxHz >= 75;
            items.Add(new CheckItem($"Screen {d.Name}", $"{d.Width}x{d.Height} at {d.CurrentHz} Hz" + (d.MaxHz > d.CurrentHz ? $" (can do {d.MaxHz} Hz)" : ""),
                low ? CheckState.Warning : CheckState.Ok,
                low ? $"The screen runs slower than it can. Settings > System > Display > Advanced display > Choose a refresh rate: {d.MaxHz} Hz. On a desktop, use DisplayPort or the cable that came with the monitor." : null));
        }

        if (f.RamMts > 0)
        {
            var gen = f.RamGeneration > 0 ? $"DDR{f.RamGeneration} " : "";
            var slow = !f.IsLaptop && LooksLikeDefaultSpeed(f.RamGeneration, f.RamMts);
            items.Add(new CheckItem("RAM speed", $"{gen}{f.RamMts} MT/s, {f.RamModules} module(s)",
                slow ? CheckState.Warning : CheckState.Ok,
                slow ? "The RAM runs at its basic speed, so XMP (Intel) or EXPO (AMD) is probably off in the BIOS. Turning it on often gives more FPS. If the PC crashes after that, turn it back off." : null));
            if (f.RamModules == 1 && !f.IsLaptop)
            {
                items.Add(new CheckItem("RAM channels", "one module (single channel)", CheckState.Warning,
                    "With one stick the RAM runs in single channel, which costs FPS in many games. Two matching sticks are better."));
            }
        }

        if (f.PowerPlan is { } plan)
        {
            var saver = plan.Contains("saver", StringComparison.OrdinalIgnoreCase) || plan.Contains("economizor", StringComparison.OrdinalIgnoreCase);
            items.Add(new CheckItem("Power plan", plan, saver ? CheckState.Warning : CheckState.Ok,
                saver ? "Power saver slows the PC down. Choose Balanced or High performance (Control Panel > Power Options)." : null));
        }
        if (f.OnBattery == true)
        {
            items.Add(new CheckItem("Power source", "on battery", CheckState.Warning, "Laptops run their graphics card much slower on battery. Plug in the charger for gaming."));
        }
        if (f.GameMode is { } gm)
        {
            items.Add(new CheckItem("Game Mode", gm ? "on" : "off", gm ? CheckState.Ok : CheckState.Warning,
                gm ? null : "Turn it on in Settings > Gaming > Game Mode. It stops Windows Update and background work from interrupting games."));
        }
        if (f.Hags is { } h)
        {
            items.Add(new CheckItem("Hardware-accelerated GPU scheduling", h ? "on" : "off", CheckState.Info,
                h ? "If you get black screens or stutters, try turning it off (Settings > Display > Graphics > Change default graphics settings) and restart." : "Needed for DLSS Frame Generation. Turn on in Settings > Display > Graphics."));
        }
        if (f.PendingReboot.Count > 0)
        {
            items.Add(new CheckItem("Restart needed", string.Join(", ", f.PendingReboot), CheckState.Warning,
                "Windows is waiting for a restart to finish installing updates or drivers. Restart before testing or gaming."));
        }
        if (f.SystemDriveFreeBytes is { } free && f.SystemDriveBytes is { } size and > 0)
        {
            var gb = free / 1e9;
            var pct = 100.0 * free / size;
            var low = gb < 20 || pct < 10;
            items.Add(new CheckItem("Free space on C:", string.Create(CultureInfo.InvariantCulture, $"{gb:0} GB ({pct:0}%)"), gb < 10 ? CheckState.Problem : low ? CheckState.Warning : CheckState.Ok,
                low ? "Windows needs free space for updates, the page file and crash reports. Free up space or move games to another disk." : null));
        }
        var days = f.Uptime.TotalDays;
        items.Add(new CheckItem("Time since last restart", days >= 1 ? $"{days:0} day(s)" : $"{f.Uptime.TotalHours:0} hour(s)", days >= 14 ? CheckState.Warning : CheckState.Ok,
            days >= 14 ? "Restart now and then: Fast Startup means \"Shut down\" does not fully restart Windows, so problems can build up." : null));
        return new CheckSection("setup", "Gaming setup", items, []);
    }
}
