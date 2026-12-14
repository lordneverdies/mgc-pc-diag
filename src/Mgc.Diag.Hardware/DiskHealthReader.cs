using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Mgc.Diag.Testing;

namespace Mgc.Diag.Hardware;

/// <summary>Disk health from Windows' storage management (the same data as Settings > Storage > Disks).</summary>
[SupportedOSPlatform("windows")]
public static class DiskHealthReader
{
    public static IReadOnlyList<DiskHealth> Read()
    {
        var counters = Query("SELECT DeviceId, Temperature, Wear, PowerOnHours, ReadErrorsUncorrected FROM MSFT_StorageReliabilityCounter")
            .ToDictionary(c => Str(c, "DeviceId"), c => c);
        return Query("SELECT DeviceId, FriendlyName, MediaType, BusType, HealthStatus, OperationalStatus FROM MSFT_PhysicalDisk")
            .Select(d =>
            {
                counters.TryGetValue(Str(d, "DeviceId"), out var c);
                return new DiskHealth(
                    Str(d, "FriendlyName"),
                    Num(d, "MediaType") switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "disk" },
                    Num(d, "BusType") switch { 17 => "NVMe", 11 => "SATA", 7 => "USB", 8 => "RAID", 10 => "SAS", _ => "" },
                    Num(d, "HealthStatus") switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => "Unknown" },
                    d["OperationalStatus"] is ushort[] os ? string.Join(",", os) : "",
                    Opt(c, "Temperature") is { } t and > 0 and < 150 ? (int)t : null,
                    Opt(c, "Wear") is { } w && w <= 100 ? (int)w : null,
                    Opt(c, "PowerOnHours") is { } h and > 0 ? h : null,
                    Opt(c, "ReadErrorsUncorrected"));
            })
            .ToList();
    }

    private static List<ManagementBaseObject> Query(string q)
    {
        try
        {
            using var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", q);
            return s.Get().Cast<ManagementBaseObject>().ToList();
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException)
        {
            return []; // the reliability counters need administrator rights
        }
    }

    private static string Str(ManagementBaseObject? o, string n) => o?[n]?.ToString() ?? "";

    private static long Num(ManagementBaseObject o, string n) =>
        long.TryParse(Str(o, n), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1;

    private static long? Opt(ManagementBaseObject? o, string n) =>
        o is not null && long.TryParse(Str(o, n), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
}

/// <summary>Free physical memory, for sizing the RAM test.</summary>
[SupportedOSPlatform("windows")]
public static class MemoryStatus
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    public static long AvailableBytes()
    {
        var s = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref s) ? (long)s.AvailPhys : 0;
    }
}
