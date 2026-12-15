using Mgc.Diag.Events;
using Mgc.Diag.Pc;
using Mgc.Diag.Rules;

namespace Mgc.Diag.Analysis;

/// <summary>One matched event, with the rule's title and the detail taken from it.</summary>
public sealed record FlaggedEvent(DateTimeOffset Time, string RuleCode, Severity Severity, string Title, string? Detail, string Source, string Message);

/// <summary>Context event near a crash that no rule knows, kept because it is an error.</summary>
public sealed record OtherEvent(DateTimeOffset Time, string Source, EventLevel Level, string Message);

/// <summary>All events of one rule in the period, counted.</summary>
public sealed record Finding(
    string RuleCode,
    Severity Severity,
    Area Area,
    string Title,
    string Explanation,
    string WhatToCheck,
    int Count,
    DateTimeOffset First,
    DateTimeOffset Last,
    IReadOnlyList<string> Details);

/// <summary>One crash, black screen or unexpected restart, with what was logged around it.</summary>
public sealed record Incident(
    DateTimeOffset Time,
    string Verdict,
    string Explanation,
    string WhatToCheck,
    Area LikelyArea,
    IReadOnlyList<FlaggedEvent> Flagged,
    IReadOnlyList<OtherEvent> OtherErrors);

/// <summary>Problems on one day (the PC's local date), to see whether a fix worked.</summary>
public sealed record DayCount(DateOnly Day, int Graphics, int Crashes, int Other);

/// <summary>When one problem happened: a graphics problem (black screen, GPU hang) or a crash/restart.</summary>
public sealed record ProblemMark(DateTimeOffset Time, bool Graphics, bool Crash);

/// <summary>The result of one Event Viewer check.</summary>
public sealed record ScanReport(
    string Computer,
    DateTimeOffset Since,
    DateTimeOffset Until,
    int EventsRead,
    IReadOnlyList<Incident> Incidents,
    IReadOnlyList<Finding> Findings,
    IReadOnlyList<string> Summary,
    IReadOnlyList<DayCount> PerDay,
    PcInfo? Pc = null,
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<ProblemMark>? Marks = null)
{
    /// <summary>Worst severity found, or Info when nothing was found.</summary>
    public Severity Worst => Findings.Count == 0 ? Severity.Info : Findings.Max(f => f.Severity);
}
