using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Threading;
using Mgc.Diag.Analysis;
using Mgc.Diag.Checks;
using Mgc.Diag.Hardware;
using Mgc.Diag.Health;
using Mgc.Diag.Online;
using Mgc.Diag.Pc;
using Mgc.Diag.Reports;
using Mgc.Diag.Sources;
using Mgc.Diag.Testing;
using Microsoft.Win32;

namespace Mgc.Diag.App;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<SensorRow> _sensorRows = [];
    private readonly DispatcherTimer _sensorTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private SensorReader? _sensors;
    private StreamWriter? _sensorLog;
    private CancellationTokenSource? _testCancel;

    private PcInfo? _pc;
    private ScanReport? _events;
    private UpdateReport? _updates;
    private IReadOnlyList<TestResult> _tests = [];
    private readonly List<CheckSection> _extras = [];

    public MainWindow()
    {
        InitializeComponent();
        var view = CollectionViewSource.GetDefaultView(_sensorRows);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SensorRow.Group)));
        SensorGrid.ItemsSource = view;
        _sensorTimer.Tick += (_, _) => RefreshSensors();
        AdminButton.Visibility = IsAdmin() ? Visibility.Collapsed : Visibility.Visible;
        SubTitle.Text = $"{Environment.MachineName} · version {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}" + (IsAdmin() ? " · administrator" : "");
        Loaded += async (_, _) =>
        {
            if (!_screenshotMode)
            {
                var auto = await Task.Run(BlackBox.AutostartInstalled);
                BlackBoxAuto.IsChecked = auto;
                if (auto)
                {
                    // It should already be running from the logon task; start it if it is not.
                    _boxWanted = true;
                    await StartBoxAsync();
                }
                else
                {
                    _boxWanted = await Task.Run(BlackBox.IsRunning);
                    await BlackBoxTickAsync();
                }
                _boxTimer.Tick += async (_, _) => await BlackBoxTickAsync();
                _boxTimer.Start();
                await LoadPcAsync();
                await LoadPowerAsync();
                await CheckForUpdateAsync();
            }
        };
    }

    private bool _screenshotMode;

    // ------------------------------------------------------------------ overview

    private async Task LoadPcAsync()
    {
        await Busy("Reading PC details...", async () =>
        {
            _pc = await Task.Run(PcInfoReader.Read);
            ShowPc(_pc);
        });
    }

    private async void OnFullCheck(object sender, RoutedEventArgs e)
    {
        CheckButton.IsEnabled = false;
        try
        {
            await Busy("Running full check...", async () =>
            {
                var progress = new Progress<TestProgress>(p => StatusText.Text = p.Message);
                var report = await Diagnostics.RunAsync(new CheckOptions { Days = SelectedDays() }, progress);
                _pc = report.Pc;
                _events = report.Events;
                _updates = report.Updates;
                foreach (var c in report.Extra)
                {
                    SetExtra(c);
                }
                ShowAll(report);
                await RefreshPlainAsync();
            });
        }
        finally
        {
            CheckButton.IsEnabled = true;
        }
    }

    private async void OnEventsOnly(object sender, RoutedEventArgs e)
    {
        var days = SelectedDays();
        await Busy($"Reading Event Viewer, last {days} days...", async () =>
        {
            _pc ??= await Task.Run(PcInfoReader.Read);
            var pc = _pc;
            _events = await Task.Run(() =>
            {
                var until = DateTimeOffset.UtcNow;
                var since = until.AddDays(-days);
                return new Analyzer().Analyze(new WindowsEventSource().Read(since).ToList(), since, until, Environment.MachineName, pc);
            });
            ShowAll(Current());
            await RefreshPlainAsync();
        });
    }

    // ------------------------------------------------------------------ plain summary and fixes

    private FixStep? _nextFix;

    private async Task RefreshPlainAsync()
    {
        var events = _events;
        var pc = _pc;
        var verdict = _extras.FirstOrDefault(x => x.Id == "gpu_verdict");
        var (plain, history, next) = await Task.Run(() => FixStore.Update(events, verdict, pc));
        SetExtra(plain);
        if (history is not null)
        {
            SetExtra(history);
        }
        _nextFix = next;
        var manual = next is { Detect: "manual" } && events is { Marks.Count: > 0 };
        DidThisButton.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        DidThisButton.Content = manual ? $"I did this: {next!.Title}" : "I did this";
    }

    private async void OnDidThis(object sender, RoutedEventArgs e)
    {
        if (_nextFix is not { } step)
        {
            return;
        }
        FixStore.MarkDone(step);
        DidThisText.Text = $"Noted at {DateTime.Now:HH:mm}. From now on the program counts the black screens after it and tells you whether it worked.";
        await RefreshPlainAsync();
    }

    private void ShowAll(FullReport r)
    {
        if (r.Pc is { } pc)
        {
            ShowPc(pc);
        }
        var h = HealthSummary.From(r, Environment.MachineName);
        var (fg, bg, label) = h.Status switch
        {
            HealthStatus.Ok => ("Ok", "OkBg", "OK"),
            HealthStatus.Warning => ("Warn", "WarnBg", "WARNING"),
            _ => ("Bad", "BadBg", "PROBLEM"),
        };
        HealthText.Text = label;
        HealthText.Foreground = (Brush)FindResource(fg);
        HealthBadge.Background = (Brush)FindResource(bg);
        Headline.Text = h.Headline;

        if (r.Events is { } ev)
        {
            NotesList.ItemsSource = ev.Summary;
            NotesCard.Visibility = ev.Summary.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var max = Math.Max(1, ev.PerDay.Count == 0 ? 1 : ev.PerDay.Max(d => d.Graphics + d.Crashes + d.Other));
            const double width = 420;
            DaysList.ItemsSource = ev.PerDay.Select(d => new DayRow(
                d.Day.ToString("yyyy-MM-dd ddd", CultureInfo.InvariantCulture),
                width * d.Graphics / max, width * d.Crashes / max, width * d.Other / max,
                $"{d.Graphics} graphics, {d.Crashes} crashes, {d.Other} other")).ToList();
            DaysCard.Visibility = ev.PerDay.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            EventsText.Text = ReportWriter.ToText(ev);
        }
        if (r.Updates is { } u && (r.Pc ?? _pc) is { } upc)
        {
            ShowUpdates(u, upc);
        }
        if (r.Tests.Count > 0)
        {
            TestResults.ItemsSource = r.Tests.Select(TestRow.From).ToList();
        }
        ReportButton.IsEnabled = true;
    }

    private void ShowPc(PcInfo pc)
    {
        var rows = new List<KeyValuePair<string, string>>
        {
            new("Model", $"{pc.Manufacturer} {pc.Model} ({(pc.IsLaptop ? "laptop" : "desktop")})".Trim()),
        };
        if (pc.IsLaptop && pc.OnCharger is { } ac)
        {
            rows.Add(new("Power", (ac ? "On charger" : "On battery") + (pc.BatteryPercent is { } b ? $", battery {b}%" : "")));
        }
        if (!pc.IsLaptop && pc.Board.Length > 0)
        {
            rows.Add(new("Motherboard", pc.Board));
        }
        rows.Add(new("Windows", pc.Windows));
        rows.Add(new("BIOS", pc.Bios + (pc.BiosDate is { } bd ? $" ({bd:yyyy-MM-dd})" : "")));
        if (pc.Cpu is { } cpu)
        {
            rows.Add(new("CPU", $"{cpu.Name} ({cpu.Cores} cores, {cpu.Threads} threads)"));
        }
        var ram = pc.Memory.Count > 0 ? pc.Memory.Sum(m => m.Bytes) : pc.TotalMemoryBytes;
        var speed = pc.Memory.Select(m => m.ConfiguredMts > 0 ? m.ConfiguredMts : m.SpeedMts).DefaultIfEmpty().Max();
        rows.Add(new("RAM", $"{ram / 1073741824.0:0} GB" + (pc.Memory.Count > 0 ? $" in {pc.Memory.Count} module(s)" : "") + (speed > 0 ? $", {speed} MT/s" : "")));
        foreach (var g in pc.Gpus)
        {
            rows.Add(new("Graphics", $"{g.Name}, driver {g.FriendlyDriverVersion}" + (g.DriverDate is { } d ? $" ({d:yyyy-MM-dd})" : "")));
        }
        foreach (var d in pc.Disks)
        {
            rows.Add(new("Disk", $"{d.Model}, {d.Bytes / 1e9:0} GB"));
        }
        PcList.ItemsSource = rows;
    }

    private int SelectedDays() => int.Parse(((ComboBoxItem)DaysBox.SelectedItem).Content.ToString()!, CultureInfo.InvariantCulture);

    private FullReport Current() => new(DateTimeOffset.Now, _pc, _events, _updates, _sensorRows.Count > 0 ? _sensors?.Read() ?? [] : [], _tests, _extras.ToList());

    // ------------------------------------------------------------------ more checks

    private void SetExtra(CheckSection c)
    {
        var i = _extras.FindIndex(x => x.Id == c.Id);
        if (i >= 0)
        {
            _extras[i] = c;
        }
        else
        {
            _extras.Add(c);
        }
        ExtraResults.ItemsSource = _extras.Where(x => !GpuIds.Contains(x.Id) && x.Id is not ("plain" or "fix_history")).Select(SectionRow.From).ToList();
        PlainResults.ItemsSource = _extras.Where(x => x.Id is "plain" or "fix_history").OrderBy(x => x.Id == "plain" ? 0 : 1).Select(SectionRow.From).ToList();
        GpuResults.ItemsSource = _extras.Where(x => GpuIds.Contains(x.Id)).OrderBy(x => Array.IndexOf(GpuIds, x.Id)).Select(SectionRow.From).ToList();
        ReportButton.IsEnabled = true;
    }

    private static readonly string[] GpuIds = ["gpu_verdict", "gpu_stress", "gpu_connector", "gpu_ab", "vram"];
    private CancellationTokenSource? _gpuCancel;

    private static int Pick(ComboBox box) =>
        int.Parse(((ComboBoxItem)box.SelectedItem).Content.ToString()!.Split(' ')[0], CultureInfo.InvariantCulture);

    private async void OnGpuTest(object sender, RoutedEventArgs e)
    {
        var id = (string)((Button)sender).Tag;
        if (id == "gpu_ab" && !IsAdmin())
        {
            GpuText.Text = "The power-limit A/B test needs administrator rights: click \"Restart as administrator\" first.";
            return;
        }
        if (id is "gpu_stress" or "gpu_ab" && MessageBox.Show(this,
                "Save your work first. If the graphics card has the fault, the screen can go black during the test (the PC usually recovers by itself within a few seconds).\n\nStart the test?",
                Diagnostics.Titles[id], MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
        {
            return;
        }
        GpuButtons.IsEnabled = false;
        GpuStopButton.IsEnabled = true;
        _gpuCancel = new CancellationTokenSource();
        try
        {
            await Busy($"Running: {Diagnostics.Titles[id]}...", async () =>
            {
                var progress = new Progress<string>(m => GpuText.Text = StatusText.Text = m);
                if (id != "gpu_verdict")
                {
                    var options = new GpuTestOptions { Minutes = Pick(StressMinutes), Percent = Pick(AbPercent) };
                    SetExtra(await Diagnostics.GpuTestAsync(id, options, progress, _gpuCancel.Token));
                }
                GpuText.Text = "Updating the verdict...";
                SetExtra(await Diagnostics.VerdictAsync(SelectedDays(), _pc));
                GpuText.Text = "Done. The verdict at the top includes this result.";
            });
        }
        catch (OperationCanceledException)
        {
            GpuText.Text = "Stopped.";
        }
        finally
        {
            _gpuCancel.Dispose();
            _gpuCancel = null;
            GpuButtons.IsEnabled = true;
            GpuStopButton.IsEnabled = false;
        }
    }

    private void OnGpuStop(object sender, RoutedEventArgs e) => _gpuCancel?.Cancel();

    private async Task CheckForUpdateAsync()
    {
        if (await AppUpdate.NewerAsync(AppUpdate.Current) is { } newer && Uri.TryCreate(newer.Installer, UriKind.Absolute, out var url))
        {
            UpdateLink.NavigateUri = url;
            UpdateRun.Text = $"Version {newer.Version} is available (you have {AppUpdate.Current}). Click to download the installer." + (newer.Changes is { Length: > 0 } c ? " New: " + c : "");
            UpdateText.Visibility = Visibility.Visible;
        }
    }

    // ------------------------------------------------------------------ power cap and power supply

    private PowerLimitState? _limits;
    private readonly DispatcherTimer _capTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private bool _capChecking;

    /// <summary>Every 15 s: sets the saved cap again if a driver reset removed it, and shows whether it is on.</summary>
    private async Task CapTickAsync()
    {
        if (_capChecking)
        {
            return;
        }
        _capChecking = true;
        try
        {
            var applied = await Task.Run(PowerCap.ApplySaved);
            var now = await Task.Run(PowerCap.Read);
            var status = await Task.Run(() => PowerCap.Status(now));
            _limits = now ?? _limits;
            CapStatus.Text = status;
            CapStatus.Foreground = now is { } n && n.Current < n.Default - 1 ? (Brush)FindResource("Ok") : (Brush)FindResource("Warn");
            if (applied is not null)
            {
                CapText.Text = "The cap had been removed (driver reset or restart) and was set again: " + applied;
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write("power cap check", ex);
        }
        finally
        {
            _capChecking = false;
        }
    }

    private async Task LoadPowerAsync()
    {
        var settings = UserSettings.Load();
        PsuName.Text = settings.PsuName ?? "";
        PsuWatts.Text = settings.PsuWatts?.ToString(CultureInfo.InvariantCulture) ?? "";
        try
        {
            if (await Task.Run(PowerCap.ApplySaved) is { } applied)
            {
                GpuText.Text = "Saved power cap set again: " + applied;
            }
            _limits = await Task.Run(PowerCap.Read);
            if (_limits is not null)
            {
                _capTimer.Tick += async (_, _) => await CapTickAsync();
                _capTimer.Start();
                await CapTickAsync();
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write("read power limit", ex);
            _limits = null;
        }
        ShowLimits();
    }

    private void ShowLimits()
    {
        if (_limits is not { } l || l.Default <= 0)
        {
            CapText.Text = "No NVIDIA graphics card with an adjustable power limit was found.";
            CapSlider.IsEnabled = false;
            return;
        }
        CapSlider.IsEnabled = true;
        CapSlider.Minimum = Math.Max(30, Math.Ceiling(l.Min / l.Default * 20) * 5);
        CapSlider.Maximum = Math.Floor(l.Max / l.Default * 20) * 5;
        CapSlider.Value = Math.Clamp(Math.Round(l.Current / l.Default * 20) * 5, CapSlider.Minimum, CapSlider.Maximum);
        CapText.Text = string.Create(CultureInfo.InvariantCulture,
            $"{l.Card}: now {l.Current:0} W ({l.Current / l.Default * 100:0} %), default {l.Default:0} W, allowed {l.Min:0}-{l.Max:0} W.") +
            (IsAdmin() ? "" : " Changing it needs \"Restart as administrator\".");
        OnCapSlider(this, new RoutedPropertyChangedEventArgs<double>(0, CapSlider.Value));
    }

    private float CapWatts() => _limits is { } l ? (float)(l.Default * CapSlider.Value / 100) : 0;

    private void OnCapSlider(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (CapValue is not null)
        {
            CapValue.Text = _limits is null ? $"{CapSlider.Value:0} %" : string.Create(CultureInfo.InvariantCulture, $"{CapSlider.Value:0} % = {CapWatts():0} W");
        }
    }

    private async void OnCapApply(object sender, RoutedEventArgs e)
    {
        var watts = CapWatts();
        // Apply always saves the cap, so the 15-second re-apply and the black box keep it on.
        var (_, message) = await Task.Run(() => PowerCap.Apply(watts));
        _limits = await Task.Run(PowerCap.Read);
        ShowLimits();
        CapText.Text = message;
        await CapTickAsync();
    }

    private async void OnCapRestore(object sender, RoutedEventArgs e)
    {
        // Forget the saved cap first, or it would be set again in a few seconds.
        await Task.Run(PowerCap.RemoveStartup);
        var (_, message) = await Task.Run(PowerCap.Restore);
        _limits = await Task.Run(PowerCap.Read);
        ShowLimits();
        CapText.Text = message + " The cap is no longer saved.";
        await CapTickAsync();
    }

    private void OnPsuSave(object sender, RoutedEventArgs e)
    {
        int? watts = int.TryParse(PsuWatts.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) && w is >= 200 and <= 3000 ? w : null;
        (UserSettings.Load() with { PsuWatts = watts, PsuName = string.IsNullOrWhiteSpace(PsuName.Text) ? null : PsuName.Text.Trim() }).Save();
        GpuText.Text = watts is null ? "Saved without watts (enter a number like 1200)." : "Saved. Click \"Update verdict\" to use it.";
    }

    private async void OnExtra(object sender, RoutedEventArgs e)
    {
        var id = (string)((Button)sender).Tag;
        ExtraButtons.IsEnabled = false;
        try
        {
            await Busy($"Checking {Diagnostics.Titles[id]}...", async () =>
            {
                var progress = new Progress<string>(m => StatusText.Text = m);
                var section = await Diagnostics.ExtraAsync(id, _pc, progress);
                SetExtra(section ?? new CheckSection(id, "Graphics card limits and PCIe link (NVIDIA)", [], ["No NVIDIA graphics card found, so there is nothing to read."]));
            });
        }
        finally
        {
            ExtraButtons.IsEnabled = true;
        }
    }

    private void OnCompareBench(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Folder with benchmark files (bench-*.json) from several PCs", InitialDirectory = Bench.Folder };
        if (dialog.ShowDialog(this) == true)
        {
            SetExtra(Bench.Compare(dialog.FolderName));
        }
    }

    private void OnMemTest(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this,
                "Windows Memory Diagnostic tests all of the RAM before Windows starts, which takes 10-20 minutes. In the next window choose \"Restart now and check for problems\" (save your work first).\n\nAfterwards, run the full check here: the result shows under Crashes and errors.",
                "Full RAM test", MessageBoxButton.OKCancel, MessageBoxImage.Information) == MessageBoxResult.OK
            && !Diagnostics.StartMemoryTest())
        {
            StatusText.Text = "Windows Memory Diagnostic did not start.";
        }
    }

    // The black box records in its own background process (see BlackBox.StartBackground), so it keeps
    // going if a sensor read hangs or this window closes. This window only starts it, stops it, and
    // checks every 5 seconds that live.csv is still being written; if not, it starts it again.
    private readonly DispatcherTimer _boxTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _boxWanted;
    private DateTime _boxStarted;

    private async void OnBlackBox(object sender, RoutedEventArgs e)
    {
        if (await Task.Run(BlackBox.IsRunning))
        {
            _boxWanted = false;
            await Task.Run(BlackBox.StopBackground);
            await Task.Delay(1500);
            await BlackBoxTickAsync();
            return;
        }
        _boxWanted = true;
        await StartBoxAsync();
    }

    private async Task StartBoxAsync()
    {
        _boxStarted = DateTime.Now;
        var (_, message) = await Task.Run(BlackBox.StartBackground);
        BlackBoxText.Text = message;
        await Task.Delay(1500);
        await BlackBoxTickAsync();
    }

    private async Task BlackBoxTickAsync()
    {
        try
        {
            var (running, last) = await Task.Run(() => (BlackBox.IsRunning(), BlackBox.LastWrite()));
            var (healthy, text) = BlackBox.Status(running, last, DateTime.Now);
            BlackBoxButton.Content = running ? "Stop recording" : "Start recording";
            BlackBoxText.Text = text;
            BlackBoxText.Foreground = healthy || !_boxWanted ? new SolidColorBrush(Color.FromRgb(0x5D, 0x64, 0x73)) : Brushes.Firebrick;
            if (!_boxWanted || DateTime.Now - _boxStarted < TimeSpan.FromSeconds(30))
            {
                return;
            }
            if (!running)
            {
                CrashLog.Step("black box: not running, starting it again");
                await StartBoxAsync();
            }
            else if (last is { } t && DateTime.Now - t > TimeSpan.FromSeconds(90))
            {
                CrashLog.Step($"black box: no readings since {t:HH:mm:ss}, restarting it");
                await Task.Run(BlackBox.KillStuck);
                await StartBoxAsync();
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write("black box status", ex);
        }
    }

    private async void OnBlackBoxAuto(object sender, RoutedEventArgs e)
    {
        var on = BlackBoxAuto.IsChecked == true;
        var (ok, message) = await Task.Run(() => on ? BlackBox.InstallAutostart() : BlackBox.RemoveAutostart());
        BlackBoxText.Text = message;
        if (!ok)
        {
            BlackBoxAuto.IsChecked = !on;
        }
        else if (on)
        {
            _boxWanted = true;
            await StartBoxAsync();
        }
    }

    private void OnBlackBoxFolder(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(BlackBox.Folder);
        Process.Start(new ProcessStartInfo(BlackBox.Folder) { UseShellExecute = true });
    }

    // ------------------------------------------------------------------ sensors

    private void OnToggleSensors(object sender, RoutedEventArgs e)
    {
        if (_sensorTimer.IsEnabled)
        {
            StopSensors();
            return;
        }
        try
        {
            _sensors ??= new SensorReader();
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or TypeInitializationException or DllNotFoundException)
        {
            SensorNote.Text = "Sensors could not be read: " + ex.Message;
            return;
        }
        if (LogCheck.IsChecked == true)
        {
            var path = Path.Combine(ReportFolder(), $"mgc-diag-sensors-{DateTime.Now:yyyyMMdd-HHmm}.csv");
            _sensorLog = new StreamWriter(path, append: true) { AutoFlush = true };
            _sensorLog.WriteLine("time,hardware,kind,sensor,value");
            SensorNote.Text = "Recording to " + path;
        }
        else
        {
            SensorNote.Text = IsAdmin() ? "" : "CPU temperature needs administrator rights.";
        }
        LogCheck.IsEnabled = false;
        SensorButton.Content = "Stop";
        RefreshSensors();
        _sensorTimer.Start();
    }

    private void StopSensors()
    {
        _sensorTimer.Stop();
        _sensorLog?.Dispose();
        _sensorLog = null;
        LogCheck.IsEnabled = true;
        SensorButton.Content = "Start";
    }

    private void OnResetSensors(object sender, RoutedEventArgs e)
    {
        foreach (var r in _sensorRows)
        {
            r.ResetMinMax();
        }
    }

    private bool _reading;

    // Sensors are read off the window's thread: during a GPU test or a driver reset a reading can
    // take a while, and the window must not freeze or close because of it.
    private async void RefreshSensors()
    {
        var sensors = _sensors;
        if (sensors is null || _reading)
        {
            return;
        }
        _reading = true;
        IReadOnlyList<SensorReading> readings;
        try
        {
            readings = await Task.Run(sensors.Read);
        }
        catch (Exception ex)
        {
            CrashLog.Write("live sensors", ex);
            SensorNote.Text = "A sensor could not be read: " + ex.Message;
            return;
        }
        finally
        {
            _reading = false;
        }
        if (_sensors is null)
        {
            return;
        }
        ApplyReadings(readings);
        if (_sensorLog is not null)
        {
            var now = DateTime.Now;
            foreach (var r in readings.Where(r => r.Value is not null))
            {
                _sensorLog.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{now:yyyy-MM-dd HH:mm:ss},\"{r.Hardware}\",{r.Kind},\"{r.Name}\",{r.Value:0.###}"));
            }
        }
    }

    private void ApplyReadings(IReadOnlyList<SensorReading> readings)
    {
        foreach (var r in readings.Where(r => r.Value is not null && !(r.Kind == "Temperature" && r.Value <= 0)))
        {
            var key = $"{r.Hardware}|{r.Kind}|{r.Name}";
            var row = _sensorRows.FirstOrDefault(x => x.Key == key);
            if (row is null)
            {
                row = new SensorRow(key, $"{Label(r.HardwareKind)}: {r.Hardware}", r.IsLimit ? "Limit" : r.Kind == "SmallData" ? "Memory" : r.Kind, r.Name, r.Unit);
                _sensorRows.Add(row);
            }
            row.Update(r.Value!.Value);
        }
        var warnings = HardwareWriter.Warnings(readings);
        SensorWarnings.Text = string.Join(Environment.NewLine, warnings);
    }

    private static string Label(string kind) => kind switch { "Gpu" => "GPU", "Cpu" => "CPU", "Memory" => "RAM", "Storage" => "Disk", _ => kind };

    // ------------------------------------------------------------------ tests

    private async void OnStartTests(object sender, RoutedEventArgs e)
    {
        var list = new List<string>();
        if (TestCpu.IsChecked == true) list.Add("cpu");
        if (TestRam.IsChecked == true) list.Add("ram");
        if (TestDisk.IsChecked == true) list.Add("disk");
        if (TestGpu.IsChecked == true) list.Add("gpu");
        if (list.Count == 0)
        {
            return;
        }
        if (_pc is { IsLaptop: true, OnCharger: false } &&
            MessageBox.Show(this, "The laptop is on battery. Tests are more useful on the charger. Start anyway?", "MGC PC Diagnostics",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        _testCancel = new CancellationTokenSource();
        TestStart.IsEnabled = false;
        TestStop.IsEnabled = true;
        var plan = ThoroughRadio.IsChecked == true ? TestPlan.Thorough : TestPlan.Quick;
        var progress = new Progress<TestProgress>(p =>
        {
            TestProgressBar.Value = p.Fraction;
            TestStatus.Text = $"{p.Component}: {p.Message}";
        });
        try
        {
            SensorReader? feed = null;
            try
            {
                feed = _sensors ?? new SensorReader();
            }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or TypeInitializationException or DllNotFoundException)
            {
                feed = null;
            }
            var results = new List<TestResult>();
            foreach (var c in list)
            {
                if (_testCancel.IsCancellationRequested)
                {
                    break;
                }
                results.Add(await TestSuite.RunOneAsync(c, plan, (ISensorFeed?)feed ?? ISensorFeed.None, new SafetyLimits(), progress, _testCancel.Token));
                TestResults.ItemsSource = results.Select(TestRow.From).ToList();
            }
            if (feed is not null && !ReferenceEquals(feed, _sensors))
            {
                feed.Dispose();
            }
            _tests = results;
            TestStatus.Text = "Done.";
            ReportButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            CrashLog.Write("component tests", ex);
            TestStatus.Text = "The test stopped with an error: " + ex.Message;
        }
        finally
        {
            TestStart.IsEnabled = true;
            TestStop.IsEnabled = false;
            TestProgressBar.Value = 0;
        }
    }

    private void OnStopTests(object sender, RoutedEventArgs e) => _testCancel?.Cancel();

    // ------------------------------------------------------------------ updates

    private async void OnUpdates(object sender, RoutedEventArgs e)
    {
        UpdatesButton.IsEnabled = false;
        try
        {
            await Busy("Checking online (Windows Update can take a minute)...", async () =>
            {
                _pc ??= await Task.Run(PcInfoReader.Read);
                _updates = await OnlineChecks.RunAsync(_pc);
                ShowUpdates(_updates, _pc);
                ReportButton.IsEnabled = true;
            });
        }
        finally
        {
            UpdatesButton.IsEnabled = true;
        }
    }

    private void ShowUpdates(UpdateReport u, PcInfo pc)
    {
        UpdatesText.Text = HardwareWriter.Updates(u, pc);
        SupportLink.NavigateUri = new Uri(u.Support.Url);
        SupportLinkText.Text = u.Support.Label;
    }

    private void OnLink(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    // ------------------------------------------------------------------ report, admin, helpers

    private void OnSaveReport(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            FileName = $"mgc-diag-report-{Environment.MachineName}-{DateTime.Now:yyyyMMdd-HHmm}.html",
            Filter = "Web page (*.html)|*.html|Text (*.txt)|*.txt",
            InitialDirectory = ReportFolder(),
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        var report = Current();
        File.WriteAllText(dialog.FileName, dialog.FilterIndex == 2 ? FullText.Build(report) : HtmlReport.Build(report, Environment.MachineName));
        StatusText.Text = "Saved " + dialog.FileName;
        Process.Start(new ProcessStartInfo(dialog.FileName) { UseShellExecute = true });
    }

    private static string ReportFolder()
    {
        var docs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MGC PC Diagnostics");
        Directory.CreateDirectory(docs);
        return docs;
    }

    private void OnRestartAdmin(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            Close();
        }
        catch (Win32Exception)
        {
            // the user said no to the Windows prompt
        }
    }

    private static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private async Task Busy(string message, Func<Task> work)
    {
        StatusText.Text = message;
        CrashLog.Step("window: " + message);
        BusyBar.Visibility = Visibility.Visible;
        try
        {
            await work();
            StatusText.Text = "Ready.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CrashLog.Write(message, ex);
            StatusText.Text = "Error: " + ex.Message + " (saved to " + CrashLog.CrashFile + ")";
        }
        finally
        {
            BusyBar.Visibility = Visibility.Collapsed;
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _testCancel?.Cancel();
        _gpuCancel?.Cancel();
        _capTimer.Stop();
        _boxTimer.Stop();
        StopSensors();
        _sensors?.Dispose();
    }

    // ------------------------------------------------------------------ screenshot mode (CI)

    /// <summary>Fills the window with sample data and saves a picture of each tab.</summary>
    internal async Task ScreenshotAsync(string path)
    {
        _screenshotMode = true;
        Left = -20000;
        Top = 0;
        ShowInTaskbar = false;
        Show();
        var sample = SampleData.Report();
        _pc = sample.Pc;
        ShowAll(sample);
        ApplyReadings(sample.Sensors);
        TestResults.ItemsSource = sample.Tests.Select(TestRow.From).ToList();
        foreach (var c in sample.Extra)
        {
            SetExtra(c);
        }
        var stem = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileNameWithoutExtension(path));
        for (var i = 0; i < Tabs.Items.Count; i++)
        {
            Tabs.SelectedIndex = i;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            UpdateLayout();
            var root = (FrameworkElement)Content;
            var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            await using var f = File.Create(i == 0 ? path : $"{stem}-{i}.png");
            encoder.Save(f);
        }
        Close();
    }
}

public sealed record DayRow(string Label, double GraphicsWidth, double CrashWidth, double OtherWidth, string Counts);

public sealed class TestRow
{
    public required string Label { get; init; }
    public required string Title { get; init; }
    public required string Summary { get; init; }
    public required string Details { get; init; }
    public required Brush Background { get; init; }
    public required Brush Foreground { get; init; }

    public static TestRow From(TestResult t)
    {
        var (fg, bg) = t.Status switch
        {
            TestStatus.Pass => ("#17602B", "#DFF3E4"),
            TestStatus.Warning => ("#7A4B00", "#FFF1D6"),
            TestStatus.Fail => ("#8F1D14", "#FDE1DF"),
            _ => ("#454C5A", "#ECEEF2"),
        };
        var details = new StringBuilder(string.Join(Environment.NewLine, t.Details));
        if (t.Peaks.Count > 0)
        {
            details.AppendLine().Append("Highest during the test: ").Append(string.Join(", ", t.Peaks.Select(p => $"{p.Name} {p.Max:0} {p.Unit}")));
        }
        return new TestRow
        {
            Label = TestWriter.Label(t.Status),
            Title = $"{t.Component} · {t.Duration.TotalMinutes:0.0} min",
            Summary = t.Summary,
            Details = details.ToString(),
            Foreground = (Brush)new BrushConverter().ConvertFromString(fg)!,
            Background = (Brush)new BrushConverter().ConvertFromString(bg)!,
        };
    }
}

public sealed class SensorRow(string key, string group, string kind, string name, string unit) : INotifyPropertyChanged
{
    private float? _now, _min, _max;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Key { get; } = key;
    public string Group { get; } = group;
    public string Kind { get; } = kind;
    public string Name { get; } = name;
    public string Now => Fmt(_now);
    public string Min => Fmt(_min);
    public string Max => Fmt(_max);

    public void Update(float v)
    {
        _now = v;
        _min = _min is null ? v : Math.Min(_min.Value, v);
        _max = _max is null ? v : Math.Max(_max.Value, v);
        Changed();
    }

    public void ResetMinMax()
    {
        _min = _max = _now;
        Changed();
    }

    private void Changed()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Now)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Min)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Max)));
    }

    private string Fmt(float? v) => v is null ? "" : (Kind switch
    {
        "Voltage" => v.Value.ToString("0.000", CultureInfo.InvariantCulture),
        "Data" or "Power" => v.Value.ToString("0.0", CultureInfo.InvariantCulture),
        _ => v.Value.ToString("0", CultureInfo.InvariantCulture),
    }) + " " + unit;
}

