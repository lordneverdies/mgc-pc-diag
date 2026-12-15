using System.Globalization;

namespace Mgc.Diag.Checks;

/// <summary>One entry of Windows' Reliability Monitor (Win32_ReliabilityRecords).</summary>
public sealed record ReliabilityRecord(DateTimeOffset Time, string Source, int EventId, string Product, string Message)
{
    public bool IsChange =>
        (Source.Contains("WindowsUpdateClient", StringComparison.OrdinalIgnoreCase) && EventId == 19
         || Source.Equals("MsiInstaller", StringComparison.OrdinalIgnoreCase) && EventId is 11707 or 1033
         || Source.Contains("UserPnp", StringComparison.OrdinalIgnoreCase) && EventId is 20001 or 20003)
        && !IsRoutine;

    /// <summary>Daily virus definitions and Store app updates: they happen all the time and do not break drivers.</summary>
    public bool IsRoutine
    {
        get
        {
            var w = What;
            return w.Contains("Security Intelligence Update", StringComparison.OrdinalIgnoreCase)
                   || w.Contains("KB2267602", StringComparison.OrdinalIgnoreCase)
                   || w.Contains("Malicious Software Removal", StringComparison.OrdinalIgnoreCase)
                   || w.Contains("KB890830", StringComparison.OrdinalIgnoreCase)
                   || System.Text.RegularExpressions.Regex.IsMatch(w, @"^9[A-Z0-9]{11}-")   // Microsoft Store apps
                   || w.Contains("Microsoft Edge", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Drivers, firmware and Windows' own monthly updates: the changes most likely to cause new problems.</summary>
    public int Importance =>
        System.Text.RegularExpressions.Regex.IsMatch(What, @"Display|NVIDIA|AMD|Intel|Firmware|BIOS|Driver|Chipset", System.Text.RegularExpressions.RegexOptions.IgnoreCase) || Source.Contains("UserPnp", StringComparison.OrdinalIgnoreCase) ? 2
        : What.Contains("Cumulative", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

    public bool IsProblem =>
        Source.Equals("Application Error", StringComparison.OrdinalIgnoreCase)
        || Source.Equals("Application Hang", StringComparison.OrdinalIgnoreCase)
        || Source.Contains("SystemErrorReporting", StringComparison.OrdinalIgnoreCase)
        || Source.Equals("Windows Error Reporting", StringComparison.OrdinalIgnoreCase)
        || Source.Equals("EventLog", StringComparison.OrdinalIgnoreCase) && EventId == 6008
        || Source.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase) && EventId == 41;

    /// <summary>A short name for what was installed.</summary>
    public string What
    {
        get
        {
            var s = Product.Length > 0 ? Product : Message;
            var nl = s.IndexOfAny(['\r', '\n']);
            if (nl > 0)
            {
                s = s[..nl];
            }
            const string prefix = "Installation Successful: Windows successfully installed the following update: ";
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                s = s[prefix.Length..];
            }
            return s.Length > 110 ? s[..110] + "..." : s;
        }
    }
}

/// <summary>Windows' daily stability score, 1 (bad) to 10 (good).</summary>
public sealed record StabilityPoint(DateTimeOffset Time, double Index);

public static class ReliabilityAnalysis
{
    public static CheckSection Evaluate(IReadOnlyList<ReliabilityRecord> records, IReadOnlyList<StabilityPoint> stability, DateTimeOffset now, string? problem, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        string D(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var items = new List<CheckItem>();
        var notes = new List<string>();

        if (stability.Count > 0)
        {
            var latest = stability.MaxBy(s => s.Time)!;
            var monthAgo = stability.Where(s => s.Time <= now.AddDays(-28)).MaxBy(s => s.Time);
            var low = stability.MinBy(s => s.Index)!;
            items.Add(new CheckItem("Stability score now", $"{latest.Index:0.0} of 10" + (monthAgo is { } m ? $" (was {m.Index:0.0} four weeks ago)" : ""),
                latest.Index < 3 ? CheckState.Problem : latest.Index < 6 ? CheckState.Warning : CheckState.Ok,
                latest.Index < 6 ? "Windows has recorded many crashes and failures lately. See the changes below for what may have started it." : null));
            items.Add(new CheckItem("Lowest score", $"{low.Index:0.0} on {D(low.Time)}"));
        }

        var problems = records.Where(r => r.IsProblem).OrderBy(r => r.Time).ToList();
        var changes = records.Where(r => r.IsChange).OrderBy(r => r.Time).ToList();
        items.Add(new CheckItem("Problems recorded", problems.Count.ToString(CultureInfo.InvariantCulture)));
        items.Add(new CheckItem("Installs and updates recorded", changes.Count.ToString(CultureInfo.InvariantCulture)));

        var found = 0;
        var flaggedDays = new HashSet<DateOnly>();
        // Most important change first, so a driver wins over an app installed the same day.
        foreach (var c in changes.OrderByDescending(c => c.Importance).ThenBy(c => c.Time))
        {
            var afterEnd = c.Time.AddDays(7) < now ? c.Time.AddDays(7) : now;
            var daysAfter = (afterEnd - c.Time).TotalDays;
            if (daysAfter < 1.5)
            {
                continue;
            }
            var first = problems.Count > 0 ? problems[0].Time : c.Time;
            var beforeStart = c.Time.AddDays(-7) > first ? c.Time.AddDays(-7) : first;
            var daysBefore = Math.Max(1, (c.Time - beforeStart).TotalDays);
            var before = problems.Count(p => p.Time >= beforeStart && p.Time < c.Time) / daysBefore;
            var after = problems.Count(p => p.Time >= c.Time && p.Time < afterEnd) / daysAfter;
            if (after >= 1 && after >= 2 * before + 0.5 && flaggedDays.Add(DateOnly.FromDateTime(c.Time.UtcDateTime)))
            {
                found++;
                if (found <= 5)
                {
                    items.Add(new CheckItem($"After {D(c.Time)}",
                        string.Create(CultureInfo.InvariantCulture, $"problems went from {before:0.#} to {after:0.#} a day after installing: {c.What}"),
                        CheckState.Warning,
                        "This install may have caused the new problems. For a driver, try the previous version (Device Manager > driver > Roll Back, or the maker's older driver). For a Windows update, Settings > Windows Update > Update history > Uninstall updates."));
                }
            }
        }
        if (found == 0 && changes.Count > 0)
        {
            notes.Add("No install or update was followed by a clear rise in problems.");
        }
        foreach (var c in changes.Where(c => c.What.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || c.What.Contains("AMD", StringComparison.OrdinalIgnoreCase) || c.What.Contains("Display", StringComparison.OrdinalIgnoreCase) || c.What.Contains("BIOS", StringComparison.OrdinalIgnoreCase) || c.What.Contains("Firmware", StringComparison.OrdinalIgnoreCase)).TakeLast(4))
        {
            notes.Add($"{D(c.Time)} installed: {c.What}");
        }
        if (records.Count == 0 && stability.Count == 0 && problem is null)
        {
            notes.Add("Reliability Monitor has no data. It may be turned off on this PC.");
        }
        return new CheckSection("reliability", "Reliability history", items, notes, problem);
    }
}
