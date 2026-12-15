# MGC PC Diagnostics (mgc-pc-diag)

A Windows 11 diagnostics program: it checks Event Viewer for crashes, black screens and hardware
errors and explains each one in plain words. Later milestones add a live hardware view and
component tests.

It is built as **a library plus a standalone app**, so the MGC PC client
([mgc-pc-client](https://github.com/lordneverdies/mgc-pc-client)) can include the library later
and report each club PC's health to the Hub. Nothing in mgc-pc-client depends on this yet.

## Plan

| # | Milestone | Done when | State |
|---|-----------|-----------|-------|
| 1 | **Event Viewer checker**: finds crash events and explains them | Finds and explains the GPU/black-screen events on Emilian's PC | Done (found about 1,700 GPU hangs) |
| 2 | Hardware overview: specs, live sensors, update checks | Values match Task Manager and the BIOS | Built; waiting for a check on a real PC |
| 3 | Component tests: CPU, RAM, disk, GPU, with temperatures logged | Each runs cleanly on a real PC and saves a result | Built; CI runs them on a virtual machine |
| 4 | PC hub can check club PCs | The hub shows real results from at least two club PCs | Library side done ([contract](docs/pc-client-integration.md)); mgc-pc-client not changed yet |
| 5 | Window app, installer, report export | Installs on a clean Windows 11 Pro PC and exports a report | Built; waiting for an install on a real PC |
| + | GPU under AI load (v0.5): verdict with the failing card and a chance (%) per cause, 10 Hz GPU recorder, AI-style tensor-core stress test, 12V-2x6 connector check, power-limit A/B test, video memory test | The verdict names the RTX 5090 and a likely cause on Emilian's desktop | Built; needs a real NVIDIA PC (CI has no NVIDIA card) |
| + | Extra checks (v0.4): crash dumps, GPU limits and PCIe link, black box, gaming setup, network, benchmark, stutter check, full disk health, reliability history, full RAM test | Each gives a sensible result on Emilian's laptop | Built; CI runs them on a virtual machine |

## Run it

- Installer: https://github.com/lordneverdies/mgc-pc-diag/raw/downloads/MGC-PC-Diagnostics-Setup.exe
- Window app, no install: https://github.com/lordneverdies/mgc-pc-diag/raw/downloads/MGC-PC-Diagnostics.zip
- Console version, no install: https://github.com/lordneverdies/mgc-pc-diag/raw/downloads/mgc-diag-win-x64.zip

`MGC PC Diagnostics.exe` is the window app: Overview (health, PC details, problems per day),
Live sensors (with CSV recording), Crashes and errors, Component tests, More checks, GPU (AI load), Updates, and
Save report (HTML or text). `mgc-diag.exe` is the console version (double-click for a menu). From a terminal:

```
mgc-diag                     full check: PC details, Event Viewer crashes, updates, sensors
mgc-diag events              Event Viewer check only
mgc-diag hw --watch          live sensors with min and max (add --log sensors.csv to record)
mgc-diag updates             newest NVIDIA driver, Windows Update driver and BIOS offers
mgc-diag test [cpu ram disk gpu] [--thorough | --minutes N]   component tests
mgc-diag health              short JSON health summary (for the MGC PC client)
mgc-diag setup               gaming setup: refresh rate, RAM speed (XMP/EXPO), power plan, Game Mode, restart needed
mgc-diag network             adapters, ping, jitter, packet loss, DNS
mgc-diag smart               full disk health: SATA SMART and the NVMe health log (administrator)
mgc-diag dumps               bluescreen and GPU hang dumps: stop codes and the drivers in them (administrator)
mgc-diag reliability         Reliability Monitor: did problems start after a driver or update?
mgc-diag gpulimits           NVIDIA: what limits the card (heat, power brake) and the PCIe link speed
mgc-diag stutter --seconds 60    which driver causes stutters (DPC/ISR latency; administrator)
mgc-diag bench               benchmark, saved and compared with this PC's earlier runs
mgc-diag bench --compare DIR     compare the newest benchmark of every PC in a folder (club PCs)
mgc-diag blackbox            black box: last 10 minutes before a crash (--install starts it with Windows)
mgc-diag memtest             Windows Memory Diagnostic, full RAM test at restart
mgc-diag gpu-verdict         which graphics card fails, and a chance (%) for power, heat, VRAM, driver, other
mgc-diag gpu-stress --minutes 10     AI-style tensor-core stress test with the 10 Hz GPU recorder (NVIDIA)
mgc-diag connector           12V-2x6 pins (cards that report them) and the PSU 12V under 1 minute of load
mgc-diag gpu-ab --percent 75 stress at full power, then at 75 % power if it failed; the limit is put back (administrator)
mgc-diag vram --passes 3     video memory test (NVIDIA)
mgc-diag powercap --percent 80 [--startup]   cap the NVIDIA power limit (--restore for the default; administrator)
mgc-diag psu --watts 1200    tell the GPU verdict the power supply size (Windows cannot read it)
```

The GPU tests save their results in `%LOCALAPPDATA%\MGC PC Diagnostics\gpu-tests.json`; the
verdict (also first in the full check) combines them with Event Viewer (nvlddmkm errors, Xid codes,
Display 4101 resets, power cuts). The black box also runs the GPU recorder and saves the last 60
seconds before each driver reset as `*_gpu-60s.csv`.

The full check also runs the quick extra checks (setup, disk health, dumps, reliability, GPU
limits, network). The stutter check and the benchmark take longer and run only when asked.
The GPU test also records the PCIe speed and what limited the card under load (NVIDIA).

Run as administrator to also see CPU temperatures. Reports are saved next to the exe.
See [docs/how-to-run.md](docs/how-to-run.md) for details.

Exit codes: 0 nothing found, 1 warnings only, 3 errors or crashes found, 2 wrong usage.

## Layout

- `src/Mgc.Diag.Core`: the library.
  - `Events/`: the event model and the reader for Windows event XML.
  - `Rules/RuleCatalog.cs`: the known problem events, with the plain-words explanation and what to check. **Add new rules here.**
  - `Rules/StopCodes.cs`: bluescreen and live kernel event codes.
  - `Analysis/`: counts findings and groups crash events into incidents with a likely cause.
  - `Sources/`: `WindowsEventSource` (this PC's Event Viewer) and `XmlFileEventSource` (an export).
  - `Reports/`: text and JSON output. The JSON is what the PC client will send to the Hub later.
- `src/Mgc.Diag.Core/Pc`, `Online`: PC details, sensor readings and update-check data, plus parsers (plain data, testable anywhere).
- `src/Mgc.Diag.Hardware`: Windows-only collection: WMI (`PcInfoReader`), LibreHardwareMonitor (`SensorReader`), NVIDIA and Windows Update checks (`OnlineChecks`).
- `src/Mgc.Diag.Core/Testing`: CPU, RAM and disk tests; `Health`: `FullReport`, `HealthSummary`; `Reports/HtmlReport.cs`.
- `src/Mgc.Diag.Hardware/GpuTest.cs`, `TestSuite.cs`, `Diagnostics.cs`: GPU test and the one entry point for a check.
- `src/Mgc.Diag.Core/Checks`: the extra checks' parsers and advice (nvidia-smi, crash dump headers, SMART/NVMe, setup, network, benchmark, latency, reliability, black box). They all return a `CheckSection`.
- `src/Mgc.Diag.Hardware`: `NvidiaSmiReader`, `CrashDumpReader`, `SmartReader`, `SetupReader`, `NetworkReader`, `ReliabilityReader`, `LatencyMonitor` (ETW kernel trace), `BlackBox`, `Bench`.
- `src/Mgc.Diag.Cli`: the `mgc-diag` command.
- `src/Mgc.Diag.App`: the window app (WPF). `--screenshot file.png` draws each tab with sample data (CI uses it).
- `installer/setup.iss`: Inno Setup installer. CI builds it and publishes to the `downloads` branch.
- `tests/`: tests with real-shaped Windows event fixtures. They run on any OS.

## Build

.NET 10 SDK. `dotnet test`, then:

```
dotnet publish src/Mgc.Diag.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```
