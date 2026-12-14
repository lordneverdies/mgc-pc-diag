using Mgc.Diag.Events;

namespace Mgc.Diag.Rules;

/// <summary>
/// The known problem events. The first rule that matches an event wins, so narrower rules come
/// before broader ones for the same provider.
/// </summary>
public static class RuleCatalog
{
    private const string KernelPower = "Microsoft-Windows-Kernel-Power";
    private const string Whea = "Microsoft-Windows-WHEA-Logger";
    private static readonly string[] BugCheck = ["Microsoft-Windows-WER-SystemErrorReporting", "BugCheck"];
    private static readonly string[] Wer = ["Windows Error Reporting"];

    public static IReadOnlyList<CrashRule> All { get; } =
    [
        // ---- Crashes, restarts and black screens ----
        new("power_cut",
            [KernelPower], [41], Severity.Critical, Area.Power, IsCrash: true,
            "PC restarted without shutting down (power cut or total freeze)",
            "Windows was not shut down properly and no bluescreen was recorded. Either the power was cut, the power button was held, or the PC froze so hard that Windows could not write anything. If this happens while gaming, with the GPU at full load, the usual causes are a power supply that cannot handle the GPU's power spikes, or overheating.",
            "Check the power supply: its wattage against the GPU's recommendation, and that the GPU's power cables are separate cables, fully clicked in, not one split cable. Check GPU and CPU temperatures under load. Remove any GPU or CPU overclock or undervolt. If the PC is on a power strip or UPS, test it on a wall socket.",
            When: e => BugcheckOf(e) is null or 0,
            Detail: e => e.Named("PowerButtonTimestamp") is { Length: > 0 } t && t != "0" ? "The power button was held down." : null),

        new("bluescreen_restart",
            [KernelPower], [41], Severity.Critical, Area.Bluescreen, IsCrash: true,
            "PC restarted after a bluescreen",
            "Windows crashed with a bluescreen and restarted. The stop code says what went wrong.",
            "See the stop code below. Update or roll back the driver it points to, and check temperatures and any overclocks.",
            Detail: e => BugcheckOf(e) is { } c and not 0 ? "Stop code " + StopCodes.Describe(c) + StopMeaning(c) : null),

        new("bluescreen",
            BugCheck, [1001], Severity.Critical, Area.Bluescreen, IsCrash: true,
            "Bluescreen (Windows crashed)",
            "Windows stopped with a bluescreen. The stop code says what went wrong.",
            "See the stop code below. Update or roll back the driver it points to, and check temperatures and any overclocks.",
            Detail: e => StopCodes.Parse(FirstNonEmpty(e.Named("param1"), e.Value(0))) is { } c
                ? "Stop code " + StopCodes.Describe(c) + StopMeaning(c)
                : null),

        new("unexpected_shutdown",
            ["EventLog"], [6008], Severity.Error, Area.Shutdown, IsCrash: true,
            "Previous shutdown was unexpected",
            "Windows noticed at startup that it had not been shut down properly. This is logged together with the restart events, which say more.",
            "Look at the other events of the same crash."),

        // ---- Graphics ----
        new("gpu_driver_reset",
            ["Display"], [4101], Severity.Error, Area.Graphics, IsCrash: true,
            "Graphics driver stopped responding and was restarted",
            "The graphics card stopped responding for about 2 seconds, so Windows reset its driver. The screen goes black or flickers and games may crash. Common causes: the graphics driver, GPU overheating, a GPU overclock or undervolt, or the power supply not keeping up.",
            "Do a clean reinstall of the graphics driver (DDU in Safe Mode, then the latest driver). Watch GPU temperature and hotspot under load. Remove overclocks. Check the GPU power cables and the power supply.",
            Detail: e => FirstNonEmpty(e.Value(0)) is { Length: > 0 } d ? "Driver: " + d : null),

        new("gpu_hang_report",
            Wer, [1001], Severity.Error, Area.Graphics, IsCrash: true,
            "Graphics card hang recorded by Windows",
            "Windows recorded that the graphics card stopped responding and had to be reset. This is the same kind of problem as a driver reset, with a report saved for Microsoft.",
            "Same as a graphics driver reset: clean driver reinstall, temperatures, overclocks, power supply and GPU cables.",
            When: e => IsLiveKernel(e) && LiveKernelCode(e) is { } c && StopCodes.Find(c)?.Area == Area.Graphics,
            Detail: e => LiveKernelCode(e) is { } c ? "Code " + StopCodes.Describe(c) : null),

        new("kernel_hang_report",
            Wer, [1001], Severity.Warning, Area.Hardware, IsCrash: false,
            "Windows recorded a hardware or driver hang",
            "Windows saved a report after a driver or device stopped responding, without crashing.",
            "Note the code below and look for driver updates for the device it names.",
            When: IsLiveKernel,
            Detail: e => LiveKernelCode(e) is { } c ? "Code " + StopCodes.Describe(c) : null),

        new("nvidia_driver_error",
            ["nvlddmkm"], [], Severity.Error, Area.Graphics, IsCrash: false,
            "NVIDIA graphics driver error",
            "The NVIDIA driver reported an error. Repeated errors usually come with black screens, driver resets or game crashes.",
            "Clean reinstall of the NVIDIA driver (DDU, then the latest or a known stable version). Check GPU temperature, overclocks and power cables.",
            MinLevel: EventLevel.Error),

        new("amd_driver_error",
            ["amdkmdag", "amdwddmg", "amdkmdap"], [], Severity.Error, Area.Graphics, IsCrash: false,
            "AMD graphics driver error",
            "The AMD driver reported an error. Repeated errors usually come with black screens, driver resets or game crashes.",
            "Clean reinstall of the AMD driver (DDU, then the latest or a known stable version). Check GPU temperature, overclocks and power cables.",
            MinLevel: EventLevel.Error),

        // ---- Hardware errors ----
        new("hardware_fatal",
            [Whea], [18, 20], Severity.Critical, Area.Hardware, IsCrash: true,
            "Fatal hardware error",
            "The CPU, memory or motherboard reported an error it could not correct, and Windows had to stop. Unstable overclocks or undervolts (CPU, RAM XMP/EXPO, GPU) are the most common cause, then overheating and failing hardware.",
            "Set CPU and RAM back to default in the BIOS (turn off XMP/EXPO to test). Update the BIOS. Check CPU temperature. If it continues, test RAM sticks one at a time.",
            MinLevel: EventLevel.Error),

        new("hardware_corrected",
            [Whea], [17, 19, 47], Severity.Warning, Area.Hardware, IsCrash: false,
            "Hardware error corrected",
            "A device reported an error that it fixed by itself. A few are harmless; many, or a sudden increase, point to unstable settings or a failing part. Event 17 is usually a PCIe device (GPU or SSD slot), 19 the CPU, 47 memory.",
            "If there are many: reseat the GPU or SSD, update the BIOS, remove overclocks and undervolts."),

        new("cpu_throttled",
            ["Microsoft-Windows-Kernel-Processor-Power"], [37], Severity.Warning, Area.Cpu, IsCrash: false,
            "CPU speed limited by the motherboard",
            "The motherboard slowed the CPU down, usually because of heat or a power limit. Under gaming load this means lower performance and can point to cooling problems.",
            "Check CPU temperature under load, the cooler mounting and thermal paste, and case airflow. Check BIOS power settings."),

        // ---- Disks ----
        new("disk_bad_block",
            ["disk"], [7], Severity.Critical, Area.Disk, IsCrash: false,
            "Disk has bad blocks",
            "Part of a disk could not be read. The disk may be failing.",
            "Back up important data. Check the disk's health (SMART) and plan to replace it."),

        new("disk_io_error",
            ["disk"], [51, 153], Severity.Error, Area.Disk, IsCrash: false,
            "Disk read or write had to be retried",
            "Windows had trouble reading or writing a disk. Can be the disk, its cable or connector, or power to it.",
            "Reseat or replace the SATA cable, or reseat the M.2 SSD. Check the disk's health (SMART)."),

        new("disk_reset",
            ["storahci", "stornvme", "iaStorAC", "iaStorA", "iaStorVD"], [129], Severity.Warning, Area.Disk, IsCrash: false,
            "Disk stopped responding and was reset",
            "A disk stopped answering for a while and Windows reset it. This can cause freezes and stutters.",
            "Update the SSD firmware and the chipset/storage drivers. Reseat cables. Check the disk's health (SMART)."),

        new("filesystem_corrupt",
            ["Ntfs", "Microsoft-Windows-Ntfs"], [55], Severity.Error, Area.Disk, IsCrash: false,
            "File system is damaged",
            "Windows found damage in the file system on a disk.",
            "Run \"chkdsk C: /f\" (for the disk named in the event) and restart. Check the disk's health (SMART)."),

        new("crash_dump_failed",
            ["volmgr"], [161, 46], Severity.Warning, Area.Bluescreen, IsCrash: false,
            "Crash report could not be saved",
            "Windows crashed but could not save the crash report (dump). Usually the page file is too small or turned off.",
            "Let Windows manage the page file size on the system drive."),

        // ---- Programs and services ----
        new("app_crash",
            ["Application Error"], [1000], Severity.Warning, Area.Apps, IsCrash: false,
            "Program crashed",
            "A program closed because of an error. If the faulting module is a graphics driver file (nvwgf2umx, nvoglv64, atidxx64, amdxx64) the cause is probably the graphics driver.",
            "If it is always the same game, verify its files in its launcher. If the module is a driver file, reinstall the graphics driver.",
            Detail: e => e.Value(0) is { Length: > 0 } app
                ? $"{app}{(e.Value(3) is { Length: > 0 } m ? " (faulting module: " + m + ")" : "")}"
                : null),

        new("app_hang",
            ["Application Hang"], [1002], Severity.Warning, Area.Apps, IsCrash: false,
            "Program stopped responding",
            "A program froze and was closed.",
            "If it is always the same program, update or reinstall it.",
            Detail: e => e.Value(0) is { Length: > 0 } app ? app : null),

        new("service_crash",
            ["Service Control Manager"], [7031, 7034], Severity.Warning, Area.Services, IsCrash: false,
            "Windows service stopped unexpectedly",
            "A background service crashed.",
            "If it is the same service often, update or reinstall the software it belongs to.",
            Detail: e => e.Value(0) is { Length: > 0 } s ? s : null),

        // ---- Windows Memory Diagnostic (mdsched.exe) results, logged after the restart ----
        new("memtest_errors",
            ["Microsoft-Windows-MemoryDiagnostics-Results"], [1202], Severity.Critical, Area.Memory, IsCrash: false,
            "Windows Memory Diagnostic found RAM errors",
            "The full memory test that runs at restart found errors. Faulty or unstable RAM causes random bluescreens, game crashes and corrupted files.",
            "Turn off XMP/EXPO in the BIOS and test again. If errors remain, test one RAM stick at a time to find the bad one and replace it."),

        new("memtest_ok",
            ["Microsoft-Windows-MemoryDiagnostics-Results"], [1201], Severity.Info, Area.Memory, IsCrash: false,
            "Windows Memory Diagnostic found no RAM errors",
            "The full memory test that runs at restart finished without errors, so the RAM is very likely fine.",
            "Nothing to do."),

        new("low_memory",
            ["Microsoft-Windows-Resource-Exhaustion-Detector"], [2004], Severity.Warning, Area.Memory, IsCrash: false,
            "PC ran low on memory",
            "Windows ran low on memory and may have closed programs.",
            "Check which programs use the most memory. Let Windows manage the page file size."),
    ];

    /// <summary>The first rule that matches, or null.</summary>
    public static CrashRule? Match(DiagEvent e, IReadOnlyList<CrashRule>? rules = null) =>
        (rules ?? All).FirstOrDefault(r => r.Matches(e));

    /// <summary>Kernel-Power 41 writes the stop code as a decimal number; 0 means no bluescreen.</summary>
    internal static uint? BugcheckOf(DiagEvent e) => StopCodes.Parse(e.Named("BugcheckCode"), isDecimal: true);

    // Windows Error Reporting 1001: values are bucket, type, event name, response, cab id, P1, P2...
    private static bool IsLiveKernel(DiagEvent e) =>
        string.Equals(e.Value(2), "LiveKernelEvent", StringComparison.OrdinalIgnoreCase);

    private static uint? LiveKernelCode(DiagEvent e) => StopCodes.Parse(e.Value(5));

    private static string StopMeaning(uint code) => StopCodes.Find(code) is { } k ? ": " + k.Meaning + "." : ".";

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
}
