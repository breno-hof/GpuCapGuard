# GpuCapGuard

Keeps the NVIDIA GPU on Dell G-series laptops from getting stuck at **~30 W** by Dell's firmware power cap.

Dell G15 5530 and G16 7630 laptops cut GPU power to about 30 W when the firmware decides the laptop is moving, tilted, on a soft surface, too hot or running benchmark tools ([Dell KB 000217923](https://www.dell.com/support/kbdoc/en-us/000217923/), [Dell KB 000215120](https://www.dell.com/support/kbdoc/en-us/000215120)). The cap often won't release while the laptop is plugged in, even on a desk, and in games it can cut FPS by 30–50%. Dell offers no way to turn it off.

GpuCapGuard is a tiny background program (~11 KB, ~15 MB RAM) that blocks the cap.

## How it works

Dell's firmware sends the cap to the NVIDIA driver through the **NVIDIA Platform Controllers and Framework** (NVPCF) device. GpuCapGuard disables that device and restarts the NVIDIA driver. The GPU then runs at its own default power limit (115 W on an RTX 4050) instead of the firmware's 30 W.

It checks the GPU's power limit every 5 seconds through NVIDIA's own library (NVML) and runs hidden as a startup task.

| Mode | What you get |
|---|---|
| `stable` (default) | NVPCF stays off. The GPU stays at its default limit (e.g. 115 W), is never capped, and the screen never flickers. |
| `boost` | NVPCF stays on, so Dynamic Boost works (e.g. 140 W). When the cap appears, it switches to `stable` (the screen flickers for ~1 s). Dynamic Boost comes back after the next restart. |
| `boostretry` | Like `boost`, but after falling back it retries Dynamic Boost while the GPU is idle (first after 10 min). If the cap is still there, it goes back to 115 W and waits longer before trying again (20, 40, then at most 60 min), so you get 140 W as often as possible with little flicker. |

On the tested laptop, the cap often came back within seconds of plugging in the charger, probably because plugging in moves the laptop slightly. So `boost` usually ends up at 115 W on AC, which is why `stable` is the default.

A steady 140 W without NVPCF isn't possible: laptop drivers refuse manual limits (`nvidia-smi -pl` says *"Changing power management limit is not supported"*). 140 W is only available through Dynamic Boost, which needs NVPCF.

## Requirements

- Windows 10/11, 64-bit
- A laptop with an NVIDIA GPU and the *NVIDIA Platform Controllers and Framework* device. Tested on a **Dell G15 5530 (RTX 4050)**.
- NVIDIA driver installed (provides `nvml.dll`)
- **Administrator rights** to install. It runs as SYSTEM, because disabling a device needs admin.

## Install

1. Download or clone this repository.
2. Open **PowerShell as Administrator** in the folder and run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install.ps1
   ```

   This builds `GpuCapGuard.exe` with the C# compiler built into Windows (no SDK needed), copies it to `C:\Program Files\GpuCapGuard` and registers a startup task.
3. About 30 seconds later the screen flickers once while the NVIDIA driver restarts. That's normal.

**Check it's working:** run `nvidia-smi -q -d POWER` and look for *Current Power Limit* at the default value (e.g. 115 W), not 30 W. To see what it did, read `C:\ProgramData\GpuCapGuard\log.txt`.

## Settings

Edit `C:\Program Files\GpuCapGuard\GpuCapGuard.ini` (as admin), then restart Windows.

| Setting | Default | Meaning |
|---|---|---|
| `Mode` | `stable` | `stable`, `boost` or `boostretry` (see above) |
| `RetryMinutes` / `RetryMaxMinutes` | `10` / `60` | `boostretry` only: first retry delay and the longest wait between retries |
| `AcOnly` | `true` | Only act on AC power. On battery, the firmware's lower limits save battery. |
| `OnlyWhenIdle` | `false` | `true` = never restart the driver while the GPU is busy (some games crash when the driver restarts) |
| `CapW` | `35` | A limit at or below this many watts counts as capped |
| `PollSeconds` | `5` | How often it checks |

## Uninstall

```powershell
powershell -ExecutionPolicy Bypass -File .\uninstall.ps1
```

This removes the task and program and re-enables NVPCF. Restart Windows afterwards.

## ⚠️ Read before using

- **This turns off a protection Dell built in.** The GPU's own thermal protection (it throttles at ~87 °C) still works, but Dell's limits for **skin temperature, lap use and battery stress** won't.
  - Use the laptop on a hard, flat surface with the vents clear. **Don't game with it on your lap.**
- **Worn or swollen batteries:** if your battery is badly worn, or the touchpad or bottom panel is bulging, fix the battery first.
- **Driver restarts:** when the driver restarts, the screen goes black for about a second. A game that's running at that moment can crash. Use `stable` mode or `OnlyWhenIdle=true` to avoid restarts during play.
- **You lose Dynamic Boost** (the extra 25 W, e.g. 140 W instead of 115 W) in `stable` mode.
- NVIDIA driver updates can re-enable NVPCF. GpuCapGuard notices and disables it again the next time the GPU is idle.
- Changing system power behaviour may affect warranty support. **Use at your own risk.** The software comes with no warranty (see [LICENSE](LICENSE)).

Not affiliated with Dell or NVIDIA. Dell, Alienware and NVIDIA are trademarks of their respective owners.
