using Mgc.Diag.Analysis;
using Mgc.Diag.Events;
using Mgc.Diag.Online;
using Mgc.Diag.Pc;
using Mgc.Diag.Reports;

namespace Mgc.Diag.Tests;

public class HardwareTests
{
    private static readonly GpuInfo Gpu = new("NVIDIA GeForce RTX 5070 Ti Laptop GPU", "32.0.15.6614", new DateTimeOffset(2025, 3, 1, 0, 0, 0, TimeSpan.Zero), null);

    private static PcInfo Laptop(bool? onCharger = true, string maker = "ASUSTeK COMPUTER INC.", string serial = "") =>
        PcInfo.Unknown with
        {
            Manufacturer = maker, Model = "ROG Strix G16 G615", IsLaptop = true, OnCharger = onCharger, BatteryPercent = 80,
            Serial = serial, Bios = "G615LR.312", BiosDate = new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero),
            LastBoot = new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero), Gpus = [Gpu],
        };

    [Theory]
    [InlineData("32.0.15.6614", "566.14")]
    [InlineData("32.0.16.2147", "621.47")]
    [InlineData("31.0.15.5222", "552.22")]
    [InlineData("1.2", null)]
    public void Nvidia_versions_are_read_from_the_Windows_version(string windows, string? nvidia) =>
        Assert.Equal(nvidia, GpuInfo.NvidiaVersion(windows));

    [Fact]
    public void Nvidia_feed_gives_the_newest_driver()
    {
        var latest = NvidiaFeed.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "nvidia-latest.json")))!;
        Assert.Equal("621.47", latest.Version);
        Assert.Equal(new DateOnly(2026, 12, 1), latest.Released);
        Assert.Equal("https://www.nvidia.com/en-us/drivers/details/288950/", latest.Url);
        Assert.Null(NvidiaFeed.Parse("<html>maintenance</html>"));
        Assert.Null(NvidiaFeed.Parse("{ \"Success\" : \"0\", \"IDS\" : [{ \"downloadInfo\": { \"Success\" : \"0\" }}]}"));
    }

    [Fact]
    public void Versions_compare_by_number_not_text()
    {
        Assert.True(NvidiaFeed.CompareVersions("566.14", "621.47") < 0);
        Assert.True(NvidiaFeed.CompareVersions("621.47", "621.5") > 0);
        Assert.Equal(0, NvidiaFeed.CompareVersions("621.47", "621.47"));
    }

    [Fact]
    public void Support_links_are_direct_for_Dell_and_Lenovo_and_a_search_otherwise()
    {
        Assert.True(SupportLinks.For(Laptop(maker: "Dell Inc.", serial: "ABC1234")).IsDirect);
        Assert.Contains("pcsupport.lenovo.com/products/PF4XYZ12", SupportLinks.For(Laptop(maker: "LENOVO", serial: "PF4XYZ12")).Url);
        var asus = SupportLinks.For(Laptop());
        Assert.False(asus.IsDirect);
        Assert.Contains("site%3Aasus.com", asus.Url);
        Assert.False(SupportLinks.For(Laptop(maker: "Dell Inc.", serial: "To be filled by O.E.M.")).IsDirect);
    }

    [Fact]
    public void Update_text_says_when_the_GPU_driver_is_out_of_date()
    {
        var u = new UpdateReport(new LatestDriver("621.47", new DateOnly(2026, 12, 1), "https://nvidia.example/x"), null,
            [new PendingUpdate("ASUSTeK - Firmware - 312.0.0", "Firmware", "ASUSTeK", null)], null, SupportLinks.For(Laptop()));
        var text = HardwareWriter.Updates(u, Laptop());
        Assert.Contains("driver 566.14 is OUT OF DATE. Newest is 621.47", text);
        Assert.Contains("[FIRMWARE/BIOS]", text);
        Assert.Contains("more than a year old", text);
    }

    [Fact]
    public void Update_text_says_when_a_check_could_not_run()
    {
        var u = new UpdateReport(null, "Could not reach NVIDIA: timeout", [], "Windows Update could not be checked: x", SupportLinks.For(Laptop()));
        var text = HardwareWriter.Updates(u, Laptop());
        Assert.Contains("Could not check the newest version. Could not reach NVIDIA", text);
        Assert.Contains("Windows Update could not be checked", text);
    }

    [Fact]
    public void Hot_GPU_is_warned_about_and_missing_CPU_temperature_explained()
    {
        SensorReading[] readings =
        [
            new("NVIDIA GeForce RTX 5070 Ti Laptop GPU", "Gpu", "Temperature", "GPU Core", 70, 40, 91),
            new("NVIDIA GeForce RTX 5070 Ti Laptop GPU", "Gpu", "Load", "GPU Core", 99, 0, 100),
            new("Samsung SSD", "Storage", "Temperature", "Temperature", 45, 30, 50),
        ];
        var text = HardwareWriter.Sensors(readings, showMinMax: true);
        Assert.Contains("GPU reached 91 °C", text);
        Assert.DoesNotContain("Disk reached", text);
        Assert.Contains("CPU temperature needs administrator rights", text);
        Assert.Contains("(min 40, max 91)", text);
    }

    private static DiagEvent Hang(DateTimeOffset t) => new("Application", "Windows Error Reporting", 1001, EventLevel.Information, t, "PC", "",
        new Dictionary<string, string>(), ["", "0", "LiveKernelEvent", "", "0", "117"]);

    [Fact]
    public void Per_day_counts_and_laptop_advice_appear_in_the_report()
    {
        var start = new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero);
        var events = Enumerable.Range(0, 40).Select(i => Hang(start.AddHours(i * 6))).ToList();
        var report = new Analyzer { Zone = TimeZoneInfo.Utc }.Analyze(events, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, "PC", Laptop(onCharger: false));

        Assert.Equal(10, report.PerDay.Count);
        Assert.All(report.PerDay, d => Assert.Equal(4, d.Graphics));
        Assert.Contains(report.Summary, n => n.StartsWith("This is a laptop"));
        Assert.Contains(report.Summary, n => n.Contains("566.14") && n.Contains("6 months old"));
        Assert.Contains(report.Summary, n => n.StartsWith("The laptop is running on battery"));

        var text = ReportWriter.ToText(report, TimeZoneInfo.Utc);
        Assert.Contains("Model: ASUSTeK COMPUTER INC. ROG Strix G16 G615 (Laptop, ON BATTERY 80%)", text);
        Assert.Contains("GPU: NVIDIA GeForce RTX 5070 Ti Laptop GPU, driver 566.14 (2025-03-01)", text);
        Assert.Contains("PROBLEMS PER DAY", text);
        Assert.Contains(" 2026-12-01 Tue  GGGG", text);
    }
}
