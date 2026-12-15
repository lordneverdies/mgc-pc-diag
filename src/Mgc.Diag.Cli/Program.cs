using System.Globalization;
using System.Text;
using Mgc.Diag.Analysis;
using Mgc.Diag.Checks;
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

AppDomain.CurrentDomain.UnhandledException += (_, a) =>
    Console.Error.WriteLine("Crashed. Details saved to " + CrashLog.Write("console " + string.Join(' ', args), a.ExceptionObject as Exception));
CrashLog.Step("console: " + string.Join(' ', args));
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
        "setup" or "network" or "smart" or "dumps" or "reliability" or "gpulimits" or "stutter" => await Extra(opt),
        "bench" => await Benchmark(opt),
        "blackbox" => await BlackBoxCommand(opt),
        "memtest" => MemTest(),
        "gpu-verdict" or "gpu-stress" or "vram" or "gpu-ab" or "connector" => await GpuCommand(opt),
        "powercap" => PowerCapCommand(opt),
        "psu" => PsuCommand(opt),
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

    var report = await Diagnostics.RunAsync(new CheckOptions { Days = o.Days, Online = online, Sensors = sensors, Tests = tests, Plan = plan, Extras = o.Command == "check" }, progress, cancel.Token);
    if (!events)
    {
        report = report with { Events = null };
    }
    Console.WriteLine();
    var text = FullText.Build(report);
    Console.WriteLine(text);
    Save(report, text, o);

    var worst = report.Tests.Any(t => t.Status == TestStatus.Fail) || report.Extra.Any(c => c.Id == "smart" && c.State == CheckState.Problem) ? Severity.Error : report.Events?.Worst ?? Severity.Info;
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

async Task<int> Extra(Options o)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Works only on Windows.");
        return 2;
    }
    var id = o.Command == "gpulimits" ? "gpu_link" : o.Command;
    if (id == "stutter")
    {
        Console.WriteLine($"Measuring driver latency for {o.Seconds} seconds. Use the PC normally (or play) meanwhile; Ctrl+C stops early.");
    }
    var progress = new Progress<string>(m =>
    {
        if (!Console.IsOutputRedirected)
        {
            Console.Write("\r" + m.PadRight(100)[..100]);
        }
    });
    var section = await Diagnostics.ExtraAsync(id, null, progress, cancel.Token, TimeSpan.FromSeconds(o.Seconds));
    Console.WriteLine();
    if (section is null)
    {
        Console.WriteLine("This check does not apply to this PC (no NVIDIA graphics card found).");
        return 0;
    }
    var text = CheckWriter.ToText(section);
    Console.WriteLine(text);
    if (o.JsonPath is not null)
    {
        File.WriteAllText(o.JsonPath, System.Text.Json.JsonSerializer.Serialize(section, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
    return SectionCode(section);
}

async Task<int> GpuCommand(Options o)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Works only on Windows.");
        return 2;
    }
    var progress = new Progress<string>(m =>
    {
        if (Console.IsOutputRedirected)
        {
            return;
        }
        Console.Write("\r" + m.PadRight(110)[..110]);
    });
    CheckSection section;
    if (o.Command == "gpu-verdict")
    {
        Console.WriteLine($"Reading Event Viewer ({o.Days} days) and the saved GPU test results...");
        section = await Diagnostics.VerdictAsync(o.Days, null, cancel.Token);
    }
    else
    {
        var id = o.Command switch { "gpu-stress" => "gpu_stress", "gpu-ab" => "gpu_ab", "connector" => "gpu_connector", _ => "vram" };
        var options = new GpuTestOptions
        {
            Minutes = o.Minutes ?? 10,
            Percent = o.Percent,
            Passes = o.Passes,
            WithLoad = !o.Idle,
        };
        Console.WriteLine(id switch
        {
            "gpu_stress" => $"AI stress test for {options.Minutes:0.#} minutes: tensor-core load like AI work, with on/off pulses. Ctrl+C stops it. Save your work first: the screen may go black if the card has the fault.",
            "gpu_ab" => $"Power-limit A/B test: up to 2 x {options.Minutes:0.#} minutes (full power, then {options.Percent} % if it failed). Needs administrator. The limit is always put back.",
            "gpu_connector" => options.WithLoad ? "12V-2x6 connector check with one minute of full load..." : "12V-2x6 connector check at idle...",
            _ => $"Video memory test, {options.Passes} passes. Close games and AI programs first.",
        });
        section = await Diagnostics.GpuTestAsync(id, options, progress, cancel.Token);
    }
    Console.WriteLine();
    Console.WriteLine(CheckWriter.ToText(section));
    if (o.JsonPath is not null)
    {
        File.WriteAllText(o.JsonPath, System.Text.Json.JsonSerializer.Serialize(section, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
    return SectionCode(section);
}

static int PowerCapCommand(Options o)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Works only on Windows.");
        return 2;
    }
    var state = PowerCap.Read();
    if (state is null)
    {
        Console.WriteLine("No NVIDIA graphics card with an adjustable power limit was found.");
        return 1;
    }
    (bool Ok, string Message) result = (true, "");
    if (o.Action == "restore")
    {
        PowerCap.RemoveStartup();
        result = PowerCap.Restore();
    }
    else if (o.CapWatts is { } w || o.CapPercent is not null)
    {
        var watts = o.CapWatts ?? state.Default * o.CapPercent!.Value / 100f;
        // always saved (since 0.6.1), so the window and the black box keep setting it again
        result = PowerCap.Apply(watts);
    }
    if (result.Message.Length > 0)
    {
        Console.WriteLine(result.Message);
    }
    var now = PowerCap.Read() ?? state;
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"{now.Card}: power limit {now.Current:0} W ({now.Current / now.Default * 100:0} %), default {now.Default:0} W, allowed {now.Min:0}-{now.Max:0} W."));
    Console.WriteLine(PowerCap.StartupInstalled() ? "It is saved and set again when this program (or the black box) starts as administrator." : "It returns to the default at the next restart.");
    return result.Ok ? 0 : 1;
}

