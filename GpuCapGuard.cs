// GpuCapGuard - removes Dell's firmware GPU power cap (the ~30 W "laptop mode" limit)
// on Dell G-series laptops (tested: Dell G15 5530, RTX 4050) without crashing your games.
//
// How: once the firmware caps the GPU, the limit lives inside the NVIDIA driver until the
// driver is reset. Tests showed nothing else clears it (not the motion sensor, not the Intel
// DTT/IPF services, not disabling the NVIDIA Platform Controllers device). A driver reset
// crashes any game using the GPU, so GpuCapGuard 2 only resets when NO program is running
// on the NVIDIA GPU. While a game runs it just tells you, and fixes it the moment you close it.
//
// NVIDIA features are left alone: the NVIDIA Platform Controllers and Framework (NVPCF)
// device stays on, so Dynamic Boost (e.g. 140 W) and CPU/GPU power sharing keep working.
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
    const string Version = "2.1.0";
    const string Repo = "breno-hof/GpuCapGuard";

    // ---------- NVML (NVIDIA Management Library, installed with the driver) ----------
    [StructLayout(LayoutKind.Sequential)] struct NvmlUtil { public uint gpu; public uint memory; }
    [StructLayout(LayoutKind.Sequential)] struct NvmlProc { public uint pid; public ulong usedMemory; public uint gpuInstanceId; public uint computeInstanceId; }
    [DllImport("nvml.dll")] static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] static extern int nvmlShutdown();
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr dev);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr dev, out uint mw);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerUsage(IntPtr dev, out uint mw);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out NvmlUtil u);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint c);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetGraphicsRunningProcesses_v3(IntPtr dev, ref uint count, [Out] NvmlProc[] infos);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetComputeRunningProcesses_v3(IntPtr dev, ref uint count, [Out] NvmlProc[] infos);

    // ---------- Windows ----------
    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);
    [DllImport("psapi.dll")] static extern bool EmptyWorkingSet(IntPtr process);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    static bool OnAC() { SYSTEM_POWER_STATUS s; return GetSystemPowerStatus(out s) && s.ACLineStatus == 1; }

    // ---------- settings (GpuCapGuard.ini next to the exe) ----------
    static bool AcOnly = true;           // only act on AC power; on battery let the firmware save power
    static bool Notify = true;           // tray notifications
    static double CapW = 35;             // limit at or below this = capped
    static double BusyUtil = 15;         // fallback only: GPU % that counts as busy if the app list can't be read
    static int PollSeconds = 5;
    static int StartupDelaySeconds = 10;
    static int MaxResetsPerHour = 4;
    static string[] IgnoreApps = new string[0];   // programs that may be on the GPU and survive a reset
    static string GpuId = "";            // auto-detected if empty
    static string FixHotkey = "Ctrl+Alt+G";   // global hotkey for Fix now; empty = off
    static bool CheckUpdates = true;     // once a day, ask GitHub for the latest release (nothing is downloaded)

    // ---------- shared status (worker thread writes, tray reads) ----------
    static volatile string State = "starting";   // starting | ok | waiting | working | battery | error
    static volatile string ErrorText = "";
    static volatile string WaitingFor = "";
    static double sLimit, sDraw;
    static uint sTemp;
    static int capsToday;
    static DateTime capsDay = DateTime.Today;
    static volatile bool paused;
    static volatile bool fixNow;
    static readonly AutoResetEvent wake = new AutoResetEvent(false);

    // ---------- tray ----------
    static NotifyIcon tray;
    static Control ui;
    static Icon icoGreen, icoRed, icoYellow, icoGray;
    static ToolStripMenuItem statusItem, pauseItem, updateItem;
    static volatile string updateUrl = "";
    static volatile string updateVersion = "";

    // ---------- global hotkey ----------
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    const int WM_HOTKEY = 0x0312;
    class HotkeyWindow : NativeWindow
    {
        public HotkeyWindow() { CreateHandle(new CreateParams()); }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY) RequestFix("hotkey");
            base.WndProc(ref m);
        }
    }
    static HotkeyWindow hotkeyWnd;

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
        Log("GpuCapGuard " + Version + " started. AcOnly=" + AcOnly + " CapW=" + CapW +
            " IgnoreApps=" + string.Join(",", IgnoreApps));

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

        RegisterFixHotkey();

        if (CheckUpdates)
        {
            var upd = new Thread(UpdateLoop);
            upd.IsBackground = true;
            upd.Start();
        }

        var timer = new System.Windows.Forms.Timer();
        timer.Interval = 2000;
        timer.Tick += delegate { RefreshTray(); };
        timer.Start();

        Application.Run();
        if (hotkeyWnd != null) { UnregisterHotKey(hotkeyWnd.Handle, 1); hotkeyWnd.DestroyHandle(); }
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

        string fixText = "Fix now - a running game may crash";
        if (FixHotkey != "") fixText += "  (" + FixHotkey + ")";
        m.Items.Add(fixText, null, delegate { RequestFix("tray"); });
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
        updateItem = new ToolStripMenuItem("", null, delegate { OpenUrl(updateUrl); });
        updateItem.Visible = false;
        m.Items.Add(updateItem);
        m.Items.Add("Check for updates", null, delegate
        {
            var t = new Thread(delegate () { CheckForUpdate(true); });
            t.IsBackground = true;
            t.Start();
        });
        m.Items.Add("About GpuCapGuard " + Version, null, delegate { OpenUrl("https://github.com/" + Repo); });
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Exit", null, delegate { Application.Exit(); });
        m.Opening += delegate { RefreshTray(); };
        return m;
    }

    static void RefreshTray()
    {
        string st = paused ? "paused" : State;
        Icon ic = st == "ok" ? icoGreen : st == "waiting" ? icoRed : st == "working" ? icoYellow : icoGray;
        if (tray.Icon != ic) tray.Icon = ic;

        string head =
            st == "ok" ? "Full power" :
            st == "waiting" ? "CAPPED - fix after " + WaitingFor + " closes" :
            st == "working" ? "Fixing..." :
            st == "battery" ? "On battery (not acting)" :
            st == "paused" ? "Paused" :
            st == "error" ? "Error: " + ErrorText :
            "Starting";
        string data = sLimit > 0
            ? string.Format("Limit {0:0}W | {1:0}W | {2}C", sLimit, sDraw, sTemp)
            : "No GPU data yet";

        string tip = data + " | fixed " + capsToday + "\n" + head;
        tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;   // Windows tooltip limit

        statusItem.Text = head + "  -  " + data + "  -  caps fixed today: " + capsToday;
        pauseItem.Text = paused ? "Resume" : "Pause";
        updateItem.Visible = updateUrl != "";
        if (updateUrl != "") updateItem.Text = "Update available: " + updateVersion + " (open download page)";
    }

    static void RequestFix(string from)
    {
        fixNow = true;
        Log("Fix now requested (" + from + ")");
        ShowNotice("GpuCapGuard", "Fixing now: the NVIDIA driver resets for ~1 s.");
        wake.Set();
    }

    // "Ctrl+Alt+G" -> RegisterHotKey. Runs on the UI thread.
    static void RegisterFixHotkey()
    {
        if (FixHotkey == "") return;
        uint mods = 0x4000;   // MOD_NOREPEAT
        Keys key = Keys.None;
        foreach (string raw in FixHotkey.Split('+'))
        {
            string p = raw.Trim().ToLowerInvariant();
            if (p == "ctrl" || p == "control") mods |= 2;
            else if (p == "alt") mods |= 1;
            else if (p == "shift") mods |= 4;
            else if (p == "win") mods |= 8;
            else
            {
                try { key = (Keys)Enum.Parse(typeof(Keys), raw.Trim(), true); }
                catch { Log("Bad FixHotkey: " + FixHotkey); return; }
            }
        }
        if (key == Keys.None || (mods & 0xF) == 0) { Log("FixHotkey needs a modifier and a key: " + FixHotkey); return; }
        hotkeyWnd = new HotkeyWindow();
        if (!RegisterHotKey(hotkeyWnd.Handle, 1, mods, (uint)key))
            Log("Hotkey " + FixHotkey + " is taken by another program - pick another in the settings");
        else
            Log("Hotkey " + FixHotkey + " = Fix now");
    }

    static void OpenUrl(string url)
    {
        if (url == "" || !url.StartsWith("https://github.com/")) return;   // only ever open GitHub pages
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    // ======================= update check (only reads the latest release tag) =======================

    static void UpdateLoop()
    {
        Thread.Sleep(TimeSpan.FromMinutes(2));
        while (true)
        {
            CheckForUpdate(false);
            Thread.Sleep(TimeSpan.FromHours(24));
        }
    }

    static void CheckForUpdate(bool manual)
    {
        try
        {
            System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
            var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(
                "https://api.github.com/repos/" + Repo + "/releases/latest");
            req.UserAgent = "GpuCapGuard/" + Version;   // GitHub requires a User-Agent; nothing else is sent
            req.Accept = "application/vnd.github+json";
            req.Timeout = 15000;
            string json;
            using (var resp = req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream()))
                json = sr.ReadToEnd();

            var tag = System.Text.RegularExpressions.Regex.Match(json, "\"tag_name\"\\s*:\\s*\"v?([0-9]+(\\.[0-9]+){1,3})\"");
            var url = System.Text.RegularExpressions.Regex.Match(json, "\"html_url\"\\s*:\\s*\"(https://github\\.com/[^\"]+/releases/tag/[^\"]+)\"");
            if (!tag.Success) { if (manual) ShowNotice("GpuCapGuard", "Could not read the latest release."); return; }

            if (new Version(tag.Groups[1].Value) > new Version(Version))
            {
                bool isNew = updateVersion != tag.Groups[1].Value;
                updateVersion = tag.Groups[1].Value;
                updateUrl = url.Success ? url.Groups[1].Value : "https://github.com/" + Repo + "/releases/latest";
                if (isNew || manual)
                {
                    Log("Update available: " + updateVersion);
                    ShowNotice("GpuCapGuard " + updateVersion + " is available", "Right-click the tray icon to open the download page.");
                }
            }
            else if (manual) ShowNotice("GpuCapGuard", "You have the latest version (" + Version + ").");
        }
        catch (Exception ex)
        {
            var we = ex as System.Net.WebException;
            var hr = we != null ? we.Response as System.Net.HttpWebResponse : null;
            if (hr != null && hr.StatusCode == System.Net.HttpStatusCode.NotFound)
            { if (manual) ShowNotice("GpuCapGuard", "No releases published yet."); return; }
            if (manual) ShowNotice("GpuCapGuard", "Update check failed: " + ex.Message);
        }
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
        if (GpuId == "") { Fail("No NVIDIA display adapter"); return; }
        Log("GPU: " + GpuId);
        if (!IsAdmin()) Log("WARNING: not running as admin - caps are detected but can't be fixed. Install with install.ps1.");
        RestoreNvpcf();

        int cappedPolls = 0, polls = 0;
        bool told = false;                       // already notified about the current cap
        DateTime lastReset = DateTime.MinValue;
        var resets = new Queue<DateTime>();

        while (true)
        {
            wake.WaitOne(PollSeconds * 1000);
            try
            {
                if (DateTime.Today != capsDay) { capsDay = DateTime.Today; capsToday = 0; }
                if (++polls % 6 == 0) EmptyWorkingSet(new IntPtr(-1));   // hand idle memory back to Windows

                double limitW, drawW; uint util, temp;
                if (!ReadGpu(out limitW, out drawW, out util, out temp)) continue;
                sLimit = limitW; sDraw = drawW; sTemp = temp;
                bool capped = limitW <= CapW;
                bool manual = fixNow; fixNow = false;

                if (!manual && AcOnly && !OnAC()) { State = "battery"; cappedPolls = 0; told = false; continue; }
                if (!capped && !manual) { State = "ok"; cappedPolls = 0; told = false; continue; }
                if (!manual && (paused || ++cappedPolls < 2)) continue;   // ignore one-off blips

                // Never reset the driver under a running game: wait until nothing uses the GPU.
                List<string> apps = GpuApps(util);
                if (apps.Count > 0 && !manual)
                {
                    WaitingFor = apps[0] + (apps.Count > 1 ? " +" + (apps.Count - 1) : "");
                    if (State != "waiting")
                        Log(string.Format("Cap detected: limit {0} W, GPU {1}%, {2} C - waiting, in use by: {3}",
                            limitW, util, temp, string.Join(", ", apps)));
                    State = "waiting";
                    if (!told)
                    {
                        told = true;
                        ShowNotice("GPU capped at " + limitW.ToString("0") + " W",
                            "Will fix it when " + WaitingFor + " closes (no game crash). Or use 'Fix now' in the tray.");
                    }
                    continue;
                }

                // Safety: limited automatic resets per hour, at least 60 s apart.
                while (resets.Count > 0 && (DateTime.Now - resets.Peek()).TotalMinutes > 60) resets.Dequeue();
                if (!manual && (resets.Count >= MaxResetsPerHour || (DateTime.Now - lastReset).TotalSeconds < 60))
                {
                    if (State != "waiting") Log("Cap detected but reset limit reached (" + MaxResetsPerHour + "/hour) - waiting");
                    WaitingFor = "the hourly reset limit"; State = "waiting";
                    continue;
                }

                State = "working";
                double capLimitW = limitW;
                Log(string.Format("{0}: limit {1} W, GPU {2}%, {3} C - resetting driver{4}",
                    manual ? "Fix now" : "Cap detected", limitW, util, temp,
                    apps.Count > 0 ? " (forced, still in use by: " + string.Join(", ", apps) + ")" : " (nothing on the GPU)"));
                if (!IsAdmin() || !ResetGpu())   // pnputil exits 0 even without admin, so check first
                {
                    lastReset = DateTime.Now;   // keep the 60 s spacing, don't retry every poll
                    Fail(IsAdmin() ? "Driver reset failed (see log)" : "Can't reset: not running as admin (reinstall with install.ps1)");
                    continue;
                }
                lastReset = DateTime.Now; resets.Enqueue(lastReset);
                cappedPolls = 0; told = false;

                Thread.Sleep(10000);
                if (ReadGpu(out limitW, out drawW, out util, out temp))
                {
                    sLimit = limitW; sDraw = drawW; sTemp = temp;
                    Log("After reset: limit " + limitW + " W");
                    if (limitW > CapW && capLimitW <= CapW)
                    {
                        capsToday++;
                        ShowNotice("GPU cap removed", string.Format("{0:0} W -> {1:0} W", capLimitW, limitW));
                    }
                }
                State = limitW > CapW ? "ok" : "waiting";
                if (limitW <= CapW) WaitingFor = "the next try";
            }
            catch (Exception ex) { Log("Error: " + ex.Message); }
        }
    }

    // GpuCapGuard 1.x disabled NVPCF. Turn it back on so Dynamic Boost and NVIDIA features return
    // (takes effect at the next driver reset or reboot).
    static void RestoreNvpcf()
    {
        string id = FindDevice(@"DeviceID LIKE 'ACPI\\NVDA0820%'");
        if (id == "" || !DeviceDisabled(id)) return;
        Pnp("/enable-device " + Q(id));
        Log("Re-enabled NVPCF (left disabled by GpuCapGuard 1.x): Dynamic Boost returns after the next reset/reboot");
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
        if (nvmlInit_v2() != 0) return false;   // re-init every poll: handles die when the driver resets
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

    // Names of programs running on the NVIDIA GPU (games, 3D apps, CUDA), minus IgnoreApps.
    // If the driver can't list them, a busy GPU (>= BusyUtil %) counts as "in use".
    static List<string> GpuApps(uint util)
    {
        var names = new List<string>();
        bool listed = false;
        if (nvmlInit_v2() == 0)
        {
            try
            {
                IntPtr dev;
                if (nvmlDeviceGetHandleByIndex_v2(0, out dev) == 0)
                {
                    var pids = new HashSet<uint>();
                    listed = AddPids(dev, true, pids) & AddPids(dev, false, pids);
                    foreach (uint pid in pids)
                    {
                        string n;
                        try { n = Process.GetProcessById((int)pid).ProcessName; } catch { continue; }   // already gone
                        bool ignored = false;
                        foreach (string ig in IgnoreApps)
                            if (string.Equals(ig, n, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(ig, n + ".exe", StringComparison.OrdinalIgnoreCase)) ignored = true;
                        if (!ignored && !names.Contains(n)) names.Add(n);
                    }
                }
            }
            catch (EntryPointNotFoundException) { listed = false; }   // very old driver
            finally { nvmlShutdown(); }
        }
        if (!listed && util >= BusyUtil) names.Add("a program (GPU " + util + "% busy)");
        return names;
    }

    static bool AddPids(IntPtr dev, bool graphics, HashSet<uint> pids)
    {
        var buf = new NvmlProc[64];
        uint count = (uint)buf.Length;
        int r = graphics ? nvmlDeviceGetGraphicsRunningProcesses_v3(dev, ref count, buf)
                         : nvmlDeviceGetComputeRunningProcesses_v3(dev, ref count, buf);
        if (r != 0) return false;
        for (int i = 0; i < count && i < buf.Length; i++) pids.Add(buf[i].pid);
        return true;
    }

    static string FindDevice(string where)
    {
        using (var s = new ManagementObjectSearcher("SELECT DeviceID FROM Win32_PnPEntity WHERE " + where))
            foreach (ManagementObject o in s.Get()) return Convert.ToString(o["DeviceID"]);
        return "";
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint devInst, string id, uint flags);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);
    const uint CM_PROB_DISABLED = 22;

    static bool DeviceDisabled(string id)
    {
        uint dev, status, problem;
        if (CM_Locate_DevNodeW(out dev, id, 0) != 0) return false;
        if (CM_Get_DevNode_Status(out status, out problem, dev, 0) != 0) return false;
        return problem == CM_PROB_DISABLED;
    }

    static bool IsAdmin()
    {
        using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
            return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    static bool ResetGpu()
    {
        int code = Pnp("/restart-device " + Q(GpuId));
        if (code != 0 && code != 3010) { Log("pnputil /restart-device failed, exit code " + code); return false; }   // 3010 = reboot suggested
        Thread.Sleep(8000);
        return true;
    }
    static string Q(string s) { return "\"" + s + "\""; }

    static int Pnp(string args)
    {
        var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), args)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
        p.StandardOutput.ReadToEnd();
        if (!p.WaitForExit(30000)) return -1;
        return p.ExitCode;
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
                    case "aconly": AcOnly = bool.Parse(v); break;
                    case "notify": Notify = bool.Parse(v); break;
                    case "capw": CapW = double.Parse(v, inv); break;
                    case "busyutil": BusyUtil = double.Parse(v, inv); break;
                    case "pollseconds": PollSeconds = Math.Max(2, int.Parse(v)); break;
                    case "startupdelayseconds": StartupDelaySeconds = Math.Max(0, int.Parse(v)); break;
                    case "maxresetsperhour": MaxResetsPerHour = Math.Max(1, int.Parse(v)); break;
                    case "ignoreapps":
                        var list = new List<string>();
                        foreach (var a in v.Split(',')) if (a.Trim() != "") list.Add(a.Trim());
                        IgnoreApps = list.ToArray();
                        break;
                    case "gpuid": GpuId = v; break;
                    case "fixhotkey": FixHotkey = v; break;
                    case "checkupdates": CheckUpdates = bool.Parse(v); break;
                    // 1.x settings (Mode, OnlyWhenIdle, NvpcfId, ...) are ignored.
                }
            }
            catch { Log("Ignoring bad setting: " + line); }
        }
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
