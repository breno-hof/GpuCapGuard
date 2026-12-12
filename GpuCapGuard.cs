// GpuCapGuard - stops Dell's firmware GPU power cap (the ~30 W "laptop mode" limit)
// from throttling the NVIDIA GPU on Dell G-series laptops (tested: Dell G15 5530, RTX 4050).
//
// How: Dell's firmware sends the cap to the NVIDIA driver through the
// "NVIDIA Platform Controllers and Framework" (NVPCF) device. With NVPCF disabled
// and the driver restarted, the GPU runs at its own default power limit instead.
//
// Modes (GpuCapGuard.ini or the tray menu):
//   stable     - NVPCF kept off: fixed default limit (e.g. 115 W), never capped, no flicker.
//   boost      - NVPCF on (Dynamic Boost, e.g. 140 W); falls back to stable the moment the cap appears.
//   boostretry - like boost, but after a fallback it retries Dynamic Boost while the GPU is idle
//                (10 -> 20 -> 40 -> 60 min while the cap persists).
//
// A fixed 140 W without NVPCF is not possible: laptop drivers refuse manual power limits.
//
// Runs at logon with admin rights (scheduled task) and shows a tray icon. License: MIT.
// Written for the C# 5 compiler that ships with Windows (no C# 6+ syntax).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

static class GpuCapGuard
{
    const string Version = "1.2.0";