static int PsuCommand(Options o)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Works only on Windows.");
        return 2;
    }
    var settings = UserSettings.Load();
    if (o.CapWatts is { } w)
    {
        settings = settings with { PsuWatts = (int)w, PsuName = o.Name ?? settings.PsuName };
        settings.Save();
    }
    Console.WriteLine(settings.PsuWatts is null ? "Power supply: not entered (mgc-diag psu --watts 1200 --name \"Lian Li EDGE 1200\")." : $"Power supply: {settings.PsuName} {settings.PsuWatts} W");
    return 0;
}

static int SectionCode(CheckSection s) => s.State switch { CheckState.Problem => 3, CheckState.Warning => 1, _ => 0 };

async Task<int> Benchmark(Options o)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Works only on Windows.");
        return 2;
    }
    if (o.CompareFolder is { } folder)
    {
        var cmp = Bench.Compare(folder);
        Console.WriteLine(CheckWriter.ToText(cmp));
        return SectionCode(cmp);
    }
    Console.WriteLine("Benchmark: about one minute. Close games and big programs first.");
    var progress = new Progress<string>(Console.WriteLine);
    var (result, section) = await Bench.RunAsync(null, progress, cancel.Token);
    Console.WriteLine();
    Console.WriteLine(CheckWriter.ToText(section));
    if (o.JsonPath is not null)
    {
        File.WriteAllText(o.JsonPath, result.ToJson());
    }
    return SectionCode(section);
}

