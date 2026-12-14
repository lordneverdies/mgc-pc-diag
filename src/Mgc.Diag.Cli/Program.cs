using Mgc.Diag.Cli;
using System.Globalization;
using Mgc.Diag.Analysis;
using Mgc.Diag.Events;
using Mgc.Diag.Reports;
using Mgc.Diag.Rules;
using Mgc.Diag.Sources;

// mgc-diag: checks Event Viewer for crashes, black screens and hardware errors, and explains them.
//
//   mgc-diag                       check this PC, last 14 days
//   mgc-diag --days 3              check the last 3 days
//   mgc-diag --json report.json    also save the result as JSON
//   mgc-diag --from-xml file.xml   check an export made with: wevtutil qe System /f:RenderedXml > file.xml

var days = 14;
string? jsonPath = null;
string? xmlPath = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--days" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d > 0:
            days = d;
            i++;
            break;
        case "--json" when i + 1 < args.Length:
            jsonPath = args[++i];
            break;
        case "--from-xml" when i + 1 < args.Length:
            xmlPath = args[++i];
            break;
        case "-h" or "--help" or "/?":
            PrintHelp();
            return 0;
        default:
            Console.Error.WriteLine($"Unknown option: {args[i]}");
            PrintHelp();
            return 2;
    }
}

var until = DateTimeOffset.UtcNow;
var since = until.AddDays(-days);
IEventSource source;
if (xmlPath is not null)
{
    if (!File.Exists(xmlPath))
    {
        Console.Error.WriteLine($"File not found: {xmlPath}");
        return 2;
    }
    source = new XmlFileEventSource(xmlPath);
    since = DateTimeOffset.MinValue; // an export is checked whole
}
else if (OperatingSystem.IsWindows())
{
    source = new WindowsEventSource();
}
else
{
    Console.Error.WriteLine("Reading Event Viewer works only on Windows. Use --from-xml with an exported file.");
    return 2;
}

Console.WriteLine(xmlPath is null ? $"Reading Event Viewer, last {days} days..." : $"Reading {xmlPath}...");
List<DiagEvent> events;
try
{
    events = source.Read(since).ToList();
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
{
    Console.Error.WriteLine($"Could not read the events: {ex.Message}");
    if (Launch.StartedByDoubleClick())
    {
        Console.WriteLine("Press any key to close this window.");
        Console.ReadKey(intercept: true);
    }
    return 1;
}
if (OperatingSystem.IsWindows() && source is WindowsEventSource w)
{
    foreach (var p in w.Problems)
    {
        Console.Error.WriteLine($"Warning: could not read {p}");
    }
}
if (xmlPath is not null && events.Count > 0)
{
    since = events.Min(e => e.Time);
    until = events.Max(e => e.Time);
}

var report = new Analyzer().Analyze(events, since, until, xmlPath is null ? Environment.MachineName : "");
var text = ReportWriter.ToText(report);
Console.WriteLine();
Console.WriteLine(text);

// Always keep a copy, so a double-click that closes the window loses nothing.
var savedTo = Launch.SaveText(text, $"mgc-diag-report-{DateTime.Now:yyyyMMdd-HHmm}.txt");
if (savedTo is not null)
{
    Console.WriteLine($"Report saved to {savedTo}");
}

if (jsonPath is not null)
{
    File.WriteAllText(jsonPath, ReportWriter.ToJson(report));
    Console.WriteLine($"Saved JSON report to {Path.GetFullPath(jsonPath)}");
}

if (Launch.StartedByDoubleClick())
{
    if (savedTo is not null)
    {
        Launch.OpenInNotepad(savedTo);
    }
    Console.WriteLine();
    Console.WriteLine("Press any key to close this window.");
    Console.ReadKey(intercept: true);
}

// 0 = nothing serious, 1 = warnings only, 3 = errors or crashes found (2 is bad usage).
return report.Worst switch
{
    Severity.Critical or Severity.Error => 3,
    Severity.Warning => 1,
    _ => 0,
};

static void PrintHelp() => Console.WriteLine("""
    mgc-diag - checks Event Viewer for crashes, black screens and hardware errors

      mgc-diag                       check this PC, last 14 days
      mgc-diag --days 3              check the last 3 days
      mgc-diag --json report.json    also save the result as JSON
      mgc-diag --from-xml file.xml   check an exported log instead of this PC
                                     (export with: wevtutil qe System /f:RenderedXml > file.xml)
    """);
