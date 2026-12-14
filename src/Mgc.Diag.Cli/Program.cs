using System.Globalization;
using System.Text;
using Mgc.Diag.Analysis;
using Mgc.Diag.Cli;
using Mgc.Diag.Hardware;
using Mgc.Diag.Health;
using Mgc.Diag.Reports;
using Mgc.Diag.Rules;
using Mgc.Diag.Sources;
using Mgc.Diag.Testing;

// mgc-diag: Windows PC diagnostics, console version. See PrintHelp below, or run with --help.

Console.OutputEncoding = Encoding.UTF8;
var opt = Options.Parse(args);
if (opt is null)
{
    PrintHelp();
    return 2;
}
if (opt.Command == "help")
{
    PrintHelp();
    return 0;
}

var doubleClick = Launch.StartedByDoubleClick();
if (doubleClick && args.Length == 0)
{
    opt = Menu();
    if (opt is null)
    {
        return 0;
    }
}

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
    Console.WriteLine("Stopping...");
};

int code;
try
{
    code = opt.Command switch
    {
        "events" when opt.FromXml is not null => FromXml(opt),
        "hw" => Hardware(opt),
        "updates" => await Run(opt with { Days = 1 }, sensors: false, online: true, events: false),
        "test" => await Run(opt, sensors: true, online: false, events: false),
        "events" => await Run(opt, sensors: false, online: false, events: true),
        "health" => await Health(opt),
        _ => await Run(opt, sensors: true, online: !opt.Offline, events: true),
    };
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    code = 1;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Stopped.");
    code = 1;
}

if (doubleClick)
{
    Console.WriteLine();
    Console.WriteLine("Press any key to close this window.");
    Console.ReadKey(intercept: true);
}
return code;

// ---------------------------------------------------------------------------------------------

async Task<int> Run(Options o, bool sensors, bool online, bool events)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Checking this PC works only on Windows. Use --from-xml with an exported Event Viewer file.");
        return 2;
    }
    var tests = o.Command == "test" ? (o.Tests.Count > 0 ? o.Tests : TestSuite.Components) : [];
    var plan = o.Minutes is { } m
        ? new TestPlan(TimeSpan.FromMinutes(m), TimeSpan.FromMinutes(m), TimeSpan.FromMinutes(m), o.Thorough ? 4L << 30 : 1L << 30)
        : o.Thorough ? TestPlan.Thorough : TestPlan.Quick;
    if (tests.Count > 0)
    {
        Console.WriteLine($"Running tests: {string.Join(", ", tests)}. Press Ctrl+C to stop. The PC will be slow and loud while they run.");
    }

    var lastLine = "";
    var progress = new Progress<TestProgress>(p =>
    {
        var line = p.Component == "Check" ? p.Message : $"[{p.Component} {p.Fraction:P0}] {p.Message}";
        if (line == lastLine)
        {
            return;
        }
        lastLine = line;
        if (p.Component == "Check" || Console.IsOutputRedirected)
        {
            Console.WriteLine(line);
        }
        else
        {
            Console.Write("\r" + line.PadRight(Math.Max(10, Math.Min(Console.WindowWidth - 1, 119)))[..Math.Max(10, Math.Min(Console.WindowWidth - 1, 119))]);
        }
    });

    var report = await Diagnostics.RunAsync(new CheckOptions { Days = o.Days, Online = online, Sensors = sensors, Tests = tests, Plan = plan }, progress, cancel.Token);
    if (!events)
    {
        report = report with { Events = null };
    }
    Console.WriteLine();
    var text = FullText.Build(report);
    Console.WriteLine(text);
    Save(report, text, o);

    var worst = report.Tests.Any(t => t.Status == TestStatus.Fail) ? Severity.Error : report.Events?.Worst ?? Severity.Info;
    if (report.Tests.Any(t => t.Status == TestStatus.Warning) && worst < Severity.Warning)
    {
        worst = Severity.Warning;
    }
    return ExitCode(worst);
}

void Save(FullReport report, string text, Options o)
{
    var stamp = DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
    var txt = Launch.SaveText(text, $"mgc-diag-report-{stamp}.txt");
    var html = o.HtmlPath is not null
        ? WriteTo(o.HtmlPath, HtmlReport.Build(report, Environment.MachineName))
        : Launch.SaveText(HtmlReport.Build(report, Environment.MachineName), $"mgc-diag-report-{stamp}.html");
    if (txt is not null)
    {
        Console.WriteLine($"Report saved to {txt}");
    }
    if (html is not null)
    {
        Console.WriteLine($"Report saved to {html} (open it in a browser, or send it)");
        if (Launch.StartedByDoubleClick())
        {
            Launch.Open(html);
        }
    }
    if (o.JsonPath is not null && report.Events is { } ev)
    {
        File.WriteAllText(o.JsonPath, ReportWriter.ToJson(ev));
        Console.WriteLine($"Saved JSON report to {Path.GetFullPath(o.JsonPath)}");
    }
}

