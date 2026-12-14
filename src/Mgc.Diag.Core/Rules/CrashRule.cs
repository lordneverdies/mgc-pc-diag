using Mgc.Diag.Events;

namespace Mgc.Diag.Rules;

public enum Severity
{
    Info = 0,
    Warning = 1,
    Error = 2,
    Critical = 3,
}

/// <summary>What part of the PC a rule points at. Used to work out the likely cause of a crash.</summary>
public enum Area
{
    Graphics,
    Power,
    Bluescreen,
    Hardware,
    Disk,
    Cpu,
    Memory,
    Apps,
    Services,
    Shutdown,
}

/// <summary>
/// One known kind of problem event and what to tell the person about it, in plain words.
/// </summary>
/// <param name="Code">Stable id, used in reports and by the PC client later.</param>
/// <param name="Providers">Event providers it matches (case ignored); any of them.</param>
/// <param name="EventIds">Event ids it matches; empty means any id from these providers.</param>
/// <param name="IsCrash">True when the event marks a crash, black screen or unexpected restart.</param>
/// <param name="When">Extra test on the event; null matches all.</param>
/// <param name="Detail">A one-line detail taken from the event, such as the program that crashed.</param>
/// <param name="MinLevel">Ignore events less serious than this (for providers matched by name only).</param>
public sealed record CrashRule(
    string Code,
    string[] Providers,
    int[] EventIds,
    Severity Severity,
    Area Area,
    bool IsCrash,
    string Title,
    string Explanation,
    string WhatToCheck,
    Func<DiagEvent, bool>? When = null,
    Func<DiagEvent, string?>? Detail = null,
    EventLevel MinLevel = EventLevel.Information)
{
    public bool Matches(DiagEvent e) =>
        Providers.Any(p => string.Equals(p, e.Provider, StringComparison.OrdinalIgnoreCase))
        && (EventIds.Length == 0 || EventIds.Contains(e.EventId))
        && e.Level <= MinLevel
        && (When is null || When(e));
}
