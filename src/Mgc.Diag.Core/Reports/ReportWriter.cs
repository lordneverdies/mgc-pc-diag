using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mgc.Diag.Analysis;
using Mgc.Diag.Pc;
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
        sb.AppendLine($"MGC PC Diagnostics report, {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"PC: {(report.Computer.Length > 0 ? report.Computer : "(unknown)")}");
        if (report.Pc is { } pc)
        {
            AppendPc(sb, pc);
        }
        sb.AppendLine($"Period: {T(report.Since)} to {T(report.Until)}   Events read: {report.EventsRead}");
        sb.AppendLine();

        if (report.Findings.Count == 0)
        {
            sb.AppendLine("No known problems found in this period.");
            return sb.ToString();
        }

        if (report.Summary.Count > 0)
        {
            sb.AppendLine("SUMMARY");
            foreach (var note in report.Summary)
            {
                Wrap(sb, note, "   ", prefix: " *");
            }
            sb.AppendLine();
        }

        if (report.PerDay.Count > 1)
        {
            AppendPerDay(sb, report.PerDay);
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
            Wrap(sb, inc.WhatToCheck, "    ", prefix: "    What to check:");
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
            Wrap(sb, f.WhatToCheck, "    ", prefix: "    What to check:");
        }
        return sb.ToString();
    }

    /// <summary>The short "what is this PC" block at the top of a report.</summary>
    public static void AppendPc(StringBuilder sb, PcInfo pc)
    {
        var kind = pc.IsLaptop ? "Laptop" : "Desktop";
        var power = pc.OnCharger switch
        {
            true => pc.BatteryPercent is { } b ? $", on charger, battery {b}%" : ", on charger",
            false => pc.BatteryPercent is { } b ? $", ON BATTERY {b}%" : ", ON BATTERY",
            null => "",
        };
        sb.AppendLine($"Model: {Join(pc.Manufacturer, pc.Model)} ({kind}{power})");
        if (pc.Board.Length > 0 && !pc.IsLaptop)
        {
            sb.AppendLine($"Motherboard: {pc.Board}");
        }
        if (pc.Windows.Length > 0)
        {
            sb.AppendLine($"Windows: {pc.Windows}");
        }
        if (pc.Bios.Length > 0)
        {
            sb.AppendLine($"BIOS: {pc.Bios}{(pc.BiosDate is { } d ? $" ({d:yyyy-MM-dd})" : "")}");
        }
        if (pc.Cpu is { } cpu)
        {
            sb.AppendLine($"CPU: {cpu.Name.Trim()} ({cpu.Cores} cores, {cpu.Threads} threads)");
        }
        if (pc.TotalMemoryBytes > 0)
        {
            var total = pc.Memory.Count > 0 ? pc.Memory.Sum(m => m.Bytes) : pc.TotalMemoryBytes;
            var speed = pc.Memory.Select(m => m.ConfiguredMts > 0 ? m.ConfiguredMts : m.SpeedMts).Where(v => v > 0).DefaultIfEmpty().Max();
            sb.AppendLine($"RAM: {total / 1073741824.0:0} GB{(pc.Memory.Count > 0 ? $" in {pc.Memory.Count} module(s)" : "")}{(speed > 0 ? $", {speed} MT/s" : "")}");
        }
        foreach (var g in pc.Gpus)
        {
            sb.AppendLine($"GPU: {g.Name}, driver {g.FriendlyDriverVersion}{(g.DriverDate is { } d ? $" ({d:yyyy-MM-dd})" : "")}");
        }
        foreach (var d in pc.Disks)
        {
            sb.AppendLine($"Disk: {d.Model.Trim()}, {Gb(d.Bytes):0} GB{(d.Status is { Length: > 0 } st && st != "OK" ? $", status {st}" : "")}");
        }
    }

    private static void AppendPerDay(StringBuilder sb, IReadOnlyList<DayCount> days)
    {
        sb.AppendLine("PROBLEMS PER DAY (G = graphics, C = crashes and restarts, O = other)");
        var max = Math.Max(1, days.Max(d => d.Graphics + d.Crashes + d.Other));
        const int barWidth = 50;
        foreach (var d in days)
        {
            var total = d.Graphics + d.Crashes + d.Other;
            var len = (int)Math.Ceiling(total * (double)barWidth / max);
            var g = (int)Math.Round(len * (double)d.Graphics / Math.Max(1, total));
            var c = (int)Math.Round(len * (double)d.Crashes / Math.Max(1, total));
            var bar = new string('G', g) + new string('C', c) + new string('o', Math.Max(0, len - g - c));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $" {d.Day:yyyy-MM-dd} {d.Day.DayOfWeek.ToString()[..3]}  {bar,-50} {d.Graphics,4} G {d.Crashes,3} C {d.Other,3} O"));
        }
        sb.AppendLine();
    }

    private static string Join(params string[] parts) => string.Join(' ', parts.Where(p => p.Trim().Length > 0).Select(p => p.Trim()));

    private static double Gb(long bytes) => bytes / 1_000_000_000.0;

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

    /// <summary>Word-wraps <paramref name="text"/>; continuation lines start with <paramref name="indent"/>.
    /// With <paramref name="prefix"/>, that is written first on the current line (e.g. "What to check:").</summary>
    private static void Wrap(StringBuilder sb, string text, string indent, string? prefix = null, int width = 100)
    {
        var line = new StringBuilder(prefix ?? indent);
        var empty = true;
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var sep = empty && prefix is null ? "" : " ";
            if (!empty && line.Length + sep.Length + word.Length > width)
            {
                sb.AppendLine(line.ToString());
                line.Clear().Append(indent);
                sep = "";
            }
            line.Append(sep).Append(word);
            empty = false;
        }
        sb.AppendLine(line.ToString());
    }

}
