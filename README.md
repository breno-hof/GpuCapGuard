![made-with-csharp](https://img.shields.io/badge/Made%20with-C%23-brightgreen)
[![Platform: Windows](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D6?logo=windows&logoColor=white)](#requirements)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

<br />
<div align="center">
  <h1>GpuCapGuard</h1>
  <p>Tiny Windows watcher that removes Dell's ~30 W firmware cap from your NVIDIA GPU without crashing your games.</p>
  <p>
    <a href="#about-the-project">About The Project</a> •
    <a href="#installing">Installing</a> •
    <a href="#usage">Usage</a> •
    <a href="#examples">Examples</a> •
    <a href="#best-practice">Best Practice</a> •
    <a href="#uninstalling">Uninstalling</a>
  </p>
</div>

## About The Project

Dell G15 5530 and G16 7630 laptops cut GPU power to ~30 W when the firmware thinks the laptop is moving, tilted, on a soft surface or too warm ([Dell KB 000217923](https://www.dell.com/support/kbdoc/en-us/000217923/), [KB 000215120](https://www.dell.com/support/kbdoc/en-us/000215120)). The cap often stays on while plugged in, and Dell has no option to turn it off.

Once set, the cap lives inside the NVIDIA driver. Only a driver reset clears it. Turning off the motion sensor, restarting Intel's thermal services or disabling NVIDIA's platform device doesn't. A reset crashes any game using the GPU, so GpuCapGuard **only resets when no program runs on the NVIDIA GPU**. If the cap lands mid-game, it tells you and fixes it the moment you close the game.

NVIDIA features stay on: Dynamic Boost (up to 140 W on an RTX 4050) and CPU/GPU power sharing keep working. It lives in the tray, uses about 25–40 MB of RAM and checks every 5 seconds.

## Requirements

- Windows 10/11 x64 with .NET Framework 4.x (built in)
- An NVIDIA GPU with a recent driver (2022 or newer)
- Administrator rights to install (it starts at logon with admin rights, with no UAC prompt)
- Tested on a Dell G15 5530 with an RTX 4050

## Installing

**From a release:** download `GpuCapGuard-vX.Y.Z.zip` from [Releases](https://github.com/breno-hof/GpuCapGuard/releases), check it, unzip it and run the installer from an **Administrator** PowerShell:

```powershell
Get-FileHash .\GpuCapGuard-v2.1.0.zip    # must match SHA256SUMS.txt on the release page
gh attestation verify .\GpuCapGuard-v2.1.0.zip -R breno-hof/GpuCapGuard   # optional: proves GitHub built it from this repo
powershell -ExecutionPolicy Bypass -File .\install.ps1 -Prebuilt
```

**From source:** clone the repo and run the installer without `-Prebuilt` from an **Administrator** PowerShell. It builds the exe with the C# compiler built into Windows.

```powershell
git clone https://github.com/breno-hof/GpuCapGuard.git
cd GpuCapGuard
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

The installer copies the exe to `C:\Program Files\GpuCapGuard` and registers a task that starts it with admin rights each time you log in. A **G** icon appears in the tray.

Releases are built by GitHub Actions from the tagged source, with SHA-256 checksums and a signed [build attestation](https://docs.github.com/actions/security-for-github-actions/using-artifact-attestations). The exe isn't Authenticode-signed, so Windows SmartScreen may warn about an unknown publisher. Building from source avoids that.

Upgrading from 1.x: the installer saves your old settings as `GpuCapGuard.ini.v1.bak`, and GpuCapGuard turns the NVIDIA Platform Controllers device back on. Dynamic Boost returns after the next reset or reboot.

## Usage

The tray icon shows the state: green is full power, red is capped and waiting for a game to close, yellow is fixing, and grey is on battery or paused. Hover over it for the power limit, power draw, temperature and caps fixed today. Right-click to:

- **Fix now** (or press **Ctrl+Alt+G** anywhere): reset immediately, even with a game open (it may crash)
- **Pause / Resume**
- **Open log** / **Open settings**
- **Check for updates:** it also checks once a day and shows a link when a newer release exists. Nothing is downloaded or installed automatically.
- **Exit**

Settings live in `C:\Program Files\GpuCapGuard\GpuCapGuard.ini`. Restart Windows after editing.

```ini
AcOnly=true            ; only act on AC power, leave battery limits alone
Notify=true            ; tray pop-ups
CapW=35                ; a limit at or below this (watts) counts as capped
IgnoreApps=            ; programs that may stay on the GPU during a reset, e.g. obs64,Discord
MaxResetsPerHour=4     ; protects against reset loops
FixHotkey=Ctrl+Alt+G   ; global hotkey for Fix now, empty = off
CheckUpdates=true      ; daily check of the latest GitHub release (sends no personal data)
PollSeconds=5
```

Everything is logged to `C:\ProgramData\GpuCapGuard\log.txt`.

## Examples

Checking the limit and which programs are on the GPU:

```powershell
nvidia-smi --query-gpu=enforced.power.limit,clocks_throttle_reasons.sw_power_cap --format=csv
nvidia-smi    # "Processes" lists what would block a reset
```

A cap landing mid-game, fixed when the game closes (illustrative log):

```text
21:14:05  Cap detected: limit 30 W, GPU 97%, 71 C - waiting, in use by: vodka
21:52:40  Cap detected: limit 30 W, GPU 0%, 55 C - nothing on the GPU, resetting driver
21:53:00  After reset: limit 140 W
```

Measured on a G15 5530 / RTX 4050: capped at 30 W and ~1,700 MHz before, 115–140 W and 2,550 MHz under load after.

## Best Practice

GpuCapGuard turns off a protection Dell built in. The GPU still throttles itself at ~87 °C, but Dell's limits for skin temperature and lap use no longer apply.

- Play on a hard, flat surface with the vents clear. Don't game with it on your lap.
- The CPU and GPU share one cooler. At full GPU power the CPU runs hotter, so cap your FPS in games.
- Check the battery first. If it's below ~60% health (`powercfg /batteryreport`) or the touchpad or bottom panel is bulging, replace it before using this.
- A game launcher left open (Steam, a game's own launcher) can sit on the GPU and block the fix. Close it, or use **Fix now**.
- A steady 140 W isn't possible. Laptop drivers reject `nvidia-smi -pl` ("not supported"), so 140 W only comes through Dynamic Boost.
- Use at your own risk. It may affect warranty support, and it comes with no warranty (see [LICENSE](LICENSE)).

## Uninstalling

```powershell
powershell -ExecutionPolicy Bypass -File .\uninstall.ps1
```

This removes the task and program. Restart Windows afterwards.

## Credits

- [Dell KB 000217923](https://www.dell.com/support/kbdoc/en-us/000217923/) and [KB 000215120](https://www.dell.com/support/kbdoc/en-us/000215120), for documenting the cap triggers.
- [NVML](https://developer.nvidia.com/management-library-nvml), NVIDIA's monitoring library, used to read the power limit and the programs on the GPU.

Not affiliated with Dell or NVIDIA. All trademarks belong to their owners.
