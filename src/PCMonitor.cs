// PC Monitor - a local task-manager dashboard served to your browser, with a Mem Reduct-style memory cleaner.
// Listens only on 127.0.0.1 and requires a secret token, so nothing outside this PC can reach it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    const int Port = 47821;
    const string MutexName = "Local\\PCMonitor_SingleInstance_v1";
    static string Token, Url, Html;
    static byte[] FaviconPng;
    static bool Elevated;
    static NotifyIcon Tray;
    static Control UiInvoker;
    static readonly object StatsLock = new object(), CleanLock = new object();
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };

    static readonly HashSet<string> Protected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "Idle","System","Registry","Memory Compression","Secure System","smss","csrss","wininit","winlogon",
        "services","lsass","LsaIso","svchost","dwm","fontdrvhost","MsMpEng","NisSrv","SecurityHealthService",
        "WUDFHost","sihost","ctfmon","conhost","PCMonitor","MpDefenderCoreService","spoolsv","dllhost"
    };

    [STAThread]
    static void Main(string[] args)
    {
        bool noBrowser = args.Contains("--no-browser");
        bool restart = args.Contains("--restart");
        Elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

        string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitor");
        Directory.CreateDirectory(dataDir);
        string tokFile = Path.Combine(dataDir, "token.txt");
        if (File.Exists(tokFile)) Token = File.ReadAllText(tokFile).Trim();
        if (string.IsNullOrEmpty(Token) || Token.Length < 32) { Token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"); File.WriteAllText(tokFile, Token); }
        Url = "http://127.0.0.1:" + Port + "/?t=" + Token;

        // Single instance: a second launch just opens the dashboard.
        Mutex mutex = null;
        try
        {
            bool createdNew;
            mutex = new Mutex(true, MutexName, out createdNew);
            if (!createdNew)
            {
                bool got = false;
                if (Elevated && !restart)
                {
                    // An admin launch replaces a running non-admin copy so deep cleaning works.
                    try
                    {
                        using (var wc = new WebClient())
                        {
                            wc.Headers["X-Token"] = Token;
                            var st = wc.DownloadString("http://127.0.0.1:" + Port + "/api/stats?lite=1");
                            if (st.Contains("\"elevated\":false")) { wc.Headers["X-Token"] = Token; wc.UploadString("http://127.0.0.1:" + Port + "/api/quit", ""); restart = true; }
                        }
                    }
                    catch { }
                }
                if (restart) { try { got = mutex.WaitOne(15000); } catch (AbandonedMutexException) { got = true; } }
                if (!got) { OpenBrowser(); return; }
            }
        }
        catch (UnauthorizedAccessException) { OpenBrowser(); return; } // running elevated already

        AppDomain.CurrentDomain.ProcessExit += (a, b) => { try { NetMon.Stop(); } catch { } };
        NetMon.StartWatchdog();
        Html = ReadResourceText("index.html").Replace("__TOKEN__", Token);
        FaviconPng = ReadResourceBytes("favicon.png");

        var listener = new TcpListener(IPAddress.Loopback, Port);
        bool started = false;
        for (int i = 0; i < 30 && !started; i++) { try { listener.Start(); started = true; } catch { Thread.Sleep(300); } }
        if (!started) { MessageBox.Show("PC Monitor could not start on port " + Port + ".", "PC Monitor"); return; }
        var t = new Thread(() => Serve(listener)); t.IsBackground = true; t.Start();

        Application.EnableVisualStyles();
        UiInvoker = new Control(); UiInvoker.CreateControl();
        Tray = new NotifyIcon();
        try { using (var bmp = new Bitmap(new MemoryStream(ReadResourceBytes("tray.png")))) Tray.Icon = Icon.FromHandle(bmp.GetHicon()); }
        catch { Tray.Icon = SystemIcons.Application; }
        Tray.Text = Elevated ? "PC Monitor (admin)" : "PC Monitor";
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open dashboard", null, (a, b) => OpenBrowser());
        menu.Items.Add("Clean memory", null, (a, b) => ThreadPool.QueueUserWorkItem(_ =>
        {
            var r = (Dictionary<string, object>)CleanMemory();
            UiInvoker.BeginInvoke(new Action(() => Tray.ShowBalloonTip(3000, "Memory cleaned", "Freed " + FormatBytes(Convert.ToInt64(r["freed"])), ToolTipIcon.Info)));
        }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit PC Monitor", null, (a, b) => Quit());
        Tray.ContextMenuStrip = menu;
        Tray.DoubleClick += (a, b) => OpenBrowser();
        Tray.Visible = true;
        if (!noBrowser) OpenBrowser();
        Application.Run();
        GC.KeepAlive(mutex);
    }

    static string ReadResourceText(string name) { using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) using (var r = new StreamReader(s, Encoding.UTF8)) return r.ReadToEnd(); }
    static byte[] ReadResourceBytes(string name) { using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) using (var m = new MemoryStream()) { s.CopyTo(m); return m.ToArray(); } }

    static void Quit()
    {
        // Shut everything down: network tracing session, tray icon, then the whole process.
        try { NetMon.Stop(); } catch { }
        UiInvoker.BeginInvoke(new Action(() => { try { Tray.Visible = false; Tray.Dispose(); } catch { } Application.Exit(); Environment.Exit(0); }));
        ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(3000); Environment.Exit(0); }); // safety net
    }

    static void OpenBrowser()
    {
        // From an admin process, hand the URL to Explorer so the browser does NOT start as admin.
        try
        {
            if (Elevated) Process.Start(new ProcessStartInfo("explorer.exe", "\"" + Url + "\"") { UseShellExecute = false });
            else Process.Start(new ProcessStartInfo(Url) { UseShellExecute = true });
        }
        catch { }
    }

    static string FormatBytes(long b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" }; double v = Math.Abs(b); int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return (b < 0 ? "-" : "") + v.ToString(i < 2 ? "0" : "0.0") + " " + u[i];
    }

    // ---------------- HTTP ----------------
    static void Serve(TcpListener l)
    {
        while (true)
        {
            TcpClient c;
            try { c = l.AcceptTcpClient(); } catch { return; }
            ThreadPool.QueueUserWorkItem(_ => { try { Handle(c); } catch { } finally { try { c.Close(); } catch { } } });
        }
    }

    static void Handle(TcpClient c)
    {
        c.ReceiveTimeout = 5000; c.SendTimeout = 10000;
        var ns = c.GetStream();
        var buf = new byte[16384]; int len = 0;
        while (len < buf.Length)
        {
            int n = ns.Read(buf, len, buf.Length - len);
            if (n <= 0) break;
            len += n;
            if (Encoding.ASCII.GetString(buf, 0, len).Contains("\r\n\r\n")) break;
        }
        string req = Encoding.ASCII.GetString(buf, 0, len);
        int headEnd = req.IndexOf("\r\n\r\n");
        if (headEnd < 0) return;
        var lines = req.Substring(0, headEnd).Split(new[] { "\r\n" }, StringSplitOptions.None);
        var first = lines[0].Split(' ');
        if (first.Length < 2) return;
        string method = first[0], target = first[1];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int k = lines[i].IndexOf(':');
            if (k > 0) headers[lines[i].Substring(0, k).Trim()] = lines[i].Substring(k + 1).Trim();
        }

        // Block other websites (DNS rebinding / cross-site requests).
        string host; headers.TryGetValue("Host", out host);
        if (host != "127.0.0.1:" + Port && host != "localhost:" + Port) { Send(ns, 403, "text/plain", "Forbidden"); return; }
        string origin;
        if (headers.TryGetValue("Origin", out origin) && origin != "http://127.0.0.1:" + Port && origin != "http://localhost:" + Port) { Send(ns, 403, "text/plain", "Forbidden"); return; }

        string path = target, qs = "";
        int qi = target.IndexOf('?');
        if (qi >= 0) { path = target.Substring(0, qi); qs = target.Substring(qi + 1); }
        var q = new Dictionary<string, string>();
        foreach (var part in qs.Split('&'))
        {
            if (part.Length == 0) continue;
            int e = part.IndexOf('=');
            string key = Uri.UnescapeDataString((e < 0 ? part : part.Substring(0, e)).Replace('+', ' '));
            string val = e < 0 ? "" : Uri.UnescapeDataString(part.Substring(e + 1).Replace('+', ' '));
            q[key] = val;
        }
        string hTok; headers.TryGetValue("X-Token", out hTok);
        string qTok; q.TryGetValue("t", out qTok);
        bool authed = hTok == Token || qTok == Token;

        if (path == "/favicon.png" || path == "/favicon.ico") { SendBytes(ns, 200, "image/png", FaviconPng, "max-age=86400"); return; }
        if (!authed) { Send(ns, 403, "text/html", "<h3 style='font-family:sans-serif'>Open PC Monitor from the desktop shortcut.</h3>"); return; }

        if (method == "GET" && path == "/") { Send(ns, 200, "text/html; charset=utf-8", Html); return; }
        if (method == "GET" && path == "/icon") { SendIcon(ns, q.ContainsKey("p") ? q["p"] : ""); return; }
        if (hTok != Token) { Send(ns, 403, "text/plain", "Forbidden"); return; } // API needs header token

        if (method == "POST" && path == "/api/speedtest") { SpeedTest.Start(); Send(ns, 200, "application/json", Json.Serialize(SpeedTest.Status())); return; }
        if (method == "GET" && path == "/api/speedtest") { Send(ns, 200, "application/json", Json.Serialize(SpeedTest.Status())); return; }
        if (method == "POST" && path == "/api/pause") { NetMon.Paused = true; NetMon.Stop(); Send(ns, 200, "application/json", "{\"ok\":true}"); return; }
        if (method == "POST" && path == "/api/resume") { NetMon.Paused = false; Send(ns, 200, "application/json", "{\"ok\":true}"); return; }
        if (method == "GET" && path == "/api/stats")
        {
            NetMon.LastTouch = DateTime.UtcNow;
            if (Elevated && !NetMon.Paused && !NetMon.Running) NetMon.Start();
            object s; lock (StatsLock) s = CollectStats();
            Send(ns, 200, "application/json", Json.Serialize(s)); return;
        }
        if (method == "POST" && path == "/api/clean") { Send(ns, 200, "application/json", Json.Serialize(CleanMemory())); return; }
        if (method == "POST" && path == "/api/elevate") { Send(ns, 200, "application/json", Json.Serialize(RestartElevated())); return; }
        if (method == "POST" && path == "/api/kill")
        {
            int pid; int.TryParse(q.ContainsKey("pid") ? q["pid"] : "", out pid);
            Send(ns, 200, "application/json", Json.Serialize(KillPids(new[] { pid }))); return;
        }
        if (method == "POST" && path == "/api/killname")
        {
            string name = q.ContainsKey("name") ? q["name"] : "";
            var pids = new List<int>();
            foreach (var p in Process.GetProcesses()) { if (string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)) pids.Add(p.Id); p.Dispose(); }
            Send(ns, 200, "application/json", Json.Serialize(KillPids(pids))); return;
        }
        if (method == "POST" && path == "/api/quit") { Send(ns, 200, "application/json", "{\"ok\":true}"); Quit(); return; }
        Send(ns, 404, "text/plain", "Not found");
    }

    static void Send(NetworkStream ns, int code, string type, string body) { SendBytes(ns, code, type, Encoding.UTF8.GetBytes(body), "no-store"); }

    static void SendBytes(NetworkStream ns, int code, string type, byte[] body, string cache)
    {
        string status = code == 200 ? "OK" : code == 204 ? "No Content" : code == 403 ? "Forbidden" : "Not Found";
        string head = "HTTP/1.1 " + code + " " + status + "\r\nContent-Type: " + type + "\r\nContent-Length: " + body.Length +
            "\r\nCache-Control: " + cache + "\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n";
        var hb = Encoding.ASCII.GetBytes(head);
        ns.Write(hb, 0, hb.Length);
        if (body.Length > 0) ns.Write(body, 0, body.Length);
    }

    static readonly Dictionary<string, byte[]> IconCache = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    static void SendIcon(NetworkStream ns, string exePath)
    {
        byte[] png = null;
        lock (IconCache)
        {
            if (!IconCache.TryGetValue(exePath, out png))
            {
                try
                {
                    if (exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exePath))
                        using (var ic = Icon.ExtractAssociatedIcon(exePath))
                        using (var bmp = ic.ToBitmap())
                        using (var ms = new MemoryStream()) { bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png); png = ms.ToArray(); }
                }
                catch { png = null; }
                IconCache[exePath] = png;
            }
        }
        if (png == null) { Send(ns, 404, "text/plain", ""); return; }
        SendBytes(ns, 200, "image/png", png, "max-age=86400");
    }

    static object KillPids(IEnumerable<int> pids)
    {
        int killed = 0; var errors = new List<string>();
        int self = Process.GetCurrentProcess().Id;
        foreach (int pid in pids)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    if (pid == self || pid <= 4 || Protected.Contains(p.ProcessName)) { errors.Add(p.ProcessName + " is a Windows system process and is protected"); continue; }
                    p.Kill(); killed++;
                }
            }
            catch (ArgumentException) { killed++; } // already gone
            catch (Exception ex) { errors.Add("PID " + pid + ": " + (ex is System.ComponentModel.Win32Exception ? "access denied (needs admin)" : ex.Message)); }
        }
        return new Dictionary<string, object> { { "killed", killed }, { "errors", errors.Distinct().ToList() } };
    }

    // ---------------- Memory cleaning (same Windows calls Mem Reduct uses) ----------------
    const int SystemMemoryListInformation = 80, SystemCombinePhysicalMemoryInformation = 130;
    const int MemoryEmptyWorkingSets = 2, MemoryFlushModifiedList = 3, MemoryPurgeLowPriorityStandbyList = 5;

    static object CleanMemory()
    {
        lock (CleanLock)
        {
            var m0 = new MEMORYSTATUSEX(); GlobalMemoryStatusEx(m0);
            var done = new List<string>(); var failed = new List<string>();
            if (Elevated)
            {
                EnablePrivilege("SeProfileSingleProcessPrivilege");
                EnablePrivilege("SeIncreaseQuotaPrivilege");
                try
                {
                    var ci = new MEMORY_COMBINE_INFORMATION_EX();
                    (NtSetSystemInformation(SystemCombinePhysicalMemoryInformation, ref ci, Marshal.SizeOf(ci)) == 0 ? done : failed).Add("Combined duplicate memory pages");
                }
                catch { failed.Add("Combined duplicate memory pages"); }
                MemCmd(MemoryEmptyWorkingSets, "Trimmed app working sets", done, failed);
                (SetSystemFileCacheSize(new IntPtr(-1), new IntPtr(-1), 0) ? done : failed).Add("Flushed system file cache");
                MemCmd(MemoryFlushModifiedList, "Flushed modified page list", done, failed);
                MemCmd(MemoryPurgeLowPriorityStandbyList, "Cleared low-priority standby list", done, failed);
            }
            else
            {
                int n = 0;
                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        IntPtr h = OpenProcess(0x1000 | 0x0100, false, p.Id); // QUERY_LIMITED | SET_QUOTA
                        if (h != IntPtr.Zero) { if (K32EmptyWorkingSet(h)) n++; CloseHandle(h); }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                done.Add("Trimmed working sets of " + n + " apps");
            }
            Thread.Sleep(500);
            var m1 = new MEMORYSTATUSEX(); GlobalMemoryStatusEx(m1);
            long freed = (long)m1.ullAvailPhys - (long)m0.ullAvailPhys;
            return new Dictionary<string, object> {
                { "elevated", Elevated }, { "freed", Math.Max(0, freed) },
                { "before", (long)m0.ullAvailPhys }, { "after", (long)m1.ullAvailPhys }, { "total", (long)m1.ullTotalPhys },
                { "done", done }, { "failed", failed }, { "at", DateTime.Now.ToString("o") }
            };
        }
    }

    static void MemCmd(int cmd, string label, List<string> done, List<string> failed)
    {
        int c = cmd;
        (NtSetSystemInformation(SystemMemoryListInformation, ref c, 4) == 0 ? done : failed).Add(label);
    }

    static object RestartElevated()
    {
        if (Elevated) return new Dictionary<string, object> { { "ok", true }, { "already", true } };
        try
        {
            Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--restart --no-browser") { Verb = "runas", UseShellExecute = true });
        }
        catch (Exception) { return new Dictionary<string, object> { { "ok", false }, { "error", "Admin permission was not given." } }; }
        ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(400); Quit(); });
        return new Dictionary<string, object> { { "ok", true } };
    }

    static void EnablePrivilege(string name)
    {
        IntPtr tok;
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0020 | 0x0008, out tok)) return;
        try
        {
            var tp = new TOKEN_PRIVILEGES { Count = 1, Attr = 2 };
            if (LookupPrivilegeValue(null, name, out tp.Luid)) AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally { CloseHandle(tok); }
    }

    // ---------------- Stats ----------------
    class Prev { public long Cpu; public ulong Io; }
    static Dictionary<int, Prev> PrevProc = new Dictionary<int, Prev>();
    static long PrevTicks, PrevIdle, PrevKernel, PrevUser;
    static long PrevNetRx, PrevNetTx;
    static readonly Dictionary<string, string> DescCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    static PerformanceCounter DiskRead, DiskWrite, DiskIdle;
    static bool DiskInit;
    static string CpuName;
    static Dictionary<int, long[]> PrevNet = new Dictionary<int, long[]>();
    static readonly Dictionary<int, string> PidName = new Dictionary<int, string>();
    static readonly Dictionary<string, string[]> NameInfo = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, long[]> NetTotals = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);

    static object CollectStats()
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        double elapsedMs = PrevTicks == 0 ? 0 : (nowTicks - PrevTicks) / 10000.0;
        int cores = Environment.ProcessorCount;

        long idle, kernel, user; GetSystemTimes(out idle, out kernel, out user);
        double cpuTotal = 0;
        if (PrevKernel != 0)
        {
            long dIdle = idle - PrevIdle, dSys = (kernel - PrevKernel) + (user - PrevUser);
            if (dSys > 0) cpuTotal = Math.Max(0, Math.Min(100, (dSys - dIdle) * 100.0 / dSys));
        }
        PrevIdle = idle; PrevKernel = kernel; PrevUser = user;

        var titles = new Dictionary<int, string>();
        EnumWindows((h, l) =>
        {
            if (!IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true;
            int cloaked = 0; DwmGetWindowAttribute(h, 14, out cloaked, 4);
            if (cloaked != 0) return true;
            int tl = GetWindowTextLength(h); if (tl == 0) return true;
            var sb = new StringBuilder(tl + 1); GetWindowText(h, sb, sb.Capacity);
            int pid; GetWindowThreadProcessId(h, out pid);
            if (!titles.ContainsKey(pid) && sb.ToString() != "Program Manager") titles[pid] = sb.ToString();
            return true;
        }, IntPtr.Zero);

        Hw.Collect(Elevated);
        var procs = new List<Dictionary<string, object>>();
        var nextPrev = new Dictionary<int, Prev>();
        int self = Process.GetCurrentProcess().Id;
        int threadTotal = 0, handleTotal = 0;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                int pid = p.Id; if (pid == 0) continue;
                string name = p.ProcessName;
                long ws = 0, priv = 0; int threads = 0, handles = 0;
                try { ws = p.WorkingSet64; priv = p.PrivateMemorySize64; threads = p.Threads.Count; handles = p.HandleCount; } catch { }
                threadTotal += threads; handleTotal += handles;
                long cpuT = -1; ulong io = 0; bool ioOk = false; string exe = null;
                IntPtr h = OpenProcess(0x1000, false, pid);
                if (h != IntPtr.Zero)
                {
                    long cr, ex, k, u;
                    if (GetProcessTimes(h, out cr, out ex, out k, out u)) cpuT = k + u;
                    IO_COUNTERS ioc;
                    if (GetProcessIoCounters(h, out ioc)) { io = ioc.ReadTransferCount + ioc.WriteTransferCount; ioOk = true; }
                    var sb = new StringBuilder(1024); int sz = sb.Capacity;
                    if (QueryFullProcessImageName(h, 0, sb, ref sz)) exe = sb.ToString();
                    CloseHandle(h);
                }
                double cpu = 0, ioRate = 0;
                Prev pr;
                if (elapsedMs > 0 && PrevProc.TryGetValue(pid, out pr))
                {
                    if (cpuT >= 0 && pr.Cpu >= 0) cpu = Math.Max(0, (cpuT - pr.Cpu) / 10000.0 / (elapsedMs * cores) * 100.0);
                    if (ioOk && io >= pr.Io) ioRate = (io - pr.Io) / (elapsedMs / 1000.0);
                }
                nextPrev[pid] = new Prev { Cpu = cpuT, Io = io };
                string desc = "";
                if (exe != null && !DescCache.TryGetValue(exe, out desc))
                {
                    try { desc = FileVersionInfo.GetVersionInfo(exe).FileDescription ?? ""; } catch { desc = ""; }
                    DescCache[exe] = desc;
                }
                string title; titles.TryGetValue(pid, out title);
                procs.Add(new Dictionary<string, object> {
                    { "pid", pid }, { "name", name }, { "desc", (desc ?? "").Trim() }, { "title", title ?? "" },
                    { "exe", exe ?? "" }, { "cpu", Math.Round(cpu, 2) }, { "ws", ws }, { "priv", priv },
                    { "io", Math.Round(ioRate) }, { "threads", threads }, { "gpu", Hw.PidGpu.ContainsKey(pid) ? Math.Round(Hw.PidGpu[pid], 1) : 0.0 },
                    { "app", title != null }, { "prot", pid == self || pid <= 4 || Protected.Contains(name) }, { "self", pid == self }
                });
            }
            catch { }
            finally { p.Dispose(); }
        }
        PrevProc = nextPrev;

        // Per-app internet usage (from the kernel network trace; needs admin)
        foreach (var pr in procs)
        {
            string nm = (string)pr["name"];
            PidName[(int)pr["pid"]] = nm;
            if (!NameInfo.ContainsKey(nm) || (((string)pr["exe"]).Length > 0 && NameInfo[nm][1].Length == 0))
                NameInfo[nm] = new[] { (string)pr["desc"], (string)pr["exe"] };
        }
        var snap = NetMon.Snapshot();
        var rateByName = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in snap)
        {
            long[] prev; PrevNet.TryGetValue(kv.Key, out prev);
            long dRx = kv.Value[0] - (prev == null ? 0 : prev[0]), dTx = kv.Value[1] - (prev == null ? 0 : prev[1]);
            if (dRx < 0 || dTx < 0) { dRx = kv.Value[0]; dTx = kv.Value[1]; }
            if (dRx == 0 && dTx == 0) continue;
            string nm;
            if (!PidName.TryGetValue(kv.Key, out nm)) nm = kv.Key <= 4 ? "System" : "Exited process";
            long[] tot; if (!NetTotals.TryGetValue(nm, out tot)) { tot = new long[2]; NetTotals[nm] = tot; }
            tot[0] += dRx; tot[1] += dTx;
            double[] rate; if (!rateByName.TryGetValue(nm, out rate)) { rate = new double[2]; rateByName[nm] = rate; }
            if (elapsedMs > 0) { rate[0] += dRx / (elapsedMs / 1000.0); rate[1] += dTx / (elapsedMs / 1000.0); }
        }
        PrevNet = snap;
        var netApps = new List<object>();
        foreach (var kv in NetTotals)
        {
            double[] rate; rateByName.TryGetValue(kv.Key, out rate);
            string[] info; NameInfo.TryGetValue(kv.Key, out info);
            netApps.Add(new Dictionary<string, object> {
                { "name", kv.Key }, { "desc", info != null ? info[0] : "" }, { "exe", info != null ? info[1] : "" },
                { "rx", rate != null ? Math.Round(rate[0]) : 0 }, { "tx", rate != null ? Math.Round(rate[1]) : 0 },
                { "totRx", kv.Value[0] }, { "totTx", kv.Value[1] }
            });
        }

        var m = new MEMORYSTATUSEX(); GlobalMemoryStatusEx(m);

        var drives = new List<object>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable)) continue;
                drives.Add(new Dictionary<string, object> { { "name", d.Name.TrimEnd('\\') }, { "label", d.VolumeLabel }, { "total", d.TotalSize }, { "free", d.TotalFreeSpace }, { "fs", d.DriveFormat } });
            }
            catch { }
        }
        if (!DiskInit)
        {
            DiskInit = true;
            try
            {
                DiskRead = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total");
                DiskWrite = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total");
                DiskIdle = new PerformanceCounter("PhysicalDisk", "% Idle Time", "_Total");
                DiskRead.NextValue(); DiskWrite.NextValue(); DiskIdle.NextValue();
            }
            catch { DiskRead = null; }
        }
        double dr = 0, dw = 0, dActive = 0;
        if (DiskRead != null)
        {
            try { dr = DiskRead.NextValue(); dw = DiskWrite.NextValue(); dActive = Math.Max(0, Math.Min(100, 100 - DiskIdle.NextValue())); } catch { }
        }

        long rx = 0, tx = 0;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                var st = ni.GetIPv4Statistics(); rx += st.BytesReceived; tx += st.BytesSent;
            }
        }
        catch { }
        double rxRate = 0, txRate = 0;
        if (elapsedMs > 0 && PrevNetRx > 0) { rxRate = Math.Max(0, (rx - PrevNetRx) / (elapsedMs / 1000.0)); txRate = Math.Max(0, (tx - PrevNetTx) / (elapsedMs / 1000.0)); }
        PrevNetRx = rx; PrevNetTx = tx;
        PrevTicks = nowTicks;

        var ps = SystemInformation.PowerStatus;
        bool hasBattery = ps.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery && ps.BatteryChargeStatus != BatteryChargeStatus.Unknown;

        if (CpuName == null)
        {
            try { CpuName = ((string)Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", "") ?? "").Trim(); } catch { CpuName = ""; }
        }

        return new Dictionary<string, object> {
            { "machine", Environment.MachineName }, { "cpuName", CpuName }, { "cores", cores }, { "elevated", Elevated },
            { "uptime", (long)(GetTickCount64() / 1000) }, { "warm", elapsedMs > 0 },
            { "cpu", Math.Round(cpuTotal, 1) },
            { "memTotal", (long)m.ullTotalPhys }, { "memAvail", (long)m.ullAvailPhys },
            { "commitTotal", (long)m.ullTotalPageFile }, { "commitAvail", (long)m.ullAvailPageFile },
            { "diskRead", Math.Round(dr) }, { "diskWrite", Math.Round(dw) }, { "diskActive", Math.Round(dActive, 1) },
            { "netRx", Math.Round(rxRate) }, { "netTx", Math.Round(txRate) },
            { "battery", hasBattery ? (object)Math.Round(ps.BatteryLifePercent * 100) : null },
            { "charging", ps.PowerLineStatus == PowerLineStatus.Online },
            { "threads", threadTotal }, { "handles", handleTotal },
            { "drives", drives }, { "procs", procs },
            { "gpus", Hw.Gpus }, { "sensors", Hw.Sensors }, { "disks", Hw.Disks() }, { "bat", Hw.Battery() },
            { "netApps", netApps }, { "netMon", new Dictionary<string, object> { { "running", NetMon.Running }, { "paused", NetMon.Paused }, { "error", NetMon.Error } } }
        };
    }

    // ---------------- Win32 ----------------
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);
    [StructLayout(LayoutKind.Sequential)] struct IO_COUNTERS { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(IntPtr h, out IO_COUNTERS c);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [StructLayout(LayoutKind.Sequential)]
    class MEMORYSTATUSEX { public uint dwLength = 64; public uint dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual; }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX m);
    [DllImport("kernel32.dll")] static extern ulong GetTickCount64();
    [DllImport("kernel32.dll")] static extern bool K32EmptyWorkingSet(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool SetSystemFileCacheSize(IntPtr min, IntPtr max, int flags);
    [StructLayout(LayoutKind.Sequential)] struct MEMORY_COMBINE_INFORMATION_EX { public IntPtr Handle; public UIntPtr PagesCombined; public uint Flags; }
    [DllImport("ntdll.dll")] static extern int NtSetSystemInformation(int cls, ref int info, int len);
    [DllImport("ntdll.dll")] static extern int NtSetSystemInformation(int cls, ref MEMORY_COMBINE_INFORMATION_EX info, int len);
    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct TOKEN_PRIVILEGES { public int Count; public long Luid; public int Attr; }
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr h, int access, out IntPtr tok);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool LookupPrivilegeValue(string sys, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool AdjustTokenPrivileges(IntPtr tok, bool disableAll, ref TOKEN_PRIVILEGES n, int len, IntPtr prev, IntPtr retLen);
    delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int val, int size);
}