static string WriteTo(string path, string content)
{
    File.WriteAllText(path, content);
    return Path.GetFullPath(path);
}

async Task<int> Health(Options o)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Works only on Windows.");
        return 2;
    }
    var h = await Diagnostics.HealthAsync(new CheckOptions { Days = o.Days, Online = !o.Offline }, cancel.Token);
    var json = h.ToJson(indented: true);
    if (o.JsonPath is not null)
    {
        File.WriteAllText(o.JsonPath, json);
    }
    Console.WriteLine(json);
    return h.Status switch { HealthStatus.Problem => 3, HealthStatus.Warning => 1, _ => 0 };
}

static int FromXml(Options o)
{
    var source = new XmlFileEventSource(o.FromXml!);
    var events = source.Read(DateTimeOffset.MinValue).ToList();
    var since = events.Count > 0 ? events.Min(e => e.Time) : DateTimeOffset.UtcNow;
    var until = events.Count > 0 ? events.Max(e => e.Time) : DateTimeOffset.UtcNow;
    var report = new Analyzer().Analyze(events, since, until);
    Console.WriteLine(ReportWriter.ToText(report));
    if (o.JsonPath is not null)
    {
        File.WriteAllText(o.JsonPath, ReportWriter.ToJson(report));
    }
    return ExitCode(report.Worst);
}

// 0 = nothing serious, 1 = warnings only, 3 = errors, crashes or failed tests (2 is bad usage).
static int ExitCode(Severity worst) => worst switch
{
    Severity.Critical or Severity.Error => 3,
    Severity.Warning => 1,
    _ => 0,
};

static int Hardware(Options opt)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("The hardware view works only on Windows.");
        return 2;
    }
    var pc = PcInfoReader.Read();
    var header = new StringBuilder();
    ReportWriter.AppendPc(header, pc);

    using var sensors = new SensorReader();
    sensors.Read();
    if (!opt.Watch)
    {
        Thread.Sleep(1000);
        Console.WriteLine(header);
        Console.WriteLine(HardwareWriter.Sensors(sensors.Read(), showMinMax: false));
        return 0;
    }

    StreamWriter? log = null;
    if (opt.LogPath is not null)
    {
        var isNew = !File.Exists(opt.LogPath);
        log = new StreamWriter(opt.LogPath, append: true) { AutoFlush = true };
        if (isNew)
        {
            log.WriteLine("time,hardware,kind,sensor,value");
        }
    }
    using (log)
    {
        var started = DateTime.Now;
        while (true)
        {
            var readings = sensors.Read();
            var now = DateTime.Now;
            if (log is not null)
            {
                foreach (var r in readings.Where(r => r.Value is not null))
                {
                    log.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{now:yyyy-MM-dd HH:mm:ss},\"{r.Hardware}\",{r.Kind},\"{r.Name}\",{r.Value:0.###}"));
                }
            }
            if (!Console.IsOutputRedirected)
            {
                Console.Clear();
            }
            Console.WriteLine($"Live hardware view, watching since {started:HH:mm:ss}. Press any key to stop." +
                (log is not null ? $" Logging to {Path.GetFullPath(opt.LogPath!)}" : ""));
            Console.WriteLine(header);
            Console.WriteLine(HardwareWriter.Sensors(readings, showMinMax: true));
            for (var i = 0; i < 10; i++)
            {
                if (!Console.IsInputRedirected && Console.KeyAvailable)
                {
                    Console.ReadKey(intercept: true);
                    return 0;
                }
                Thread.Sleep(100);
            }
        }
    }
}

