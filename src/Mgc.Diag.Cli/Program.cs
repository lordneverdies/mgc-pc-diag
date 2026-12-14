using System.Globalization;
using System.Text;
using Mgc.Diag.Analysis;
using Mgc.Diag.Cli;
using Mgc.Diag.Hardware;
using Mgc.Diag.Pc;
using Mgc.Diag.Reports;
using Mgc.Diag.Rules;
using Mgc.Diag.Sources;

// mgc-diag: Windows PC diagnostics. See PrintHelp below, or run with --help.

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

int code;
try
{
    code = opt.Command switch
    {
        "events" => await Events(opt, withPc: false, withOnline: false, withSensors: false),
        "hw" => Hardware(opt),
        "updates" => await UpdatesOnly(),
        _ => await Events(opt, withPc: true, withOnline: !opt.Offline, withSensors: true),
    };
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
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

static async Task<int> Events(Options opt, bool withPc, bool withOnline, bool withSensors)
{
    var until = DateTimeOffset.UtcNow;
    var since = until.AddDays(-opt.Days);
    IEventSource source;
    if (opt.FromXml is not null)
    {
        source = new XmlFileEventSource(opt.FromXml);
        since = DateTimeOffset.MinValue;
        withPc = withOnline = withSensors = false; // the export is from another PC
    }
    else if (OperatingSystem.IsWindows())
    {
        source = new WindowsEventSource();
    }
    else
    {
        Console.Error.WriteLine("Reading this PC works only on Windows. Use --from-xml with an exported file.");
        return 2;
    }

    PcInfo? pc = null;
    if (withPc && OperatingSystem.IsWindows())
    {
        Console.WriteLine("Reading PC details...");
        pc = PcInfoReader.Read();
    }

    Console.WriteLine(opt.FromXml is null ? $"Reading Event Viewer, last {opt.Days} days..." : $"Reading {opt.FromXml}...");
    var events = source.Read(since).ToList();
    if (OperatingSystem.IsWindows() && source is WindowsEventSource w)
    {
        foreach (var p in w.Problems)
        {
            Console.Error.WriteLine($"Warning: could not read {p}");
        }
    }
    if (opt.FromXml is not null && events.Count > 0)
    {
        since = events.Min(e => e.Time);
        until = events.Max(e => e.Time);
    }

    var report = new Analyzer().Analyze(events, since, until, opt.FromXml is null ? Environment.MachineName : "", pc);
    var text = new StringBuilder(ReportWriter.ToText(report));

    if (withOnline && pc is not null && OperatingSystem.IsWindows())
    {
        Console.WriteLine("Checking online for driver and BIOS updates (Windows Update can take a minute)...");
        var updates = await OnlineChecks.RunAsync(pc);
        text.AppendLine().Append(HardwareWriter.Updates(updates, pc));
    }
    if (withSensors && OperatingSystem.IsWindows())
    {
        Console.WriteLine("Reading sensors...");
        text.AppendLine().AppendLine("SENSORS RIGHT NOW (for live values over time, run: mgc-diag hw --watch)");
        text.Append(ReadSensorsOnce());
    }

    var output = text.ToString();
    Console.WriteLine();
    Console.WriteLine(output);
    var saved = Launch.SaveText(output, $"mgc-diag-report-{DateTime.Now:yyyyMMdd-HHmm}.txt");
    if (saved is not null)
    {
        Console.WriteLine($"Report saved to {saved}");
        if (Launch.StartedByDoubleClick())
        {
            Launch.OpenInNotepad(saved);
        }
    }
    if (opt.JsonPath is not null)
    {
        File.WriteAllText(opt.JsonPath, ReportWriter.ToJson(report));
        Console.WriteLine($"Saved JSON report to {Path.GetFullPath(opt.JsonPath)}");
    }

    // 0 = nothing serious, 1 = warnings only, 3 = errors or crashes found (2 is bad usage).
    return report.Worst switch
    {
        Severity.Critical or Severity.Error => 3,
        Severity.Warning => 1,
        _ => 0,
    };
}

static string ReadSensorsOnce()
{
    if (!OperatingSystem.IsWindows())
    {
        return "";
    }
    try
    {
        using var sensors = new SensorReader();
        sensors.Read();
        Thread.Sleep(1000); // some values (load, clocks) need two readings
        return HardwareWriter.Sensors(sensors.Read(), showMinMax: false);
    }
    catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or TypeInitializationException or DllNotFoundException)
    {
        return $"Sensors could not be read: {ex.Message}\n";
    }
}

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