// ---------------- Per-app internet usage via the Windows kernel network trace (ETW). Admin only. ----------------
static class NetMon
{
    const string SessionName = "PCMonitor-NetTrace";
    static readonly Guid KernelNetwork = new Guid("7DD42A49-5329-4832-8DFD-43D979153A88");
    public static volatile bool Running, Paused;
    public static string Error;
    public static DateTime LastTouch = DateTime.UtcNow;
    static readonly object L = new object();
    static readonly Dictionary<int, long[]> Bytes = new Dictionary<int, long[]>();
    static ulong TraceHandle = ulong.MaxValue;
    static Thread Worker;
    static EventRecordCallback Callback = OnEvent; // kept alive for the native side
    static IntPtr LogFile = IntPtr.Zero, LoggerName = IntPtr.Zero;

    public static Dictionary<int, long[]> Snapshot()
    {
        lock (Bytes) return Bytes.ToDictionary(k => k.Key, k => new[] { k.Value[0], k.Value[1] });
    }

    // Stop tracing when nobody is looking at the dashboard, so it costs nothing in the background.
    public static void StartWatchdog()
    {
        var t = new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(10000);
                if (Running && (DateTime.UtcNow - LastTouch).TotalSeconds > 30) Stop();
            }
        });
        t.IsBackground = true; t.Start();
    }

    static IntPtr NewProps()
    {
        const int size = 120 + 1024;
        IntPtr p = Marshal.AllocHGlobal(size);
        Marshal.Copy(new byte[size], 0, p, size);
        Marshal.WriteInt32(p, 0, size);          // Wnode.BufferSize
        Marshal.WriteInt32(p, 40, 1);            // Wnode.ClientContext = QPC
        Marshal.WriteInt32(p, 44, 0x00020000);   // WNODE_FLAG_TRACED_GUID
        Marshal.WriteInt32(p, 48, 64);           // BufferSize (KB)
        Marshal.WriteInt32(p, 64, 0x100);        // EVENT_TRACE_REAL_TIME_MODE
        Marshal.WriteInt32(p, 68, 1);            // FlushTimer (s)
        Marshal.WriteInt32(p, 116, 120);         // LoggerNameOffset
        return p;
    }

    static void StopSession()
    {
        IntPtr p = NewProps();
        try { ControlTrace(0, SessionName, p, 1); } finally { Marshal.FreeHGlobal(p); }
    }

    public static void Start()
    {
        lock (L)
        {
            if (Running) return;
            try
            {
                IntPtr props = NewProps();
                ulong session;
                int rc;
                try
                {
                    rc = StartTrace(out session, SessionName, props);
                    if (rc == 183) { StopSession(); Marshal.FreeHGlobal(props); props = NewProps(); rc = StartTrace(out session, SessionName, props); }
                }
                finally { Marshal.FreeHGlobal(props); }
                if (rc != 0) throw new Exception("StartTrace failed (" + rc + ")");
                Guid g = KernelNetwork;
                rc = EnableTraceEx2(session, ref g, 1, 4, 0x30, 0, 0, IntPtr.Zero); // IPv4 + IPv6 keywords
                if (rc != 0) { StopSession(); throw new Exception("EnableTrace failed (" + rc + ")"); }

                LogFile = Marshal.AllocHGlobal(448);
                Marshal.Copy(new byte[448], 0, LogFile, 448);
                LoggerName = Marshal.StringToHGlobalUni(SessionName);
                Marshal.WriteIntPtr(LogFile, 8, LoggerName);                       // LoggerName
                Marshal.WriteInt32(LogFile, 28, 0x100 | 0x10000000);              // REAL_TIME | EVENT_RECORD
                Marshal.WriteIntPtr(LogFile, 424, Marshal.GetFunctionPointerForDelegate(Callback));
                TraceHandle = OpenTrace(LogFile);
                if (TraceHandle == ulong.MaxValue) { StopSession(); throw new Exception("OpenTrace failed (" + Marshal.GetLastWin32Error() + ")"); }
                ulong h = TraceHandle;
                Worker = new Thread(() => { ProcessTrace(new[] { h }, 1, IntPtr.Zero, IntPtr.Zero); });
                Worker.IsBackground = true; Worker.Start();
                Running = true; Error = null;
            }
            catch (Exception ex) { Error = ex.Message; Running = false; }
        }
    }

    public static void Stop()
    {
        lock (L)
        {
            if (TraceHandle != ulong.MaxValue) { try { CloseTrace(TraceHandle); } catch { } TraceHandle = ulong.MaxValue; }
            try { StopSession(); } catch { }
            if (Worker != null) { Worker.Join(2000); Worker = null; }
            if (LogFile != IntPtr.Zero) { Marshal.FreeHGlobal(LogFile); LogFile = IntPtr.Zero; }
            if (LoggerName != IntPtr.Zero) { Marshal.FreeHGlobal(LoggerName); LoggerName = IntPtr.Zero; }
            Running = false;
        }
    }

    static void OnEvent(IntPtr r)
    {
        try
        {
            int id = (ushort)Marshal.ReadInt16(r, 40);
            bool send, v6;
            switch (id)
            {
                case 10: case 42: send = true; v6 = false; break;   // TCP/UDP send IPv4
                case 11: case 43: send = false; v6 = false; break;  // TCP/UDP recv IPv4
                case 26: case 58: send = true; v6 = true; break;    // TCP/UDP send IPv6
                case 27: case 59: send = false; v6 = true; break;   // TCP/UDP recv IPv6
                default: return;
            }
            int len = (ushort)Marshal.ReadInt16(r, 86);
            if (len < 8) return;
            IntPtr ud = Marshal.ReadIntPtr(r, 96);
            int pid = Marshal.ReadInt32(ud, 0), size = Marshal.ReadInt32(ud, 4);
            if (size <= 0) return;
            if (!v6 && len >= 16) { if (Marshal.ReadByte(ud, 8) == 127 || Marshal.ReadByte(ud, 12) == 127) return; }
            if (v6 && len >= 24)
            {
                bool lo = Marshal.ReadByte(ud, 23) == 1;
                for (int i = 8; lo && i < 23; i++) if (Marshal.ReadByte(ud, i) != 0) lo = false;
                if (lo) return;
            }
            lock (Bytes)
            {
                long[] a;
                if (!Bytes.TryGetValue(pid, out a)) { a = new long[2]; Bytes[pid] = a; }
                a[send ? 1 : 0] += size;
            }
        }
        catch { }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void EventRecordCallback(IntPtr record);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern int StartTrace(out ulong handle, string name, IntPtr props);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern int ControlTrace(ulong handle, string name, IntPtr props, uint code);
    [DllImport("advapi32.dll")] static extern int EnableTraceEx2(ulong handle, ref Guid provider, uint control, byte level, ulong any, ulong all, uint timeout, IntPtr p);
    [DllImport("advapi32.dll", SetLastError = true, EntryPoint = "OpenTraceW")] static extern ulong OpenTrace(IntPtr logfile);
    [DllImport("advapi32.dll")] static extern int ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")] static extern int CloseTrace(ulong handle);
}

