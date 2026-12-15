using Mgc.Diag.Analysis;
using Mgc.Diag.Checks;
using Mgc.Diag.Events;
using Mgc.Diag.Health;
using Mgc.Diag.Online;
using Mgc.Diag.Pc;
using Mgc.Diag.Testing;

namespace Mgc.Diag.App;

/// <summary>Made-up data for the screenshot mode, shaped like a laptop with a GPU problem.</summary>
internal static class SampleData
{
    public static FullReport Report()
    {
        var now = DateTimeOffset.Now;
        var pc = new PcInfo("ASUSTeK COMPUTER INC.", "ROG Strix G16", "", "", true, true, 87, "Windows 11 Pro (build 26100)",
            "G615LR.312", now.AddDays(-400), now.AddHours(-5), new CpuInfo("Intel Core Ultra 9 275HX", 24, 24, 2700), 34359738368,
            [new MemoryModule(17179869184, 5600, 5600, "Samsung", "M425R2GA3BB0"), new MemoryModule(17179869184, 5600, 5600, "Samsung", "M425R2GA3BB0")],
            [new GpuInfo("NVIDIA GeForce RTX 5070 Ti Laptop GPU", "32.0.15.6614", now.AddDays(-300), null), new GpuInfo("Intel(R) Graphics", "32.0.101.6556", now.AddDays(-90), null)],
            [new DiskInfo("Samsung SSD 990 PRO 2TB", 2000398934016, "Fixed hard disk media", "OK")]);
        var events = new List<DiagEvent>();
        for (var i = 0; i < 60; i++)
        {
            events.Add(new DiagEvent("Application", "Windows Error Reporting", 1001, EventLevel.Information, now.AddHours(-i * 5), "PC", "",
                new Dictionary<string, string>(), ["", "0", "LiveKernelEvent", "", "0", i % 5 == 0 ? "1a8" : "117"]));
        }
        events.Add(new DiagEvent("System", "Display", 4101, EventLevel.Warning, now.AddHours(-2), "PC", "Display driver nvlddmkm stopped responding and has successfully recovered.",
            new Dictionary<string, string>(), ["nvlddmkm"]));
        var scan = new Analyzer().Analyze(events, now.AddDays(-14), now, "MGC-LAPTOP", pc);
        var updates = new UpdateReport(new LatestDriver("621.47", new DateOnly(2026, 12, 1), "https://www.nvidia.com/en-us/drivers/details/288950/"), null,
            [new PendingUpdate("ASUSTeK COMPUTER INC. - Firmware - 312.0.0.0", "Firmware", "ASUSTeK", null)], null, SupportLinks.For(pc));
        SensorReading[] sensors =
        [
            new("NVIDIA GeForce RTX 5070 Ti Laptop GPU", "Gpu", "Temperature", "GPU Core", 71, 45, 83),
            new("NVIDIA GeForce RTX 5070 Ti Laptop GPU", "Gpu", "Temperature", "GPU Hot Spot", 82, 50, 94),
            new("NVIDIA GeForce RTX 5070 Ti Laptop GPU", "Gpu", "Load", "GPU Core", 98, 0, 100),
            new("NVIDIA GeForce RTX 5070 Ti Laptop GPU", "Gpu", "Clock", "GPU Core", 2235, 210, 2400),
            new("NVIDIA GeForce RTX 5070 Ti Laptop GPU", "Gpu", "Power", "GPU Package", 138.5f, 8, 140),
            new("Intel Core Ultra 9 275HX", "Cpu", "Temperature", "Core Max", 78, 40, 96),
            new("Intel Core Ultra 9 275HX", "Cpu", "Load", "CPU Total", 23, 1, 100),
            new("Total Memory", "Memory", "Data", "Memory Used", 14.2f, 9, 20),
        ];
        TestResult[] tests =
        [
            new("CPU", TestStatus.Pass, "No calculation errors at full load.", ["24 threads for 60 s, 1440 blocks of work checked."], TimeSpan.FromMinutes(1), [new SensorPeak("CPU", "Core Max", "Temperature", 92, "°C")]),
            new("GPU", TestStatus.Fail, "The graphics driver stopped responding and was reset during the test. This is the same fault as the black screens in Event Viewer.", ["Graphics card: NVIDIA GeForce RTX 5070 Ti Laptop GPU"], TimeSpan.FromSeconds(38), [new SensorPeak("RTX", "GPU Core", "Temperature", 84, "°C")]),
        ];
        var setup = SetupCheck.Evaluate(new SetupFacts(true, [new DisplayFacts("DISPLAY1 (Generic PnP Monitor)", 2560, 1600, 60, 240)], 5, 5600, 2, "Balanced", true, true, [],
            412_000_000_000, 2_000_000_000_000, TimeSpan.FromDays(3), false));
        var gpu = NvidiaSmi.Evaluate(
            [new NvidiaGpuState("NVIDIA GeForce RTX 5070 Ti Laptop GPU", "566.14", 5, 1, 16, 8, ["Idle"], 52, 95, 12, 140, 210, 3090)],
            [new NvidiaSample(now, 84, 139, 2400, 4, 8, 0x4), new NvidiaSample(now, 87, 140, 2250, 4, 8, 0x80), new NvidiaSample(now, 86, 140, 2300, 4, 8, 0x4)]);
        var dumps = CrashDumps.Evaluate(
            [new DumpInfo(@"C:\Windows\LiveKernelReports\WATCHDOG\WD-20261214-1903.dmp", "WATCHDOG", now.AddHours(-2), 0x141, [0, 0, 0, 0], 24, "nvlddmkm.sys", ["nvlddmkm.sys", "dxgkrnl.sys"]),
             new DumpInfo(@"C:\Windows\LiveKernelReports\WATCHDOG\WD-20261213-2211.dmp", "WATCHDOG", now.AddDays(-1), 0x141, [0, 0, 0, 0], 24, "nvlddmkm.sys", ["nvlddmkm.sys"])], null);
        var smart = DiskSmartParser.Evaluate([new DiskSmart("Samsung SSD 990 PRO 2TB", null, new NvmeHealth(0, 41, 100, 10, 2, 8.1, 6.4, 310, 1200, 37, 0, 0))], null);
        var stutter = new LatencyStats();
        stutter.Add("nvlddmkm.sys", false, 1450);
        stutter.Add("ndis.sys", false, 310);
        stutter.Add("acpi.sys", true, 95);
        var stress = new CheckSection("gpu_stress", "AI stress test",
            [new CheckItem("Result", "FAILED after 7 min 42 s: Windows reset the graphics driver (black screen)", CheckState.Problem,
                "The card failed under AI-type load: the same fault as the black screens, now reproducible. See the readings at the failure below."),
             new CheckItem("At the failure", "power 139 W (limit 140 W), 2250 MHz, 84 °C; power brake 0.4 s before the reset", CheckState.Problem),
             new CheckItem("Highest power", "140 W"),
             new CheckItem("Highest GPU temperature", "87 °C", CheckState.Ok),
             new CheckItem("What limited the card", "Power cap, HW power brake", CheckState.Warning)],
            ["Card: NVIDIA GeForce RTX 5070 Ti Laptop GPU, 70 multiprocessors, tensor cores (CUDA, half precision).", "9,240 batches of tensor-core work, every 10th checked against the first result."]);
        var (connector, connectorHints) = ConnectorCheck.Evaluate(new ConnectorFacts("NVIDIA GeForce RTX 5090", "ASUS",
            [12.02f, 12.01f, 11.98f, 12.03f, 12.02f, 11.97f], [8.1f, 7.9f, 3.2f, 8.4f, 8.2f, 9.6f], 12.10f, 11.85f, 32, 575, 575, 0x4, true));
        var lab = new List<GpuLabResult>
        {
            new("gpu_stress", now.AddMinutes(-40), stress, [new CauseHint(GpuCause.Power, 5, "The card received a power brake 0.4 s before the reset.")]),
            new("gpu_connector", now.AddMinutes(-20), connector, connectorHints),
        };
        var verdict = GpuVerdict.Evaluate(GpuEvidence.FromEvents(events, pc), lab, now);
        var fixes = new FixState([new FixRecord(now.AddHours(-30), "reseat_cable", "Reseat the 12V-2x6 power cable", "marked as done", false),
            new FixRecord(now.AddHours(-3), "bios", "BIOS update", "BIOS G615LR.311 -> G615LR.312", true)], null);
        var (plain, history) = PlainSummary.Build(scan, verdict, fixes, now);
        return new FullReport(now, pc, scan, updates, sensors, tests, [plain, history!, verdict, stress, connector, setup, gpu, dumps, smart, stutter.Evaluate(TimeSpan.FromSeconds(60))]);
    }
}
