![made-with-csharp](https://img.shields.io/badge/Made%20with-C%23-brightgreen)
[![Platform: Windows](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D6?logo=windows&logoColor=white)](#requirements)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

<br />
<div align="center">
  <h1>GpuCapGuard</h1>
  <p>Tiny Windows watcher that keeps Dell's ~30 W firmware cap off your NVIDIA GPU.</p>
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

Dell G15 5530 and G16 7630 laptops cut GPU power to ~30 W when the firmware thinks the laptop is moving, tilted, on a soft surface or too warm ([Dell KB 000217923](https://www.dell.com/support/kbdoc/en-us/000217923/), [KB 000215120](https://www.dell.com/support/kbdoc/en-us/000215120)). The cap often won't release while plugged in, and Dell has no option to turn it off. GpuCapGuard disables the *NVIDIA Platform Controllers and Framework* device the cap travels through and restarts the NVIDIA driver, so the GPU runs at its own default limit (115 W on an RTX 4050) instead of 30 W. It lives in the tray, uses about 25 MB of RAM and checks every 5 seconds.

## Requirements

- Windows 10/11 x64 with .NET Framework 4.x (built in)
- An NVIDIA GPU with the driver installed and the *NVIDIA Platform Controllers and Framework* device
- Administrator rights to install (it starts at logon with admin rights, with no UAC prompt)
- Tested on a Dell G15 5530 with an RTX 4050

## Installing

Clone the repo and run the installer from an **Administrator** PowerShell:

```powershell
git clone https://github.com/breno-hof/GpuCapGuard.git
cd GpuCapGuard
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

It builds `GpuCapGuard.exe` with the C# compiler built into Windows, copies it to `C:\Program Files\GpuCapGuard` and registers a task that starts it with admin rights each time you log in. A **G** icon appears in the tray. If the mode needs a change, the screen flickers once while the driver restarts.

## Usage

The tray icon shows the state: green is full power, red is capped, yellow is fixing, and grey is on battery or paused. Hover over it for the power limit, power draw, temperature, mode and caps blocked today. Right-click to switch modes (applied immediately and saved), pause, open the log or settings, or exit. Double-click opens the log.

Other settings live in `C:\Program Files\GpuCapGuard\GpuCapGuard.ini`. Edit it via the tray's *Open settings*, then restart Windows.

```ini
Mode=stable            ; stable | boost | boostretry
AcOnly=true            ; only act on AC power, leave battery limits alone
OnlyWhenIdle=false     ; true = never restart the driver while the GPU is busy
Notify=true            ; tray pop-up when a cap is removed or the mode changes
CapW=35                ; a limit at or below this (watts) counts as capped
RetryMinutes=10        ; boostretry: first retry after a fallback
RetryMaxMinutes=60     ; boostretry: longest wait between retries
PollSeconds=5
```

- `stable` keeps the GPU at its default limit (115 W). It's never capped and never flickers. This is the default.
- `boost` keeps Dynamic Boost (140 W) until the cap appears, then switches to `stable` until the next restart.
- `boostretry` is like `boost`, but while the GPU is idle it retries Dynamic Boost after 10, then 20, 40 and at most 60 minutes.

Everything is logged to `C:\ProgramData\GpuCapGuard\log.txt`.

## Examples

Checking the limit (it should be the default, not 30 W):

```powershell
nvidia-smi --query-gpu=enforced.power.limit,clocks_throttle_reasons.sw_power_cap --format=csv
```

A cap being caught right after plugging in the charger:

```text
12:07:51  Cap detected: limit 30 W, GPU 0%, 57 C
12:07:51  NVPCF disabled
12:07:54  Restarting NVIDIA driver (cap removal)
12:08:14  After fix: limit 115 W
```

Measured on a G15 5530 / RTX 4050: capped at 30 W and ~1,700 MHz before, 115 W limit and 2,550 MHz under load after.

## Best Practice

GpuCapGuard turns off a protection Dell built in. The GPU still throttles itself at ~87 °C, but Dell's limits for skin temperature and lap use no longer apply.

- Play on a hard, flat surface with the vents clear. Don't game with it on your lap.
- Check the battery first. If it's below ~60% health (`powercfg /batteryreport`) or the touchpad or bottom panel is bulging, replace it before using this.
- Use `stable` or `OnlyWhenIdle=true` if a game crashes when the driver restarts. The screen goes black for about 1 second.
- A steady 140 W isn't possible. Laptop drivers reject `nvidia-smi -pl` ("not supported"), so 140 W only comes through Dynamic Boost (`boost` / `boostretry`).
- NVIDIA driver updates can switch NVPCF back on. GpuCapGuard notices and switches it off again once the GPU is idle.
- Use at your own risk. It may affect warranty support, and it comes with no warranty (see [LICENSE](LICENSE)).

## Uninstalling

```powershell
powershell -ExecutionPolicy Bypass -File .\uninstall.ps1
```

This removes the task and program and re-enables NVPCF. Restart Windows afterwards.

## Credits

- [Dell KB 000217923](https://www.dell.com/support/kbdoc/en-us/000217923/) and [KB 000215120](https://www.dell.com/support/kbdoc/en-us/000215120), for documenting the cap triggers.
- [NVML](https://developer.nvidia.com/management-library-nvml), NVIDIA's monitoring library, used to read the power limit.

Not affiliated with Dell or NVIDIA. All trademarks belong to their owners.