// ---------------- Internet speed test (Cloudflare speed endpoints). Runs only when you click it. ----------------
static class SpeedTest
{
    class Flag { public volatile bool Stop; }
    const string Host = "https://speed.cloudflare.com";
    static readonly object L = new object();
    static volatile bool Running;
    static volatile string Phase = "idle", Error, Colo;
    static double Ping, Jitter, Down, Up, Live, Progress;
    static long DataUsed;

    public static void Start()
    {
        lock (L)
        {
            if (Running) return;
            Running = true; Phase = "ping"; Error = null; Colo = null;
            Ping = Jitter = Down = Up = Live = Progress = 0; DataUsed = 0;
        }
        var t = new Thread(Run); t.IsBackground = true; t.Start();
    }

    public static object Status()
    {
        return new Dictionary<string, object> {
            { "running", Running }, { "phase", Phase }, { "error", Error }, { "server", Colo },
            { "ping", Math.Round(Ping, 1) }, { "jitter", Math.Round(Jitter, 1) },
            { "down", Math.Round(Down, 2) }, { "up", Math.Round(Up, 2) }, { "live", Math.Round(Live, 2) },
            { "progress", Math.Round(Progress, 3) }, { "data", Interlocked.Read(ref DataUsed) }
        };
    }

    static HttpWebRequest Req(string url, string method)
    {
        var r = (HttpWebRequest)WebRequest.Create(url);
        r.Method = method; r.UserAgent = "PCMonitor/1.0"; r.KeepAlive = true;
        r.Timeout = 15000; r.ReadWriteTimeout = 15000;
        return r;
    }

