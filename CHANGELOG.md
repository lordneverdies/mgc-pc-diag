# Changelog

The newest version is at the top. Download: [latest installer](https://github.com/lordneverdies/mgc-pc-diag/raw/downloads/MGC-PC-Diagnostics-Setup.exe); older installers are in the `versions` folder of the [downloads branch](https://github.com/lordneverdies/mgc-pc-diag/tree/downloads/versions).

## 0.6.1 (2026-12-16)
- Black box keeps recording: it now runs as its own background process (it keeps going when the window closes), a stuck sensor read can no longer stop it (the NVIDIA numbers are still recorded), and the window shows "Recording, last readings saved X s ago" or a red "NOT recording" and starts it again by itself.
- Black box files have a new column, gpu_power_limit_w: the card's power limit every second, so you can see whether the power cap was on at the moment of a crash.
- Power cap: "Apply" now always saves the cap (no more "Keep after restart" box), so it is set again every 15 seconds and after restarts and driver resets. "Restore default" removes it. The console's powercap --watts saves it too.

## 0.6.0 (2026-12-15)
- "In plain words" at the top of Crashes and errors and of every report: is the PC OK, which part fails, how bad it is, the most likely cause and the one thing to do now.
- Fix tracking: BIOS, graphics driver and power cap changes are noticed by themselves (other fixes with "I did this"); the program then says whether the black screens stopped since, and recommends the next fix if not. "Fixes tried" history in the report.
- Power cap stays on: the black box (started with Windows as administrator) and the open window set it again after a restart or a driver reset; the GPU tab shows whether the cap is active now.
- The A/B test runs part A at full power even when a cap is set, and puts the cap back.

## 0.5.5 (2026-12-15)
- Black box: an error while recording no longer closes the program (it is saved to crash.log).
- Live sensors: the columns have their normal widths before you press Start.
- Versioned downloads: every installer has its version in the name; the app tells you when a newer version is out.

## 0.5.4 (2026-12-15)
- A disk's "Warning Temperature" and "Critical Temperature" are its limits, not readings: no more false "Disk reached 74 °C".

## 0.5.3 (2026-12-15)
- Removed the power cap's own start-up task (Defender flagged the installer). The cap is kept through the app and the black box.

## 0.5.2 (2026-12-15)
- GPU power cap on the GPU tab; power supply size used by the GPU verdict.

## 0.5.1 (2026-12-15)
- The window no longer disappears when live sensors and a test run together; crash.log and last-steps.log.

## 0.5.0 (2026-12-15)
- GPU (AI load) tab: verdict with the failing card and a chance (%) per cause, 10 Hz GPU recorder, AI-style stress test, 12V-2x6 connector check, power-limit A/B test, video memory test.
- Fixes: dump culprit, reliability noise, stop code names (0x1A8/0x1B8).

## 0.4.0 (2026-12-14)
- Crash dumps, GPU limits and PCIe link, black box, gaming setup, network, benchmark, stutter check, disk health (SMART), reliability history, full RAM test.

## 0.3.0 (2026-12-14)
- Event Viewer checker, hardware and sensors, update checks, CPU/RAM/disk/GPU tests, health summary, window app, installer.