    // ---------- NVML (NVIDIA Management Library, installed with the driver) ----------
    [StructLayout(LayoutKind.Sequential)] struct NvmlUtil { public uint gpu; public uint memory; }
    [DllImport("nvml.dll")] static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] static extern int nvmlShutdown();
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr dev);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr dev, out uint mw);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerUsage(IntPtr dev, out uint mw);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out NvmlUtil u);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint c);

    // ---------- Windows ----------
    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);
    [DllImport("psapi.dll")] static extern bool EmptyWorkingSet(IntPtr process);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    static bool OnAC() { SYSTEM_POWER_STATUS s; return GetSystemPowerStatus(out s) && s.ACLineStatus == 1; }

    // ---------- settings (GpuCapGuard.ini next to the exe) ----------
    static volatile string Mode = "stable";
    static bool AcOnly = true;           // only act on AC power; on battery let the firmware save power
    static bool OnlyWhenIdle = false;    // never restart the driver while the GPU is busy
    static bool Notify = true;           // balloon notification when a cap is removed
    static double CapW = 35;             // limit at or below this = capped
    static double IdleUtil = 15;         // GPU % below this = idle
    static int PollSeconds = 5;
    static int StartupDelaySeconds = 10;
    static int RetryMinutes = 10;        // boostretry: first retry after a fallback
    static int RetryMaxMinutes = 60;     // boostretry: longest wait between retries
    static string NvpcfId = "";          // auto-detected if empty
    static string GpuId = "";            // auto-detected if empty

    // ---------- shared status (worker thread writes, tray reads) ----------
    static volatile string State = "starting";   // starting | ok | capped | working | battery | error
    static volatile string ErrorText = "";
    static double sLimit, sDraw;
    static uint sTemp;
    static int capsToday;
    static DateTime capsDay = DateTime.Today;
    static volatile bool paused;
    static readonly AutoResetEvent wake = new AutoResetEvent(false);
    static readonly Queue<string> commands = new Queue<string>();

    // boostretry state
    static bool fallback;
    static int retryWait;
    static DateTime nextRetry = DateTime.MaxValue;
    static DateTime lastRestore = DateTime.MinValue;

    // ---------- tray ----------
    static NotifyIcon tray;
    static Control ui;
    static Icon icoGreen, icoRed, icoYellow, icoGray;
    static ToolStripMenuItem statusItem, modeStable, modeBoost, modeRetry, pauseItem;

    static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"GpuCapGuard\log.txt");
    static string IniPath() { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "GpuCapGuard.ini"); }

    [STAThread]
    static void Main()
    {
        bool first;
        var mutex = new Mutex(true, @"Global\GpuCapGuard", out first);
        if (!first) return;                                  // already running

        Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
        LoadIni();
        Log("GpuCapGuard " + Version + " started. Mode=" + Mode + " AcOnly=" + AcOnly + " OnlyWhenIdle=" + OnlyWhenIdle + " CapW=" + CapW);

        Application.EnableVisualStyles();
        ui = new Control(); ui.CreateControl();             // lets the worker thread post to the UI thread
        icoGreen = MakeIcon(Color.FromArgb(39, 174, 96));
        icoRed = MakeIcon(Color.FromArgb(231, 76, 60));
        icoYellow = MakeIcon(Color.FromArgb(230, 160, 20));
        icoGray = MakeIcon(Color.FromArgb(127, 140, 141));

        tray = new NotifyIcon();
        tray.Icon = icoGray;
        tray.Text = "GpuCapGuard: starting";
        tray.ContextMenuStrip = BuildMenu();
        tray.DoubleClick += delegate { OpenInNotepad(LogPath); };
        tray.Visible = true;

        var worker = new Thread(Worker);
        worker.IsBackground = true;
        worker.Start();

        var timer = new System.Windows.Forms.Timer();
        timer.Interval = 2000;
        timer.Tick += delegate { RefreshTray(); };
        timer.Start();

        Application.Run();
        tray.Visible = false;
        Log("Exited from tray");
        GC.KeepAlive(mutex);
    }

    // ======================= tray UI =======================

    static ContextMenuStrip BuildMenu()
    {
        var m = new ContextMenuStrip();
        statusItem = new ToolStripMenuItem("Starting...");
        statusItem.Enabled = false;
        m.Items.Add(statusItem);
        m.Items.Add(new ToolStripSeparator());

        var mode = new ToolStripMenuItem("Mode");
        modeStable = new ToolStripMenuItem("stable - default limit, never capped", null, delegate { Enqueue("mode:stable"); });
        modeBoost = new ToolStripMenuItem("boost - Dynamic Boost until capped", null, delegate { Enqueue("mode:boost"); });
        modeRetry = new ToolStripMenuItem("boostretry - retry Dynamic Boost when idle", null, delegate { Enqueue("mode:boostretry"); });
        mode.DropDownItems.AddRange(new ToolStripItem[] { modeStable, modeBoost, modeRetry });
        m.Items.Add(mode);

        pauseItem = new ToolStripMenuItem("Pause", null, delegate
        {
            paused = !paused;
            Log(paused ? "Paused from tray" : "Resumed from tray");
            wake.Set();
            RefreshTray();
        });
        m.Items.Add(pauseItem);
        m.Items.Add("Open log", null, delegate { OpenInNotepad(LogPath); });
        m.Items.Add("Open settings", null, delegate { OpenInNotepad(IniPath()); });
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Exit", null, delegate { Application.Exit(); });
        m.Opening += delegate { RefreshTray(); };
        return m;
    }

    static void RefreshTray()
    {
        string st = paused ? "paused" : State;
        Icon ic = st == "ok" ? icoGreen : st == "capped" ? icoRed : st == "working" ? icoYellow : icoGray;
        if (tray.Icon != ic) tray.Icon = ic;

        string head =
            st == "ok" ? "Full power" :
            st == "capped" ? "CAPPED" :
            st == "working" ? "Fixing..." :
            st == "battery" ? "On battery (not acting)" :
            st == "paused" ? "Paused" :
            st == "error" ? "Error: " + ErrorText :
            "Starting";
        string data = sLimit > 0
            ? string.Format("Limit {0:0}W | {1:0}W | {2}C", sLimit, sDraw, sTemp)
            : "No GPU data yet";

        string tip = head + "\n" + data + "\n" + Mode + " | caps today " + capsToday;
        tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;   // Windows tooltip limit

        statusItem.Text = head + "  -  " + data + "  -  caps blocked today: " + capsToday;
        modeStable.Checked = Mode == "stable";
        modeBoost.Checked = Mode == "boost";
        modeRetry.Checked = Mode == "boostretry";
        pauseItem.Text = paused ? "Resume" : "Pause";
    }

    static Icon MakeIcon(Color c)
    {
        using (var bmp = new Bitmap(16, 16))
        {
            using (var g = Graphics.FromImage(bmp))
            using (var fill = new SolidBrush(c))
            using (var font = new Font("Segoe UI", 7.5f, FontStyle.Bold, GraphicsUnit.Point))
            using (var fmt = new StringFormat())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                g.FillEllipse(fill, 0, 0, 15, 15);
                fmt.Alignment = StringAlignment.Center;
                fmt.LineAlignment = StringAlignment.Center;
                g.DrawString("G", font, Brushes.White, new RectangleF(0, 0, 16, 16), fmt);
            }
            IntPtr h = bmp.GetHicon();
            Icon ic = (Icon)Icon.FromHandle(h).Clone();
            DestroyIcon(h);
            return ic;
        }
    }

    static void ShowNotice(string title, string text)
    {
        if (!Notify) return;
        try { ui.BeginInvoke((MethodInvoker)delegate { tray.ShowBalloonTip(4000, title, text, ToolTipIcon.Info); }); }
        catch { }
    }

    static void OpenInNotepad(string path)
    {
        try { Process.Start(Path.Combine(Environment.SystemDirectory, "notepad.exe"), "\"" + path + "\""); } catch { }
    }

    static void Enqueue(string cmd) { lock (commands) commands.Enqueue(cmd); wake.Set(); }

    // ======================= watcher (background thread) =======================

    static void Worker()
    {
        try { WorkerLoop(); }
        catch (Exception ex) { Log("Fatal: " + ex); ErrorText = "see log"; State = "error"; }
    }

    static void Fail(string msg) { Log(msg); ErrorText = msg; State = "error"; }

    static void WorkerLoop()
    {
        Thread.Sleep(StartupDelaySeconds * 1000);

        if (!NvmlAvailable()) { Fail("NVIDIA driver (nvml.dll) not found"); return; }
        if (GpuId == "") GpuId = FindDevice("PNPClass='Display' AND Name LIKE '%NVIDIA%'");
        if (NvpcfId == "") NvpcfId = FindDevice(@"DeviceID LIKE 'ACPI\\NVDA0820%'");
        if (GpuId == "") { Fail("No NVIDIA display adapter"); return; }
        if (NvpcfId == "") { Fail("No NVIDIA Platform Controllers device"); return; }
        Log("GPU: " + GpuId);
        Log("NVPCF: " + NvpcfId);

        ApplyMode("startup");

        int cappedPolls = 0, idlePolls = 0, polls = 0;
        retryWait = RetryMinutes;
        DateTime lastRestart = DateTime.MinValue;
        var restarts = new Queue<DateTime>();

        while (true)
        {
            wake.WaitOne(PollSeconds * 1000);
            try
            {
                ProcessCommands();
                if (DateTime.Today != capsDay) { capsDay = DateTime.Today; capsToday = 0; }
                if (++polls % 6 == 0) EmptyWorkingSet(new IntPtr(-1));   // hand idle memory back to Windows

                double limitW, drawW; uint util, temp;
                if (!ReadGpu(out limitW, out drawW, out util, out temp)) continue;
                sLimit = limitW; sDraw = drawW; sTemp = temp;
                bool capped = limitW <= CapW;

                if (AcOnly && !OnAC()) { State = "battery"; cappedPolls = 0; continue; }
                State = capped ? "capped" : "ok";
                if (paused) { cappedPolls = 0; continue; }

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

                // Safety: at most 3 automatic driver restarts per hour, at least 60 s apart.
                while (restarts.Count > 0 && (DateTime.Now - restarts.Peek()).TotalMinutes > 60) restarts.Dequeue();
                if (restarts.Count >= 3 || (DateTime.Now - lastRestart).TotalSeconds < 60) continue;
                if (OnlyWhenIdle && util >= IdleUtil) continue;

                State = "working";
                double capLimitW = limitW;
                if (capped) Log(string.Format("Cap detected: limit {0} W, GPU {1}%, {2} C", limitW, util, temp));
                else Log("NVPCF was re-enabled (driver update?) - disabling again");

                if (NvpcfEnabled()) SetNvpcf(false);
                RestartGpu(capped ? "cap removal" : "keep stable");
                lastRestart = DateTime.Now; restarts.Enqueue(lastRestart);
                cappedPolls = 0;

                Thread.Sleep(10000);
                if (ReadGpu(out limitW, out drawW, out util, out temp))
                {
                    sLimit = limitW; sDraw = drawW; sTemp = temp;
                    Log("After fix: limit " + limitW + " W");
                    if (capped && limitW > CapW)
                    {
                        capsToday++;
                        ShowNotice("GPU cap removed", string.Format("Firmware cap blocked: {0:0} W -> {1:0} W", capLimitW, limitW));
                    }
                }
                State = limitW > CapW ? "ok" : "capped";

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

    static void ProcessCommands()
    {
        while (true)
        {
            string cmd;
            lock (commands) { if (commands.Count == 0) return; cmd = commands.Dequeue(); }
            if (cmd.StartsWith("mode:"))
            {
                string m = cmd.Substring(5);
                if (m == Mode) continue;
                Mode = m;
                SaveSetting("Mode", m);
                Log("Mode switched to " + m + " from tray");
                ApplyMode("mode switch");
                ShowNotice("GpuCapGuard", "Mode: " + m);
            }
        }
    }

    // Bring NVPCF into the state the current mode wants (restarts the driver only if something changes).
    static void ApplyMode(string why)
    {
        fallback = false;
        retryWait = RetryMinutes;
        nextRetry = DateTime.MaxValue;
        bool on = NvpcfEnabled();
        if (Mode == "stable" && on) { State = "working"; SetNvpcf(false); RestartGpu("stable (" + why + ")"); }
        else if (Mode != "stable" && !on) { State = "working"; SetNvpcf(true); RestartGpu(Mode + " (" + why + ")"); }
    }

    static void TryRestoreBoost()
    {
        State = "working";
        Log("Trying to restore Dynamic Boost");
        SetNvpcf(true);
        RestartGpu("boost retry");
        Thread.Sleep(20000);                     // give the firmware time to re-apply its cap

        double limitW, drawW; uint util, temp;
        if (ReadGpu(out limitW, out drawW, out util, out temp) && limitW > CapW)
        {
            fallback = false;
            lastRestore = DateTime.Now;
            Log("Dynamic Boost restored (limit " + limitW + " W)");
            ShowNotice("Dynamic Boost restored", "No firmware cap - full boost again.");
            return;
        }

        Log("Firmware cap still active (" + limitW + " W) - back to stable");
        SetNvpcf(false);
        RestartGpu("boost retry failed");
        retryWait = Math.Min(retryWait * 2, RetryMaxMinutes);
        nextRetry = DateTime.Now.AddMinutes(retryWait);
        Log("Next try in " + retryWait + " min");
    }

    // ======================= helpers =======================

    static bool NvmlAvailable()
    {
        try { if (nvmlInit_v2() != 0) return false; nvmlShutdown(); return true; }
        catch (DllNotFoundException) { return false; }
    }

    static bool ReadGpu(out double limitW, out double drawW, out uint util, out uint temp)
    {
        limitW = 0; drawW = 0; util = 0; temp = 0;
        if (nvmlInit_v2() != 0) return false;   // re-init every poll: handles die when the driver restarts
        try
        {
            IntPtr dev; uint mw; NvmlUtil u;
            if (nvmlDeviceGetHandleByIndex_v2(0, out dev) != 0) return false;
            if (nvmlDeviceGetEnforcedPowerLimit(dev, out mw) != 0) return false;
            limitW = mw / 1000.0;
            if (nvmlDeviceGetPowerUsage(dev, out mw) == 0) drawW = mw / 1000.0;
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

    // Lightweight device check via the Configuration Manager API (no WMI on every poll).
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint devInst, string id, uint flags);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);
    const uint CM_PROB_DISABLED = 22;

    static bool NvpcfEnabled()
    {
        uint dev, status, problem;
        if (CM_Locate_DevNodeW(out dev, NvpcfId, 0) != 0) return false;
        if (CM_Get_DevNode_Status(out status, out problem, dev, 0) != 0) return false;
        return problem != CM_PROB_DISABLED;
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
        string ini = IniPath();
        if (!File.Exists(ini)) return;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var raw in File.ReadAllLines(ini))
        {
            var line = raw.Trim();
            if (line == "" || line.StartsWith(";") || line.StartsWith("#") || !line.Contains("=")) continue;
            var k = line.Substring(0, line.IndexOf('=')).Trim().ToLowerInvariant();
            var v = line.Substring(line.IndexOf('=') + 1).Trim();
            int sc = v.IndexOf(';'); if (sc >= 0) v = v.Substring(0, sc).Trim();   // allow trailing comments
            try
            {
                switch (k)
                {
                    case "mode":
                        v = v.ToLowerInvariant();
                        Mode = (v == "boost" || v == "boostretry") ? v : "stable";
                        break;
                    case "aconly": AcOnly = bool.Parse(v); break;
                    case "onlywhenidle": OnlyWhenIdle = bool.Parse(v); break;
                    case "notify": Notify = bool.Parse(v); break;
                    case "capw": CapW = double.Parse(v, inv); break;
                    case "idleutil": IdleUtil = double.Parse(v, inv); break;
                    case "pollseconds": PollSeconds = Math.Max(2, int.Parse(v)); break;
                    case "startupdelayseconds": StartupDelaySeconds = Math.Max(0, int.Parse(v)); break;
                    case "retryminutes": RetryMinutes = Math.Max(1, int.Parse(v)); break;
                    case "retrymaxminutes": RetryMaxMinutes = Math.Max(1, int.Parse(v)); break;
                    case "nvpcfid": NvpcfId = v; break;
                    case "gpuid": GpuId = v; break;
                }
            }
            catch { Log("Ignoring bad setting: " + line); }
        }
    }

    // Rewrites one "Key=value" line in the .ini (or appends it), keeping comments.
    static void SaveSetting(string key, string value)
    {
        try
        {
            string ini = IniPath();
            var lines = File.Exists(ini) ? new List<string>(File.ReadAllLines(ini)) : new List<string>();
            bool done = false;
            for (int i = 0; i < lines.Count; i++)
            {
                string t = lines[i].TrimStart();
                if (t.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)) { lines[i] = key + "=" + value; done = true; break; }
            }
            if (!done) lines.Add(key + "=" + value);
            File.WriteAllLines(ini, lines.ToArray());
        }
        catch (Exception ex) { Log("Could not save setting: " + ex.Message); }
    }

    static readonly object logLock = new object();
    static void Log(string msg)
    {
        lock (logLock)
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
}
