using System.Text;

namespace Mgc.Diag.Testing;

public static class TestWriter
{
    public static string Label(TestStatus s) => s switch
    {
        TestStatus.Pass => "PASS",
        TestStatus.Warning => "WARNING",
        TestStatus.Fail => "FAIL",
        _ => "NOT RUN",
    };

    public static string ToText(IReadOnlyList<TestResult> results)
    {
        var sb = new StringBuilder();
        sb.AppendLine("COMPONENT TESTS");
        foreach (var r in results)
        {
            sb.AppendLine();
            sb.AppendLine($" [{Label(r.Status)}] {r.Component} ({r.Duration.TotalMinutes:0.0} min)");
            sb.AppendLine($"    {r.Summary}");
            foreach (var d in r.Details)
            {
                sb.AppendLine($"    - {d}");
            }
            if (r.Peaks.Count > 0)
            {
                sb.AppendLine("    Highest values during the test: " + string.Join(", ", r.Peaks.Select(p => $"{p.Name} {p.Max:0} {p.Unit}")));
            }
        }
        return sb.ToString();
    }
}