    static void Run()
    {
        try
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            ServicePointManager.DefaultConnectionLimit = 32;
            ServicePointManager.Expect100Continue = false;

            // 1) Latency: small requests over a warm connection, minus Cloudflare's own processing time.
            var times = new List<double>();
            for (int i = 0; i < 11; i++)
            {
                var sw = Stopwatch.StartNew();
                using (var resp = (HttpWebResponse)Req(Host + "/__down?bytes=0", "GET").GetResponse())
                {
                    sw.Stop();
                    double ms = sw.Elapsed.TotalMilliseconds;
                    string st = resp.Headers["Server-Timing"];
                    if (st != null)
                    {
                        int k = st.IndexOf("dur=");
                        double dur;
                        if (k >= 0 && double.TryParse(new string(st.Substring(k + 4).TakeWhile(c => char.IsDigit(c) || c == '.').ToArray()), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out dur)) ms = Math.Max(0.1, ms - dur);
                    }
                    string ray = resp.Headers["cf-ray"];
                    if (ray != null && ray.LastIndexOf('-') > 0) Colo = ray.Substring(ray.LastIndexOf('-') + 1);
                    if (i > 0) times.Add(ms);
                }
                Progress = 0.1 * (i + 1) / 11;
            }
            var sorted = times.OrderBy(x => x).ToList();
            Ping = sorted[sorted.Count / 2];
            double j = 0; for (int i = 1; i < times.Count; i++) j += Math.Abs(times[i] - times[i - 1]);
            Jitter = j / Math.Max(1, times.Count - 1);

            // 2) Download, 3) Upload
            Phase = "download"; Down = Measure(true, 7000, 4, 0.1, 0.55);
            Phase = "upload"; Up = Measure(false, 6000, 3, 0.55, 1.0);
            Phase = "done"; Progress = 1; Live = 0;
        }
        catch (Exception ex) { Error = "Speed test failed: " + (ex is WebException ? "no internet connection or the test server is unreachable." : ex.Message); Phase = "error"; }
        finally { Running = false; }
    }

    static double Measure(bool down, int ms, int streams, double p0, double p1)
    {
        long total = 0;
        var flag = new Flag();
        var reqs = new List<HttpWebRequest>();
        var payload = new byte[65536]; new Random().NextBytes(payload);
        var sw = Stopwatch.StartNew();
        for (int s = 0; s < streams; s++)
        {
            var t = new Thread(() =>
            {
                var buf = new byte[65536];
                while (!flag.Stop)
                {
                    try
                    {
                        if (down)
                        {
                            var rq = Req(Host + "/__down?bytes=50000000", "GET");
                            lock (reqs) reqs.Add(rq);
                            using (var resp = rq.GetResponse())
                            using (var st = resp.GetResponseStream())
                            {
                                int n;
                                while (!flag.Stop && (n = st.Read(buf, 0, buf.Length)) > 0) Interlocked.Add(ref total, n);
                            }
                        }
                        else
                        {
                            const int len = 20000000;
                            var rq = Req(Host + "/__up", "POST");
                            rq.ContentType = "application/octet-stream"; rq.ContentLength = len; rq.AllowWriteStreamBuffering = false;
                            lock (reqs) reqs.Add(rq);
                            using (var st = rq.GetRequestStream())
                            {
                                int sent = 0;
                                while (!flag.Stop && sent < len) { int n = Math.Min(payload.Length, len - sent); st.Write(payload, 0, n); sent += n; Interlocked.Add(ref total, n); }
                            }
                            if (!flag.Stop) using (rq.GetResponse()) { }
                        }
                    }
                    catch { if (!flag.Stop) Thread.Sleep(150); }
                }
            });
            t.IsBackground = true; t.Start();
        }

        var win = new Queue<KeyValuePair<double, long>>();
        double startT = 0; long startB = 0; bool warm = false;
        while (sw.ElapsedMilliseconds < ms)
        {
            Thread.Sleep(200);
            double t = sw.Elapsed.TotalSeconds; long b = Interlocked.Read(ref total);
            if (!warm && t >= 1.2) { warm = true; startT = t; startB = b; }
            win.Enqueue(new KeyValuePair<double, long>(t, b));
            while (win.Count > 1 && t - win.Peek().Key > 1.2) win.Dequeue();
            var first = win.Peek();
            if (t >= 0.8 && t > first.Key) Live = (b - first.Value) * 8 / 1e6 / (t - first.Key);
            Progress = p0 + (p1 - p0) * Math.Min(1, sw.ElapsedMilliseconds / (double)ms);
        }
        flag.Stop = true;
        lock (reqs) foreach (var r in reqs) { try { r.Abort(); } catch { } }
        double t2 = sw.Elapsed.TotalSeconds; long b2 = Interlocked.Read(ref total);
        Interlocked.Add(ref DataUsed, b2);
        return warm && t2 > startT ? (b2 - startB) * 8 / 1e6 / (t2 - startT) : b2 * 8 / 1e6 / Math.Max(0.1, t2);
    }
}

