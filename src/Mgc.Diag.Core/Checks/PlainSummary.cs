using Mgc.Diag.Analysis;
using Mgc.Diag.Pc;

namespace Mgc.Diag.Checks;

/// <summary>
/// The report in plain words for people who are not technical: is the PC OK, which part is at
/// fault, how bad it is, whether the last change helped, and the one thing to do now.
/// </summary>
public static class PlainSummary
{
    public static (CheckSection Summary, CheckSection? History) Build(ScanReport? events, CheckSection? verdict, FixState fixes, DateTimeOffset now)
    {
        var items = new List<CheckItem>();
        if (events is null)
        {
            items.Add(new CheckItem("Your PC", "not checked yet: click \"Run full check\" or \"Check Event Viewer\"", CheckState.Info));
            return (new CheckSection("plain", "In plain words", items, []), null);
        }
        var marks = events.Marks ?? [];
        var all = FixTracker.Episodes(marks.Select(m => m.Time));
        var graphics = FixTracker.Episodes(marks.Where(m => m.Graphics).Select(m => m.Time));
        var days = Math.Max(1, (int)Math.Round((events.Until - events.Since).TotalDays));
        var results = fixes.Fixes.OrderBy(f => f.Time).Select(f => FixTracker.Judge(f, all, events.Since, events.Until)).ToList();

        if (all.Count == 0)
        {
            items.Add(new CheckItem("Your PC", $"OK: no crashes or black screens in the last {days} days.", CheckState.Ok));
        }
        else
        {
            var gpu = graphics.Count * 2 >= all.Count;
            var card = verdict?.Items.FirstOrDefault(i => i.Name == "Failing card" && i.State == CheckState.Problem)?.Value;
            var last24 = all.Count(t => t > events.Until.AddHours(-24));
            var perDay = all.Count / (double)days;
            var bad = last24 > 0 || perDay >= 1 ? CheckState.Problem : CheckState.Warning;
            items.Add(new CheckItem("Your PC", gpu
                ? $"Not OK: the graphics card{(card is null ? "" : $" ({card})")} keeps failing. The screen goes black and Windows restarts the graphics driver."
                : "Not OK: the PC crashed or restarted on its own.", bad));
            items.Add(new CheckItem("How bad", $"{all.Count} black screen(s) or crash(es) in {days} days" +
                (perDay >= 1 ? $", about {perDay:0} a day" : "") + $"; {last24} in the last 24 hours. The last one: {all[^1].ToLocalTime():d MMM HH:mm}.", bad));
            if (verdict?.Items.FirstOrDefault(i => i.Name == "Most likely cause") is { } cause)
            {
                var chance = verdict.Items.FirstOrDefault(i => i.Name.StartsWith("Chance:", StringComparison.Ordinal));
                items.Add(new CheckItem("Most likely cause", cause.Value + (chance is null ? "" : $" ({chance.Value.Split(' ')[0]} % likely)"), cause.State));
            }
        }

        var latest = results.LastOrDefault();
        if (latest is not null)
        {
            items.Add(new CheckItem("Since your last change", latest.Text, latest.Outcome switch
            {
                FixOutcome.Worked => CheckState.Ok,
                FixOutcome.DidNotWork => CheckState.Problem,
                _ => CheckState.Info,
            }));
        }

        if (all.Count > 0)
        {
            var plan = FixTracker.Plan(CauseOf(verdict));
            var next = FixTracker.Next(plan, fixes.Fixes);
            if (latest is { Outcome: FixOutcome.Worked } && latest.Fix.Time > all[^1])
            {
                items.Add(new CheckItem("Do this now", "Nothing: keep the last change. Check again in a few days.", CheckState.Ok));
            }
            else if (latest is { Outcome: FixOutcome.TooEarly })
            {
                items.Add(new CheckItem("Do this now", "Use the PC as usual and check again later (the black box can record meanwhile)." +
                    (next is null ? "" : $" If a black screen comes back, the next step is: {next.Title}."), CheckState.Info));
            }
            else if (next is not null)
            {
                items.Add(new CheckItem("Do this now", next.Title, CheckState.Warning, next.HowTo +
                    (next.Detect == "manual" ? " Then click \"I did this\" so the program can tell you if it worked." : " The program notices this change by itself and tells you if it worked.")));
            }
            else
            {
                items.Add(new CheckItem("Do this now", "All the usual fixes were tried. Contact the seller or the maker for a warranty check, and show them this report.", CheckState.Problem));
            }
        }

        CheckSection? history = null;
        if (results.Count > 0)
        {
            history = new CheckSection("fix_history", "Fixes tried",
                results.Select(r => new CheckItem($"{r.Fix.Time.ToLocalTime():d MMM HH:mm} {r.Fix.Title}", (r.Fix.Detail.Length > 0 ? r.Fix.Detail + ". " : "") + r.Outcome switch
                {
                    FixOutcome.Worked => "Worked",
                    FixOutcome.DidNotWork => $"Did not work ({r.ProblemsSince} problem(s) after it)",
                    _ => "Too early to tell",
                }, r.Outcome switch { FixOutcome.Worked => CheckState.Ok, FixOutcome.DidNotWork => CheckState.Problem, _ => CheckState.Info })).ToList(),
                ["Changes to the BIOS, the graphics driver and the power cap are noticed by the program; other fixes are marked with \"I did this\"."]);
        }
        return (new CheckSection("plain", "In plain words", items, []), history);
    }

    /// <summary>The fix plan for this verdict's most likely cause (the driver plan when it is not clear).</summary>
    public static IReadOnlyList<FixStep> PlanFor(CheckSection? verdict) => FixTracker.Plan(CauseOf(verdict));

    private static GpuCause? CauseOf(CheckSection? verdict)
    {
        var text = verdict?.Items.FirstOrDefault(i => i.Name == "Most likely cause")?.Value;
        return text is null ? null : Enum.GetValues<GpuCause>().Cast<GpuCause?>().FirstOrDefault(c => text.StartsWith(GpuVerdict.Name(c!.Value), StringComparison.Ordinal));
    }
}
