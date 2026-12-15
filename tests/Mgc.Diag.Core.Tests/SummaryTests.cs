using Mgc.Diag.Analysis;
using Mgc.Diag.Events;
using Mgc.Diag.Reports;
using Mgc.Diag.Rules;

namespace Mgc.Diag.Tests;

public class SummaryTests
{
    private static DiagEvent LiveKernel(DateTimeOffset t, string code) => new(
        "Application", "Windows Error Reporting", 1001, EventLevel.Information, t, "PC", "",
        new Dictionary<string, string>(), ["", "0", "LiveKernelEvent", "Not available", "0", code]);

    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Code_1B8_counts_as_a_graphics_hang()
    {
        var e = LiveKernel(Start, "1b8");
        Assert.Equal("gpu_hang_report", RuleCatalog.Match(e)!.Code);
    }

    [Fact]
    public void Many_graphics_hangs_over_days_are_called_a_recurring_fault()
    {
        var events = Enumerable.Range(0, 14 * 10)
            .Select(i => LiveKernel(Start.AddHours(i * 2.4), i % 7 == 0 ? "1a8" : "117"))
            .ToList();
        var report = new Analyzer().Analyze(events, DateTimeOffset.MinValue, DateTimeOffset.MaxValue);

        Assert.Contains(report.Summary, n => n.StartsWith("Recurring graphics fault: 140 graphics problems on 14 different days"));
        Assert.Contains(report.Summary, n => n.Contains("detected black screens"));
        var text = ReportWriter.ToText(report, TimeZoneInfo.Utc);
        Assert.True(text.IndexOf("SUMMARY", StringComparison.Ordinal) < text.IndexOf("CRASHES", StringComparison.Ordinal));
        Assert.DoesNotContain("  What", text.Replace("    What to check:", ""));
    }

    [Fact]
    public void A_single_hang_is_not_called_recurring()
    {
        var report = new Analyzer().Analyze([LiveKernel(Start, "141")], DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        Assert.DoesNotContain(report.Summary, n => n.StartsWith("Recurring"));
    }

    [Fact]
    public void Wrapped_lines_stay_within_100_columns()
    {
        var events = Enumerable.Range(0, 30).Select(i => LiveKernel(Start.AddHours(i * 5), "117")).ToList();
        var text = ReportWriter.ToText(new Analyzer().Analyze(events, DateTimeOffset.MinValue, DateTimeOffset.MaxValue), TimeZoneInfo.Utc);
        Assert.All(text.Split('\n'), l => Assert.True(l.TrimEnd().Length <= 100, l));
    }
}
