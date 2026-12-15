# Using mgc-pc-diag from the MGC PC client (milestone 4)

This repo is built so the MGC PC client (`lordneverdies/mgc-pc-client`) can include it later
without copying code. Nothing in mgc-pc-client has been changed yet; this page is the contract.

## What to reference

| Project | What it has | Runs on |
|---|---|---|
| `src/Mgc.Diag.Core` | Event rules and analysis, health summary, reports, the CPU/RAM/disk tests. Plain data, no Windows calls except `WindowsEventSource`. | any OS (tests run on Linux) |
| `src/Mgc.Diag.Hardware` | `Diagnostics.RunAsync` (the one entry point), WMI PC details, live sensors (LibreHardwareMonitor), GPU test (Direct3D 11), online update checks. | Windows |

Both target `net10.0`, like mgc-pc-client. Reference them as projects (git submodule) or as a
package built from this repo.

## The one call

```csharp
using Mgc.Diag.Hardware;
using Mgc.Diag.Health;

// Light check for a club PC: no internet calls, no load tests. About 2-5 seconds.
HealthSummary health = await Diagnostics.HealthAsync(new CheckOptions { Days = 7, Online = false });
string json = health.ToJson(); // under 16 KB, fits the Hub link's 64 KB frame
```

For a deeper check (only when no session is running, because tests load the PC fully):

```csharp
var report = await Diagnostics.RunAsync(new CheckOptions
{
    Days = 14,
    Online = true,
    Tests = ["cpu", "ram", "disk", "gpu"],
    Plan = TestPlan.Quick,          // about 4 minutes in total
}, progress, cancel);
var health = HealthSummary.From(report, Environment.MachineName);
var html = HtmlReport.Build(report, Environment.MachineName); // full page for reception
```

Without linking the code, the PC client can also run `mgc-diag.exe health --offline` and read
the JSON it prints (exit code 0 ok, 1 warning, 3 problem).

## Proposed messages on the Hub link

To be added to `docs/hub-pc-channel.md` in mgc-pc-client when it is folded in:

| From | Message | What it carries |
|---|---|---|
| PC | `health` | A running number and the `HealthSummary` JSON below. Sent after start-up, every 30 minutes, and after a `health_check`. Kept on the PC until the Hub acknowledges it. |
| Hub | `health_check` | A running number and `depth`: `light` (events and sensors) or `tests` (adds the quick tests; the PC refuses while a session is running). |
| Hub | `health_answer` | The running number of the `health` message received. |

## HealthSummary fields (version 1)

```json
{
  "version": 1,
  "computer": "MGC-PC04",
  "created": "2026-12-14T21:30:00+02:00",
  "status": "problem",                       // ok | warning | problem
  "headline": "GPU test failed: ...",        // one line for reception, at most 200 characters
  "notes": ["Recurring graphics fault: ..."],// up to 4 plain-language notes
  "days_checked": 7,
  "crashes_last7_days": 3,
  "graphics_problems_last7_days": 120,
  "incidents": [{ "time": "...", "verdict": "...", "area": "graphics" }],   // newest 5
  "findings": [{ "code": "gpu_hang_report", "severity": "error", "title": "...", "count": 1717, "last": "..." }], // top 10
  "gpu": "NVIDIA GeForce RTX 5070 Ti Laptop GPU",
  "gpu_driver": "566.14",
  "gpu_driver_newest": "621.47",             // only when the online check ran
  "gpu_driver_outdated": true,
  "cpu_temp_max": 78.0,                      // °C, needs administrator; the PC service runs as SYSTEM
  "gpu_temp_max": 83.0,
  "tests": [{ "component": "GPU", "status": "fail", "summary": "...", "when": "..." }],
  "checks": [{ "id": "smart", "state": "ok", "headline": "No problems found." }]  // extra checks, when run
}
```

Fields that were not measured are left out. Rule codes in `findings` are stable (see
`src/Mgc.Diag.Core/Rules/RuleCatalog.cs` and `docs/how-to-run.md`). New fields may be added;
existing ones keep their meaning. A breaking change raises `version`.

Ids in `checks`: `gpu_verdict` (first), `setup`, `smart`, `dumps`, `reliability`, `gpu_link`, `network` (all run by the full
check), and `stutter`, `bench` when those were run. The GPU tests (`Diagnostics.GpuTestAsync` with
`gpu_stress`, `vram`, `gpu_ab`, `gpu_connector`) are never run by the full check; their saved results
feed `gpu_verdict`, whose items include "Chance: ..." lines with a percentage per cause. `state` is `info`, `ok`, `warning` or `problem`.
Turn them off with `CheckOptions.Extras = false`.

## Status rules

- **problem**: disk health (SMART) reports a problem, a test failed, or there was a crash in the last 7 days together with error-level
  findings, or 7 or more graphics problems in the last 7 days.
- **warning**: warning-level findings, a test warning, an out-of-date GPU driver, any graphics
  problem in the last 7 days, or an extra check with a warning or problem.
- **ok**: none of the above.
