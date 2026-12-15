using Mgc.Diag.Events;
using Mgc.Diag.Pc;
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

    /// <summary>Time zone for the per-day counts; the PC's own by default.</summary>
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;

    public ScanReport Analyze(IEnumerable<DiagEvent> events, DateTimeOffset since, DateTimeOffset until, string computer = "", PcInfo? pc = null)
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
        return new ScanReport(computer, since, until, all.Count, Incidents(all, matched), findings,
            Summarize(matched, all, pc), PerDay(matched), pc,
            matched.Where(m => m.Rule.Area == Area.Graphics || m.Rule.IsCrash)
                .Select(m => new ProblemMark(m.Event.Time, m.Rule.Area == Area.Graphics, m.Rule.IsCrash)).OrderBy(m => m.Time).ToList());
    }

    /// <summary>Graphics hangs at or above this many per day mean a recurring fault, not a one-off.</summary>
    public double RecurringGraphicsPerDay { get; init; } = 1.0;

    /// <summary>The big picture across the whole period, most important first.</summary>
    private List<DayCount> PerDay(List<(DiagEvent Raw, FlaggedEvent Event, CrashRule Rule)> matched) =>
        matched
            .GroupBy(m => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(m.Event.Time, Zone).DateTime))
            .OrderBy(g => g.Key)
            .Select(g => new DayCount(g.Key,
                g.Count(m => m.Rule.Area == Area.Graphics),
                g.Count(m => m.Rule.IsCrash && m.Rule.Area != Area.Graphics),
                g.Count(m => m.Rule.Area != Area.Graphics && !m.Rule.IsCrash)))
            .ToList();

    private List<string> Summarize(List<(DiagEvent Raw, FlaggedEvent Event, CrashRule Rule)> matched, List<DiagEvent> all, PcInfo? pc)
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
        var recurringGraphics = notes.Count > 0;
        if (recurringGraphics && pc is { IsLaptop: true })
        {
            notes.Add("This is a laptop, so also check: use the original charger and keep it plugged in; set the " +
                "maker's app (Armoury Crate, Legion Space/Vantage, Omen Hub, Dragon Center...) to its standard or " +
                "balanced mode; if there is a GPU or MUX switch, try \"dGPU only\" and then \"Hybrid/Optimus\" and see " +
                "whether the problems follow one mode; install the graphics driver from the laptop maker's support page " +
                "if the newest NVIDIA/AMD driver does not help; update the BIOS from the laptop maker.");
        }
        if (graphics.Count > 0 && Mgc.Diag.Checks.GpuEvidence.FromEvents(matched.Select(m => m.Raw), pc) is { Card: not null } blame)
        {
            notes.Insert(0, $"The failing graphics card is the {blame.Card.Name}: {blame.Why}. " +
                (pc?.Gpus.Count > 1 ? "The other graphics in the list are not the problem. " : "") +
                "Use \"GPU (AI load)\" in the window app to find out whether the cause is power, heat, video memory or the driver.");
        }
        if (recurringGraphics && pc is not null)
        {
            var blamed = Mgc.Diag.Checks.GpuEvidence.FromEvents(matched.Select(m => m.Raw), pc).Card;
            foreach (var gpu in pc.Gpus.Where(g => (blamed is null ? !g.IsIntegrated : g == blamed) && g.DriverDate is { } d && pc.LastBoot is { } b && b - d > TimeSpan.FromDays(180)))
            {
                notes.Add($"The {gpu.Name} driver ({gpu.FriendlyDriverVersion}) is from {gpu.DriverDate:yyyy-MM-dd}, more than " +
                    "6 months old. Try a newer one.");
            }
        }
        if (pc is { IsLaptop: true, OnCharger: false })
        {
            notes.Add("The laptop is running on battery right now. The GPU gets less power on battery, and some laptops " +
                "are only unstable on battery or only on the charger. Note which one it is when problems happen.");
        }
        if (matched.Any(m => m.Event.Detail?.Contains("0x1A8", StringComparison.Ordinal) == true || m.Event.Detail?.Contains("0x1B8", StringComparison.Ordinal) == true))
        {
            notes.Add("Windows itself detected black screens (codes 0x1A8 and 0x1B8): the graphics card stopped showing " +
                "a picture and had to be reset. That matches the monitor going black.");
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
