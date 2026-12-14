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

## Run it

- Installer: https://github.com/lordneverdies/mgc-pc-diag/raw/downloads/MGC-PC-Diagnostics-Setup.exe
- Window app, no install: https://github.com/lordneverdies/mgc-pc-diag/raw/downloads/MGC-PC-Diagnostics.zip
- Console version, no install: https://github.com/lordneverdies/mgc-pc-diag/raw/downloads/mgc-diag-win-x64.zip

`MGC PC Diagnostics.exe` is the window app: Overview (health, PC details, problems per day),
Live sensors (with CSV recording), Crashes and errors, Component tests, Updates, and Save report
(HTML or text). `mgc-diag.exe` is the console version (double-click for a menu). From a terminal:

```
mgc-diag                     full check: PC details, Event Viewer crashes, updates, sensors
mgc-diag events              Event Viewer check only
mgc-diag hw --watch          live sensors with min and max (add --log sensors.csv to record)
mgc-diag updates             newest NVIDIA driver, Windows Update driver and BIOS offers
mgc-diag test [cpu ram disk gpu] [--thorough | --minutes N]   component tests
mgc-diag health              short JSON health summary (for the MGC PC client)
```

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
- `src/Mgc.Diag.Cli`: the `mgc-diag` command.
- `src/Mgc.Diag.App`: the window app (WPF). `--screenshot file.png` draws each tab with sample data (CI uses it).
- `installer/setup.iss`: Inno Setup installer. CI builds it and publishes to the `downloads` branch.
- `tests/`: tests with real-shaped Windows event fixtures. They run on any OS.

## Build

.NET 10 SDK. `dotnet test`, then:

```
dotnet publish src/Mgc.Diag.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```
