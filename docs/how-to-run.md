# How to run the Event Viewer check

## On the PC itself

**Easiest:** unzip and double-click `mgc-diag.exe`. It checks the last 14 days, opens the report in
Notepad, saves it next to the exe as `mgc-diag-report-<date>.txt`, and keeps its window open until
you press a key.

**From a terminal** (for options such as `--days`):

1. Put `mgc-diag.exe` in a folder, for example `C:\Tools`.
2. Open Terminal (or PowerShell) in that folder: in File Explorer, right-click the folder > "Open in Terminal".
3. Run `.\mgc-diag.exe`. It reads the last 14 days of the System and Application logs. That takes a few seconds.
4. Read the top section first: **crashes, black screens and unexpected restarts**. Each one shows
   the likely cause, the events logged around it, and what to check.
5. Optional: `.\mgc-diag.exe --json report.json` saves the result for sharing.

Windows may warn that the program is from an unknown publisher (it is not code-signed yet).
Choose "More info" > "Run anyway".

## Checking another PC's logs

On that PC, in PowerShell:

```
wevtutil qe System /q:"*[System[TimeCreated[timediff(@SystemTime) <= 1209600000]]]" /f:RenderedXml > system.xml
wevtutil qe Application /q:"*[System[TimeCreated[timediff(@SystemTime) <= 1209600000]]]" /f:RenderedXml > application.xml
```

(1209600000 ms = 14 days.) Then anywhere: `mgc-diag.exe --from-xml system.xml` and the same for `application.xml`.

## What it looks for

| Rule | Events | Meaning |
|------|--------|---------|
| power_cut | Kernel-Power 41, stop code 0 | Restarted without shutting down, no bluescreen: power cut or total freeze |
| bluescreen_restart | Kernel-Power 41, stop code set | Restarted after a bluescreen |
| bluescreen | BugCheck 1001 | Bluescreen, with the stop code explained |
| unexpected_shutdown | EventLog 6008 | Previous shutdown was unexpected |
| gpu_driver_reset | Display 4101 | Graphics driver stopped responding and was restarted (black screen) |
| gpu_hang_report | Windows Error Reporting 1001, LiveKernelEvent 141/117/... | Graphics card hang recorded |
| kernel_hang_report | Windows Error Reporting 1001, other LiveKernelEvent | Other hardware or driver hang |
| nvidia_driver_error / amd_driver_error | nvlddmkm, amdkmdag errors | Graphics driver errors |
| hardware_fatal | WHEA-Logger 18, 20 | Fatal hardware error |
| hardware_corrected | WHEA-Logger 17, 19, 47 | Corrected hardware errors (PCIe, CPU, memory) |
| cpu_throttled | Kernel-Processor-Power 37 | CPU speed limited by the motherboard (heat or power) |
| disk_bad_block, disk_io_error, disk_reset, filesystem_corrupt | disk 7/51/153, storahci/stornvme 129, Ntfs 55 | Disk problems |
| crash_dump_failed | volmgr 161, 46 | Crash report could not be saved |
| app_crash, app_hang | Application Error 1000, Application Hang 1002 | Program crashed or froze |
| service_crash | Service Control Manager 7031, 7034 | Service stopped unexpectedly |
| low_memory | Resource-Exhaustion-Detector 2004 | Ran low on memory |

Crash events less than 5 minutes apart are one incident, and events from the 10 minutes before
it are shown with it. The likely cause is worked out from all of them. For example, a graphics
driver reset followed by a restart with no bluescreen points to GPU power or heat.
