using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Mgc.Diag.Pc;

namespace Mgc.Diag.Hardware;

/// <summary>Reads what this PC is from WMI. Any part that fails is left empty; it never throws.</summary>
[SupportedOSPlatform("windows")]
public static class PcInfoReader
{
    public static PcInfo Read()
    {
        var cs = First("SELECT Manufacturer, Model, PCSystemType, TotalPhysicalMemory FROM Win32_ComputerSystem");
        var os = First("SELECT Caption, Version, BuildNumber, LastBootUpTime FROM Win32_OperatingSystem");
        var bios = First("SELECT SMBIOSBIOSVersion, ReleaseDate, SerialNumber FROM Win32_BIOS");
        var board = First("SELECT Manufacturer, Product FROM Win32_BaseBoard");
        var cpu = First("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor");
        var chassis = First("SELECT ChassisTypes FROM Win32_SystemEnclosure");
        var hasBattery = All("SELECT BatteryStatus FROM Win32_Battery").Count > 0;

        var (onCharger, battery) = PowerStatus();
        var isLaptop = Int(cs, "PCSystemType") == 2 || IsPortableChassis(chassis) || hasBattery;

        return new PcInfo(
            Manufacturer: Str(cs, "Manufacturer"),
            Model: Str(cs, "Model"),
            Board: $"{Str(board, "Manufacturer")} {Str(board, "Product")}".Trim(),
            Serial: Str(bios, "SerialNumber"),
            IsLaptop: isLaptop,
            OnCharger: hasBattery ? onCharger : null,
            BatteryPercent: hasBattery ? battery : null,
            Windows: $"{Str(os, "Caption")} (build {Str(os, "BuildNumber")})".Replace("Microsoft ", "", StringComparison.Ordinal),
            Bios: Str(bios, "SMBIOSBIOSVersion"),
            BiosDate: Date(bios, "ReleaseDate"),
            LastBoot: Date(os, "LastBootUpTime"),
            Cpu: cpu is null ? null : new CpuInfo(Str(cpu, "Name"), Int(cpu, "NumberOfCores"), Int(cpu, "NumberOfLogicalProcessors"), Int(cpu, "MaxClockSpeed")),
            TotalMemoryBytes: Long(cs, "TotalPhysicalMemory"),
            Memory: All("SELECT Capacity, Speed, ConfiguredClockSpeed, Manufacturer, PartNumber FROM Win32_PhysicalMemory")
                .Select(m => new MemoryModule(Long(m, "Capacity"), Int(m, "Speed"), Int(m, "ConfiguredClockSpeed"), Str(m, "Manufacturer"), Str(m, "PartNumber")))
                .ToList(),
            Gpus: All("SELECT Name, DriverVersion, DriverDate, AdapterRAM, PNPDeviceID FROM Win32_VideoController")
                .Where(g => !Str(g, "PNPDeviceID").StartsWith("SWD\\", StringComparison.OrdinalIgnoreCase)) // remote desktop and other virtual adapters
                .Select(g => new GpuInfo(Str(g, "Name"), Str(g, "DriverVersion"), Date(g, "DriverDate"), Long(g, "AdapterRAM") is var r and > 0 ? r : null))
                .ToList(),
            Disks: All("SELECT Model, Size, MediaType, Status FROM Win32_DiskDrive")
                .Select(d => new DiskInfo(Str(d, "Model"), Long(d, "Size"), Str(d, "MediaType"), Str(d, "Status")))
                .ToList());
    }

    // ChassisTypes 8-14, 30-32 are portable, laptop, notebook, handheld, sub-notebook, tablet, convertible, detachable.
    private static bool IsPortableChassis(ManagementBaseObject? chassis) =>
        chassis?["ChassisTypes"] is ushort[] types && types.Any(t => t is >= 8 and <= 14 or >= 30 and <= 32);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    internal static (bool? OnCharger, int? Percent) PowerStatus()
    {
        try
        {
            if (!GetSystemPowerStatus(out var s))
            {
                return (null, null);
            }
            bool? ac = s.ACLineStatus switch { 0 => false, 1 => true, _ => null };
            int? pct = s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : null;
            return (ac, pct);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return (null, null);
        }
    }

    internal static ManagementBaseObject? First(string query) => All(query).FirstOrDefault();

    internal static List<ManagementBaseObject> All(string query) => AllIn(null, query);

    internal static List<ManagementBaseObject> AllIn(string? scope, string query)
    {
        try
        {
            using var searcher = scope is null ? new ManagementObjectSearcher(query) : new ManagementObjectSearcher(scope, query);
            return searcher.Get().Cast<ManagementBaseObject>().ToList();
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException or PlatformNotSupportedException)
        {
            return [];
        }
    }

    internal static string Str(ManagementBaseObject? o, string name)
    {
        try
        {
            return o?[name]?.ToString()?.Trim() ?? "";
        }
        catch (ManagementException)
        {
            return "";
        }
    }

    internal static long Long(ManagementBaseObject? o, string name) =>
        long.TryParse(Str(o, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    internal static int Int(ManagementBaseObject? o, string name) =>
        int.TryParse(Str(o, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    internal static DateTimeOffset? Date(ManagementBaseObject? o, string name)
    {
        var s = Str(o, name);
        if (s.Length < 14)
        {
            return null;
        }
        try
        {
            return new DateTimeOffset(ManagementDateTimeConverter.ToDateTime(s));
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
