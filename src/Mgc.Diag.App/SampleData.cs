using Mgc.Diag.Analysis;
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
        return new FullReport(now, pc, scan, updates, sensors, tests);
    }
}
