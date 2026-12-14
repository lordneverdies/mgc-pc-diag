using Mgc.Diag.Events;
using Mgc.Diag.Rules;

namespace Mgc.Diag.Tests;

public class RuleTests
{
    private static string? CodeOf(DiagEvent e) => RuleCatalog.Match(e)?.Code;

    [Fact]
    public void Each_black_screen_event_gets_its_rule()
    {
        var events = Fixture.Events("gpu-blackscreen.xml");
        Assert.Equal("app_crash", CodeOf(events.Single(e => e.EventId == 1000)));
        Assert.Equal("nvidia_driver_error", CodeOf(events.Single(e => e.EventId == 153)));
        Assert.Equal("gpu_driver_reset", CodeOf(events.Single(e => e.EventId == 4101)));
        Assert.Equal("power_cut", CodeOf(events.Single(e => e.EventId == 41)));
        Assert.Equal("unexpected_shutdown", CodeOf(events.Single(e => e.EventId == 6008)));
        Assert.Null(CodeOf(events.Single(e => e.EventId == 7036))); // ordinary service message
    }

    [Fact]
    public void Kernel_Power_41_with_a_stop_code_is_a_bluescreen_not_a_power_cut()
    {
        var kp = Fixture.Events("bluescreens.xml").Single(e => e.EventId == 41);
        var rule = RuleCatalog.Match(kp)!;
        Assert.Equal("bluescreen_restart", rule.Code);
        Assert.Contains("0x124 WHEA_UNCORRECTABLE_ERROR", rule.Detail!(kp));
    }

    [Fact]
    public void Windows_Error_Reporting_only_flags_live_kernel_events()
    {
        var events = Fixture.Events("bluescreens.xml").Where(e => e.Provider == "Windows Error Reporting").ToList();
        var gpu = events.Single(e => e.Value(2) == "LiveKernelEvent");
        Assert.Equal("gpu_hang_report", CodeOf(gpu));
        Assert.Contains("VIDEO_ENGINE_TIMEOUT_DETECTED", RuleCatalog.Match(gpu)!.Detail!(gpu));
        Assert.Null(CodeOf(events.Single(e => e.Value(2) == "APPCRASH"))); // the Application Error event covers it
    }

    [Fact]
    public void App_crash_names_the_program_and_module()
    {
        var crash = Fixture.Events("gpu-blackscreen.xml").Single(e => e.EventId == 1000);
        Assert.Equal("cs2.exe (faulting module: nvwgf2umx.dll)", RuleCatalog.Match(crash)!.Detail!(crash));
    }

    [Theory]
    [InlineData("0x00000116 (0xffff, 0x1)", false, 0x116u)]
    [InlineData("0x0000000000000124", false, 0x124u)]
    [InlineData("141", false, 0x141u)]
    [InlineData("278", true, 0x116u)]
    [InlineData("0x116", true, 0x116u)]
    public void Stop_codes_parse(string text, bool isDecimal, uint expected) =>
        Assert.Equal(expected, StopCodes.Parse(text, isDecimal));

    [Fact]
    public void Rule_codes_are_unique() =>
        Assert.Equal(RuleCatalog.All.Count, RuleCatalog.All.Select(r => r.Code).Distinct().Count());

    [Fact]
    public void Every_rule_says_what_to_check()
    {
        foreach (var r in RuleCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(r.Explanation), r.Code);
            Assert.False(string.IsNullOrWhiteSpace(r.WhatToCheck), r.Code);
        }
    }
}
