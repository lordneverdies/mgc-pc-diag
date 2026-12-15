using Mgc.Diag.Analysis;
using Mgc.Diag.Checks;

namespace Mgc.Diag.Tests;

public class FixTrackerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    // A black screen every 4 hours (each writes 3 events within a minute) until the fix.
    private static List<ProblemMark> Marks(DateTimeOffset until) =>
        Enumerable.Range(0, 1000).Select(i => Start.AddHours(i * 4)).TakeWhile(t => t < until)
            .SelectMany(t => new[] { t, t.AddSeconds(20), t.AddSeconds(40) })
            .Select(t => new ProblemMark(t, true, false)).ToList();

    private static ScanReport Scan(List<ProblemMark> marks, DateTimeOffset until) =>
        new("PC", Start, until, 1000, [], [], [], [], null, marks);

    [Fact]
    public void Events_close_together_count_as_one_episode()
    {
        var e = FixTracker.Episodes(Marks(Start.AddDays(1)).Select(m => m.Time));
        Assert.Equal(6, e.Count);
    }

    [Fact]
    public void Bios_and_driver_changes_are_noticed_and_dated_at_the_restart()
    {
        var s = FixTracker.Detect(FixState.Empty, new FixSnapshot(Start, "F9a", "32.0.15.6214", 100), null);
        Assert.Empty(s.Fixes);
        var boot = Start.AddDays(2);
        s = FixTracker.Detect(s, new FixSnapshot(Start.AddDays(3), "F11", "32.0.15.6214", 80), boot);
        Assert.Contains(s.Fixes, f => f.Id == "bios" && f.Time == boot && f.Detail.Contains("F11", StringComparison.Ordinal));
        Assert.Contains(s.Fixes, f => f.Id == "powercap");
        Assert.DoesNotContain(s.Fixes, f => f.Id == "driver");
    }

    [Fact]
    public void No_problems_for_three_usual_gaps_means_fixed()
    {
        var fix = new FixRecord(Start.AddDays(5), "bios", "BIOS update", "", true);
        var e = FixTracker.Episodes(Marks(fix.Time).Select(m => m.Time));
        var early = FixTracker.Judge(fix, e, Start, fix.Time.AddHours(5));
        Assert.Equal(FixOutcome.TooEarly, early.Outcome);
        Assert.Contains("0 black screens so far", early.Text);
        var later = FixTracker.Judge(fix, e, Start, fix.Time.AddHours(13));
        Assert.Equal(FixOutcome.Worked, later.Outcome);
        Assert.Contains("Looks fixed", later.Text);
    }

    [Fact]
    public void A_problem_after_the_fix_means_it_did_not_work_and_the_next_fix_is_recommended()
    {
        var fixTime = Start.AddDays(5);
        var marks = Marks(fixTime);
        marks.Add(new ProblemMark(fixTime.AddHours(2), true, false));
        var until = fixTime.AddHours(3);
        var state = new FixState([new FixRecord(fixTime, "reseat_cable", "Reseat the 12V-2x6 power cable", "marked as done", false)], null);
        var verdict = new CheckSection("gpu_verdict", "GPU verdict",
            [new CheckItem("Failing card", "NVIDIA GeForce RTX 5090", CheckState.Problem),
             new CheckItem("Chance: Power (PSU, 12V-2x6 cable)", "62 %  ████"),
             new CheckItem("Most likely cause", GpuVerdict.Name(GpuCause.Power), CheckState.Problem)], []);
        var (plain, history) = PlainSummary.Build(Scan(marks, until), verdict, state, until);
        Assert.Contains(plain.Items, i => i.Name == "Your PC" && i.Value.Contains("RTX 5090", StringComparison.Ordinal));
        Assert.Contains(plain.Items, i => i.Name == "Since your last change" && i.State == CheckState.Problem);
        Assert.Contains(plain.Items, i => i.Name == "Do this now" && i.Value.StartsWith("Cap the graphics card", StringComparison.Ordinal));
        Assert.Contains(plain.Items, i => i.Name == "Most likely cause" && i.Value.Contains("62 % likely", StringComparison.Ordinal));
        Assert.NotNull(history);
        Assert.Contains("Did not work", history!.Items[0].Value);
    }

    [Fact]
    public void A_pc_without_problems_is_ok_in_plain_words()
    {
        var until = Start.AddDays(14);
        var (plain, history) = PlainSummary.Build(Scan([], until), null, FixState.Empty, until);
        Assert.Equal(CheckState.Ok, plain.State);
        Assert.Null(history);
    }

    [Fact]
    public void Fix_state_round_trips()
    {
        var s = new FixState([new FixRecord(Start, "bios", "BIOS update", "F9a -> F11", true)], new FixSnapshot(Start, "F11", "x", 80));
        var back = FixState.FromJson(s.ToJson());
        Assert.Equal("F11", back.Last?.Bios);
        Assert.Single(back.Fixes);
        Assert.Empty(FixState.FromJson("{bad").Fixes);
    }
}