static async Task<int> UpdatesOnly()
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("The update check works only on Windows.");
        return 2;
    }
    var pc = PcInfoReader.Read();
    var sb = new StringBuilder();
    ReportWriter.AppendPc(sb, pc);
    Console.WriteLine(sb);
    Console.WriteLine("Checking online (Windows Update can take a minute)...");
    Console.WriteLine();
    Console.WriteLine(HardwareWriter.Updates(await OnlineChecks.RunAsync(pc), pc));
    return 0;
}

static Options? Menu()
{
    Console.WriteLine("MGC PC Diagnostics");
    Console.WriteLine();
    Console.WriteLine("  1  Full check: PC details, crashes in Event Viewer, driver and BIOS updates, sensors (recommended)");
    Console.WriteLine("  2  Live hardware view: temperatures, clocks, usage, fans (updates every second)");
    Console.WriteLine("  3  Live hardware view and save to a log file (leave it running while you play)");
    Console.WriteLine("  4  Check for driver and BIOS updates only");
    Console.WriteLine("  5  Event Viewer check only");
    Console.WriteLine("  Q  Quit");
    Console.WriteLine();
    Console.Write("Choose 1-5: ");
    var key = Console.ReadKey().KeyChar;
    Console.WriteLine();
    Console.WriteLine();
    return key switch
    {
        '1' => new Options("check"),
        '2' => new Options("hw") { Watch = true },
        '3' => new Options("hw") { Watch = true, LogPath = Path.Combine(AppContext.BaseDirectory, $"mgc-diag-sensors-{DateTime.Now:yyyyMMdd-HHmm}.csv") },
        '4' => new Options("updates"),
        '5' => new Options("events"),
        _ => null,
    };
}

static void PrintHelp() => Console.WriteLine("""
    mgc-diag - Windows PC diagnostics

      mgc-diag                     full check: PC details, Event Viewer crashes, updates, sensors
                                   (double-click shows a menu instead)
      mgc-diag events              Event Viewer check only
      mgc-diag hw                  hardware and sensors, once
      mgc-diag hw --watch          live sensors, every second, with min and max
      mgc-diag hw --watch --log sensors.csv   live sensors, also saved to a CSV file
      mgc-diag updates             check online for newer GPU driver, driver and BIOS updates

    Options:
      --days N            how many days of Event Viewer to check (default 14)
      --json report.json  also save the Event Viewer result as JSON
      --offline           skip the online checks in the full check
      --from-xml file     check an exported log instead of this PC
                          (export with: wevtutil qe System /f:RenderedXml > file.xml)

    Run as administrator to also see CPU temperatures.
    """);

internal sealed record Options(string Command)
{
    public int Days { get; init; } = 14;
    public string? JsonPath { get; init; }
    public string? FromXml { get; init; }
    public string? LogPath { get; init; }
    public bool Watch { get; init; }
    public bool Offline { get; init; }

    public static Options? Parse(string[] args)
    {
        var o = new Options("check");
        var i = 0;
        if (args.Length > 0 && args[0] is "check" or "events" or "hw" or "updates")
        {
            o = o with { Command = args[0] };
            i = 1;
        }
        for (; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--days" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d > 0:
                    o = o with { Days = d };
                    i++;
                    break;
                case "--json" when i + 1 < args.Length:
                    o = o with { JsonPath = args[++i] };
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
        return o;
    }
}
