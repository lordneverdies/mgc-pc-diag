using System.Management;
using System.Runtime.Versioning;
using Mgc.Diag.Checks;

namespace Mgc.Diag.Hardware;

/// <summary>Reads Windows' Reliability Monitor history (the "View reliability history" page).</summary>
[SupportedOSPlatform("windows")]
public static class ReliabilityReader
{
    public static CheckSection Check(int days = 60)
    {
        var now = DateTimeOffset.Now;
        var since = ManagementDateTimeConverter.ToDmtfDateTime(now.AddDays(-days).LocalDateTime);
        var records = PcInfoReader.All($"SELECT SourceName, EventIdentifier, ProductName, Message, TimeGenerated FROM Win32_ReliabilityRecords WHERE TimeGenerated > '{since}'")
            .Select(o => new ReliabilityRecord(
                PcInfoReader.Date(o, "TimeGenerated") ?? now,
                PcInfoReader.Str(o, "SourceName"),
                PcInfoReader.Int(o, "EventIdentifier"),
                PcInfoReader.Str(o, "ProductName"),
                PcInfoReader.Str(o, "Message")))
            .ToList();
        var stability = PcInfoReader.All($"SELECT SystemStabilityIndex, TimeGenerated FROM Win32_ReliabilityStabilityMetrics WHERE TimeGenerated > '{since}'")
            .Select(o => (Time: PcInfoReader.Date(o, "TimeGenerated"), Index: o["SystemStabilityIndex"] is { } v ? Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture) : -1))
            .Where(x => x.Time is not null && x.Index >= 0)
            .Select(x => new StabilityPoint(x.Time!.Value, x.Index))
            .ToList();
        return ReliabilityAnalysis.Evaluate(records, stability, now, null);
    }
}
