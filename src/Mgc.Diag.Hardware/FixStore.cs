using System.Runtime.Versioning;
using Mgc.Diag.Analysis;
using Mgc.Diag.Checks;
using Mgc.Diag.Pc;

namespace Mgc.Diag.Hardware;

/// <summary>Keeps the fixes tried (fixes.json) and builds the plain-words summary.</summary>
[SupportedOSPlatform("windows")]
public static class FixStore
{
    private static readonly object Gate = new();

    private static string FilePath => Path.Combine(CrashLog.Folder, "fixes.json");

    public static FixState Load()
    {
        lock (Gate)
        {
            try
            {
                return File.Exists(FilePath) ? FixState.FromJson(File.ReadAllText(FilePath)) : FixState.Empty;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return FixState.Empty;
            }
        }
    }

    public static void Save(FixState state)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(CrashLog.Folder);
                File.WriteAllText(FilePath, state.ToJson());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>What the PC looks like now: BIOS, graphics driver and power cap.</summary>
    public static FixSnapshot Snapshot(PcInfo pc)
    {
        int? cap = null;
        try
        {
            if (PowerCap.Read() is { Default: > 0 } l)
            {
                cap = (int)Math.Round(l.Current / l.Default * 100);
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write("fix snapshot: power limit", ex);
        }
        return new FixSnapshot(DateTimeOffset.Now, pc.Bios, Diagnostics.MainCard(pc)?.DriverVersion, cap);
    }

    /// <summary>Notices changes since the last check, saves them, and builds the summary and the fix history.</summary>
    public static (CheckSection Summary, CheckSection? History, FixStep? Next) Update(ScanReport? events, CheckSection? verdict, PcInfo? pc)
    {
        var state = Load();
        if (pc is not null)
        {
            var detected = FixTracker.Detect(state, Snapshot(pc), pc.LastBoot);
            foreach (var f in detected.Fixes.Skip(state.Fixes.Count))
            {
                CrashLog.Step($"fix noticed: {f.Title}, {f.Detail}");
            }
            state = detected;
            Save(state);
        }
        var (summary, history) = PlainSummary.Build(events, verdict, state, DateTimeOffset.Now);
        return (summary, history, FixTracker.Next(PlainSummary.PlanFor(verdict), state.Fixes));
    }

    /// <summary>The user did a fix the program cannot notice by itself.</summary>
    public static void MarkDone(FixStep step)
    {
        var state = FixTracker.Mark(Load(), step, DateTimeOffset.Now);
        Save(state);
        CrashLog.Step("fix marked done: " + step.Title);
    }
}
