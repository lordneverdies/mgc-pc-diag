using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;
using Mgc.Diag.Checks;
using Mgc.Diag.Pc;
using Mgc.Diag.Testing;

namespace Mgc.Diag.Hardware;

/// <summary>
/// The black box recorder: reads the sensors every second and keeps the last 10 minutes. It writes
/// them to disk every 10 seconds, so after a hard crash or power cut the last minutes are still
/// there; and it saves a copy straight away when the graphics driver resets (Display 4101) or
/// Windows reports a GPU hang. Files go to %LOCALAPPDATA%\MGC PC Diagnostics\blackbox.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class BlackBox : IDisposable
{
    public const string TaskName = "MGC PC Diagnostics Black Box";

    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MGC PC Diagnostics", "blackbox");

    private static string LivePath => Path.Combine(Folder, "live.csv");

    private readonly BlackBoxLog _log = new(600);
    private readonly List<EventLogWatcher> _watchers = [];
    private ISensorFeed _sensors = ISensorFeed.None;
    private SensorReader? _reader;
    private GpuRecorder? _gpu;

    /// <summary>Saved files, newest first, with a one-line summary each.</summary>
    public static IReadOnlyList<(string File, DateTime Time)> Saved() =>
        Directory.Exists(Folder)
            ? Directory.GetFiles(Folder, "*.csv").Where(f => !f.EndsWith("live.csv", StringComparison.OrdinalIgnoreCase))
                .Select(f => (f, File.GetLastWriteTime(f))).OrderByDescending(x => x.Item2).ToList()
            : [];

    /// <summary>Records until cancelled. <paramref name="say"/> gets a line for each saved file.</summary>
    public async Task RunAsync(Action<string>? say = null, CancellationToken cancel = default)
    {
        Directory.CreateDirectory(Folder);
        CrashLog.Step("black box: start");
        try
        {
            say?.Invoke(RescuePrevious());
        }
        catch (Exception ex)
        {
            CrashLog.Write("black box: earlier recording", ex);
        }
        try
        {
            PowerCap.ApplySaved();
        }
        catch (Exception ex)
        {
            CrashLog.Write("black box: saved power cap", ex);
        }
        try
        {
            _reader = new SensorReader();
            _sensors = _reader;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or TypeInitializationException or DllNotFoundException)
        {
            _sensors = ISensorFeed.None;
        }
        _gpu = GpuRecorder.Start();
        Watch("System", "*[System[Provider[@Name='Display'] and EventID=4101]]", "gpu-driver-reset", say);
        Watch("System", "*[System[Provider[@Name='nvlddmkm'] and (Level=1 or Level=2)]]", "nvidia-driver-error", say);
        Watch("Application", "*[System[EventID=1001]]", "error-report", say, e => e.Properties.Count > 2 && e.Properties[2].Value?.ToString() == "LiveKernelEvent");
        say?.Invoke($"Black box recording{(_gpu is null ? "" : $", with the fast GPU recorder on {_gpu.CardName} (10 readings a second)")}. Files: {Folder}");

        var hasNvidia = NvidiaSmiReader.Find() is not null;
        var tick = 0;
        string? limits = null;
        while (!cancel.IsCancellationRequested)
        {
            var start = Stopwatch.StartNew();
            try
            {
                if (hasNvidia && tick % 5 == 0)
                {
                    var s = NvidiaSmiReader.Sample();
                    limits = s is null ? null : string.Join("+", NvidiaSmi.ReasonNames(s.Reasons).Where(r => r != "Idle"));
                }
                // Keep the saved power cap on: a restart or a driver reset puts the default back.
                if (tick % 15 == 7 && PowerCap.ApplySaved() is { } capMessage)
                {
                    say?.Invoke("Power cap set again: " + capMessage);
                }
                var readings = _sensors.Read();
                _gpu?.UpdateSlow(readings);
                _log.Add(Sample(readings, limits));
                if (++tick % 10 == 0)
                {
                    Flush();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // keep recording
                if (tick % 60 == 0)
                {
                    CrashLog.Write("black box reading", ex);
                }
                tick++;
            }
            var wait = TimeSpan.FromSeconds(1) - start.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(wait, cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        try
        {
            Flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        CrashLog.Step("black box: stopped");
    }

    internal static BlackBoxSample Sample(IReadOnlyList<SensorReading> r, string? limits)
    {
        float? Pick(string hw, string kind, params string[] names)
        {
            var list = r.Where(s => s.HardwareKind == hw && s.Kind == kind && s.Value is not null && !s.IsLimit && !(kind == "Temperature" && s.Value <= 0)).ToList();
            foreach (var n in names)
            {
                if (list.FirstOrDefault(s => s.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) is { } hit)
                {
                    return hit.Value;
                }
            }
            return names.Length == 0 && list.Count > 0 ? list.Max(s => s.Value) : null;
        }
        return new BlackBoxSample(
            DateTimeOffset.Now,
            Pick("Cpu", "Load", "CPU Total"),
            Pick("Cpu", "Temperature", "Core (Tctl/Tdie)", "CPU Package", "Core Max", "Core Average") ?? Pick("Cpu", "Temperature"),
            Pick("Cpu", "Power", "CPU Package", "Package"),
            Pick("Gpu", "Load", "GPU Core", "D3D 3D"),
            Pick("Gpu", "Temperature", "GPU Core"),
            Pick("Gpu", "Temperature", "GPU Hot Spot", "GPU Hotspot"),
            Pick("Gpu", "Power", "GPU Package", "GPU Power", "GPU Core"),
            Pick("Gpu", "Clock", "GPU Core"),
            Pick("Gpu", "SmallData", "GPU Memory Used", "D3D Dedicated Memory Used"),
            Pick("Memory", "Load", "Memory", "Physical Memory"),
            limits);
    }

    private void Flush()
    {
        var tmp = LivePath + ".tmp";
        File.WriteAllText(tmp, BlackBoxLog.ToCsv(_log.Snapshot(), "MGC PC Diagnostics black box, live"));
        File.Move(tmp, LivePath, overwrite: true);
    }

    private DateTimeOffset _lastSave = DateTimeOffset.MinValue;

    private void Save(string what, Action<string>? say)
    {
        // One failure writes several events within seconds; keep the first.
        if (DateTimeOffset.Now - _lastSave < TimeSpan.FromSeconds(30))
        {
            return;
        }
        _lastSave = DateTimeOffset.Now;
        try
        {
            if (_gpu is not null)
            {
                var trace = _gpu.Trace.Snapshot();
                var (summary, hints) = GpuTrace.Explain(trace);
                var gpuPath = Path.Combine(Folder, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{what}_gpu-60s.csv");
                File.WriteAllText(gpuPath, GpuTrace.ToCsv(trace, $"{what} at {DateTime.Now:yyyy-MM-dd HH:mm:ss} on {_gpu.CardName}: {summary}"));
                GpuLab.Save(new GpuLabResult("recorded", DateTimeOffset.Now,
                    new CheckSection("gpu_recorded", "Real failure caught by the GPU recorder",
                        [new CheckItem("Failure", $"{what} at {DateTime.Now:yyyy-MM-dd HH:mm:ss}", CheckState.Problem)], [summary, "Readings: " + gpuPath]),
                    hints));
                say?.Invoke($"Saved the last 60 s of the graphics card ({Path.GetFileName(gpuPath)}): {summary}");
            }
            var snap = _log.Snapshot();
            var path = Path.Combine(Folder, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{what}.csv");
            File.WriteAllText(path, BlackBoxLog.ToCsv(snap, $"{what} at {DateTime.Now:yyyy-MM-dd HH:mm:ss}. {BlackBoxLog.Summarize(snap)}"));
            Prune();
            say?.Invoke($"Saved {Path.GetFileName(path)}: {BlackBoxLog.Summarize(snap)}");
        }
        catch (Exception ex)
        {
            CrashLog.Write("black box save", ex);
        }
    }

    /// <summary>If the last run ended with a crash or power cut, keep its file.</summary>
    private static string RescuePrevious()
    {
        if (!File.Exists(LivePath))
        {
            return "No earlier recording to check.";
        }
        var csv = File.ReadAllText(LivePath);
        var last = BlackBoxLog.LastTime(csv);
        var boot = DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (last is null || last > boot)
        {
            return "The earlier recording ended normally.";
        }
        var crashed = CrashSince(last.Value);
        var name = $"{last:yyyy-MM-dd_HH-mm-ss}_{(crashed ? "before-crash" : "before-restart")}.csv";
        File.Copy(LivePath, Path.Combine(Folder, name), overwrite: true);
        Prune();
        return crashed
            ? $"The PC crashed or lost power at about {last:HH:mm} on {last:yyyy-MM-dd}. The last 10 minutes before it are saved in {name}."
            : $"Kept the recording from before the last restart ({name}).";
    }

    private static bool CrashSince(DateTimeOffset t)
    {
        try
        {
            var ms = (long)(DateTimeOffset.Now - t).TotalMilliseconds + 60_000;
            var q = new EventLogQuery("System", PathType.LogName,
                $"*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41 and TimeCreated[timediff(@SystemTime) <= {ms}]]]");
            using var reader = new EventLogReader(q);
            using var e = reader.ReadEvent();
            return e is not null;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Prune()
    {
        foreach (var old in Saved().Skip(30))
        {
            try
            {
                File.Delete(old.File);
            }
            catch (IOException)
            {
            }
        }
    }

    private void Watch(string log, string xpath, string what, Action<string>? say, Func<EventRecord, bool>? when = null)
    {
        try
        {
            var w = new EventLogWatcher(new EventLogQuery(log, PathType.LogName, xpath));
            w.EventRecordWritten += (_, e) =>
            {
                // This runs on a Windows event thread: an error here would close the whole program.
                try
                {
                    using var rec = e.EventRecord;
                    if (rec is not null && (when is null || when(rec)))
                    {
                        CrashLog.Step("black box: event " + what);
                        Save(what, say);
                    }
                }
                catch (Exception ex)
                {
                    CrashLog.Write("black box event " + what, ex);
                }
            };
            w.Enabled = true;
            _watchers.Add(w);
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
        }
    }

    // ---- Start with Windows ----

    /// <summary>The program the logon task runs: the window app (no window) if it is installed next to us, else the console app.</summary>
    internal static (string Exe, string Args) Launcher(string appArgs = "--blackbox", string consoleArgs = "blackbox --run")
    {
        var self = Environment.ProcessPath ?? "";
        var dir = Path.GetDirectoryName(self) ?? "";
        var app = Path.Combine(dir, "MGC PC Diagnostics.exe");
        return File.Exists(app) ? (app, appArgs) : (self, consoleArgs);
    }

    public static (bool Ok, string Message) InstallAutostart()
    {
        var (exe, args) = Launcher();
        var admin = SmartReader.IsAdmin();
        var tr = $"\"\\\"{exe}\\\" {args}\"";
        var (ok, output) = Schtasks($"/Create /TN \"{TaskName}\" /TR {tr} /SC ONLOGON {(admin ? "/RL HIGHEST " : "")}/F");
        return ok
            ? (true, $"The black box will start when you sign in to Windows{(admin ? " (with administrator rights, so CPU temperature is recorded too)" : "")}. It records quietly in the background.")
            : (false, "Windows did not create the start-up task: " + output.Trim());
    }

    public static (bool Ok, string Message) RemoveAutostart()
    {
        var (ok, output) = Schtasks($"/Delete /TN \"{TaskName}\" /F");
        return ok ? (true, "The black box will no longer start with Windows.") : (false, output.Trim());
    }

    public static bool AutostartInstalled() => Schtasks($"/Query /TN \"{TaskName}\"").Ok;

    /// <summary>True when the start-up task runs with administrator rights (needed to set the power cap).</summary>
    public static bool AutostartElevated()
    {
        var (ok, xml) = Schtasks($"/Query /TN \"{TaskName}\" /XML");
        return ok && xml.Contains("HighestAvailable", StringComparison.Ordinal);
    }

    internal static (bool Ok, string Output) Schtasks(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null)
            {
                return (false, "");
            }
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return (p.ExitCode == 0, output);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (false, ex.Message);
        }
    }

    public void Dispose()
    {
        foreach (var w in _watchers)
        {
            w.Enabled = false;
            w.Dispose();
        }
        _gpu?.Dispose();
        _reader?.Dispose();
    }
}
