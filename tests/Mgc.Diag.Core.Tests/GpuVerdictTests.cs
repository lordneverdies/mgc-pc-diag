using Mgc.Diag.Analysis;
using Mgc.Diag.Checks;
using Mgc.Diag.Events;
using Mgc.Diag.Pc;
using Mgc.Diag.Rules;

namespace Mgc.Diag.Tests;

public class GpuVerdictTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static PcInfo Desktop() => new("Gigabyte Technology Co., Ltd.", "X870E AORUS MASTER X3D ICE", "", "", false, null, null, "Windows 11 Pro",
        "F9a", Now.AddDays(-60), Now.AddHours(-3), new CpuInfo("AMD Ryzen 7 9800X3D 8-Core Processor", 8, 16, 4700), 137438953472, [],
        [new GpuInfo("AMD Radeon(TM) Graphics", "32.0.21036.18", Now.AddDays(-400), null), new GpuInfo("NVIDIA GeForce RTX 5090", "32.0.16.2147", Now.AddDays(-10), null)],
        []);

    private static DiagEvent Ev(string provider, int id, EventLevel level, string message, DateTimeOffset? t = null) =>
        new("System", provider, id, level, t ?? Now.AddHours(-1), "PC", message, new Dictionary<string, string>(), [message]);

    [Fact]
    public void Integrated_graphics_are_detected()
    {
        Assert.True(new GpuInfo("AMD Radeon(TM) Graphics", "", null, null).IsIntegrated);
        Assert.True(new GpuInfo("AMD Radeon 780M Graphics", "", null, null).IsIntegrated);
        Assert.True(new GpuInfo("Intel(R) UHD Graphics 770", "", null, null).IsIntegrated);
        Assert.False(new GpuInfo("AMD Radeon RX 9070 XT", "", null, null).IsIntegrated);
        Assert.False(new GpuInfo("Intel(R) Arc(TM) B580 Graphics", "", null, null).IsIntegrated);
        Assert.False(new GpuInfo("NVIDIA GeForce RTX 5090", "", null, null).IsIntegrated);
    }

    [Fact]
    public void Nvidia_errors_blame_the_nvidia_card_not_the_igpu()
    {
        var events = new List<DiagEvent>
        {
            Ev("nvlddmkm", 13, EventLevel.Error, "Graphics Exception: Xid 79, GPU has fallen off the bus."),
            Ev("nvlddmkm", 153, EventLevel.Error, "Xid (PCI:0000:01:00): 109, pid=1234"),
            Ev("Display", 4101, EventLevel.Warning, "Display driver nvlddmkm stopped responding and has successfully recovered."),
        };
        var e = GpuEvidence.FromEvents(events, Desktop());
        Assert.Equal("NVIDIA GeForce RTX 5090", e.Card?.Name);
        Assert.Equal(3, e.NvidiaErrors);
        Assert.Equal(0, e.AmdErrors);
        Assert.Equal(1, e.Xids[79]);
        Assert.Equal(1, e.Xids[109]);
        Assert.Contains(e.Hints, h => h.Cause == GpuCause.Power);
    }

    [Fact]
    public void No_graphics_errors_blame_no_card()
    {
        var e = GpuEvidence.FromEvents([Ev("Service Control Manager", 7000, EventLevel.Error, "A service failed")], Desktop());
        Assert.Null(e.Card);
        var v = GpuVerdict.Evaluate(e, [], Now);
        Assert.Equal(CheckState.Ok, v.State);
    }

    [Fact]
    public void Analyzer_names_the_failing_card_first_and_skips_igpu_driver_age()
    {
        var events = Enumerable.Range(0, 20).Select(i => Ev("nvlddmkm", 153, EventLevel.Error, "Error occurred on GPUID: 100", Now.AddHours(-i * 6))).ToList();
        var report = new Analyzer().Analyze(events, Now.AddDays(-14), Now, "PC", Desktop());
        Assert.StartsWith("The failing graphics card is the NVIDIA GeForce RTX 5090", report.Summary[0]);
        Assert.DoesNotContain(report.Summary, n => n.Contains("Radeon", StringComparison.Ordinal) && n.Contains("driver", StringComparison.OrdinalIgnoreCase) && n.Contains("old", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Verdict_ranks_lab_results_over_weak_event_hints()
    {
        var e = GpuEvidence.FromEvents([Ev("nvlddmkm", 153, EventLevel.Error, "Error occurred")], Desktop());
        var section = new CheckSection("gpu_ab", "Power-limit A/B test", [new CheckItem("Result", "fails at full power, stable at 75 %", CheckState.Problem)], []);
        var lab = new List<GpuLabResult> { new("gpu_ab", Now.AddHours(-1), section, [new CauseHint(GpuCause.Power, 6, "Stable at 75 % power.")]) };
        var v = GpuVerdict.Evaluate(e, lab, Now);
        var cause = Assert.Single(v.Items, i => i.Name == "Most likely cause");
        Assert.StartsWith("Power", cause.Value);
        Assert.Contains(v.Items, i => i.Name == "Failing card" && i.Value == "NVIDIA GeForce RTX 5090");
    }

    [Fact]
    public void Old_lab_results_are_ignored()
    {
        var e = GpuEvidence.FromEvents([Ev("nvlddmkm", 153, EventLevel.Error, "Error occurred")], Desktop());
        var section = new CheckSection("vram", "VRAM", [new CheckItem("Result", "errors", CheckState.Problem)], []);
        var lab = new List<GpuLabResult> { new("vram", Now.AddDays(-60), section, [new CauseHint(GpuCause.Vram, 6, "old")]) };
        var v = GpuVerdict.Evaluate(e, lab, Now);
        Assert.DoesNotContain(v.Items, i => i.Name == "Most likely cause" && i.Value.StartsWith("Video memory", StringComparison.Ordinal));
    }

    [Fact]
    public void Lab_results_round_trip_through_json()
    {
        var section = new CheckSection("gpu_stress", "AI stress test", [new CheckItem("Result", "passed", CheckState.Ok)], ["note"]);
        var json = GpuLabResult.ToJson([new GpuLabResult("gpu_stress", Now, section, [new CauseHint(GpuCause.Heat, -2, "cool")])]);
        var back = Assert.Single(GpuLabResult.FromJson(json));
        Assert.Equal("gpu_stress", back.Test);
        Assert.Equal(GpuCause.Heat, back.Hints[0].Cause);
        Assert.Equal("passed", back.Section.Items[0].Value);
        Assert.Empty(GpuLabResult.FromJson("not json"));
    }

    private static GpuSample S(double secondsBefore, float power, float temp, ulong reasons = 0, float? pinV = null, float? pinA = null) =>
        new(Now.AddSeconds(-secondsBefore), power, 575, 2700, 14000, 100, temp, temp + 12, temp + 10, 20000, reasons, pinV, pinA, pinA is null ? null : pinA - 2, null);

    [Fact]
    public void Trace_explains_a_power_brake_with_normal_temperatures()
    {
        var trace = Enumerable.Range(0, 100).Select(i => S(10 - i * 0.1, i % 2 == 0 ? 560 : 300, 70, i == 95 ? 0x80UL : 0)).ToList();
        var (summary, hints) = GpuTrace.Explain(trace, Now);
        Assert.Contains("power up to 560 W", summary);
        Assert.Contains(hints, h => h.Cause == GpuCause.Power && h.Weight >= 5);
        Assert.Contains(hints, h => h.Cause == GpuCause.Heat && h.Weight < 0);
    }

    [Fact]
    public void Trace_flags_heat_and_pin_problems()
    {
        var trace = Enumerable.Range(0, 50).Select(i => S(5 - i * 0.1, 570, 91, 0, 11.2f, 9.8f)).ToList();
        var (_, hints) = GpuTrace.Explain(trace, Now);
        Assert.Contains(hints, h => h.Cause == GpuCause.Heat && h.Weight > 0);
        Assert.Contains(hints, h => h.Cause == GpuCause.Power && h.Why.Contains("11.20", StringComparison.Ordinal));
        Assert.Contains(hints, h => h.Cause == GpuCause.Power && h.Why.Contains("9.8 A", StringComparison.Ordinal));
        var csv = GpuTrace.ToCsv(trace, "test");
        Assert.Equal(52, csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void Ring_keeps_only_the_newest_samples()
    {
        var ring = new GpuTrace(10);
        for (var i = 0; i < 25; i++)
        {
            ring.Add(S(25 - i, i, 60));
        }
        var snap = ring.Snapshot();
        Assert.Equal(10, snap.Count);
        Assert.Equal(15f, snap[0].PowerW);
        Assert.Equal(24f, snap[^1].PowerW);
    }

    [Fact]
    public void Connector_imbalance_and_sag_are_problems()
    {
        var (section, hints) = ConnectorCheck.Evaluate(new ConnectorFacts("NVIDIA GeForce RTX 5090", "ASUS",
            [12.0f, 12.0f, 11.3f, 12.0f, 12.0f, 12.0f], [8.5f, 8.4f, 1.1f, 8.6f, 9.6f, 8.2f], 12.1f, 11.9f, 30, 575, 575, 0, true));
        Assert.Equal(CheckState.Problem, section.State);
        Assert.Contains(section.Items, i => i.Name == "Pin balance under load" && i.State == CheckState.Problem);
        Assert.Contains(section.Items, i => i.Name == "Pin voltage under load" && i.State == CheckState.Problem);
        Assert.True(hints.Where(h => h.Cause == GpuCause.Power).Sum(h => h.Weight) >= 10);
    }

    [Fact]
    public void Even_connector_is_ok_and_cards_without_pins_say_so()
    {
        var (good, goodHints) = ConnectorCheck.Evaluate(new ConnectorFacts("RTX 5090", "ASUS",
            [12.02f, 12.01f, 12.0f, 12.02f, 12.01f, 12.0f], [8.0f, 8.1f, 7.9f, 8.0f, 8.2f, 7.8f], 12.1f, 12.0f, 30, 575, 575, 0x4, true));
        Assert.NotEqual(CheckState.Problem, good.State);
        Assert.Empty(goodHints);
        var (none, _) = ConnectorCheck.Evaluate(new ConnectorFacts("RTX 5090", "Gigabyte", [], [], null, null, 30, 570, 575, 0x80, true));
        Assert.Contains(none.Items, i => i.Name == "Per-pin readings");
        Assert.Contains(none.Items, i => i.Name == "Power brake signal" && i.State == CheckState.Problem);
        Assert.Equal("ASUS", ConnectorCheck.Maker(0x89EC1043));
        Assert.Equal("Gigabyte", ConnectorCheck.Maker(0x41851458));
    }

    [Fact]
    public void Live_dump_codes_have_the_right_names()
    {
        Assert.Equal("VIDEO_DXGKRNL_BLACK_SCREEN_LIVEDUMP", StopCodes.Find(0x1A8)?.Name);
        Assert.Equal("VIDEO_MINIPORT_BLACK_SCREEN_LIVEDUMP", StopCodes.Find(0x1B8)?.Name);
        Assert.NotNull(StopCodes.Find(0x19E));
        Assert.NotNull(StopCodes.Find(0x187));
    }

    [Fact]
    public void Routine_updates_are_not_blamed()
    {
        ReliabilityRecord R(string msg) => new(Now, "Microsoft-Windows-WindowsUpdateClient", 19, "", msg);
        Assert.True(R("Installation Successful: Windows successfully installed the following update: Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.421.1)").IsRoutine);
        Assert.True(R("Installation Successful: Windows successfully installed the following update: 9NBLGGH4NNS1-Microsoft.DesktopAppInstaller").IsRoutine);
        var driver = R("Installation Successful: Windows successfully installed the following update: NVIDIA - Display - 32.0.15.9147");
        Assert.False(driver.IsRoutine);
        Assert.True(driver.IsChange);
        Assert.Equal(2, driver.Importance);
    }
}

public class GpuChanceTests
{
    [Fact]
    public void Chances_add_up_to_100_and_follow_the_evidence()
    {
        var none = GpuVerdict.Chances([]);
        Assert.Equal(100, none.Sum(c => c.Percent));
        Assert.Equal(5, none.Count);
        Assert.True(none.Max(c => c.Percent) - none.Min(c => c.Percent) <= 1);

        var power = GpuVerdict.Chances([new CauseHint(GpuCause.Power, 6, "a"), new CauseHint(GpuCause.Power, 5, "b"), new CauseHint(GpuCause.Heat, -2, "c"), new CauseHint(GpuCause.Driver, 2, "d")]);
        Assert.Equal(100, power.Sum(c => c.Percent));
        Assert.Equal(GpuCause.Power, power[0].Cause);
        Assert.True(power[0].Percent >= 60);
        Assert.True(power.First(c => c.Cause == GpuCause.Heat).Percent < power.First(c => c.Cause == GpuCause.Driver).Percent);
    }
}

public class GpuPsuTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static GpuEvidence Evidence() => new(new Mgc.Diag.Pc.GpuInfo("NVIDIA GeForce RTX 5090", "", null, null), "errors", 5, 0, 0, 10, 0,
        new Dictionary<int, int>(), [new CauseHint(GpuCause.Power, 4, "power brake")]);

    [Fact]
    public void A_big_enough_psu_lowers_the_power_chance_and_says_so()
    {
        var without = GpuVerdict.Evaluate(Evidence(), [], Now);
        var with = GpuVerdict.Evaluate(Evidence(), [], Now, 1200, "Lian Li EDGE 1200 Platinum");
        static int Power(CheckSection s) => int.Parse(s.Items.First(i => i.Name.StartsWith("Chance: Power", StringComparison.Ordinal)).Value.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(Power(with) < Power(without));
        var psu = Assert.Single(with.Items, i => i.Name == "Power supply (you entered)");
        Assert.Equal(CheckState.Ok, psu.State);
        Assert.Contains("needs 1000 W", psu.Value);
    }

    [Fact]
    public void A_small_psu_raises_the_power_chance()
    {
        var small = GpuVerdict.Evaluate(Evidence(), [], Now, 850);
        Assert.Contains(small.Items, i => i.Name == "Power supply (you entered)" && i.State == CheckState.Warning);
        Assert.Equal(1000, GpuVerdict.RecommendedPsuWatts("NVIDIA GeForce RTX 5090"));
    }
}

public class SensorLimitTests
{
    [Fact]
    public void Disk_warning_and_critical_temperatures_are_limits_not_readings()
    {
        Mgc.Diag.Pc.SensorReading[] r =
        [
            new("KINGSTON SNV3S4000G", "Storage", "Temperature", "Composite Temperature", 38, 37, 38),
            new("KINGSTON SNV3S4000G", "Storage", "Temperature", "Temperature #1", 56, 52, 56),
            new("KINGSTON SNV3S4000G", "Storage", "Temperature", "Warning Temperature", 74, 74, 74),
            new("KINGSTON SNV3S4000G", "Storage", "Temperature", "Critical Temperature", 79, 79, 79),
            new("AMD Ryzen 7 9800X3D", "Cpu", "Temperature", "Core Max", 70, 40, 70),
        ];
        Assert.True(r[2].IsLimit);
        Assert.True(r[3].IsLimit);
        Assert.False(r[1].IsLimit);
        Assert.False(r[4].IsLimit);
        Assert.Empty(Mgc.Diag.Reports.HardwareWriter.Warnings(r));
        var hot = r.Append(new("KINGSTON SNV3S4000G", "Storage", "Temperature", "Temperature #2", 75, 60, 75)).ToList();
        var w = Assert.Single(Mgc.Diag.Reports.HardwareWriter.Warnings(hot));
        Assert.Contains("75 °C", w);
    }
}
