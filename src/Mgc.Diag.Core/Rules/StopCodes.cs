using System.Globalization;
using System.Text.RegularExpressions;

namespace Mgc.Diag.Rules;

/// <summary>Bluescreen stop codes and Windows live kernel event codes, with what they usually mean.</summary>
public static partial class StopCodes
{
    public sealed record StopCode(uint Code, string Name, string Meaning, Area Area);

    private static readonly StopCode[] Known =
    [
        new(0x0A, "IRQL_NOT_LESS_OR_EQUAL", "a driver touched memory it should not have. Often a bad driver, sometimes faulty RAM", Area.Memory),
        new(0x19, "BAD_POOL_HEADER", "Windows memory got corrupted, usually by a driver or faulty RAM", Area.Memory),
        new(0x1A, "MEMORY_MANAGEMENT", "a memory problem. Faulty or overclocked RAM (XMP/EXPO) is the most common cause", Area.Memory),
        new(0x1E, "KMODE_EXCEPTION_NOT_HANDLED", "a driver crashed", Area.Bluescreen),
        new(0x24, "NTFS_FILE_SYSTEM", "the file system on a disk is damaged, or the disk is failing", Area.Disk),
        new(0x3B, "SYSTEM_SERVICE_EXCEPTION", "a driver or system component crashed. Graphics drivers are a frequent cause", Area.Bluescreen),
        new(0x50, "PAGE_FAULT_IN_NONPAGED_AREA", "a driver read invalid memory. Can be a bad driver, faulty RAM or a failing disk", Area.Memory),
        new(0x7A, "KERNEL_DATA_INPAGE_ERROR", "Windows could not read data back from the disk. Check the disk and its cable", Area.Disk),
        new(0x7E, "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED", "a driver crashed", Area.Bluescreen),
        new(0x9F, "DRIVER_POWER_STATE_FAILURE", "a driver did not handle sleep or wake properly", Area.Bluescreen),
        new(0xC2, "BAD_POOL_CALLER", "a driver misused memory", Area.Bluescreen),
        new(0xD1, "DRIVER_IRQL_NOT_LESS_OR_EQUAL", "a driver crashed. Network and graphics drivers are common causes", Area.Bluescreen),
        new(0xEF, "CRITICAL_PROCESS_DIED", "a core Windows process stopped. Can be damaged system files or a failing disk", Area.Bluescreen),
        new(0x101, "CLOCK_WATCHDOG_TIMEOUT", "a CPU core stopped responding. Often an unstable CPU overclock or undervolt, or a failing CPU", Area.Cpu),
        new(0x109, "CRITICAL_STRUCTURE_CORRUPTION", "core Windows memory was changed. Faulty RAM or a bad driver", Area.Memory),
        new(0x116, "VIDEO_TDR_FAILURE", "the graphics card stopped responding and Windows could not reset it. Graphics driver, GPU overheating, GPU overclock or not enough power to the GPU", Area.Graphics),
        new(0x117, "VIDEO_TDR_TIMEOUT_DETECTED", "the graphics card stopped responding", Area.Graphics),
        new(0x119, "VIDEO_SCHEDULER_INTERNAL_ERROR", "the graphics system hit an internal error. Usually the graphics driver", Area.Graphics),
        new(0x124, "WHEA_UNCORRECTABLE_ERROR", "the hardware itself reported a fatal error: CPU, RAM, motherboard or power. Unstable overclocks and undervolts are common causes", Area.Hardware),
        new(0x133, "DPC_WATCHDOG_VIOLATION", "a driver took too long. Often storage (SSD firmware) or chipset drivers", Area.Bluescreen),
        new(0x139, "KERNEL_SECURITY_CHECK_FAILURE", "Windows found corrupted data, usually from a driver or faulty RAM", Area.Memory),
        new(0x141, "VIDEO_ENGINE_TIMEOUT_DETECTED", "the graphics card stopped responding and Windows reset it", Area.Graphics),
        new(0x193, "VIDEO_DXGKRNL_LIVEDUMP", "the graphics system saved a report after a graphics problem", Area.Graphics),
        new(0x1A1, "WIN32K_CALLOUT_WATCHDOG_LIVEDUMP", "the desktop stopped responding for a while", Area.Graphics),
        new(0x187, "VIDEO_DWMINIT_TIMEOUT_FALLBACK_BDD", "the graphics driver failed to start in time, so Windows used the basic display driver. The screen goes black or drops to a low resolution while this happens", Area.Graphics),
        new(0x1A8, "VIDEO_DXGKRNL_BLACK_SCREEN_LIVEDUMP", "Windows detected a black screen: the graphics system stopped showing a picture", Area.Graphics),
        new(0x1B0, "VIDEO_MINIPORT_FAILED_LIVEDUMP", "the graphics card's driver failed", Area.Graphics),
        new(0x1B8, "VIDEO_MINIPORT_BLACK_SCREEN_LIVEDUMP", "the graphics card's driver reported a black screen", Area.Graphics),
        // Not in Microsoft's public list; seen in batches together with the graphics hang reports.
        new(0x19E, "LIVEDUMP_19E", "Windows saved a hang report with no public name. On this kind of PC it comes in the same batches as the graphics hangs", Area.Hardware),
    ];

    public static StopCode? Find(uint code) => Known.FirstOrDefault(k => k.Code == code);

    /// <summary>"0x116 VIDEO_TDR_FAILURE" or "0x1234 (unknown code)".</summary>
    public static string Describe(uint code) =>
        Find(code) is { } k ? $"0x{code:X} {k.Name}" : $"0x{code:X} (not a code this program knows)";

    /// <summary>Reads "0x00000116", "0x116", "116" (hex, as WER writes it) or a decimal when <paramref name="isDecimal"/>.</summary>
    public static uint? Parse(string? text, bool isDecimal = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        var match = HexRule().Match(text);
        if (!match.Success)
        {
            return null;
        }
        var digits = match.Groups[1].Value;
        if (isDecimal && !text.TrimStart().StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d <= uint.MaxValue ? (uint)d : null;
        }
        return ulong.TryParse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h) && h <= uint.MaxValue ? (uint)h : null;
    }

    [GeneratedRegex(@"^\s*(?:0x)?([0-9A-Fa-f]{1,16})\b")]
    private static partial Regex HexRule();
}