async Task<int> BlackBoxCommand(Options o)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("Works only on Windows.");
        return 2;
    }
    switch (o.Action)
    {
        case "install":
            var (ok, msg) = BlackBox.InstallAutostart();
            Console.WriteLine(msg);
            return ok ? 0 : 1;
        case "uninstall":
            var (ok2, msg2) = BlackBox.RemoveAutostart();
            Console.WriteLine(msg2);
            return ok2 ? 0 : 1;
        case "list":
            Console.WriteLine($"Black box files in {BlackBox.Folder}:");
            foreach (var (file, time) in BlackBox.Saved())
            {
                var first = File.ReadLines(file).FirstOrDefault() ?? "";
                Console.WriteLine($"  {time:yyyy-MM-dd HH:mm}  {Path.GetFileName(file)}");
                if (first.StartsWith('#'))
                {
                    Console.WriteLine("      " + first.TrimStart('#', ' '));
                }
            }
            Console.WriteLine(BlackBox.AutostartInstalled() ? "Starts with Windows: yes." : "Starts with Windows: no (mgc-diag blackbox --install).");
            return 0;
        case "run":
            // started by the window or the logon task: no output, one at a time, stops on the stop event
            await BlackBox.RunBackgroundAsync(cancel.Token);
            return 0;
        default:
            Console.WriteLine("Black box recording: keeps the last 10 minutes of temperatures, loads and power, and saves them when");
            Console.WriteLine("the graphics driver resets or the PC crashes. Leave this window open while you play. Ctrl+C stops.");
            using (var box = new BlackBox())
            {
                if (o.Seconds is > 0 and var secs && o.SecondsSet)
                {
                    cancel.CancelAfter(TimeSpan.FromSeconds(secs));
                }
                await box.RunAsync(m => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {m}"), cancel.Token);
            }
            return 0;
    }
}

