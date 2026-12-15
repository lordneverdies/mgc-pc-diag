using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mgc.Diag.Checks;
using Mgc.Diag.Online;
using Mgc.Diag.Rules;
using Mgc.Diag.Testing;

namespace Mgc.Diag.Health;

public enum HealthStatus
{
    Ok,
    Warning,
    Problem,
}

public sealed record HealthIncident(DateTimeOffset Time, string Verdict, string Area);

public sealed record HealthFinding(string Code, string Severity, string Title, int Count, DateTimeOffset Last);

public sealed record HealthTest(string Component, string Status, string Summary, DateTimeOffset? When);

/// <summary>One extra check (setup, network, smart, dumps, reliability, gpu_link, stutter, bench) in short.</summary>
public sealed record HealthCheck(string Id, string State, string Headline);

/// <summary>
/// The short health message for the MGC PC client and Hub: small (well under the Hub link's
/// 64 KB frame), stable field names, no personal data. See docs/pc-client-integration.md.
/// </summary>
public sealed record HealthSummary(
    int Version,
    string Computer,
    DateTimeOffset Created,
    HealthStatus Status,
    string Headline,
    IReadOnlyList<string> Notes,
    int DaysChecked,
    int CrashesLast7Days,
    int GraphicsProblemsLast7Days,
    IReadOnlyList<HealthIncident> Incidents,
    IReadOnlyList<HealthFinding> Findings,
    string? Gpu,
    string? GpuDriver,
    string? GpuDriverNewest,
    bool? GpuDriverOutdated,
    float? CpuTempMax,
    float? GpuTempMax,
    IReadOnlyList<HealthTest> Tests,
    IReadOnlyList<HealthCheck>? Checks = null)
{
    public const int CurrentVersion = 1;

    /// <summary>Hard cap on the JSON size; notes and lists are cut to stay under it.</summary>
    public const int MaxBytes = 16 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static HealthSummary From(FullReport r, string computer)
    {
        var events = r.Events;
        var since7 = r.Created.AddDays(-7);
        var incidents = events?.Incidents ?? [];
        var findings = events?.Findings ?? [];
        var nvidia = r.Pc?.Gpus.FirstOrDefault(g => g.IsNvidia) ?? r.Pc?.Gpus.FirstOrDefault();
        var newest = nvidia is { IsNvidia: true } ? r.Updates?.Nvidia?.Version : null;
        bool? outdated = newest is not null && nvidia is not null ? NvidiaFeed.CompareVersions(nvidia.FriendlyDriverVersion, newest) < 0 : null;

        float? Max(string kind) => r.Sensors.Where(s => s.HardwareKind == kind && s.Kind == "Temperature" && s.Value > 0 && !s.IsLimit)
            .Select(s => s.Max ?? s.Value).Max();

        var crashes7 = incidents.Count(i => i.Time >= since7);
        var graphics7 = events?.PerDay.Where(d => d.Day >= DateOnly.FromDateTime(since7.LocalDateTime)).Sum(d => d.Graphics) ?? 0;

        var failedTests = r.Tests.Where(t => t.Status == TestStatus.Fail).ToList();
        var worst = events?.Worst ?? Severity.Info;
        var diskFailing = r.Extra.Any(c => c.Id == "smart" && c.State == CheckState.Problem);
        var extraWarn = r.Extra.Any(c => c.State >= CheckState.Warning);
        var status = diskFailing || failedTests.Count > 0 || worst >= Severity.Error && crashes7 > 0 || graphics7 >= 7 ? HealthStatus.Problem
            : worst >= Severity.Warning || r.Tests.Any(t => t.Status == TestStatus.Warning) || outdated == true || graphics7 > 0 || extraWarn ? HealthStatus.Warning
            : HealthStatus.Ok;

        var verdict = r.Extra.FirstOrDefault(c => c.Id == "gpu_verdict" && c.State >= CheckState.Warning);
        var headline = diskFailing ? "Disk health problem: " + r.Extra.First(c => c.Id == "smart").Headline
            : failedTests.Count > 0 ? $"{string.Join(", ", failedTests.Select(t => t.Component))} test failed: {failedTests[0].Summary}"
            : verdict is not null && (crashes7 > 0 || graphics7 > 0) ? $"{Math.Max(crashes7, graphics7)} graphics problem(s) or crash(es) in the last 7 days. {verdict.Headline}"
            : incidents.Count > 0 && crashes7 > 0 ? $"{crashes7} crash(es) or black screen(s) in the last 7 days. Latest: {incidents[0].Verdict}"
            : graphics7 > 0 ? $"{graphics7} graphics problem(s) in the last 7 days"
            : outdated == true ? $"Graphics driver {nvidia!.FriendlyDriverVersion} is out of date (newest {newest})"
            : status == HealthStatus.Ok ? "No problems found"
            : findings.FirstOrDefault()?.Title ?? r.Extra.Where(c => c.State >= CheckState.Warning).Select(c => c.Title + ": " + c.Headline).FirstOrDefault() ?? "Minor warnings";

        var s = new HealthSummary(
            CurrentVersion, computer, r.Created, status, Trim(headline, 200),
            (events?.Summary ?? []).Select(n => Trim(n, 400)).Take(4).ToList(),
            events is null ? 0 : Math.Max(1, (int)Math.Round((events.Until - events.Since).TotalDays)),
            crashes7, graphics7,
            incidents.Take(5).Select(i => new HealthIncident(i.Time, Trim(i.Verdict, 120), i.LikelyArea.ToString().ToLowerInvariant())).ToList(),
            findings.Take(10).Select(f => new HealthFinding(f.RuleCode, f.Severity.ToString().ToLowerInvariant(), f.Title, f.Count, f.Last)).ToList(),
            nvidia?.Name, nvidia?.FriendlyDriverVersion, newest, outdated,
            Max("Cpu"), Max("Gpu"),
            r.Tests.Select(t => new HealthTest(t.Component, t.Status.ToString().ToLowerInvariant(), Trim(t.Summary, 300), r.Created)).ToList(),
            r.Extra.Count == 0 ? null : r.Extra.Select(c => new HealthCheck(c.Id, c.State.ToString().ToLowerInvariant(), Trim(c.Headline, 300))).ToList());

        // Stay under the cap even with odd data.
        while (Encoding.UTF8.GetByteCount(s.ToJson()) > MaxBytes && (s.Notes.Count > 0 || s.Findings.Count > 3))
        {
            s = s.Notes.Count > 0 ? s with { Notes = s.Notes.SkipLast(1).ToList() } : s with { Findings = s.Findings.Take(s.Findings.Count - 1).ToList() };
        }
        return s;
    }

    public string ToJson(bool indented = false) =>
        JsonSerializer.Serialize(this, new JsonSerializerOptions(Json) { WriteIndented = indented });

    public static HealthSummary? FromJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<HealthSummary>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 3)] + "...";
}
