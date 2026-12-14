using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.Versioning;
using Mgc.Diag.Events;

namespace Mgc.Diag.Sources;

/// <summary>
/// Reads this PC's Event Viewer (the System and Application logs). Needs no admin rights for these
/// two logs. Asks Windows only for critical, error and warning events, plus the few information
/// events the rules need (Windows Error Reporting 1001), so a long period stays quick.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsEventSource : IEventSource
{
    public static readonly string[] DefaultLogs = ["System", "Application"];

    public IReadOnlyList<string> Logs { get; init; } = DefaultLogs;

    /// <summary>Safety cap per log, newest first.</summary>
    public int MaxPerLog { get; init; } = 50_000;

    /// <summary>Logs that could not be read, with the reason (filled by <see cref="Read"/>).</summary>
    public List<string> Problems { get; } = [];

    public IEnumerable<DiagEvent> Read(DateTimeOffset since, CancellationToken cancel = default)
    {
        var ms = Math.Max(0, (long)(DateTimeOffset.UtcNow - since).TotalMilliseconds);
        var xpath = string.Create(CultureInfo.InvariantCulture,
            $"*[System[TimeCreated[timediff(@SystemTime) <= {ms}] and (Level=1 or Level=2 or Level=3 or EventID=1001 or EventID=1201 or EventID=1202)]]");

        foreach (var log in Logs)
        {
            var query = new EventLogQuery(log, PathType.LogName, xpath) { ReverseDirection = true };
            EventLogReader reader;
            try
            {
                reader = new EventLogReader(query);
            }
            catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
            {
                Problems.Add($"{log}: {ex.Message}");
                continue;
            }

            using (reader)
            {
                for (var n = 0; n < MaxPerLog; n++)
                {
                    cancel.ThrowIfCancellationRequested();
                    EventRecord? record;
                    try
                    {
                        record = reader.ReadEvent();
                    }
                    catch (EventLogException ex)
                    {
                        Problems.Add($"{log}: {ex.Message}");
                        break;
                    }
                    if (record is null)
                    {
                        break;
                    }
                    using (record)
                    {
                        var e = Convert(record);
                        if (e is not null)
                        {
                            yield return e;
                        }
                    }
                }
            }
        }
    }

    private static DiagEvent? Convert(EventRecord record)
    {
        string? message;
        try
        {
            message = record.FormatDescription();
        }
        catch (EventLogException)
        {
            message = null; // the provider's message file is missing; the event data is still there
        }
        return EventXml.Parse(record.ToXml(), message);
    }
}