static int MemTest()
{
    if (!OperatingSystem.IsWindows())
    {
        return 2;
    }
    Console.WriteLine("Starting Windows Memory Diagnostic. Choose \"Restart now and check for problems\".");
    Console.WriteLine("The test runs before Windows starts (about 10-20 minutes). Afterwards run mgc-diag again: the result shows in the report.");
    return Diagnostics.StartMemoryTest() ? 0 : 1;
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
    Console.WriteLine("  8  Stutter check: which driver causes stutters (60 s, needs administrator)");
    Console.WriteLine("  9  Benchmark (about 1 minute, compared with earlier runs)");
    Console.WriteLine("  B  Black box: record the last 10 minutes before a crash (leave it running)");
    Console.WriteLine("  N  Network check: ping, jitter, packet loss");
    Console.WriteLine("  M  Full RAM test with Windows Memory Diagnostic (restarts the PC)");
    Console.WriteLine("  G  GPU verdict: which graphics card fails, and why (power, heat, video memory, driver)");
    Console.WriteLine("  A  AI stress test for the graphics card (10 minutes, NVIDIA)");
    Console.WriteLine("  V  Video memory (VRAM) test (NVIDIA)");
    Console.WriteLine("  P  Power-limit A/B test (2 x 10 minutes, administrator)");
    Console.WriteLine("  C  12V-2x6 power connector check (1 minute of load)");
    Console.WriteLine("  Q  Quit");
    Console.WriteLine();
    Console.Write("Choose: ");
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
        '8' => new Options("stutter"),
        '9' => new Options("bench"),
        'b' or 'B' => new Options("blackbox"),
        'n' or 'N' => new Options("network"),
        'm' or 'M' => new Options("memtest"),
        'g' or 'G' => new Options("gpu-verdict"),
        'a' or 'A' => new Options("gpu-stress"),
        'v' or 'V' => new Options("vram"),
        'p' or 'P' => new Options("gpu-ab"),
        'c' or 'C' => new Options("connector"),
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
      mgc-diag setup               gaming setup: refresh rate, RAM speed (XMP), power plan, Game Mode...
      mgc-diag network             adapters, ping, jitter and packet loss, DNS
      mgc-diag smart               full disk health (SATA SMART, NVMe health log; administrator)
      mgc-diag dumps               bluescreen and GPU hang dumps: stop codes and drivers (administrator)
      mgc-diag reliability         Windows Reliability Monitor: what changed before problems started
      mgc-diag gpulimits           NVIDIA: PCIe link and what is limiting the card (heat, power)
      mgc-diag stutter [--seconds N]     driver latency (DPC/ISR) per driver (administrator)
      mgc-diag bench               benchmark, saved and compared with earlier runs
      mgc-diag bench --compare DIR       compare the benchmark files of several PCs in one folder
      mgc-diag blackbox            record the last 10 minutes before a crash (--install: start with
                                   Windows, --uninstall, --list: saved recordings)
      mgc-diag memtest             start Windows Memory Diagnostic (full RAM test at restart)
      mgc-diag gpu-verdict         which graphics card fails and the likely cause (power, heat,
                                   video memory, driver), from Event Viewer and the GPU tests
      mgc-diag gpu-stress [--minutes N]  AI-type tensor-core stress test with the fast GPU recorder
      mgc-diag vram [--passes N]   video memory test (NVIDIA)
      mgc-diag gpu-ab [--percent 75] [--minutes N]   stress at full power, then at a lower power
                                   limit if it failed; the limit is put back (administrator)
      mgc-diag powercap            show the NVIDIA power limit; --percent 80 or --watts 450 caps it,
                                   --restore puts the default back; a cap is saved and kept after restarts
                                   (set again when the app or the black box starts; administrator)
      mgc-diag psu --watts 1200 [--name "..."]   tell the GPU verdict your power supply size
      mgc-diag connector [--idle]  12V-2x6 pins and the power supply's 12V under one minute of load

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
    public int Seconds { get; init; } = 60;
    public bool SecondsSet { get; init; }
    public string? CompareFolder { get; init; }
    public string? Action { get; init; }
    public int Percent { get; init; } = 75;
    public int Passes { get; init; } = 3;
    public bool Idle { get; init; }
    public float? CapWatts { get; init; }
    public int? CapPercent { get; init; }
    public bool Startup { get; init; }
    public string? Name { get; init; }

    private static readonly string[] Commands =
        ["check", "events", "hw", "updates", "test", "health", "setup", "network", "smart", "dumps", "reliability", "gpulimits", "stutter", "bench", "blackbox", "memtest", "gpu-verdict", "gpu-stress", "vram", "gpu-ab", "connector", "powercap", "psu"];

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
                case "--seconds" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sec) && sec > 0:
                    o = o with { Seconds = sec, SecondsSet = true };
                    i++;
                    break;
                case "--compare" when i + 1 < args.Length && o.Command == "bench":
                    o = o with { CompareFolder = args[++i] };
                    break;
                case "--install" or "--uninstall" or "--list" or "--run" when o.Command == "blackbox":
                    o = o with { Action = args[i][2..] };
                    break;
                case "--percent" when o.Command == "powercap" && i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cp) && cp is >= 30 and <= 133:
                    o = o with { CapPercent = cp };
                    i++;
                    break;
                case "--watts" when o.Command is "powercap" or "psu" && i + 1 < args.Length && float.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var cw) && cw > 0:
                    o = o with { CapWatts = cw };
                    i++;
                    break;
                case "--name" when o.Command == "psu" && i + 1 < args.Length:
                    o = o with { Name = args[i + 1] };
                    i++;
                    break;
                case "--restore" when o.Command == "powercap":
                    o = o with { Action = "restore" };
                    break;
                case "--startup" when o.Command == "powercap":
                    o = o with { Startup = true };
                    break;
                case "--percent" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pc) && pc is >= 50 and <= 95:
                    o = o with { Percent = pc };
                    i++;
                    break;
                case "--passes" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ps) && ps is > 0 and <= 20:
                    o = o with { Passes = ps };
                    i++;
                    break;
                case "--idle" when o.Command == "connector":
                    o = o with { Idle = true };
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
