using System.Globalization;

namespace Mgc.Diag.Checks;

/// <summary>DPC/ISR times of one driver during the stutter check.</summary>
public sealed record DriverLatency(string Driver, long Dpcs, long Isrs, double MaxDpcUs, double MaxIsrUs, double TotalMs);

/// <summary>Adds up DPC and ISR durations per driver.</summary>
public sealed class LatencyStats
{
    private sealed class Acc
    {
        public long Dpcs, Isrs;
        public double MaxDpc, MaxIsr, Total;
    }

    private readonly Dictionary<string, Acc> _by = new(StringComparer.OrdinalIgnoreCase);

    public long Events { get; private set; }

    public void Add(string driver, bool isr, double microseconds)
    {
        if (microseconds < 0 || microseconds > 1_000_000)
        {
            return; // clock mix-up, not a real duration
        }
        Events++;
        if (!_by.TryGetValue(driver, out var a))
        {
            _by[driver] = a = new Acc();
        }
        a.Total += microseconds / 1000;
        if (isr)
        {
            a.Isrs++;
            a.MaxIsr = Math.Max(a.MaxIsr, microseconds);
        }
        else
        {
            a.Dpcs++;
            a.MaxDpc = Math.Max(a.MaxDpc, microseconds);
        }
    }

    public IReadOnlyList<DriverLatency> Drivers =>
        _by.Select(kv => new DriverLatency(kv.Key, kv.Value.Dpcs, kv.Value.Isrs, kv.Value.MaxDpc, kv.Value.MaxIsr, kv.Value.Total))
            .OrderByDescending(d => Math.Max(d.MaxDpcUs, d.MaxIsrUs)).ToList();

    /// <summary>
    /// Thresholds as used by LatencyMon: under 500 µs is fine for games and audio, 500-2000 µs can
    /// give small stutters and audio crackles, over 2000 µs gives clear stutters.
    /// </summary>
    public CheckSection Evaluate(TimeSpan duration)
    {
        var items = new List<CheckItem>();
        foreach (var d in Drivers.Take(10))
        {
            var worst = Math.Max(d.MaxDpcUs, d.MaxIsrUs);
            var state = worst >= 2000 ? CheckState.Problem : worst >= 500 ? CheckState.Warning : CheckState.Ok;
            items.Add(new CheckItem(d.Driver,
                string.Create(CultureInfo.InvariantCulture, $"longest {worst:0} µs ({d.Dpcs:N0} DPCs, {d.Isrs:N0} interrupts, {d.TotalMs / duration.TotalSeconds:0.0} ms per second)"),
                state, state == CheckState.Ok ? null : Advice(d.Driver)));
        }
        var notes = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"Measured {Events:N0} driver calls over {duration.TotalSeconds:0} seconds. Drivers that take a long time block the CPU core they run on, which gives stutters, audio crackles and input lag."),
            "Run it while the problem happens (in a game, with Wi-Fi and sound in use) for the best result.",
        };
        if (Events == 0)
        {
            notes.Insert(0, "No driver activity was recorded. Windows may not allow the measurement on this PC.");
        }
        return new CheckSection("stutter", "Stutter check (driver latency)", items, notes);
    }

    public static string Advice(string driver) => driver.ToLowerInvariant() switch
    {
        "nvlddmkm.sys" => "NVIDIA graphics driver: clean reinstall (DDU), and on laptops check the power plan and that the charger is plugged in.",
        "dxgkrnl.sys" => "Windows graphics: update the graphics driver; try turning hardware-accelerated GPU scheduling off.",
        var d when d.StartsWith("amdkm", StringComparison.Ordinal) => "AMD graphics driver: clean reinstall (DDU).",
        var d when d.StartsWith("netwtw", StringComparison.Ordinal) || d.StartsWith("rtwlan", StringComparison.Ordinal) || d.StartsWith("athw", StringComparison.Ordinal) || d == "ndis.sys" || d == "tcpip.sys" =>
            "Network driver: update the Wi-Fi/Ethernet driver; in the adapter's advanced settings turn off power saving. Using a cable instead of Wi-Fi often fixes it.",
        "acpi.sys" => "ACPI (power management, often the laptop battery): update the BIOS and chipset driver; try the High performance power plan.",
        "storport.sys" or "stornvme.sys" or "storahci.sys" => "Storage driver: update SSD firmware and the chipset/storage driver.",
        "usbport.sys" or "usbxhci.sys" or "ucx01000.sys" => "USB: unplug USB devices one at a time to find the one causing it; update the chipset driver.",
        "hdaudbus.sys" or "portcls.sys" or "rtkvhd64.sys" => "Sound driver: update the audio driver from the PC maker.",
        "wdf01000.sys" => "A driver built on Windows' driver framework: often a chipset, Bluetooth or USB driver. Update the chipset driver.",
        _ => "Update or reinstall the driver, or the software or device it belongs to.",
    };
}
