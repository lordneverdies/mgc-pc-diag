# MGC PC Diagnostics (mgc-pc-diag)

A Windows 11 diagnostics program: it checks Event Viewer for crashes, black screens and hardware
errors and explains each one in plain words. Later milestones add a live hardware view and
component tests.

It is built as **a library plus a standalone app**, so the MGC PC client
([mgc-pc-client](https://github.com/lordneverdies/mgc-pc-client)) can include the library later
and report each club PC's health to the Hub. Nothing in mgc-pc-client depends on this yet.

## Plan

| # | Milestone | Done when |
|---|-----------|-----------|
| 1 | **Event Viewer checker**: finds crash events and explains them | It finds and explains the GPU/black-screen event on Emilian's PC |
| 2 | Hardware overview: specs plus live temperatures, clocks, fans, usage | Values match Task Manager and the BIOS |
| 3 | Component tests: CPU, RAM, disk, GPU, with temperatures logged | Each runs cleanly on a real PC and saves a result |
| 4 | PC hub can check club PCs (mgc-pc-client includes the library) | The hub shows real results from at least two club PCs |
| 5 | Packaged app with report export | Installs on a clean Windows 11 Pro PC and exports a report |

## Run it

Download: https://github.com/lordneverdies/mgc-pc-diag/raw/downloads/mgc-diag-win-x64.zip

Unzip and double-click `mgc-diag.exe` for a menu. From a terminal:

```
mgc-diag                     full check: PC details, Event Viewer crashes, updates, sensors
mgc-diag events              Event Viewer check only
mgc-diag hw --watch          live sensors with min and max (add --log sensors.csv to record)
mgc-diag updates             newest NVIDIA driver, Windows Update driver and BIOS offers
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
- `src/Mgc.Diag.Cli`: the `mgc-diag` command.
- `tests/`: tests with real-shaped Windows event fixtures. They run on any OS.

## Build

.NET 10 SDK. `dotnet test`, then:

```
dotnet publish src/Mgc.Diag.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```
