using Mgc.Diag.Analysis;
using Mgc.Diag.Health;
using Mgc.Diag.Pc;
using Mgc.Diag.Reports;
using Mgc.Diag.Testing;

namespace Mgc.Diag.Tests;

public class ComponentTestTests
{
    private sealed class FakeSensors(params SensorReading[] readings) : ISensorFeed
    {
        public IReadOnlyList<SensorReading> Read() => readings;
    }

    [Fact]
    public void Cpu_work_is_deterministic() => Assert.Equal(CpuTest.Work(3), CpuTest.Work(3));

    [Fact]
    public async Task Cpu_test_passes_on_a_healthy_machine()
    {
        var r = await new CpuTest { Threads = 2 }.RunAsync(TimeSpan.FromSeconds(2), ISensorFeed.None, new SafetyLimits());
        Assert.Equal(TestStatus.Pass, r.Status);
        Assert.Contains("CPU temperature was not available", string.Join(" ", r.Details));
    }

    [Fact]
    public async Task Cpu_test_stops_when_too_hot()
    {
        var hot = new FakeSensors(new SensorReading("CPU", "Cpu", "Temperature", "Core Max", 99, 40, 99));
        var r = await new CpuTest { Threads = 1 }.RunAsync(TimeSpan.FromSeconds(30), hot, new SafetyLimits());
        Assert.Equal(TestStatus.Fail, r.Status);
        Assert.Contains("too hot", r.Summary);
        Assert.True(r.Duration < TimeSpan.FromSeconds(15));
        Assert.Contains(r.Peaks, p => p.Max == 99);
    }

    [Fact]
    public async Task Ram_test_checks_the_memory_it_gets()
    {
        var r = await new RamTest { Bytes = 128L << 20 }.RunAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(TestStatus.Pass, r.Status);
        Assert.Contains("Tested 0.1 GB", r.Details[0]);
    }

    [Fact]
    public async Task Disk_test_writes_reads_checks_and_cleans_up()
    {
        var dir = Directory.CreateTempSubdirectory("mgc-disk-").FullName;
        try
        {
            var health = new[] { new DiskHealth("Test SSD", "SSD", "NVMe", "Healthy", "2", 45, 3, 1200, 0) };
            var r = await new DiskTest { Folder = dir, Bytes = 64L << 20 }.RunAsync(health);
            Assert.NotEqual(TestStatus.Fail, r.Status);
            Assert.Contains(r.Details, d => d.Contains("write") && d.Contains("MB/s"));
            Assert.Contains(r.Details, d => d.StartsWith("Test SSD (NVMe SSD): health Healthy, 45 °C, 3% worn"));
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Unhealthy_disk_fails()
    {
        var r = await new DiskTest { Folder = Path.GetTempPath(), Bytes = 0 }.RunAsync([new DiskHealth("Old HDD", "HDD", "SATA", "Unhealthy", "", null, null, null, 12)]);
        Assert.Equal(TestStatus.Fail, r.Status);
        Assert.Contains("Back up", r.Summary);
    }

    private static FullReport Sample(IReadOnlyList<TestResult>? tests = null)
    {
        var scan = Fixture.Scan("gpu-blackscreen.xml");
        var pc = PcInfo.Unknown with
        {
            Manufacturer = "ASUS", Model = "ROG", IsLaptop = true, OnCharger = true,
            Gpus = [new GpuInfo("NVIDIA GeForce RTX 5070 Ti Laptop GPU", "32.0.15.6614", null, null)],
        };
        var updates = new Mgc.Diag.Online.UpdateReport(new Mgc.Diag.Online.LatestDriver("621.47", null, "https://x"), null, [], null,
            Mgc.Diag.Online.SupportLinks.For(pc));
        return new FullReport(new DateTimeOffset(2026, 12, 14, 18, 0, 0, TimeSpan.Zero), pc, scan, updates,
            [new SensorReading("RTX", "Gpu", "Temperature", "GPU Core", 70, 40, 84)],
            tests ?? [new TestResult("GPU", TestStatus.Fail, "The graphics driver stopped responding <b>", ["x"], TimeSpan.FromMinutes(1), [])]);
    }

    [Fact]
    public void Health_summary_is_small_and_names_the_problem()
    {
        var h = HealthSummary.From(Sample(), "MGC-PC04");
        Assert.Equal(HealthStatus.Problem, h.Status);
        Assert.StartsWith("GPU test failed", h.Headline);
        Assert.Equal("566.14", h.GpuDriver);
        Assert.True(h.GpuDriverOutdated);
        Assert.Equal(84, h.GpuTempMax);
        Assert.Equal(1, h.CrashesLast7Days);
        var json = h.ToJson();
        Assert.True(json.Length < HealthSummary.MaxBytes);
        Assert.Contains("\"status\":\"problem\"", json);
        Assert.Equal(h.Headline, HealthSummary.FromJson(json)!.Headline);
    }

    [Fact]
    public void Health_is_ok_when_nothing_is_found()
    {
        var empty = new Analyzer().Analyze([], DateTimeOffset.UtcNow.AddDays(-14), DateTimeOffset.UtcNow);
        var h = HealthSummary.From(new FullReport(DateTimeOffset.UtcNow, null, empty, null, [], []), "PC");
        Assert.Equal(HealthStatus.Ok, h.Status);
        Assert.Equal("No problems found", h.Headline);
    }

    [Fact]
    public void Html_report_has_every_section_and_escapes_text()
    {
        var html = HtmlReport.Build(Sample(), "MGC-PC04", TimeZoneInfo.Utc);
        Assert.StartsWith("<!DOCTYPE html>", html);
        foreach (var s in new[] { "This PC", "Problems per day", "Crashes, black screens", "All problems found", "Component tests", "Updates", "Sensors" })
        {
            Assert.Contains(s, html);
        }
        Assert.Contains("&lt;b&gt;", html);
        Assert.DoesNotContain("responding <b>", html);
    }

    [Fact]
    public void Test_text_lists_status_and_peaks()
    {
        var t = TestWriter.ToText([new TestResult("CPU", TestStatus.Pass, "No errors.", ["8 threads"], TimeSpan.FromMinutes(1), [new SensorPeak("CPU", "Core Max", "Temperature", 88, "°C")])]);
        Assert.Contains("[PASS] CPU (1.0 min)", t);
        Assert.Contains("Core Max 88 °C", t);
    }
}
