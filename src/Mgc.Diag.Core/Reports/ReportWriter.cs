using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mgc.Diag.Analysis;
using Mgc.Diag.Rules;

namespace Mgc.Diag.Reports;

/// <summary>Writes a <see cref="ScanReport"/> as plain text for people, or JSON for programs (the PC client later).</summary>
public static class ReportWriter
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static string ToJson(ScanReport report) => JsonSerializer.Serialize(report, Json);

    /// <param name="zone">Time zone to show times in; the PC's own when null.</param>
    /// <param name="maxIncidents">Older incidents beyond this are only counted.</param>
    public static string ToText(ScanReport report, TimeZoneInfo? zone = null, int maxIncidents = 10)
    {
        zone ??= TimeZoneInfo.Local;
        string T(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        string Clock(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).ToString("HH:mm:ss", CultureInfo.InvariantCulture);

        var sb = new StringBuilder();
        sb.AppendLine("MGC PC Diagnostics - Event Viewer check");
        sb.AppendLine($"PC: {(report.Computer.Length > 0 ? report.Computer : "(unknown)")}");
        sb.AppendLine($"Period: {T(report.Since)} to {T(report.Until)}   Events read: {report.EventsRead}");
        sb.AppendLine();

        if (report.Findings.Count == 0)
        {
            sb.AppendLine("No known problems found in this period.");
            return sb.ToString();
        }

        sb.AppendLine($"CRASHES, BLACK SCREENS AND UNEXPECTED RESTARTS: {report.Incidents.Count}");
        if (report.Incidents.Count == 0)
        {
            sb.AppendLine("  None.");
        }
        var i = 0;
        foreach (var inc in report.Incidents.Take(maxIncidents))
        {
            i++;
            sb.AppendLine();
            sb.AppendLine($" {i}. {T(inc.Time)}  {inc.Verdict}");
            Wrap(sb, inc.Explanation, "    ");
            sb.AppendLine("    Logged around it:");
            foreach (var f in inc.Flagged)
            {
                sb.AppendLine($"      {Clock(f.Time)}  {f.Title}  [{f.Source}]");
                if (f.Detail is { Length: > 0 })
                {
                    sb.AppendLine($"                {f.Detail}");
                }
            }
            foreach (var o in inc.OtherErrors)
            {
                sb.AppendLine($"      {Clock(o.Time)}  Other {o.Level.ToString().ToLowerInvariant()}: {FirstLine(o.Message)}  [{o.Source}]");
            }
            sb.Append("    What to check:");
            Wrap(sb, inc.WhatToCheck, "    ", firstIndentDone: true);
        }
        if (report.Incidents.Count > maxIncidents)
        {
            sb.AppendLine();
            sb.AppendLine($"  ...and {report.Incidents.Count - maxIncidents} older ones.");
        }

        sb.AppendLine();
        sb.AppendLine("ALL PROBLEMS FOUND, MOST SERIOUS FIRST");
        foreach (var f in report.Findings)
        {
            sb.AppendLine();
            var times = f.Count == 1 ? $"once, {T(f.Last)}" : $"{f.Count} times, last {T(f.Last)}";
            sb.AppendLine($" [{Label(f.Severity)}] {f.Title} - {times}");
            Wrap(sb, f.Explanation, "    ");
            foreach (var d in f.Details)
            {
                sb.AppendLine($"    - {d}");
            }
            sb.Append("    What to check:");
            Wrap(sb, f.WhatToCheck, "    ", firstIndentDone: true);
        }
        return sb.ToString();
    }

    private static string Label(Severity s) => s switch
    {
        Severity.Critical => "CRITICAL",
        Severity.Error => "ERROR",
        Severity.Warning => "WARNING",
        _ => "INFO",
    };

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length > 110 ? line[..107] + "..." : line;
    }

    private static void Wrap(StringBuilder sb, string text, string indent, bool firstIndentDone = false, int width = 100)
    {
        var col = firstIndentDone ? indent.Length + 14 : 0;
        if (!firstIndentDone)
        {
            sb.Append(indent);
            col = indent.Length;
        }
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (col + word.Length + 1 > width && col > indent.Length)
            {
                sb.AppendLine();
                sb.Append(indent);
                col = indent.Length;
            }
            else if (col > indent.Length)
            {
                sb.Append(' ');
                col++;
            }
            sb.Append(word);
            col += word.Length;
        }
        sb.AppendLine();
    }
}
