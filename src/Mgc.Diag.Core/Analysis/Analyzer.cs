using Mgc.Diag.Events;
using Mgc.Diag.Rules;

namespace Mgc.Diag.Analysis;

/// <summary>
/// Matches events against the rules, counts them, and groups crash events that happened close
/// together into one incident with a likely cause. Pure: no clock, no Windows calls.
/// </summary>
public sealed class Analyzer
{
    /// <summary>Crash events closer than this belong to the same incident (the restart events come after the crash).</summary>
    public TimeSpan IncidentGap { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How far before an incident to look for related events.</summary>
    public TimeSpan LookBack { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>At most this many unknown error events are kept per incident.</summary>
    public int MaxOtherErrors { get; init; } = 10;

    public IReadOnlyList<CrashRule> Rules { get; init; } = RuleCatalog.All;

    public ScanReport Analyze(IEnumerable<DiagEvent> events, DateTimeOffset since, DateTimeOffset until, string computer = "")
    {
        var all = events.Where(e => e.Time >= since && e.Time <= until).OrderBy(e => e.Time).ToList();
        var matched = new List<(DiagEvent Raw, FlaggedEvent Event, CrashRule Rule)>();
        foreach (var e in all)
        {
            if (RuleCatalog.Match(e, Rules) is { } rule)
            {
                matched.Add((e, Flag(e, rule), rule));
            }
        }

        if (string.IsNullOrEmpty(computer))
        {
            computer = all.Select(e => e.Computer).FirstOrDefault(c => c.Length > 0) ?? "";
        }

        var findings = Findings(matched);
        return new ScanReport(computer, since, until, all.Count, Incidents(all, matched), findings, Summarize(matched, all));
    }

    /// <summary>Graphics hangs at or above this many per day mean a recurring fault, not a one-off.</summary>
    public double RecurringGraphicsPerDay { get; init; } = 1.0;

    /// <summary>The big picture across the whole period, most important first.</summary>
    private List<string> Summarize(List<(DiagEvent Raw, FlaggedEvent Event, CrashRule Rule)> matched, List<DiagEvent> all)
    {
        var notes = new List<string>();
        if (all.Count == 0)
        {
            return notes;
        }
        var days = Math.Max(1.0, (all[^1].Time - all[0].Time).TotalDays);

        var graphics = matched.Where(m => m.Rule.Area == Area.Graphics).ToList();
        if (graphics.Count >= 3 && graphics.Count / days >= RecurringGraphicsPerDay)
        {
            var activeDays = graphics.Select(m => m.Event.Time.UtcDateTime.Date).Distinct().Count();
            notes.Add($"Recurring graphics fault: {graphics.Count} graphics problems on {activeDays} different days " +
                $"(about {graphics.Count / days:0} a day). This is not a one-off. The graphics card or its driver keeps " +
                "failing, and Windows keeps resetting it. Work through these in order: clean reinstall of the graphics " +
                "driver with DDU (try the latest driver, then an older stable one), remove any GPU overclock or undervolt, " +
                "check GPU temperature and hotspot under load, reseat the GPU and its power cables (separate cables, not one " +
                "split cable), then test with another power supply or another graphics card if you can.");
        }
        if (matched.Any(m => m.Event.Detail?.Contains("0x1A8", StringComparison.Ordinal) == true))
        {
            notes.Add("Windows could not start the graphics driver at least once and switched to the basic display " +
                "driver (code 0x1A8). That is when the monitor goes black or drops to a low resolution.");
        }
        if (matched.Count(m => m.Rule.Code == "hardware_corrected") >= 10)
        {
            notes.Add("Many corrected hardware errors. A part or setting is unstable even if nothing has crashed yet.");
        }
        if (matched.Count(m => m.Rule.Code is "power_cut") >= 2)
        {
            notes.Add("The PC lost power or froze completely more than once. Check the power supply and temperatures first.");
        }
        return notes;
    }

    private static FlaggedEvent Flag(DiagEvent e, CrashRule rule)
    {
        string? detail = null;
        try
        {
            detail = rule.Detail?.Invoke(e);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException)
        {
            // A detail is a nice-to-have; an odd event must never stop the check.
        }
        return new FlaggedEvent(e.Time, rule.Code, rule.Severity, rule.Title, detail, e.ShortSource, e.Message);
    }

    private static List<Finding> Findings(List<(DiagEvent Raw, FlaggedEvent Event, CrashRule Rule)> matched) =>
        matched
            .GroupBy(m => m.Rule.Code)
            .Select(g =>
            {
                var rule = g.First().Rule;
                var details = g.Select(m => m.Event.Detail).OfType<string>()
                    .GroupBy(d => d).OrderByDescending(d => d.Count())
                    .Select(d => d.Count() > 1 ? $"{d.Key} (x{d.Count()})" : d.Key)
                    .Take(5).ToList();
                return new Finding(rule.Code, rule.Severity, rule.Area, rule.Title, rule.Explanation, rule.WhatToCheck,
                    g.Count(), g.Min(m => m.Event.Time), g.Max(m => m.Event.Time), details);
            })
            .OrderByDescending(f => f.Severity).ThenByDescending(f => f.Last)
            .ToList();

    private List<Incident> Incidents(List<DiagEvent> all, List<(DiagEvent Raw, FlaggedEvent Event, CrashRule Rule)> matched)
    {
        var anchors = matched.Where(m => m.Rule.IsCrash).ToList();
        var clusters = new List<List<(DiagEvent Raw, FlaggedEvent Event, CrashRule Rule)>>();
        foreach (var a in anchors)
        {
            if (clusters.Count > 0 && a.Event.Time - clusters[^1][^1].Event.Time <= IncidentGap)
            {
                clusters[^1].Add(a);
            }
            else
            {
                clusters.Add([a]);
            }
        }

        var incidents = new List<Incident>();
        foreach (var cluster in clusters)
        {
            var start = cluster[0].Event.Time;
            var end = cluster[^1].Event.Time;
            var from = start - LookBack;
            var related = matched.Where(m => m.Event.Time >= from && m.Event.Time <= end).ToList();
            var stopCodes = related
                .Select(m => m.Rule.Code switch
                {
                    "bluescreen" => StopCodes.Parse(m.Raw.Named("param1") is { Length: > 0 } p ? p : m.Raw.Value(0)),
                    "bluescreen_restart" => RuleCatalog.BugcheckOf(m.Raw),
                    _ => null,
                })
                .OfType<uint>().Where(c => c != 0).Distinct().ToList();

            var verdict = Verdicts.For(related.Select(m => (m.Event, m.Rule)).ToList(), stopCodes);
            var known = related.Select(m => m.Raw).ToHashSet();
            var others = all
                .Where(e => e.Time >= from && e.Time <= end && e.Level <= EventLevel.Error && !known.Contains(e))
                .Take(MaxOtherErrors)
                .Select(e => new OtherEvent(e.Time, e.ShortSource, e.Level, e.Message))
                .ToList();

            incidents.Add(new Incident(start, verdict.Title, verdict.Explanation, verdict.WhatToCheck, verdict.Area,
                related.Select(m => m.Event).ToList(), others));
        }
        incidents.Reverse(); // newest first
        return incidents;
    }
}
