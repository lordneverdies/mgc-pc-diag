using Mgc.Diag.Reports;
using Mgc.Diag.Rules;

namespace Mgc.Diag.Tests;

public class AnalyzerTests
{
    [Fact]
    public void Gpu_reset_then_power_cut_is_one_incident_blamed_on_the_graphics_card_and_power()
    {
        var report = Fixture.Scan("gpu-blackscreen.xml");

        var incident = Assert.Single(report.Incidents);
        Assert.Equal(Area.Graphics, incident.LikelyArea);
        Assert.Contains("lost power", incident.Verdict);
        Assert.Contains("power supply", incident.WhatToCheck);
        // The game crash and NVIDIA error just before belong to the same incident.
        Assert.Equal(["app_crash", "nvidia_driver_error", "gpu_driver_reset", "power_cut", "unexpected_shutdown"],
            incident.Flagged.Select(f => f.RuleCode));
        Assert.Equal("MGC-PC04", report.Computer);
        Assert.Equal(Severity.Critical, report.Worst);
    }

    [Fact]
    public void Fatal_hardware_error_wins_over_the_bluescreen_and_separate_days_are_separate_incidents()
    {
        var report = Fixture.Scan("bluescreens.xml");

        Assert.Equal(2, report.Incidents.Count);
        var newest = report.Incidents[0];
        Assert.Equal(Area.Graphics, newest.LikelyArea); // the GPU hang on the 12th
        var oldest = report.Incidents[1];
        Assert.Equal(Area.Hardware, oldest.LikelyArea);
        Assert.Equal("Hardware error made Windows stop", oldest.Verdict);
    }

    [Fact]
    public void Findings_are_counted_and_most_serious_first()
    {
        var report = Fixture.Scan("bluescreens.xml");
        var corrected = report.Findings.Single(f => f.RuleCode == "hardware_corrected");
        Assert.Equal(2, corrected.Count);
        Assert.Equal(Severity.Critical, report.Findings[0].Severity);
        Assert.Equal(Severity.Warning, report.Findings[^1].Severity);
    }

    [Fact]
    public void A_bluescreen_alone_is_explained_by_its_stop_code()
    {
        var events = Fixture.Events("bluescreens.xml").Where(e => e.Provider != "Microsoft-Windows-WHEA-Logger").ToList();
        var report = new Mgc.Diag.Analysis.Analyzer().Analyze(events, DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        Assert.Equal(Area.Hardware, report.Incidents[^1].LikelyArea); // 0x124 is a hardware stop code
    }

    [Fact]
    public void Nothing_found_says_so()
    {
        var report = new Mgc.Diag.Analysis.Analyzer().Analyze([], DateTimeOffset.MinValue, DateTimeOffset.MaxValue, "PC1");
        Assert.Empty(report.Incidents);
        Assert.Contains("No known problems found", ReportWriter.ToText(report, TimeZoneInfo.Utc));
    }

    [Fact]
    public void Text_and_json_reports_render()
    {
        var report = Fixture.Scan("gpu-blackscreen.xml");
        var text = ReportWriter.ToText(report, TimeZoneInfo.Utc);
        Assert.Contains("CRASHES, BLACK SCREENS AND UNEXPECTED RESTARTS: 1", text);
        Assert.Contains("16:51:58  Graphics driver stopped responding and was restarted  [Display 4101]", text);
        Assert.Contains("cs2.exe (faulting module: nvwgf2umx.dll)", text);

        var json = ReportWriter.ToJson(report);
        Assert.Contains("\"rule_code\": \"power_cut\"", json);
        Assert.Contains("\"likely_area\": \"graphics\"", json);
    }
}
