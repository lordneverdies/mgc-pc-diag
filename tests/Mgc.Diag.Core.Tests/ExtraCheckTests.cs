using System.Buffers.Binary;
using System.Text;
using Mgc.Diag.Checks;
using Mgc.Diag.Health;
using Mgc.Diag.Reports;
using Mgc.Diag.Rules;
using Mgc.Diag.Events;

namespace Mgc.Diag.Tests;

public class ExtraCheckTests
{
    private static string FixtureText(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void NvidiaSmi_query_is_parsed()
    {
        var gpus = NvidiaSmi.ParseQuery(FixtureText("nvidia-smi-q.txt"));
        var g = Assert.Single(gpus);
        Assert.Equal("NVIDIA GeForce RTX 5070 Ti Laptop GPU", g.Name);
        Assert.Equal("581.57", g.Driver);
        Assert.Equal(5, g.PcieGenMax);
        Assert.Equal(1, g.PcieGenCurrent);
        Assert.Equal(16, g.LinkWidthMax);
        Assert.Equal(8, g.LinkWidthCurrent);
        Assert.Equal(52f, g.TempC);
        Assert.Equal(95f, g.SlowdownTempC);
        Assert.Equal(11.82f, g.PowerW);
        Assert.Equal(140f, g.PowerLimitW);
        Assert.Contains("Idle", g.ActiveLimits);
        Assert.Contains("HW Thermal Slowdown", g.ActiveLimits);
        Assert.DoesNotContain("SW Power Cap", g.ActiveLimits);
    }

    [Fact]
    public void NvidiaSmi_samples_and_limits_under_load()
    {
        var t = DateTimeOffset.Now;
        var s = NvidiaSmi.ParseSample("83, 139.50, 2550, 4, 8, 0x0000000000000040", t);
        Assert.NotNull(s);
        Assert.Equal(83f, s.TempC);
        Assert.Equal(4, s.PcieGen);
        Assert.Equal(0x40UL, s.Reasons);
        Assert.Equal(["Overheating (hardware)"], NvidiaSmi.ReasonNames(s.Reasons));
        Assert.True(NvidiaSmi.HasBadReason(s.Reasons));
        Assert.False(NvidiaSmi.HasBadReason(0x4 | 0x1));

        var gpus = NvidiaSmi.ParseQuery(FixtureText("nvidia-smi-q.txt"));
        var section = NvidiaSmi.Evaluate(gpus, [s, s, s with { Reasons = 0x4 }]);
        Assert.Equal(CheckState.Problem, section.State);
        Assert.Contains(section.Items, i => i.Name == "PCIe generation under load" && i.State == CheckState.Warning);
    }

    private static byte[] Dump(uint code, ulong p1, params string[] drivers)
    {
        var d = new byte[0x3000];
        "PAGEDU64"u8.CopyTo(d);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x34), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x38), code);
        BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(0x40), p1);
        BinaryPrimitives.WriteInt64LittleEndian(d.AsSpan(0xFA8), new DateTime(2026, 12, 10, 20, 15, 0, DateTimeKind.Utc).ToFileTimeUtc());
        var at = 0x1100;
        foreach (var name in drivers)
        {
            var bytes = Encoding.Unicode.GetBytes(name);
            bytes.CopyTo(d, at);
            at += bytes.Length + 8;
        }
        return d;
    }

    [Fact]
    public void Crash_dump_header_is_read()
    {
        var info = CrashDumps.Parse(Dump(0x116, 0xFFFF8001234, "ntoskrnl.exe", "acpi.sys", "nvlddmkm.sys"), "x.dmp", "Bluescreen", DateTimeOffset.Now);
        Assert.NotNull(info);
        Assert.Equal(0x116u, info.BugCheck);
        Assert.Equal(0xFFFF8001234UL, info.Parameters[0]);
        Assert.Equal(16, info.Processors);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 20, 15, 0, TimeSpan.Zero), info.Time);
        Assert.Equal("nvlddmkm.sys", info.Suspect);
        Assert.Equal("nvlddmkm.sys", info.Drivers[0]);

        Assert.Null(CrashDumps.Parse(new byte[0x2000], "y.dmp", "Bluescreen", DateTimeOffset.Now));

        var section = CrashDumps.Evaluate([info, info with { Kind = "WATCHDOG" }], null);
        Assert.Equal(CheckState.Warning, section.State);
        Assert.Contains(section.Items, i => i.Value.Contains("nvlddmkm.sys", StringComparison.Ordinal));
    }

    [Fact]
    public void Ata_smart_attributes_are_parsed_and_judged()
    {
        var data = new byte[512];
        void Attr(int slot, byte id, byte cur, ulong raw)
        {
            var o = 2 + slot * 12;
            data[o] = id;
            data[o + 3] = cur;
            data[o + 4] = cur;
            for (var b = 0; b < 6; b++)
            {
                data[o + 5 + b] = (byte)(raw >> (8 * b));
            }
        }
        Attr(0, 5, 100, 0);
        Attr(1, 9, 99, 12345);
        Attr(2, 194, 70, 41);
        Attr(3, 197, 100, 3);
        Attr(4, 199, 100, 0);
        var attrs = DiskSmartParser.ParseAta(data);
        Assert.Equal(5, attrs.Count);
        Assert.Equal(12345UL, attrs.Single(a => a.Id == 9).Raw);

        var s = DiskSmartParser.Evaluate([new DiskSmart("Samsung SSD 860", attrs, null)], null);
        Assert.Equal(CheckState.Problem, s.State); // pending sectors
        Assert.Contains(s.Items, i => i.Name.EndsWith("temperature", StringComparison.Ordinal) && i.Value == "41 °C");
    }

    [Fact]
    public void Nvme_health_log_is_parsed()
    {
        var log = new byte[512];
        BinaryPrimitives.WriteUInt16LittleEndian(log.AsSpan(1), 273 + 45);
        log[3] = 100;
        log[4] = 10;
        log[5] = 3;
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(48), 20_000_000); // 10.24 TB written
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(128), 1500);
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(144), 42);
        var n = DiskSmartParser.ParseNvme(log);
        Assert.Equal(45, n.TemperatureC);
        Assert.Equal(3, n.PercentUsed);
        Assert.Equal(1500UL, n.PowerOnHours);
        Assert.Equal(42UL, n.UnsafeShutdowns);
        Assert.Equal(10.24, n.TerabytesWritten, 2);
        Assert.Equal(CheckState.Ok, DiskSmartParser.Evaluate([new DiskSmart("NVMe", null, n)], null).State);
        Assert.Equal(CheckState.Problem, DiskSmartParser.Evaluate([new DiskSmart("NVMe", null, n with { MediaErrors = 2 })], null).State);
    }

    [Fact]
    public void Setup_check_spots_slow_screen_and_xmp_off()
    {
        Assert.Equal("Balanced", SetupCheck.ParsePowerPlan("Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)"));
        Assert.Equal("Echilibrat", SetupCheck.ParsePowerPlan("GUID schemă de alimentare: 381b4222-f694-41f0-9685-ff5bb260df2e  (Echilibrat) *\r\n"));
        var facts = new SetupFacts(false, [new DisplayFacts("DISPLAY1", 2560, 1440, 60, 165)], 5, 4800, 2, "Balanced", false, true, ["Windows Update"],
            15_000_000_000, 500_000_000_000, TimeSpan.FromDays(20), null);
        var s = SetupCheck.Evaluate(facts);
        Assert.Contains(s.Items, i => i.Name == "Screen DISPLAY1" && i.State == CheckState.Warning);
        Assert.Contains(s.Items, i => i.Name == "RAM speed" && i.State == CheckState.Warning);
        Assert.Contains(s.Items, i => i.Name == "Game Mode" && i.State == CheckState.Warning);
        Assert.Contains(s.Items, i => i.Name == "Restart needed");
        Assert.Contains(s.Items, i => i.Name == "Free space on C:" && i.State == CheckState.Warning);

        // Laptops: RAM speed is fixed, so no XMP advice.
        var laptop = SetupCheck.Evaluate(facts with { IsLaptop = true });
        Assert.Contains(laptop.Items, i => i.Name == "RAM speed" && i.State == CheckState.Ok);
    }

    [Fact]
    public void Network_stats_and_advice()
    {
        var p = new PingRun("1.1.1.1", "internet (1.1.1.1)", [10, 12, null, 30, 10]);
        Assert.Equal(20, p.LossPercent);
        Assert.Equal(15.5, p.Average!.Value, 1);
        Assert.Equal(30, p.Max);
        Assert.Equal((2 + 18 + 20) / 3.0, p.Jitter!.Value, 3);

        var f = new NetworkFacts(false, [new AdapterFacts("Realtek", "Cable", 100_000_000, "192.168.1.1")], [p], [("www.google.com", 20)]);
        var s = NetworkCheck.Evaluate(f);
        Assert.Contains(s.Items, i => i.Name == "Adapter Realtek" && i.State == CheckState.Warning);
        Assert.Contains(s.Items, i => i.Name.StartsWith("Ping", StringComparison.Ordinal) && i.State == CheckState.Problem);

        var blocked = NetworkCheck.Evaluate(f with { Pings = [new PingRun("192.168.1.1", "router", [null, null])] });
        Assert.Contains(blocked.Items, i => i.Value == "no answer" && i.State == CheckState.Info);
        var allBlocked = NetworkCheck.Evaluate(f with { Pings = [new PingRun("1.1.1.1", "internet (1.1.1.1)", [null, null])] });
        Assert.DoesNotContain(allBlocked.Items, i => i.Name.StartsWith("Ping", StringComparison.Ordinal) && i.State != CheckState.Info);
        Assert.Contains(allBlocked.Notes, n => n.Contains("blocks ping", StringComparison.Ordinal));
    }

    [Fact]
    public void Benchmark_history_and_club_comparison()
    {
        var t = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        BenchResult B(string pc, double cpu, double gpu, int day) => new(1, pc, t.AddDays(day), "Ryzen 7 7800X3D", "RTX 4070", cpu, cpu * 8, 50, 3000, 5000, gpu);
        var old = B("PC01", 1000, 500, 0);
        var now = B("PC01", 700, 500, 5);
        var s = BenchCompare.AgainstHistory(now, [old]);
        Assert.Contains(s.Items, i => i.Name == "CPU single core" && i.State == CheckState.Problem);
        Assert.Contains(s.Items, i => i.Name == "Graphics card" && i.State == CheckState.Ok);

        var json = now.ToJson();
        Assert.Equal(now, BenchResult.FromJson(json));

        var club = BenchCompare.AcrossPcs([B("PC01", 1000, 500, 1), B("PC02", 1010, 505, 1), B("PC03", 990, 300, 1), B("PC03", 990, 520, 0)]);
        Assert.Equal(3, club.Items.Count);
        Assert.Equal(CheckState.Problem, club.Items.Single(i => i.Name == "PC03").State);
        Assert.Equal(CheckState.Ok, club.Items.Single(i => i.Name == "PC01").State);
    }

    [Fact]
    public void Latency_stats_by_driver()
    {
        var l = new LatencyStats();
        l.Add("nvlddmkm.sys", false, 2500);
        l.Add("nvlddmkm.sys", false, 100);
        l.Add("ndis.sys", true, 40);
        l.Add("bogus.sys", false, -5);
        Assert.Equal(3, l.Events);
        var d = l.Drivers[0];
        Assert.Equal("nvlddmkm.sys", d.Driver);
        Assert.Equal(2, d.Dpcs);
        Assert.Equal(2500, d.MaxDpcUs);
        var s = l.Evaluate(TimeSpan.FromSeconds(10));
        Assert.Equal(CheckState.Problem, s.State);
        Assert.Contains("NVIDIA", s.Items[0].Advice, StringComparison.Ordinal);
    }

    [Fact]
    public void Reliability_finds_install_followed_by_problems()
    {
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var records = new List<ReliabilityRecord>
        {
            new(now.AddDays(-20), "Application Error", 1000, "game.exe", ""),
            new(now.AddDays(-8), "Microsoft-Windows-WindowsUpdateClient", 19, "", "Installation Successful: Windows successfully installed the following update: NVIDIA - Display - 32.0.15.8157"),
        };
        for (var i = 0; i < 12; i++)
        {
            records.Add(new(now.AddDays(-7).AddHours(i * 12), "Windows Error Reporting", 1001, "", "LiveKernelEvent"));
        }
        var s = ReliabilityAnalysis.Evaluate(records, [new StabilityPoint(now.AddDays(-30), 9.5), new StabilityPoint(now, 2.1)], now, null, TimeZoneInfo.Utc);
        Assert.Contains(s.Items, i => i.Name == "Stability score now" && i.State == CheckState.Problem);
        var hit = Assert.Single(s.Items, i => i.Name.StartsWith("After", StringComparison.Ordinal));
        Assert.Contains("NVIDIA - Display - 32.0.15.8157", hit.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void Black_box_ring_keeps_the_last_samples()
    {
        var log = new BlackBoxLog(3);
        var t = new DateTimeOffset(2026, 12, 14, 20, 0, 0, TimeSpan.FromHours(2));
        for (var i = 0; i < 5; i++)
        {
            log.Add(new BlackBoxSample(t.AddSeconds(i), 50, 70, 45, 99, 80 + i, 95, 140, 2500, 6000, 60, i == 4 ? "Power brake, x" : null));
        }
        var snap = log.Snapshot();
        Assert.Equal(3, snap.Count);
        Assert.Equal(82f, snap[0].GpuTemp);
        var csv = BlackBoxLog.ToCsv(snap, "test");
        Assert.Contains("Power brake; x", csv, StringComparison.Ordinal);
        Assert.Equal(t.AddSeconds(4).DateTime, BlackBoxLog.LastTime(csv)!.Value.DateTime);
        Assert.Contains("GPU temp up to 84 °C", BlackBoxLog.Summarize(snap), StringComparison.Ordinal);
    }

    [Fact]
    public void Black_box_fills_gaps_from_the_fast_gpu_recorder_and_records_the_power_limit()
    {
        var t = new DateTimeOffset(2026, 12, 15, 19, 56, 0, TimeSpan.FromHours(2));
        // the sensor read was stuck: no sensor values at all
        var empty = new BlackBoxSample(t, null, null, null, null, null, null, null, null, null, null, null);
        var g = new GpuSample(t.AddMilliseconds(-300), 455, 460, 2700, 14000, 100, 78, 90, 88, 30000, 0, null, null, null, null);
        var s = empty.WithGpu(g);
        Assert.Equal(455f, s.GpuPower);
        Assert.Equal(460f, s.GpuPowerLimit);
        Assert.Equal(100f, s.GpuLoad);
        Assert.Equal(90f, s.GpuHotspot);
        // sensor values win when present; an old NVIDIA sample is ignored
        var full = empty with { GpuPower = 300 };
        Assert.Equal(300f, full.WithGpu(g).GpuPower);
        Assert.Null(empty.WithGpu(g with { Time = t.AddMinutes(-1) }).GpuPower);

        var csv = BlackBoxLog.ToCsv([s], "test");
        Assert.Contains("gpu_power_limit_w,gpu_limits", csv, StringComparison.Ordinal);
        Assert.Contains(",460,", csv, StringComparison.Ordinal);
        Assert.Equal(t.DateTime, BlackBoxLog.LastTime(csv)!.Value.DateTime);
    }

    [Fact]
    public void Black_box_status_says_when_recording_has_stopped()
    {
        var now = new DateTime(2026, 12, 16, 1, 15, 0);
        Assert.True(BlackBoxLog.Status(true, now.AddSeconds(-8), now).Healthy);
        var stuck = BlackBoxLog.Status(true, new DateTime(2026, 12, 15, 18, 33, 0), now);
        Assert.False(stuck.Healthy);
        Assert.Contains("NOT recording", stuck.Text, StringComparison.Ordinal);
        Assert.Contains("18:33", stuck.Text, StringComparison.Ordinal);
        Assert.False(BlackBoxLog.Status(false, null, now).Healthy);
    }

    [Fact]
    public void Memory_diagnostic_results_are_recognised()
    {
        var e = new DiagEvent("System", "Microsoft-Windows-MemoryDiagnostics-Results", 1202, EventLevel.Error, DateTimeOffset.Now, "PC", "", new Dictionary<string, string>(), []);
        Assert.Equal("memtest_errors", RuleCatalog.Match(e)?.Code);
        Assert.Equal("memtest_ok", RuleCatalog.Match(e with { EventId = 1201, Level = EventLevel.Information })?.Code);
    }

    [Fact]
    public void Extra_checks_reach_reports_and_health()
    {
        var smart = new CheckSection("smart", "Disk health (SMART)", [new CheckItem("SSD: media errors", "4", CheckState.Problem, "Back up now.")], ["note"]);
        var r = new FullReport(DateTimeOffset.Now, null, null, null, [], [], [smart]);
        var h = HealthSummary.From(r, "PC01");
        Assert.Equal(HealthStatus.Problem, h.Status);
        Assert.Equal("problem", h.Checks![0].State);
        Assert.Contains("\"checks\"", h.ToJson(), StringComparison.Ordinal);
        Assert.Contains("Back up now.", HtmlReport.Build(r, "PC01"), StringComparison.Ordinal);
        Assert.Contains("[PROBLEM]", FullText.Build(r), StringComparison.Ordinal);
    }
}
