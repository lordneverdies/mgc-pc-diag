using System.Buffers.Binary;
using System.Globalization;

namespace Mgc.Diag.Checks;

/// <summary>One SATA SMART attribute.</summary>
public sealed record SmartAttribute(byte Id, byte Current, byte Worst, ulong Raw)
{
    public string Name => Id switch
    {
        5 => "Reallocated sectors",
        9 => "Power-on hours",
        12 => "Power cycles",
        177 => "Wear leveling count",
        187 => "Reported uncorrectable errors",
        188 => "Command timeouts",
        190 or 194 => "Temperature",
        196 => "Reallocation events",
        197 => "Pending sectors",
        198 => "Uncorrectable sectors",
        199 => "Cable (CRC) errors",
        231 => "SSD life left",
        233 => "Media wearout",
        241 => "Total written (LBAs)",
        _ => "Attribute " + Id.ToString(CultureInfo.InvariantCulture),
    };
}

/// <summary>The NVMe "SMART / Health Information" log page (log id 2), the SSD's own health record.</summary>
public sealed record NvmeHealth(
    byte CriticalWarning,
    int TemperatureC,
    int AvailableSparePercent,
    int SpareThresholdPercent,
    int PercentUsed,
    double TerabytesRead,
    double TerabytesWritten,
    ulong PowerCycles,
    ulong PowerOnHours,
    ulong UnsafeShutdowns,
    ulong MediaErrors,
    ulong ErrorLogEntries);

/// <summary>Health data of one disk, from SATA SMART or the NVMe health log.</summary>
public sealed record DiskSmart(string Disk, IReadOnlyList<SmartAttribute>? Ata, NvmeHealth? Nvme);

public static class DiskSmartParser
{
    /// <summary>
    /// The 512-byte SMART data block of a SATA disk (as returned by MSStorageDriver_ATAPISmartData
    /// VendorSpecific): a 2-byte version, then 30 attributes of 12 bytes each.
    /// </summary>
    public static IReadOnlyList<SmartAttribute> ParseAta(ReadOnlySpan<byte> data)
    {
        var list = new List<SmartAttribute>();
        for (var i = 0; i < 30; i++)
        {
            var o = 2 + i * 12;
            if (o + 12 > data.Length)
            {
                break;
            }
            var id = data[o];
            if (id == 0)
            {
                continue;
            }
            ulong raw = 0;
            for (var b = 5; b >= 0; b--)
            {
                raw = (raw << 8) | data[o + 5 + b];
            }
            list.Add(new SmartAttribute(id, data[o + 3], data[o + 4], raw));
        }
        return list;
    }

    /// <summary>The 512-byte NVMe SMART / Health log page.</summary>
    public static NvmeHealth ParseNvme(ReadOnlySpan<byte> log)
    {
        static ulong U64(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64LittleEndian(s[o..]); // low half of the 128-bit counters
        var kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log[1..]);
        const double unit = 512_000; // "data units" are thousands of 512-byte blocks
        return new NvmeHealth(
            log[0],
            kelvin > 0 ? kelvin - 273 : 0,
            log[3],
            log[4],
            log[5],
            U64(log, 32) * unit / 1e12,
            U64(log, 48) * unit / 1e12,
            U64(log, 112),
            U64(log, 128),
            U64(log, 144),
            U64(log, 160),
            U64(log, 176));
    }

    public static CheckSection Evaluate(IReadOnlyList<DiskSmart> disks, string? problem)
    {
        var items = new List<CheckItem>();
        foreach (var d in disks)
        {
            if (d.Nvme is { } n)
            {
                items.AddRange(Nvme(d.Disk, n));
            }
            else if (d.Ata is { } a)
            {
                items.AddRange(Ata(d.Disk, a));
            }
        }
        var notes = new List<string>();
        if (disks.Count == 0 && problem is null)
        {
            notes.Add("No disk returned health data. USB disks and some RAID setups do not share it.");
        }
        return new CheckSection("smart", "Disk health (SMART)", items, notes, problem);
    }

