using System.Globalization;
using System.Net;
using System.Text;
using Mgc.Diag.Health;
using Mgc.Diag.Online;
using Mgc.Diag.Pc;
using Mgc.Diag.Rules;
using Mgc.Diag.Testing;

namespace Mgc.Diag.Reports;

/// <summary>A single self-contained HTML page with everything a check found: easy to send or print.</summary>
public static class HtmlReport
{
    public static string Build(FullReport r, string computer, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        string T(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

        var health = HealthSummary.From(r, computer);
        var sb = new StringBuilder();
        sb.Append($$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>PC diagnostics report - {{H(computer)}} - {{T(r.Created)}}</title>
            <style>
            body{font:15px/1.5 "Segoe UI",system-ui,sans-serif;margin:0;background:#f4f5f7;color:#1d2330}
            main{max-width:1000px;margin:0 auto;padding:24px}
            h1{font-size:24px;margin:0 0 4px} h2{font-size:18px;margin:28px 0 10px;border-bottom:1px solid #d8dbe2;padding-bottom:4px}
            .muted{color:#5d6473}.card{background:#fff;border:1px solid #e1e4ea;border-radius:8px;padding:14px 16px;margin:10px 0}
            .badge{display:inline-block;padding:2px 10px;border-radius:12px;font-weight:600;font-size:13px}
            .ok{background:#dff3e4;color:#17602b}.warning{background:#fff1d6;color:#7a4b00}.problem,.fail,.critical,.error{background:#fde1df;color:#8f1d14}
            .pass{background:#dff3e4;color:#17602b}.skipped,.info{background:#eceef2;color:#454c5a}
            table{border-collapse:collapse;width:100%}td,th{text-align:left;padding:4px 8px;border-bottom:1px solid #eef0f3;vertical-align:top}
            th{color:#5d6473;font-weight:600;width:170px}
            .bars td{padding:2px 8px}.bar{display:flex;height:14px;border-radius:3px;overflow:hidden;background:#eef0f3;min-width:2px}
            .g{background:#d9534f}.c{background:#8e44ad}.o{background:#f0ad4e}
            ul{margin:6px 0 0 18px;padding:0} .small{font-size:13px}
            </style></head><body><main>
            <h1>PC diagnostics report</h1>
            <div class="muted">{{H(computer)}} · {{T(r.Created)}} · MGC PC Diagnostics</div>
            <div class="card"><span class="badge {{health.Status.ToString().ToLowerInvariant()}}">{{Status(health.Status)}}</span>
            <strong style="margin-left:8px">{{H(health.Headline)}}</strong></div>
            """);

        foreach (var c in r.Extra.Where(c => c.Id is "plain" or "fix_history"))
        {
            Section(sb, c);
        }

        if (r.Pc is { } pc)
        {
            sb.Append("<h2>This PC</h2><div class=\"card\"><table>");
            Row(sb, "Model", $"{pc.Manufacturer} {pc.Model} ({(pc.IsLaptop ? "laptop" : "desktop")})");
            if (pc.IsLaptop && pc.OnCharger is { } ac)
            {
                Row(sb, "Power", (ac ? "On charger" : "On battery") + (pc.BatteryPercent is { } b ? $", battery {b}%" : ""));
            }
            if (!pc.IsLaptop && pc.Board.Length > 0)
            {
                Row(sb, "Motherboard", pc.Board);
            }
            Row(sb, "Windows", pc.Windows);
            Row(sb, "BIOS", pc.Bios + (pc.BiosDate is { } bd ? $" ({bd:yyyy-MM-dd})" : ""));
            if (pc.Cpu is { } cpu)
            {
                Row(sb, "CPU", $"{cpu.Name} ({cpu.Cores} cores, {cpu.Threads} threads)");
            }
            var ram = pc.Memory.Count > 0 ? pc.Memory.Sum(m => m.Bytes) : pc.TotalMemoryBytes;
            Row(sb, "RAM", $"{ram / 1073741824.0:0} GB" + (pc.Memory.Count > 0 ? $" in {pc.Memory.Count} module(s): " + string.Join(", ", pc.Memory.Select(m => $"{m.Bytes / 1073741824.0:0} GB {m.Maker} {m.Part} {(m.ConfiguredMts > 0 ? m.ConfiguredMts : m.SpeedMts)} MT/s".Trim())) : ""));
            foreach (var g in pc.Gpus)
            {
                Row(sb, "Graphics", $"{g.Name}, driver {g.FriendlyDriverVersion}" + (g.DriverDate is { } d ? $" ({d:yyyy-MM-dd})" : ""));
            }
            foreach (var d in pc.Disks)
            {
                Row(sb, "Disk", $"{d.Model}, {d.Bytes / 1e9:0} GB");
            }
            sb.Append("</table></div>");
        }

        if (r.Events is { } ev)
        {
            if (ev.Summary.Count > 0)
            {
                sb.Append("<h2>Summary</h2><div class=\"card\"><ul>");
                foreach (var n in ev.Summary)
                {
                    sb.Append($"<li>{H(n)}</li>");
                }
                sb.Append("</ul></div>");
            }
            if (ev.PerDay.Count > 0)
            {
                var max = Math.Max(1, ev.PerDay.Max(d => d.Graphics + d.Crashes + d.Other));
                sb.Append("<h2>Problems per day</h2><div class=\"card\"><table class=\"bars\">");
                foreach (var d in ev.PerDay)
                {
                    string Seg(int n, string cls) => n == 0 ? "" : $"<div class=\"{cls}\" style=\"width:{100.0 * n / max:0.##}%\" title=\"{n}\"></div>";
                    sb.Append(CultureInfo.InvariantCulture, $"<tr><td class=\"small\" style=\"width:110px\">{d.Day:yyyy-MM-dd ddd}</td><td><div class=\"bar\">{Seg(d.Graphics, "g")}{Seg(d.Crashes, "c")}{Seg(d.Other, "o")}</div></td><td class=\"small\" style=\"width:190px\">{d.Graphics} graphics, {d.Crashes} crashes, {d.Other} other</td></tr>");
                }
                sb.Append("</table><div class=\"small muted\">Red: graphics problems. Purple: crashes and restarts. Orange: other problems.</div></div>");
            }
            sb.Append(CultureInfo.InvariantCulture, $"<h2>Crashes, black screens and restarts ({ev.Incidents.Count})</h2>");
            if (ev.Incidents.Count == 0)
            {
                sb.Append("<div class=\"card\">None in this period.</div>");
            }
            foreach (var inc in ev.Incidents.Take(15))
            {
                sb.Append($"<div class=\"card\"><strong>{T(inc.Time)} · {H(inc.Verdict)}</strong><div>{H(inc.Explanation)}</div><ul class=\"small\">");
                foreach (var f in inc.Flagged)
                {
                    sb.Append($"<li>{TimeZoneInfo.ConvertTime(f.Time, zone):HH:mm:ss} {H(f.Title)} <span class=\"muted\">[{H(f.Source)}]</span>{(f.Detail is { Length: > 0 } dt ? " · " + H(dt) : "")}</li>");
                }
                sb.Append($"</ul><div class=\"small\"><strong>What to check:</strong> {H(inc.WhatToCheck)}</div></div>");
            }
            if (ev.Incidents.Count > 15)
            {
                sb.Append(CultureInfo.InvariantCulture, $"<div class=\"muted\">...and {ev.Incidents.Count - 15} older ones.</div>");
            }
            sb.Append("<h2>All problems found</h2>");
            foreach (var f in ev.Findings)
            {
                sb.Append($"<div class=\"card\"><span class=\"badge {f.Severity.ToString().ToLowerInvariant()}\">{f.Severity}</span> <strong>{H(f.Title)}</strong> <span class=\"muted\">· {f.Count} time(s), last {T(f.Last)}</span><div>{H(f.Explanation)}</div>");
                if (f.Details.Count > 0)
                {
                    sb.Append("<ul class=\"small\">" + string.Concat(f.Details.Select(d => $"<li>{H(d)}</li>")) + "</ul>");
                }
                sb.Append($"<div class=\"small\"><strong>What to check:</strong> {H(f.WhatToCheck)}</div></div>");
            }
        }

        if (r.Tests.Count > 0)
        {
            sb.Append("<h2>Component tests</h2>");
            foreach (var t in r.Tests)
            {
                sb.Append($"<div class=\"card\"><span class=\"badge {t.Status.ToString().ToLowerInvariant()}\">{TestWriter.Label(t.Status)}</span> <strong>{H(t.Component)}</strong> <span class=\"muted\">· {t.Duration.TotalMinutes:0.0} min</span><div>{H(t.Summary)}</div><ul class=\"small\">");
                foreach (var d in t.Details)
                {
                    sb.Append($"<li>{H(d)}</li>");
                }
                if (t.Peaks.Count > 0)
                {
                    sb.Append("<li>Highest during the test: " + H(string.Join(", ", t.Peaks.Select(p => $"{p.Name} {p.Max:0} {p.Unit}"))) + "</li>");
                }
                sb.Append("</ul></div>");
            }
        }

        foreach (var c in r.Extra.Where(c => c.Id is not ("plain" or "fix_history")))
        {
            Section(sb, c);
        }

        if (r.Updates is { } u && r.Pc is { } upc)
        {
            sb.Append("<h2>Updates</h2><div class=\"card\"><pre style=\"white-space:pre-wrap;font:inherit;margin:0\">");
            sb.Append(H(HardwareWriter.Updates(u, upc).Replace("UPDATES (checked online)" + Environment.NewLine, "", StringComparison.Ordinal)));
            sb.Append($"</pre><div><a href=\"{H(u.Support.Url)}\">{H(u.Support.Label)}</a></div></div>");
        }

        if (r.Sensors.Count > 0)
        {
            sb.Append("<h2>Sensors at the time of the report</h2><div class=\"card\"><table class=\"small\">");
            foreach (var s in r.Sensors.Where(s => s.Value is not null && !(s.Kind == "Temperature" && s.Value <= 0) && !s.IsLimit && s.Kind is "Temperature" or "Load" or "Clock" or "Power" or "Fan")
                         .OrderBy(s => s.HardwareKind).ThenBy(s => s.Kind))
            {
                sb.Append(CultureInfo.InvariantCulture, $"<tr><td>{H(s.Hardware)}</td><td>{H(s.Kind)}</td><td>{H(s.Name)}</td><td>{s.Value:0.#} {H(s.Unit)}</td></tr>");
            }
            sb.Append("</table></div>");
        }

        sb.Append("<p class=\"small muted\">Made by MGC PC Diagnostics. Explanations are likely causes, not certainties.</p></main></body></html>");
        return sb.ToString();
    }

    private static string Status(HealthStatus s) => s switch
    {
        HealthStatus.Ok => "OK",
        HealthStatus.Warning => "WARNING",
        _ => "PROBLEM",
    };

    private static void Row(StringBuilder sb, string k, string v) =>
        sb.Append($"<tr><th>{WebUtility.HtmlEncode(k)}</th><td>{WebUtility.HtmlEncode(v)}</td></tr>");

    private static void Section(StringBuilder sb, Mgc.Diag.Checks.CheckSection c)
    {
        static string H(string s) => WebUtility.HtmlEncode(s);
            sb.Append($"<h2>{H(c.Title)}</h2><div class=\"card\">");
            if (c.Problem is { Length: > 0 } cp)
            {
                sb.Append($"<div class=\"muted\">{H(cp)}</div>");
            }
            if (c.Items.Count > 0)
            {
                sb.Append("<table>");
                foreach (var i in c.Items)
                {
                    var lbl = Mgc.Diag.Checks.CheckWriter.Label(i.State);
                    sb.Append($"<tr><th>{H(i.Name)}</th><td>{(lbl.Length > 0 ? $"<span class=\"badge {i.State.ToString().ToLowerInvariant()}\">{lbl}</span> " : "")}{H(i.Value)}");
                    if (i.Advice is { Length: > 0 } a && i.State >= Mgc.Diag.Checks.CheckState.Warning)
                    {
                        sb.Append($"<div class=\"small\">{H(a)}</div>");
                    }
                    sb.Append("</td></tr>");
                }
                sb.Append("</table>");
            }
            if (c.Notes.Count > 0)
            {
                sb.Append("<ul class=\"small\">" + string.Concat(c.Notes.Select(n => $"<li>{H(n)}</li>")) + "</ul>");
            }
            sb.Append("</div>");
            }

}
