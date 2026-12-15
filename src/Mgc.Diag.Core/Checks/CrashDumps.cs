using System.Buffers.Binary;
using System.Text;
using Mgc.Diag.Rules;

namespace Mgc.Diag.Checks;

/// <summary>What one crash dump file says.</summary>
/// <param name="Kind">"Bluescreen" for C:\Windows\Minidump, or the folder name for live kernel reports (WATCHDOG, NDIS...).</param>
/// <param name="Drivers">Driver files named inside the dump, most likely culprit first (best effort).</param>
public sealed record DumpInfo(
    string File,
    string Kind,
    DateTimeOffset Time,
    uint BugCheck,
    ulong[] Parameters,
    int Processors,
    string? Suspect,
    IReadOnlyList<string> Drivers);

/// <summary>
/// Reads the header of Windows kernel crash dumps (bluescreen minidumps and live kernel reports,
/// which are the "GPU hang" reports). These files start with the DUMP_HEADER64 structure
/// ("PAGEDU64"), which holds the stop code, its four parameters and the time.
/// </summary>
public static class CrashDumps
{
    private const int SystemTimeOffset = 0xFA8;

    /// <summary>Graphics and other drivers that are usually the one to blame when they appear in a dump.</summary>
    private static readonly string[] Known =
    [
        "nvlddmkm.sys", "amdkmdag.sys", "amdkmdap.sys", "atikmdag.sys", "atikmpag.sys", "igdkmd64.sys", "igdkmdn64.sys", "igdkmdnd64.sys",
        "rt640x64.sys", "e1d68x64.sys", "netwtw10.sys", "netwtw14.sys", "netwtw08.sys", "rtwlane.sys", "rtwlanu.sys", "athw8x.sys",
        "stornvme.sys", "storport.sys", "iastorac.sys", "iastorvd.sys",
        "vgk.sys", "easyanticheat.sys", "easyanticheat_eos.sys", "bedaisy.sys", "faceit.sys", "eaanticheat.sys",
        "wdfilter.sys", "aswsp.sys", "bdselfpr.sys",
        "nvvad64v.sys", "nvhda64v.sys", "rtkvhd64.sys",
        "dxgkrnl.sys", "dxgmms2.sys", "watchdog.sys",
    ];

    // Always loaded and almost never the real cause; listed last.
    private static readonly HashSet<string> Core = new(StringComparer.OrdinalIgnoreCase)
    {
        "ntoskrnl.exe", "hal.dll", "kdcom.dll", "ci.dll", "cng.sys", "acpi.sys", "wdf01000.sys", "pci.sys", "fltmgr.sys", "ntfs.sys",
        "tcpip.sys", "ndis.sys", "volmgr.sys", "partmgr.sys", "disk.sys", "classpnp.sys", "msrpc.sys", "ksecdd.sys", "clfs.sys",
        "tm.sys", "werkernel.sys", "pshed.sys", "mcupdate_genuineintel.dll", "mcupdate_authenticamd.dll", "bootvid.dll",
    };

    /// <summary>Reads one dump from its bytes (the first part of the file is enough, 4 MB is plenty).</summary>
    public static DumpInfo? Parse(ReadOnlySpan<byte> data, string file, string kind, DateTimeOffset fileTime)
    {
        if (data.Length < 0x1000 || !data[..8].SequenceEqual("PAGEDU64"u8))
        {
            return null;
        }
        var processors = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[0x34..]);
        var code = BinaryPrimitives.ReadUInt32LittleEndian(data[0x38..]);
        var p = new ulong[4];
        for (var i = 0; i < 4; i++)
        {
            p[i] = BinaryPrimitives.ReadUInt64LittleEndian(data[(0x40 + i * 8)..]);
        }
        var ft = (long)BinaryPrimitives.ReadUInt64LittleEndian(data[SystemTimeOffset..]);
        var time = ft > 0 && ft < DateTime.MaxValue.ToFileTimeUtc() ? new DateTimeOffset(DateTime.FromFileTimeUtc(ft)) : fileTime;