    private static IEnumerable<CheckItem> Nvme(string disk, NvmeHealth n)
    {
        var warn = n.CriticalWarning;
        yield return new CheckItem(disk + ": SSD warnings", warn == 0 ? "none" : Warnings(warn), warn == 0 ? CheckState.Ok : CheckState.Problem,
            warn == 0 ? null : "The SSD itself reports a problem. Back up your data now and plan to replace it.");
        yield return new CheckItem(disk + ": life used", $"{n.PercentUsed}%", n.PercentUsed >= 100 ? CheckState.Problem : n.PercentUsed >= 80 ? CheckState.Warning : CheckState.Ok,
            n.PercentUsed >= 80 ? "The SSD is near the end of its rated life. Back up and plan a replacement." : null);
        yield return new CheckItem(disk + ": spare blocks", $"{n.AvailableSparePercent}% (alarm below {n.SpareThresholdPercent}%)",
            n.AvailableSparePercent <= n.SpareThresholdPercent ? CheckState.Problem : n.AvailableSparePercent < 50 ? CheckState.Warning : CheckState.Ok,
            n.AvailableSparePercent < 50 ? "The SSD has used many of its spare blocks to replace worn ones. Back up and plan a replacement." : null);
        yield return new CheckItem(disk + ": media errors", n.MediaErrors.ToString(CultureInfo.InvariantCulture), n.MediaErrors > 0 ? CheckState.Problem : CheckState.Ok,
            n.MediaErrors > 0 ? "The SSD could not read some data. Back up now and run the disk test." : null);
        yield return new CheckItem(disk + ": temperature", $"{n.TemperatureC} °C", n.TemperatureC >= 70 ? CheckState.Warning : CheckState.Ok,
            n.TemperatureC >= 70 ? "Hot for an SSD. Add a heatsink or airflow over the M.2 slot." : null);
        yield return new CheckItem(disk + ": unsafe shutdowns", n.UnsafeShutdowns.ToString(CultureInfo.InvariantCulture), CheckState.Info);
        yield return new CheckItem(disk + ": power-on time", $"{n.PowerOnHours:N0} h, written {n.TerabytesWritten:0.0} TB");
    }

    private static string Warnings(byte w)
    {
        var parts = new List<string>();
        if ((w & 1) != 0) parts.Add("spare blocks low");
        if ((w & 2) != 0) parts.Add("temperature out of range");
        if ((w & 4) != 0) parts.Add("reliability degraded");
        if ((w & 8) != 0) parts.Add("read-only mode");
        if ((w & 16) != 0) parts.Add("backup power failed");
        return parts.Count == 0 ? $"0x{w:X2}" : string.Join(", ", parts);
    }

    private static IEnumerable<CheckItem> Ata(string disk, IReadOnlyList<SmartAttribute> a)
    {
        SmartAttribute? Get(byte id) => a.FirstOrDefault(x => x.Id == id);
        foreach (var (id, advice) in new (byte, string)[]
                 {
                     (5, "The disk has replaced bad sectors. A few is OK; a growing number means it is failing. Back up your data."),
                     (197, "Sectors waiting to be checked because they could not be read. The disk may be failing; back up your data."),
                     (198, "Sectors that could not be read or fixed. The disk is failing; back up your data and replace it."),
                     (187, "Errors the disk could not correct. Back up your data and watch this number."),
                 })
        {
            if (Get(id) is { } x)
            {
                var raw = x.Raw & 0xFFFFFFFF;
                yield return new CheckItem($"{disk}: {x.Name}", raw.ToString(CultureInfo.InvariantCulture),
                    raw == 0 ? CheckState.Ok : id is 198 or 197 || raw > 50 ? CheckState.Problem : CheckState.Warning, raw == 0 ? null : advice);
            }
        }
        if (Get(199) is { } crc)
        {
            var raw = crc.Raw & 0xFFFFFFFF;
            yield return new CheckItem($"{disk}: {crc.Name}", raw.ToString(CultureInfo.InvariantCulture), raw == 0 ? CheckState.Ok : CheckState.Warning,
                raw == 0 ? null : "Errors on the SATA cable. Replace the SATA cable or use another port.");
        }
        if ((Get(231) ?? Get(233) ?? Get(177)) is { } life)
        {
            yield return new CheckItem($"{disk}: life left (estimate)", $"{life.Current}%", life.Current <= 10 ? CheckState.Problem : life.Current <= 25 ? CheckState.Warning : CheckState.Ok,
                life.Current <= 25 ? "The SSD is near the end of its rated life. Back up and plan a replacement." : null);
        }
        if ((Get(194) ?? Get(190)) is { } t)
        {
            var c = (int)(t.Raw & 0xFF);
            yield return new CheckItem($"{disk}: temperature", $"{c} °C", c >= 60 ? CheckState.Warning : CheckState.Ok, c >= 60 ? "Hot for a disk. Improve case airflow." : null);
        }
        if (Get(9) is { } h)
        {
            yield return new CheckItem($"{disk}: power-on time", $"{h.Raw & 0xFFFFFFFF:N0} h");
        }
    }
}
