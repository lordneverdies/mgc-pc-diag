using System.Globalization;
using System.Text;

namespace Mgc.Diag.Checks;

/// <summary>How one line of an extra check came out. Ordered from good to bad.</summary>
public enum CheckState
{
    Info = 0,
    Ok = 1,
    Warning = 2,
    Problem = 3,
}

/// <summary>One line of an extra check: a name, what was found and, when it is not fine, what to do.</summary>
public sealed record CheckItem(string Name, string Value, CheckState State = CheckState.Info, string? Advice = null);

/// <summary>
/// The result of one extra check (gaming setup, network, disk health, crash dumps...). Every extra
/// check returns this one shape, so the console, the window app, the reports and the PC client can
/// show all of them the same way.
/// </summary>
/// <param name="Id">Stable id, such as "setup" or "network". Used by the PC client.</param>
/// <param name="Problem">Set when the check could not run at all (for example "needs administrator").</param>
public sealed record CheckSection(string Id, string Title, IReadOnlyList<CheckItem> Items, IReadOnlyList<string> Notes, string? Problem = null)
{
    public CheckState State => Items.Count == 0 ? CheckState.Info : Items.Max(i => i.State);

    /// <summary>A one-line summary: the worst lines, or that all is fine.</summary>
    public string Headline
    {
        get
        {
            if (Problem is { Length: > 0 } p && Items.Count == 0)
            {
                return "Not checked: " + p;
            }
            var bad = Items.Where(i => i.State >= CheckState.Warning).OrderByDescending(i => i.State).ToList();
            return bad.Count == 0
                ? "No problems found."
                : string.Join("; ", bad.Take(3).Select(i => $"{i.Name}: {i.Value}")) + (bad.Count > 3 ? $" (+{bad.Count - 3} more)" : "");
        }
    }

    public static CheckSection Failed(string id, string title, string problem) => new(id, title, [], [], problem);
}

/// <summary>Plain-text output for extra checks.</summary>
public static class CheckWriter
{
    public static string Label(CheckState s) => s switch
    {
        CheckState.Ok => "OK",
        CheckState.Warning => "WARNING",
        CheckState.Problem => "PROBLEM",
        _ => "",
    };

    public static string ToText(CheckSection s)
    {
        var sb = new StringBuilder();
        sb.AppendLine(s.Title.ToUpperInvariant());
        if (s.Problem is { Length: > 0 } p)
        {
            sb.AppendLine("  " + p);
        }
        var width = s.Items.Count == 0 ? 0 : Math.Min(34, s.Items.Max(i => i.Name.Length));
        foreach (var i in s.Items)
        {
            var label = Label(i.State);
            sb.Append(CultureInfo.InvariantCulture, $"  {(label.Length > 0 ? "[" + label + "]" : ""),-10}{i.Name.PadRight(width)}  {i.Value}").AppendLine();
            if (i.Advice is { Length: > 0 } a && i.State >= CheckState.Warning)
            {
                sb.AppendLine("            -> " + a);
            }
        }
        foreach (var n in s.Notes)
        {
            sb.AppendLine("  * " + n);
        }
        return sb.ToString();
    }

    public static string ToText(IEnumerable<CheckSection> sections) => string.Join(Environment.NewLine, sections.Select(ToText));
}