public sealed record ItemRow(string Name, string Value, string? Advice, Brush Color)
{
    public Visibility AdviceVisibility => string.IsNullOrEmpty(Advice) ? Visibility.Collapsed : Visibility.Visible;
}

public sealed class SectionRow
{
    public required string Label { get; init; }
    public required string Title { get; init; }
    public required string Problem { get; init; }
    public required IReadOnlyList<ItemRow> Items { get; init; }
    public required string Notes { get; init; }
    public required Brush Background { get; init; }
    public required Brush Foreground { get; init; }
    public Visibility ProblemVisibility => Problem.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility NotesVisibility => Notes.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    private static Brush B(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;

    public static SectionRow From(CheckSection c)
    {
        var (fg, bg, label) = c.State switch
        {
            CheckState.Ok => ("#17602B", "#DFF3E4", "OK"),
            CheckState.Warning => ("#7A4B00", "#FFF1D6", "WARNING"),
            CheckState.Problem => ("#8F1D14", "#FDE1DF", "PROBLEM"),
            _ => ("#454C5A", "#ECEEF2", c.Problem is { Length: > 0 } ? "NOT CHECKED" : "INFO"),
        };
        return new SectionRow
        {
            Label = label,
            Title = c.Title,
            Problem = c.Problem ?? "",
            Items = c.Items.Select(i => new ItemRow(i.Name, i.Value, i.State >= CheckState.Warning ? i.Advice : null,
                B(i.State switch { CheckState.Problem => "#8F1D14", CheckState.Warning => "#7A4B00", CheckState.Ok => "#17602B", _ => "#1D2330" }))).ToList(),
            Notes = string.Join(Environment.NewLine, c.Notes.Select(n => "• " + n)),
            Foreground = B(fg),
            Background = B(bg),
        };
    }
}
