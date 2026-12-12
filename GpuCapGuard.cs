// GpuCapGuard - stops Dell's firmware GPU power cap (the ~30 W "laptop mode" limit)
// from throttling the NVIDIA GPU on Dell G-series laptops (tested: Dell G15 5530, RTX 4050).
//
// How: Dell's firmware sends the cap to the NVIDIA driver through the
// "NVIDIA Platform Controllers and Framework" (NVPCF) device. With NVPCF disabled
// and the driver restarted, the GPU runs at its own default power limit instead.
//
// Modes (GpuCapGuard.ini):
//   stable - NVPCF kept off: fixed default limit (e.g. 115 W), never capped, no flicker.
//   boost  - NVPCF on (Dynamic Boost, e.g. 140 W); falls back to stable the moment the cap appears.
//   boostretry - like boost, but after a fallback it periodically tries (only while the GPU is idle)
//                to switch Dynamic Boost back on; if the cap is still there it backs off (10 -> 20 -> 40 -> 60 min).
//
// Note: a fixed 140 W without NVPCF is not possible - laptop drivers refuse manual power limits
// ("Changing power management limit is not supported").
//
// Runs as SYSTEM from a scheduled task. License: MIT.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;

static class GpuCapGuard
{
    const string Version = "1.1.0";

    // ---------- NVML (NVIDIA Management Library, installed with the driver) ----------
    [StructLayout(LayoutKind.Sequential)] struct NvmlUtil { public uint gpu; public uint memory; }
    [DllImport("nvml.dll")] static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] static extern int nvmlShutdown();
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr dev);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr dev, out uint mw);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out NvmlUtil u);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint c);

    // ---------- AC / battery ----------
    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);
    static bool OnAC() { SYSTEM_POWER_STATUS s; return GetSystemPowerStatus(out s) && s.ACLineStatus == 1; }

    // ---------- settings (GpuCapGuard.ini next to the exe) ----------
    static string Mode = "stable";
    static bool AcOnly = true;           // only act on AC power; on battery let the firmware save power
    static bool OnlyWhenIdle = false;    // never restart the driver while the GPU is busy
    static double CapW = 35;             // limit at or below this = capped
    static double IdleUtil = 15;         // GPU % below this = idle
    static int PollSeconds = 5;
    static int StartupDelaySeconds = 30;
    static int RetryMinutes = 10;        // boostretry: first retry after a fallback
    static int RetryMaxMinutes = 60;     // boostretry: longest wait between retries
    static string NvpcfId = "";          // auto-detected if empty
    static string GpuId = "";            // auto-detected if empty

    // boostretry state
    static bool fallback;                // we turned NVPCF off because of a cap
    static int retryWait;                // current wait between retries (minutes)
    static DateTime nextRetry = DateTime.MaxValue;
    static DateTime lastRestore = DateTime.MinValue;

    static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"GpuCapGuard\log.txt");

    static void Main()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
        LoadIni();
        Log("GpuCapGuard " + Version + " started. Mode=" + Mode + " AcOnly=" + AcOnly + " OnlyWhenIdle=" + OnlyWhenIdle + " CapW=" + CapW);
        Thread.Sleep(StartupDelaySeconds * 1000);

        if (!NvmlAvailable()) { Log("NVML (nvml.dll) not available - is the NVIDIA driver installed? Exiting."); return; }
        if (GpuId == "") GpuId = FindDevice("PNPClass='Display' AND Name LIKE '%NVIDIA%'");
        if (NvpcfId == "") NvpcfId = FindDevice(@"DeviceID LIKE 'ACPI\\NVDA0820%'");
        if (GpuId == "") { Log("No NVIDIA display adapter found. Exiting."); return; }
        if (NvpcfId == "") { Log("NVIDIA Platform Controllers and Framework not found - nothing to do. Exiting."); return; }
        Log("GPU: " + GpuId);
        Log("NVPCF: " + NvpcfId);

        if (Mode == "stable")
        {
            if (NvpcfEnabled()) { SetNvpcf(false); RestartGpu("stable mode at startup"); }
        }
        else if (!NvpcfEnabled())
        {
            SetNvpcf(true);                       // last session ended in fallback: give Dynamic Boost back
            RestartGpu("boost mode at startup");
        }

        int cappedPolls = 0, idlePolls = 0;
        retryWait = RetryMinutes;
        DateTime lastRestart = DateTime.MinValue;
        var restarts = new Queue<DateTime>();

        while (true)
        {
            Thread.Sleep(PollSeconds * 1000);
            try
            {
                if (AcOnly && !OnAC()) { cappedPolls = 0; continue; }

                double limitW; uint util, temp;
                if (!ReadGpu(out limitW, out util, out temp)) continue;
                bool capped = limitW <= CapW;
                idlePolls = util < IdleUtil ? idlePolls + 1 : 0;

                // boostretry: after a fallback, try to get Dynamic Boost back once the GPU has been idle ~15 s.
                if (Mode == "boostretry" && fallback && !capped && DateTime.Now >= nextRetry && idlePolls >= 3)
                {
                    TryRestoreBoost();
                    lastRestart = DateTime.Now;
                    idlePolls = 0;
                    continue;
                }

                // Stable mode: a driver update can re-enable NVPCF. Turn it off again while the GPU is idle.
                bool reenabled = Mode == "stable" && !capped && util < IdleUtil && NvpcfEnabled();

                if (capped) { if (++cappedPolls < 2) continue; }   // ignore one-off blips
                else { cappedPolls = 0; if (!reenabled) continue; }

                // Safety: at most 3 driver restarts per hour, at least 60 s apart.
                while (restarts.Count > 0 && (DateTime.Now - restarts.Peek()).TotalMinutes > 60) restarts.Dequeue();
                if (restarts.Count >= 3 || (DateTime.Now - lastRestart).TotalSeconds < 60) continue;
                if (OnlyWhenIdle && util >= IdleUtil) continue;

                if (capped) Log(string.Format("Cap detected: limit {0} W, GPU {1}%, {2} C", limitW, util, temp));
                else Log("NVPCF was re-enabled (driver update?) - disabling again");

                if (NvpcfEnabled()) SetNvpcf(false);
                RestartGpu(capped ? "cap removal" : "keep stable");
                lastRestart = DateTime.Now; restarts.Enqueue(lastRestart);
                cappedPolls = 0;

                Thread.Sleep(10000);
                if (ReadGpu(out limitW, out util, out temp)) Log("After fix: limit " + limitW + " W");

                if (Mode == "boostretry" && capped)
                {
                    // Cap came back soon after a restore -> the trigger is still there: wait longer next time.
                    retryWait = (DateTime.Now - lastRestore).TotalMinutes < 5
                        ? Math.Min(retryWait * 2, RetryMaxMinutes) : RetryMinutes;
                    fallback = true;
                    nextRetry = DateTime.Now.AddMinutes(retryWait);
                    Log("Will try Dynamic Boost again in " + retryWait + " min (when the GPU is idle)");
                }
            }
            catch (Exception ex) { Log("Error: " + ex.Message); }
        }
    }

    static void TryRestoreBoost()
    {
        Log("Trying to restore Dynamic Boost");
        SetNvpcf(true);
        RestartGpu("boost retry");
        Thread.Sleep(20000);                     // give the firmware time to re-apply its cap

        double limitW; uint util, temp;
        if (ReadGpu(out limitW, out util, out temp) && limitW > CapW)
        {
            fallback = false;
            lastRestore = DateTime.Now;
            Log("Dynamic Boost restored (limit " + limitW + " W)");
            return;
        }

        Log("Firmware cap still active (" + limitW + " W) - back to stable");
        SetNvpcf(false);
        RestartGpu("boost retry failed");
        retryWait = Math.Min(retryWait * 2, RetryMaxMinutes);
        nextRetry = DateTime.Now.AddMinutes(retryWait);
        Log("Next try in " + retryWait + " min");
    }

    static bool NvmlAvailable()
    {
        try { if (nvmlInit_v2() != 0) return false; nvmlShutdown(); return true; }
        catch (DllNotFoundException) { return false; }
    }

    static bool ReadGpu(out double limitW, out uint util, out uint temp)
    {
        limitW = 0; util = 0; temp = 0;
        if (nvmlInit_v2() != 0) return false;   // re-init every poll: handles die when the driver restarts
        try
        {
            IntPtr dev; uint mw; NvmlUtil u;
            if (nvmlDeviceGetHandleByIndex_v2(0, out dev) != 0) return false;
            if (nvmlDeviceGetEnforcedPowerLimit(dev, out mw) != 0) return false;
            limitW = mw / 1000.0;
            if (nvmlDeviceGetUtilizationRates(dev, out u) == 0) util = u.gpu;
            nvmlDeviceGetTemperature(dev, 0, out temp);
            return true;
        }
        finally { nvmlShutdown(); }
    }

    static string FindDevice(string where)
    {
        using (var s = new ManagementObjectSearcher("SELECT DeviceID FROM Win32_PnPEntity WHERE " + where))
            foreach (ManagementObject o in s.Get()) return Convert.ToString(o["DeviceID"]);
        return "";
    }

    static bool NvpcfEnabled()
    {
        string wql = "SELECT ConfigManagerErrorCode FROM Win32_PnPEntity WHERE DeviceID='" + NvpcfId.Replace(@"\", @"\\") + "'";
        using (var s = new ManagementObjectSearcher(wql))
            foreach (ManagementObject o in s.Get())
                return Convert.ToUInt32(o["ConfigManagerErrorCode"]) != 22;   // 22 = disabled
        return false;
    }

    static void SetNvpcf(bool on) { Pnp((on ? "/enable-device " : "/disable-device ") + Q(NvpcfId)); Log("NVPCF " + (on ? "enabled" : "disabled")); Thread.Sleep(3000); }
    static void RestartGpu(string why) { Log("Restarting NVIDIA driver (" + why + ")"); Pnp("/restart-device " + Q(GpuId)); Thread.Sleep(8000); }
    static string Q(string s) { return "\"" + s + "\""; }

    static void Pnp(string args)
    {
        var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), args)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
        p.StandardOutput.ReadToEnd(); p.WaitForExit(30000);
    }

    static void LoadIni()
    {
        string ini = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "GpuCapGuard.ini");
        if (!File.Exists(ini)) return;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var raw in File.ReadAllLines(ini))
        {
            var line = raw.Trim();
            if (line == "" || line.StartsWith(";") || line.StartsWith("#") || !line.Contains("=")) continue;
            var k = line.Substring(0, line.IndexOf('=')).Trim().ToLowerInvariant();
            var v = line.Substring(line.IndexOf('=') + 1).Trim();
            try
            {
                switch (k)
                {
                    case "mode":
                        v = v.ToLowerInvariant();
                        Mode = (v == "boost" || v == "boostretry") ? v : "stable";
                        break;
                    case "retryminutes": RetryMinutes = Math.Max(1, int.Parse(v)); break;
                    case "retrymaxminutes": RetryMaxMinutes = Math.Max(1, int.Parse(v)); break;
                    case "aconly": AcOnly = bool.Parse(v); break;
                    case "onlywhenidle": OnlyWhenIdle = bool.Parse(v); break;
                    case "capw": CapW = double.Parse(v, inv); break;
                    case "idleutil": IdleUtil = double.Parse(v, inv); break;
                    case "pollseconds": PollSeconds = Math.Max(2, int.Parse(v)); break;
                    case "startupdelayseconds": StartupDelaySeconds = Math.Max(0, int.Parse(v)); break;
                    case "nvpcfid": NvpcfId = v; break;
                    case "gpuid": GpuId = v; break;
                }
            }
            catch { Log("Ignoring bad setting: " + line); }
        }
    }

    static void Log(string msg)
    {
        try
        {
            var fi = new FileInfo(LogPath);
            if (fi.Exists && fi.Length > 512 * 1024) File.Delete(LogPath);
            File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine);
        }
        catch { }
    }
}