static Options? Menu()
{
    Console.WriteLine("MGC PC Diagnostics (console). For the window version, open \"MGC PC Diagnostics.exe\".");
    Console.WriteLine();
    Console.WriteLine("  1  Full check: PC details, crashes in Event Viewer, driver and BIOS updates, sensors (recommended)");
    Console.WriteLine("  2  Live hardware view: temperatures, clocks, usage, fans (updates every second)");
    Console.WriteLine("  3  Live hardware view and save to a log file (leave it running while you play)");
    Console.WriteLine("  4  Quick component tests: CPU, RAM, disk, GPU (about 4 minutes)");
    Console.WriteLine("  5  Thorough component tests (about 40 minutes)");
    Console.WriteLine("  6  Check for driver and BIOS updates only");
    Console.WriteLine("  7  Event Viewer check only");
    Console.WriteLine("  Q  Quit");
    Console.WriteLine();
    Console.Write("Choose 1-7: ");
    var key = Console.ReadKey().KeyChar;
    Console.WriteLine();
    Console.WriteLine();
    return key switch
    {
        '1' => new Options("check"),
        '2' => new Options("hw") { Watch = true },
        '3' => new Options("hw") { Watch = true, LogPath = Path.Combine(AppContext.BaseDirectory, $"mgc-diag-sensors-{DateTime.Now:yyyyMMdd-HHmm}.csv") },
        '4' => new Options("test"),
        '5' => new Options("test") { Thorough = true },
        '6' => new Options("updates"),
        '7' => new Options("events"),
        _ => null,
    };
}

static void PrintHelp() => Console.WriteLine("""
    mgc-diag - Windows PC diagnostics (console version)

      mgc-diag                     full check: PC details, Event Viewer crashes, updates, sensors
                                   (double-click shows a menu instead)
      mgc-diag events              Event Viewer check only
      mgc-diag hw                  hardware and sensors, once
      mgc-diag hw --watch          live sensors, every second, with min and max
      mgc-diag hw --log file.csv   live sensors, also saved to a CSV file
      mgc-diag updates             newest GPU driver, Windows Update driver and BIOS updates
      mgc-diag test [cpu ram disk gpu]   component tests (all four when none named)
      mgc-diag health              short health summary as JSON (for the MGC PC client)

    Options:
      --days N            how many days of Event Viewer to check (default 14)
      --thorough          longer tests (10-15 minutes each) instead of 1 minute
      --minutes N         run each test for N minutes
      --html report.html  where to save the HTML report (default: next to the exe)
      --json file.json    also save the Event Viewer result (or the health summary) as JSON
      --offline           skip the online checks
      --from-xml file     check an exported log instead of this PC
                          (export with: wevtutil qe System /f:RenderedXml > file.xml)

    Run as administrator to also see CPU temperatures and disk wear.
    Reports (.txt and .html) are saved next to the exe.
    """);

internal sealed record Options(string Command)
{
    public int Days { get; init; } = 14;
    public string? JsonPath { get; init; }
    public string? HtmlPath { get; init; }
    public string? FromXml { get; init; }
    public string? LogPath { get; init; }
    public bool Watch { get; init; }
    public bool Offline { get; init; }
    public bool Thorough { get; init; }
    public double? Minutes { get; init; }
    public IReadOnlyList<string> Tests { get; init; } = [];

    private static readonly string[] Commands = ["check", "events", "hw", "updates", "test", "health"];

    public static Options? Parse(string[] args)
    {
        var o = new Options("check");
        var i = 0;
        if (args.Length > 0 && Commands.Contains(args[0]))
        {
            o = o with { Command = args[0] };
            i = 1;
        }
        var tests = new List<string>();
        for (; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "cpu" or "ram" or "disk" or "gpu" when o.Command == "test":
                    tests.Add(args[i]);
                    break;
                case "--days" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d > 0:
                    o = o with { Days = d };
                    i++;
                    break;
                case "--minutes" when i + 1 < args.Length && double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && m > 0:
                    o = o with { Minutes = m };
                    i++;
                    break;
                case "--json" when i + 1 < args.Length:
                    o = o with { JsonPath = args[++i] };
                    break;
                case "--html" when i + 1 < args.Length:
                    o = o with { HtmlPath = args[++i] };
                    break;
                case "--from-xml" when i + 1 < args.Length:
                    o = o with { FromXml = args[++i], Command = "events" };
                    break;
                case "--log" when i + 1 < args.Length:
                    o = o with { LogPath = args[++i], Watch = true };
                    break;
                case "--watch":
                    o = o with { Watch = true };
                    break;
                case "--offline":
                    o = o with { Offline = true };
                    break;
                case "--thorough":
                    o = o with { Thorough = true };
                    break;
                case "-h" or "--help" or "/?":
                    return o with { Command = "help" };
                default:
                    Console.Error.WriteLine($"Unknown option: {args[i]}");
                    return null;
            }
        }
        if (o.FromXml is not null && !File.Exists(o.FromXml))
        {
            Console.Error.WriteLine($"File not found: {o.FromXml}");
            return null;
        }
        return o with { Tests = tests };
    }
}