        var drivers = DriverNames(data);
        // The order of Known is the order of blame: a card maker's driver before Windows' own graphics parts.
        var suspect = drivers.Where(d => Rank(d) < Known.Length).OrderBy(Rank).FirstOrDefault()
                      ?? SuspectFromCode(code);
        var ordered = drivers.OrderBy(d => Rank(d) < Known.Length ? Rank(d) : Core.Contains(d) ? 2000 : 1000).ToList();
        return new DumpInfo(file, kind, time, code, p, processors, suspect, ordered);
    }

    /// <summary>
    /// Driver file names stored in the dump (UTF-16 text ending in .sys). Small dumps keep a list
    /// of loaded drivers and the drivers on the crashing call stack.
    /// </summary>
    internal static List<string> DriverNames(ReadOnlySpan<byte> data)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ReadOnlySpan<byte> sys = ".\0s\0y\0s\0"u8;
        var start = 0;
        while (start < data.Length)
        {
            var at = data[start..].IndexOf(sys);
            if (at < 0)
            {
                break;
            }
            at += start;
            var b = at;
            while (b >= 2 && IsNameChar(data[b - 2]) && data[b - 1] == 0 && at - b < 120)
            {
                b -= 2;
            }
            if (at - b >= 2)
            {
                var name = Encoding.Unicode.GetString(data[b..(at + sys.Length)]).ToLowerInvariant();
                if (seen.Add(name))
                {
                    found.Add(name);
                }
            }
            start = at + sys.Length;
        }
        return found;
    }

    private static int Rank(string driver)
    {
        var i = Array.FindIndex(Known, k => k.Equals(driver, StringComparison.OrdinalIgnoreCase));
        if (i < 0)
        {
            return int.MaxValue;
        }
        // Windows' graphics parts only point at "a graphics driver"; rank them after everything else known.
        return driver is "dxgkrnl.sys" or "dxgmms2.sys" or "watchdog.sys" ? Known.Length - 1 : i;
    }

    private static bool IsNameChar(byte c) => c is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9' or (byte)'_' or (byte)'-';

    private static string? SuspectFromCode(uint code) => StopCodes.Find(code)?.Area == Area.Graphics ? "graphics driver" : null;

    public static CheckSection Evaluate(IReadOnlyList<DumpInfo> dumps, string? problem, TimeZoneInfo? zone = null, Mgc.Diag.Pc.GpuInfo? graphicsCard = null)
    {
        // A graphics hang dump that names only Windows' graphics parts belongs to the card's own driver.
        if (graphicsCard is { IsNvidia: true })
        {
            dumps = dumps.Select(d => d.Suspect is "watchdog.sys" or "dxgkrnl.sys" or "dxgmms2.sys" or "graphics driver" && StopCodes.Find(d.BugCheck)?.Area == Area.Graphics
                ? d with { Suspect = "nvlddmkm.sys" } : d).ToList();
        }
        zone ??= TimeZoneInfo.Local;
        var items = new List<CheckItem>();
        var notes = new List<string>();
        var blue = dumps.Where(d => d.Kind == "Bluescreen").OrderByDescending(d => d.Time).ToList();
        var live = dumps.Where(d => d.Kind != "Bluescreen").OrderByDescending(d => d.Time).ToList();

        items.Add(new CheckItem("Bluescreen dumps", blue.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), blue.Count > 0 ? CheckState.Warning : CheckState.Ok,
            blue.Count > 0 ? "See the stop codes and drivers below." : null));
        items.Add(new CheckItem("Hang reports (live kernel dumps)", live.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), live.Count > 0 ? CheckState.Warning : CheckState.Ok,
            live.Count > 0 ? "Windows saved these when a device (usually the graphics card) stopped responding and was reset." : null));

        foreach (var g in dumps.GroupBy(d => (d.BugCheck, d.Suspect)).OrderByDescending(g => g.Count()).Take(8))
        {
            var known = StopCodes.Find(g.Key.BugCheck);
            var last = g.Max(d => d.Time);
            items.Add(new CheckItem(
                $"{StopCodes.Describe(g.Key.BugCheck)}",
                $"{g.Count()} time(s), last {TimeZoneInfo.ConvertTime(last, zone):yyyy-MM-dd HH:mm}" + (g.Key.Suspect is { } s ? $", points to {s}" : ""),
                CheckState.Warning,
                (known?.Meaning is { } m ? m + ". " : "") + (g.Key.Suspect is { } s2 ? Advice(s2) : "")));
        }
        foreach (var d in blue.Take(3))
        {
            notes.Add($"{Path.GetFileName(d.File)}: stop {StopCodes.Describe(d.BugCheck)}, parameters {string.Join(" ", d.Parameters.Select(x => "0x" + x.ToString("X", System.Globalization.CultureInfo.InvariantCulture)))}" +
                      (d.Drivers.Count > 0 ? "; drivers in the dump: " + string.Join(", ", d.Drivers.Take(6)) : ""));
        }
        if (dumps.Count > 0)
        {
            notes.Add("A driver named in a dump was loaded at the time; the first one listed is the most likely, not certain, cause. For a full analysis open the dump in WinDbg (free from Microsoft) and run !analyze -v.");
        }
        return new CheckSection("dumps", "Crash dumps (bluescreens and GPU hangs)", items, notes, problem);
    }

    private static string Advice(string suspect) => suspect.ToLowerInvariant() switch
    {
        "nvlddmkm.sys" =>
            "The NVIDIA driver: this does not prove the driver is at fault, only that the NVIDIA card stopped responding. Use the GPU tests to tell power, heat, VRAM and driver apart.",
        "graphics driver" or "dxgkrnl.sys" or "dxgmms2.sys" or "watchdog.sys" =>
            "Clean reinstall of the graphics driver (DDU, then the latest or a known stable version); check GPU temperature, overclocks and power cables.",
        var s when s.StartsWith("amdkm", StringComparison.Ordinal) || s.StartsWith("atikm", StringComparison.Ordinal) =>
            "Clean reinstall of the AMD driver (DDU); check GPU temperature, overclocks and power cables.",
        var s when s.StartsWith("igdkmd", StringComparison.Ordinal) => "Update the Intel graphics driver from Intel or the laptop maker.",
        var s when s.StartsWith("netwtw", StringComparison.Ordinal) || s.StartsWith("rtwlan", StringComparison.Ordinal) || s.StartsWith("rt640", StringComparison.Ordinal) || s.StartsWith("e1d", StringComparison.Ordinal) || s.StartsWith("athw", StringComparison.Ordinal) =>
            "Update the network (Wi-Fi or Ethernet) driver.",
        "vgk.sys" or "easyanticheat.sys" or "easyanticheat_eos.sys" or "bedaisy.sys" or "faceit.sys" or "eaanticheat.sys" =>
            "A game anti-cheat driver: update or reinstall that game, or its anti-cheat.",
        "stornvme.sys" or "storport.sys" or "iastorac.sys" or "iastorvd.sys" => "Update the SSD firmware and the storage/chipset driver; check the disk health.",
        _ => "Update or reinstall the software that installed " + suspect + ".",
    };
}
