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

## Run it (milestone 1)

Download `mgc-diag.exe` (from the latest **build** run under Actions, or the copy shared in the
project), unzip it and double-click `mgc-diag.exe`: the report opens in Notepad and is saved
next to the exe. Or open a terminal in its folder and run:

```
mgc-diag.exe              # check the last 14 days
mgc-diag.exe --days 3     # check the last 3 days
mgc-diag.exe --json report.json
```

No admin rights are needed. See [docs/how-to-run.md](docs/how-to-run.md) for details and how to
check another PC's exported logs.

Exit codes: 0 nothing found, 1 warnings only, 3 errors or crashes found, 2 wrong usage.

## Layout

- `src/Mgc.Diag.Core`: the library.
  - `Events/`: the event model and the reader for Windows event XML.
  - `Rules/RuleCatalog.cs`: the known problem events, with the plain-words explanation and what to check. **Add new rules here.**
  - `Rules/StopCodes.cs`: bluescreen and live kernel event codes.
  - `Analysis/`: counts findings and groups crash events into incidents with a likely cause.
  - `Sources/`: `WindowsEventSource` (this PC's Event Viewer) and `XmlFileEventSource` (an export).
  - `Reports/`: text and JSON output. The JSON is what the PC client will send to the Hub later.
- `src/Mgc.Diag.Cli`: the `mgc-diag` command.
- `tests/`: tests with real-shaped Windows event fixtures. They run on any OS.

## Build

.NET 10 SDK. `dotnet test`, then:

```
dotnet publish src/Mgc.Diag.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```