// ---------------- Hardware sensors: GPUs, temperatures, CPU speed, SSD and battery health ----------------
static class Hw
{
    static readonly object L = new object();
    static Dictionary<string, string> AdapterNames;
    static Dictionary<string, CounterSample> PrevEng = new Dictionary<string, CounterSample>();
    static PerformanceCounter CpuPerf; static float CpuBaseMHz; static bool CpuInit;
    static DateTime NvAt = DateTime.MinValue, WmiAt = DateTime.MinValue, BatAt = DateTime.MinValue;
    static Dictionary<string, object> NvCache;
    static List<object> DiskCache = new List<object>();
    static Dictionary<string, object> BatStatic = new Dictionary<string, object>(), BatLive = new Dictionary<string, object>();

    public static Dictionary<int, double> PidGpu = new Dictionary<int, double>();
    public static List<object> Gpus = new List<object>();
    public static Dictionary<string, object> Sensors = new Dictionary<string, object>();

    public static void Collect(bool elevated)
    {
        lock (L)
        {
            try { SampleGpuEngines(); } catch { }
            try { SampleCpu(); } catch { }
            if ((DateTime.UtcNow - WmiAt).TotalSeconds > 60) { WmiAt = DateTime.UtcNow; try { SampleDisks(); } catch { } try { SampleBatteryStatic(); } catch { } }
            if ((DateTime.UtcNow - BatAt).TotalSeconds > 4) { BatAt = DateTime.UtcNow; try { SampleBatteryLive(); } catch { } }
        }
    }

