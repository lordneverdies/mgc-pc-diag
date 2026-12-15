using System.Globalization;

namespace Mgc.Diag.Pc;

public sealed record GpuInfo(string Name, string DriverVersion, DateTimeOffset? DriverDate, long? MemoryBytes)
{
    public bool IsNvidia => Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || Name.Contains("GeForce", StringComparison.OrdinalIgnoreCase);

    public bool IsAmd => Name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || Name.Contains("Radeon", StringComparison.OrdinalIgnoreCase);

    public bool IsIntel => Name.Contains("Intel", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Graphics built into the CPU (AMD "Radeon(TM) Graphics", Intel UHD/Iris/"Intel(R) Graphics"),
    /// as opposed to a separate graphics card.
    /// </summary>
    public bool IsIntegrated =>
        System.Text.RegularExpressions.Regex.IsMatch(Name, @"^(AMD )?Radeon(\(TM\))? (\d{3}M )?Graphics$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
        || IsIntel && !Name.Contains("Arc(TM) A", StringComparison.OrdinalIgnoreCase) && !Name.Contains("Arc(TM) B", StringComparison.OrdinalIgnoreCase) && !Name.Contains("Arc A", StringComparison.OrdinalIgnoreCase) && !Name.Contains("Arc B", StringComparison.OrdinalIgnoreCase);

    /// <summary>The version people know: NVIDIA's "566.14" instead of Windows' "32.0.15.6614".</summary>
    public string FriendlyDriverVersion => IsNvidia && NvidiaVersion(DriverVersion) is { } v ? v : DriverVersion;

    /// <summary>NVIDIA's version is the last five digits of the Windows driver version: 32.0.15.6614 is 566.14.</summary>
    public static string? NvidiaVersion(string windowsVersion)
    {
        var digits = string.Concat(windowsVersion.Split('.').TakeLast(2));
        if (digits.Length < 5 || !digits.All(char.IsAsciiDigit))
        {
            return null;
        }
        var last = digits[^5..];
        return int.Parse(last[..3], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) + "." + last[3..];
    }
}

public sealed record CpuInfo(string Name, int Cores, int Threads, int MaxMhz);

public sealed record MemoryModule(long Bytes, int SpeedMts, int ConfiguredMts, string Maker, string Part);

public sealed record DiskInfo(string Model, long Bytes, string Kind, string Status);

/// <summary>What the PC is. Filled on Windows by Mgc.Diag.Hardware; plain data so reports and tests work anywhere.</summary>
public sealed record PcInfo(
    string Manufacturer,
    string Model,
    string Board,
    string Serial,
    bool IsLaptop,
    bool? OnCharger,
    int? BatteryPercent,
    string Windows,
    string Bios,
    DateTimeOffset? BiosDate,
    DateTimeOffset? LastBoot,
    CpuInfo? Cpu,
    long TotalMemoryBytes,
    IReadOnlyList<MemoryModule> Memory,
    IReadOnlyList<GpuInfo> Gpus,
    IReadOnlyList<DiskInfo> Disks)
{
    public static PcInfo Unknown { get; } = new("", "", "", "", false, null, null, "", "", null, null, null, 0, [], [], []);
}

/// <summary>One sensor value from the live hardware view.</summary>
public sealed record SensorReading(string Hardware, string HardwareKind, string Kind, string Name, float? Value, float? Min, float? Max)
{
    /// <summary>
    /// A limit the device reports, not a measurement: for example an NVMe drive's "Warning
    /// Temperature" (74 °C) and "Critical Temperature" (79 °C). Never compare these as readings.
    /// </summary>
    public bool IsLimit => Kind == "Temperature" && System.Text.RegularExpressions.Regex.IsMatch(Name,
        @"\b(Warning|Critical|Limit|Threshold|Shutdown|Slowdown|TjMax|Tj Max|Max Operating)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public string Unit => Kind switch
    {
        "Temperature" => "°C",
        "Clock" => "MHz",
        "Load" or "Level" or "Control" => "%",
        "Fan" => "RPM",
        "Power" => "W",
        "Voltage" => "V",
        "Current" => "A",
        "Data" => "GB",
        "SmallData" => "MB",
        "Throughput" => "B/s",
        _ => "",
    };
}