    // ---- GPU usage per adapter and per app (same counters Task Manager uses) ----
    static void SampleGpuEngines()
    {
        if (AdapterNames == null) AdapterNames = EnumAdapters();
        var util = new Dictionary<string, double>();            // luid|engtype -> summed %
        var pidUtil = new Dictionary<string, double>();         // pid|luid|engtype -> %
        var next = new Dictionary<string, CounterSample>();
        var cat = new PerformanceCounterCategory("GPU Engine");
        var data = cat.ReadCategory();
        if (data.Contains("Utilization Percentage"))
        {
            foreach (InstanceData d in data["Utilization Percentage"].Values)
            {
                string inst = d.InstanceName; // pid_123_luid_0x00000000_0x000115C4_phys_0_eng_0_engtype_3D
                next[inst] = d.Sample;
                CounterSample prev;
                if (!PrevEng.TryGetValue(inst, out prev)) continue;
                double v;
                try { v = CounterSample.Calculate(prev, d.Sample); } catch { continue; }
                if (v <= 0 || double.IsNaN(v)) continue;
                var parts = inst.Split('_');
                if (parts.Length < 11) continue;
                string pid = parts[1], luid = (parts[3] + "_" + parts[4]).ToUpperInvariant().Replace("0X", "0x"), eng = parts[parts.Length - 1];
                string k1 = luid + "|" + eng, k2 = pid + "|" + k1;
                double cur; util.TryGetValue(k1, out cur); util[k1] = cur + v;
                pidUtil.TryGetValue(k2, out cur); pidUtil[k2] = cur + v;
            }
        }
        PrevEng = next;

        var pg = new Dictionary<int, double>();
        foreach (var kv in pidUtil)
        {
            int pid; if (!int.TryParse(kv.Key.Split('|')[0], out pid)) continue;
            double cur; pg.TryGetValue(pid, out cur); pg[pid] = Math.Min(100, Math.Max(cur, kv.Value));
        }
        PidGpu = pg;

        // Adapter memory
        var dedicated = new Dictionary<string, long>(); var shared = new Dictionary<string, long>();
        try
        {
            var mem = new PerformanceCounterCategory("GPU Adapter Memory").ReadCategory();
            foreach (InstanceData d in mem["Dedicated Usage"].Values) { var p = d.InstanceName.Split('_'); if (p.Length >= 3) { string k = (p[1] + "_" + p[2]).ToUpperInvariant().Replace("0X", "0x"); long c; dedicated.TryGetValue(k, out c); dedicated[k] = c + d.RawValue; } }
            foreach (InstanceData d in mem["Shared Usage"].Values) { var p = d.InstanceName.Split('_'); if (p.Length >= 3) { string k = (p[1] + "_" + p[2]).ToUpperInvariant().Replace("0X", "0x"); long c; shared.TryGetValue(k, out c); shared[k] = c + d.RawValue; } }
        }
        catch { }

        var gpus = new List<object>();
        foreach (var a in AdapterNames)
        {
            double u = 0; string topEng = "";
            foreach (var kv in util) if (kv.Key.StartsWith(a.Key + "|") && kv.Value > u) { u = kv.Value; topEng = kv.Key.Substring(a.Key.Length + 1); }
            long ded, sh; dedicated.TryGetValue(a.Key, out ded); shared.TryGetValue(a.Key, out sh);
            bool nvidia = a.Value.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0;
            var g = new Dictionary<string, object> {
                { "name", a.Value }, { "util", Math.Round(Math.Min(100, u), 1) }, { "engine", topEng },
                { "dedicated", ded }, { "shared", sh }, { "nvidia", nvidia },
                { "integrated", a.Value.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0 || a.Value.IndexOf("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) >= 0 }
            };
            if (nvidia) { var nv = Nvidia(); if (nv != null) foreach (var kv in nv) g[kv.Key] = kv.Value; }
            gpus.Add(g);
        }
        Gpus = gpus;
    }

    static Dictionary<string, string> EnumAdapters()
    {
        var res = new Dictionary<string, string>();
        try
        {
            var e = new D3DKMT_ENUMADAPTERS2();
            if (D3DKMTEnumAdapters2(ref e) != 0 || e.NumAdapters == 0) return res;
            int sz = Marshal.SizeOf(typeof(D3DKMT_ADAPTERINFO));
            e.pAdapters = Marshal.AllocHGlobal(sz * (int)e.NumAdapters);
            try
            {
                if (D3DKMTEnumAdapters2(ref e) != 0) return res;
                for (int i = 0; i < e.NumAdapters; i++)
                {
                    var ai = (D3DKMT_ADAPTERINFO)Marshal.PtrToStructure(new IntPtr(e.pAdapters.ToInt64() + i * sz), typeof(D3DKMT_ADAPTERINFO));
                    string key = "0x" + ((uint)ai.LuidHigh).ToString("X8") + "_0x" + ai.LuidLow.ToString("X8");
                    string name = null;
                    IntPtr buf = Marshal.AllocHGlobal(2080);
                    try
                    {
                        var q = new D3DKMT_QUERYADAPTERINFO { hAdapter = ai.hAdapter, Type = 8, pPrivateDriverData = buf, PrivateDriverDataSize = 2080 };
                        if (D3DKMTQueryAdapterInfo(ref q) == 0) name = Marshal.PtrToStringUni(buf);
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                    var c = new D3DKMT_CLOSEADAPTER { hAdapter = ai.hAdapter }; D3DKMTCloseAdapter(ref c);
                    if (string.IsNullOrEmpty(name) || name.IndexOf("Basic Render", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (!res.ContainsKey(key)) res[key] = name.Replace("(R)", "").Replace("(TM)", "").Trim();
                }
            }
            finally { Marshal.FreeHGlobal(e.pAdapters); }
        }
        catch { }
        return res;
    }

    // ---- NVIDIA details through NVML (the library nvidia-smi uses); refreshed every 3 s ----
    static bool NvFailed; static IntPtr NvDev;
    static Dictionary<string, object> Nvidia()
    {
        if (NvFailed) return null;
        if ((DateTime.UtcNow - NvAt).TotalSeconds < 3 && NvCache != null) return NvCache;
        NvAt = DateTime.UtcNow;
        try
        {
            if (NvDev == IntPtr.Zero)
            {
                if (nvmlInit_v2() != 0 || nvmlDeviceGetHandleByIndex_v2(0, out NvDev) != 0) { NvFailed = true; return null; }
            }
            var r = new Dictionary<string, object>();
            uint t; if (nvmlDeviceGetTemperature(NvDev, 0, out t) == 0) r["temp"] = (int)t;
            uint mw; if (nvmlDeviceGetPowerUsage(NvDev, out mw) == 0) r["power"] = Math.Round(mw / 1000.0, 1);
            uint mhz; if (nvmlDeviceGetClockInfo(NvDev, 0, out mhz) == 0) r["clock"] = (int)mhz;
            if (nvmlDeviceGetMaxClockInfo(NvDev, 0, out mhz) == 0) r["clockMax"] = (int)mhz;
            NvMem m; if (nvmlDeviceGetMemoryInfo(NvDev, out m) == 0) { r["vramUsed"] = (long)m.used; r["vramTotal"] = (long)m.total; }
            NvUtil u; if (nvmlDeviceGetUtilizationRates(NvDev, out u) == 0) r["nvUtil"] = (int)u.gpu;
            int ps; if (nvmlDeviceGetPerformanceState(NvDev, out ps) == 0) r["pstate"] = "P" + ps;
            uint fan; if (nvmlDeviceGetFanSpeed(NvDev, out fan) == 0) r["fan"] = (int)fan;
            NvCache = r; return r;
        }
        catch { NvFailed = true; return null; }
    }

    // ---- CPU temperature (ACPI thermal zone) and current clock speed ----
    static void SampleCpu()
    {
        if (!CpuInit)
        {
            CpuInit = true;
            try
            {
                CpuPerf = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total"); CpuPerf.NextValue();
                using (var f = new PerformanceCounter("Processor Information", "Processor Frequency", "_Total")) CpuBaseMHz = f.NextValue();
            }
            catch { CpuPerf = null; }
        }
        if (CpuPerf != null && CpuBaseMHz > 0) { Sensors["cpuMHz"] = Math.Round(CpuBaseMHz * CpuPerf.NextValue() / 100.0); Sensors["cpuBaseMHz"] = CpuBaseMHz; }
        double best = double.NaN;
        try
        {
            var tz = new PerformanceCounterCategory("Thermal Zone Information").ReadCategory();
            string key = tz.Contains("High Precision Temperature") ? "High Precision Temperature" : "Temperature";
            foreach (InstanceData d in tz[key].Values)
            {
                double k = key == "Temperature" ? d.RawValue : d.RawValue / 10.0;
                double c = k - 273.15;
                if (c > 5 && c < 125 && (double.IsNaN(best) || c > best)) best = c;
            }
        }
        catch { }
        if (!double.IsNaN(best)) Sensors["cpuTemp"] = Math.Round(best, 1);
    }

    // ---- SSD/HDD health (Windows Storage), refreshed every 60 s ----
    static void SampleDisks()
    {
        var rel = new Dictionary<string, ManagementBaseObject>();
        try
        {
            using (var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_StorageReliabilityCounter"))
                foreach (ManagementBaseObject o in s.Get()) rel[Convert.ToString(o["DeviceId"])] = o;
        }
        catch { }
        var list = new List<object>();
        using (var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DeviceId,FriendlyName,MediaType,BusType,HealthStatus,Size FROM MSFT_PhysicalDisk"))
        {
            foreach (ManagementBaseObject o in s.Get())
            {
                var d = new Dictionary<string, object>();
                string id = Convert.ToString(o["DeviceId"]);
                d["name"] = Convert.ToString(o["FriendlyName"]);
                int mt = Convert.ToInt32(o["MediaType"] ?? 0), bt = Convert.ToInt32(o["BusType"] ?? 0), hs = Convert.ToInt32(o["HealthStatus"] ?? 5);
                d["kind"] = mt == 4 ? "SSD" : mt == 3 ? "HDD" : mt == 5 ? "SCM" : "Disk";
                d["bus"] = bt == 17 ? "NVMe" : bt == 11 ? "SATA" : bt == 7 ? "USB" : bt == 8 ? "RAID" : "";
                d["health"] = hs == 0 ? "Healthy" : hs == 1 ? "Warning" : hs == 2 ? "Unhealthy" : "Unknown";
                d["size"] = Convert.ToInt64(o["Size"] ?? 0L);
                ManagementBaseObject r;
                if (rel.TryGetValue(id, out r))
                {
                    int temp = Convert.ToInt32(r["Temperature"] ?? 0); if (temp > 0) d["temp"] = temp;
                    int tmax = Convert.ToInt32(r["TemperatureMax"] ?? 0); if (tmax > 0) d["tempMax"] = tmax;
                    if (r["Wear"] != null) d["wear"] = Convert.ToInt32(r["Wear"]);
                    if (r["PowerOnHours"] != null) d["hours"] = Convert.ToInt64(r["PowerOnHours"]);
                    long re = Convert.ToInt64(r["ReadErrorsTotal"] ?? 0L), we = Convert.ToInt64(r["WriteErrorsTotal"] ?? 0L);
                    d["errors"] = re + we;
                }
                list.Add(d);
            }
        }
        DiskCache = list;
    }

    // ---- Battery health and live charge/discharge rate ----
    static ManagementBaseObject Wmi1(string cls)
    {
        try { using (var s = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM " + cls)) foreach (ManagementBaseObject o in s.Get()) return o; } catch { }
        return null;
    }
    static void SampleBatteryStatic()
    {
        var d = new Dictionary<string, object>();
        var st = Wmi1("BatteryStaticData"); if (st != null) { d["design"] = Convert.ToInt64(st["DesignedCapacity"] ?? 0L); d["maker"] = Convert.ToString(st["ManufactureName"]); d["model"] = Convert.ToString(st["DeviceName"]); }
        var fc = Wmi1("BatteryFullChargedCapacity"); if (fc != null) d["full"] = Convert.ToInt64(fc["FullChargedCapacity"] ?? 0L);
        var cc = Wmi1("BatteryCycleCount"); if (cc != null) { long c = Convert.ToInt64(cc["CycleCount"] ?? 0L); if (c > 0) d["cycles"] = c; }
        BatStatic = d;
    }
    static void SampleBatteryLive()
    {
        var d = new Dictionary<string, object>();
        var bs = Wmi1("BatteryStatus");
        if (bs != null)
        {
            long cr = Convert.ToInt64(bs["ChargeRate"] ?? 0L), dr = Convert.ToInt64(bs["DischargeRate"] ?? 0L);
            d["rateW"] = Math.Round((cr > 0 ? cr : -dr) / 1000.0, 1);
            d["remain"] = Convert.ToInt64(bs["RemainingCapacity"] ?? 0L);
            d["voltage"] = Math.Round(Convert.ToInt64(bs["Voltage"] ?? 0L) / 1000.0, 2);
        }
        int secs = SystemInformation.PowerStatus.BatteryLifeRemaining;
        if (secs > 0) d["timeLeft"] = secs;
        BatLive = d;
    }

    public static Dictionary<string, object> Battery()
    {
        var d = new Dictionary<string, object>(BatStatic);
        foreach (var kv in BatLive) d[kv.Key] = kv.Value;
        return d;
    }
    public static List<object> Disks() { return DiskCache; }

    // ---- Native ----
    [StructLayout(LayoutKind.Sequential)] struct D3DKMT_ADAPTERINFO { public uint hAdapter; public uint LuidLow; public int LuidHigh; public uint NumOfSources; public int bPrecise; }
    [StructLayout(LayoutKind.Sequential)] struct D3DKMT_ENUMADAPTERS2 { public uint NumAdapters; public IntPtr pAdapters; }
    [StructLayout(LayoutKind.Sequential)] struct D3DKMT_QUERYADAPTERINFO { public uint hAdapter; public int Type; public IntPtr pPrivateDriverData; public uint PrivateDriverDataSize; }
    [StructLayout(LayoutKind.Sequential)] struct D3DKMT_CLOSEADAPTER { public uint hAdapter; }
    [DllImport("gdi32.dll")] static extern int D3DKMTEnumAdapters2(ref D3DKMT_ENUMADAPTERS2 e);
    [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO q);
    [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER c);
    [StructLayout(LayoutKind.Sequential)] struct NvUtil { public uint gpu, memory; }
    [StructLayout(LayoutKind.Sequential)] struct NvMem { public ulong total, free, used; }
    [DllImport("nvml.dll")] static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint idx, out IntPtr dev);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint t);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerUsage(IntPtr dev, out uint mw);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetClockInfo(IntPtr dev, int type, out uint mhz);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetMaxClockInfo(IntPtr dev, int type, out uint mhz);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetMemoryInfo(IntPtr dev, out NvMem m);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out NvUtil u);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPerformanceState(IntPtr dev, out int p);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetFanSpeed(IntPtr dev, out uint f);
}
