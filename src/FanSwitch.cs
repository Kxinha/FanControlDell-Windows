// FanSwitch - portable tray control for the Dell fan override (FanCtrlOvrd).
//
// The setting chooses WHO controls fan speed, not whether the fan spins:
//   Enabled  -> forced full speed
//   Disabled -> firmware curve takes over
// There is no "off" state and no percentage; the BIOS exposes only these two.
//
// Portability: cctk.exe is located at runtime instead of being hard-coded, and
// FanCtrlOvrd support is probed at startup, because option availability varies
// per model even within Dell (this machine rejects ThermalManagement and
// FanSpeed while accepting FanCtrlOvrd).
//
// Threading: cctk takes 7-10 s per call and the Dell WMI provider up to 4 s.
// All of it runs on a worker thread; the UI timer only reads cached state.

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Management;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("FanSwitch")]
[assembly: AssemblyVersion("1.1.0.0")]

namespace FanSwitch
{
    internal enum FanState { Checking, Full, Automatic, Unsupported, NoCctk, NoAdmin, Error }

    internal static class Program
    {
        private const string TaskName = "FanSwitch";

        private static NotifyIcon _tray;
        private static ContextMenuStrip _menu;
        private static ToolStripMenuItem _miStatus, _miFull, _miAuto, _miStartup, _miUpdate, _miExit;
        private static Icon _icoFull, _icoAuto, _icoBusy, _icoError;

        private static string _cctk;
        private static readonly object _lock = new object();
        private static FanState _state = FanState.Checking;
        private static int _rpm = -1, _temp = -1;
        private static bool _busy;
        private static string _request;
        private static volatile bool _quit;

        [STAThread]
        private static int Main(string[] args)
        {
            // Headless: update the exe and leave. 0 = updated, 2 = already current, 1 = failed.
            if (args.Length == 1 && args[0] == "--update")
            {
                try { return InstallUpdate() != null ? 0 : 2; }
                catch { return 1; }
            }
            new Thread(CleanOldExe) { IsBackground = true }.Start();

            Application.EnableVisualStyles();

            _cctk = LocateCctk();

            _icoFull  = BuildIcon(Color.FromArgb(80, 220, 120));
            _icoAuto  = BuildIcon(Color.FromArgb(95, 170, 240));
            _icoBusy  = BuildIcon(Color.FromArgb(240, 182, 72));
            _icoError = BuildIcon(Color.FromArgb(240, 94, 86));

            BuildMenu();

            _tray = new NotifyIcon
            {
                Icon = _icoAuto,
                Text = "FanSwitch",
                ContextMenuStrip = _menu,
                Visible = true
            };
            _tray.MouseDoubleClick += (s, e) =>
            {
                lock (_lock)
                {
                    if (_busy) return;
                    if (_state == FanState.Full) _request = "Disabled";
                    else if (_state == FanState.Automatic) _request = "Enabled";
                    else return;
                }
                Notify();
            };

            // Optimistic first paint from the saved preference so the icon is
            // right immediately; the worker confirms against the BIOS after.
            string saved = ReadPreference();
            if (saved == "Enabled") _state = FanState.Full;
            else if (saved == "Disabled") _state = FanState.Automatic;

            new Thread(Worker) { IsBackground = true }.Start();

            // Fully qualified: System.Threading is also imported and both
            // namespaces define a Timer.
            var timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += (s, e) => UpdateUi();
            timer.Start();

            UpdateUi();
            Application.Run();

            _quit = true;
            _tray.Visible = false;
            _tray.Dispose();
            return 0;
        }

        // ---------- locating cctk ----------

        private static string LocateCctk()
        {
            string[] candidates =
            {
                @"C:\Program Files (x86)\Dell\Command Configure\X86_64\cctk.exe",
                @"C:\Program Files\Dell\Command Configure\X86_64\cctk.exe",
                @"C:\Program Files (x86)\Dell\Command Configure\X86\cctk.exe",
                @"C:\Program Files\Dell\Command Configure\X86\cctk.exe"
            };
            foreach (string c in candidates)
                if (File.Exists(c)) return c;

            // Fall back to a shallow scan of the Dell folders; a full recursive
            // walk of Program Files would be far too slow at startup.
            foreach (string root in new[] { @"C:\Program Files (x86)\Dell", @"C:\Program Files\Dell" })
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    string[] hits = Directory.GetFiles(root, "cctk.exe", SearchOption.AllDirectories);
                    if (hits.Length > 0) return hits[0];
                }
                catch { }
            }
            return null;
        }

        // ---------- cctk ----------

        private static string RunCctk(string args)
        {
            var psi = new ProcessStartInfo(_cctk, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using (var p = Process.Start(psi))
            {
                string outp = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                if (!p.WaitForExit(60000)) { try { p.Kill(); } catch { } return null; }
                return outp;
            }
        }

        private static FanState ReadState()
        {
            if (_cctk == null) return FanState.NoCctk;
            string r;
            try { r = RunCctk("--FanCtrlOvrd"); }
            catch { return FanState.Error; }
            if (r == null) return FanState.Error;

            if (r.IndexOf("privileges required", StringComparison.OrdinalIgnoreCase) >= 0) return FanState.NoAdmin;
            if (r.IndexOf("not available", StringComparison.OrdinalIgnoreCase) >= 0 ||
                r.IndexOf("cannot be configured", StringComparison.OrdinalIgnoreCase) >= 0) return FanState.Unsupported;
            if (r.IndexOf("Enabled", StringComparison.OrdinalIgnoreCase) >= 0) return FanState.Full;
            if (r.IndexOf("Disabled", StringComparison.OrdinalIgnoreCase) >= 0) return FanState.Automatic;
            return FanState.Error;
        }

        // ---------- sensors (optional; needs Dell Command Monitor) ----------

        private static void ReadSensors()
        {
            try
            {
                var scope = new ManagementScope(@"root\dcim\sysman");
                var query = new ObjectQuery("SELECT ElementName, CurrentReading FROM DCIM_NumericSensor");
                using (var searcher = new ManagementObjectSearcher(scope, query))
                foreach (ManagementObject mo in searcher.Get())
                {
                    string name = Convert.ToString(mo["ElementName"]);
                    if (name == null) continue;
                    int val;
                    try { val = Convert.ToInt32(mo["CurrentReading"]); } catch { continue; }
                    if (name.IndexOf("CPU Fan", StringComparison.OrdinalIgnoreCase) >= 0) _rpm = val;
                    else if (name.IndexOf("CPU Thermal", StringComparison.OrdinalIgnoreCase) >= 0) _temp = val;
                }
            }
            catch { }
        }

        // ---------- worker ----------

        private static void Worker()
        {
            ReadSensors();
            FanState actual = ReadState();
            lock (_lock) { if (actual != FanState.Error) _state = actual; }

            DateTime lastSensor = DateTime.Now;

            while (!_quit)
            {
                string req = null;
                lock (_lock)
                {
                    if (_request != null) { req = _request; _request = null; _busy = true; }
                }

                if (req != null)
                {
                    FanState result;
                    try
                    {
                        // The write must be verified. cctk exits 0 even when it
                        // refuses (BIOS setup password, unsupported option), so
                        // trusting the call would report a change that never
                        // happened.
                        string outp = RunCctk("--FanCtrlOvrd=" + req) ?? "";

                        if (outp.IndexOf("privileges required", StringComparison.OrdinalIgnoreCase) >= 0)
                            result = FanState.NoAdmin;
                        else if (outp.IndexOf("not available", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 outp.IndexOf("cannot be configured", StringComparison.OrdinalIgnoreCase) >= 0)
                            result = FanState.Unsupported;
                        else if (outp.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0)
                            result = FanState.Error;   // BIOS setup password set
                        else if (outp.IndexOf(req, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            WritePreference(req);
                            result = req == "Enabled" ? FanState.Full : FanState.Automatic;
                        }
                        else result = FanState.Error;
                    }
                    catch { result = FanState.Error; }

                    lock (_lock) { _state = result; _busy = false; }
                    ReadSensors();
                    lastSensor = DateTime.Now;
                }

                if ((DateTime.Now - lastSensor).TotalSeconds >= 5)
                {
                    ReadSensors();
                    lastSensor = DateTime.Now;
                }

                Thread.Sleep(250);
            }
        }

        // ---------- preference ----------
        // Kept in ProgramData because the "Manter desempenho maximo" scheduled
        // task runs as SYSTEM and reads it at boot to honour this choice.

        private static string PreferencePath
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FanSwitch");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "preference.txt");
            }
        }

        private static string ReadPreference()
        {
            try { return File.Exists(PreferencePath) ? File.ReadAllText(PreferencePath).Trim() : null; }
            catch { return null; }
        }

        private static void WritePreference(string value)
        {
            try { File.WriteAllText(PreferencePath, value); } catch { }
        }

        // ---------- start with Windows ----------
        // A scheduled task, not a Run key: the app needs elevation, and a Run
        // key entry would start it without a token and leave cctk unusable.

        private static bool StartupEnabled()
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", "/Query /TN \"" + TaskName + "\"")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    return p.ExitCode == 0;
                }
            }
            catch { return false; }
        }

        private static void SetStartup(bool enable)
        {
            string exe = Application.ExecutablePath;
            string args = enable
                ? string.Format("/Create /TN \"{0}\" /TR \"\\\"{1}\\\"\" /SC ONLOGON /RL HIGHEST /F", TaskName, exe)
                : string.Format("/Delete /TN \"{0}\" /F", TaskName);
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                }
            }
            catch { }
        }

        // ---------- update ----------
        // Downloads FanSwitch.exe from the latest GitHub release, checks it
        // against the release's SHA256SUMS and swaps it in. Windows does not let
        // a running exe be overwritten, but it does let it be renamed, so the
        // old one becomes FanSwitch.exe.old and is deleted on the next start.

        private const string Repo = "Kxinha/FanControlDell-Windows";

        private static Version CurrentVersion
        {
            get
            {
                Version v = typeof(Program).Assembly.GetName().Version;
                return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
            }
        }

        private sealed class UpdateClient : WebClient
        {
            protected override WebRequest GetWebRequest(Uri address)
            {
                WebRequest r = base.GetWebRequest(address);
                r.Timeout = 60000;
                var http = r as HttpWebRequest;
                if (http != null) http.UserAgent = "FanSwitch-updater";
                return r;
            }
        }

        // Returns the installed version, or null when already up to date.
        private static string InstallUpdate()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string exe = Application.ExecutablePath;
            string fresh = exe + ".new", old = exe + ".old";
            using (var web = new UpdateClient())
            {
                string json = web.DownloadString("https://api.github.com/repos/" + Repo + "/releases/latest");
                Match m = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"v(\\d+\\.\\d+\\.\\d+)\"");
                if (!m.Success) throw new Exception("The latest release could not be read.");
                string latest = m.Groups[1].Value;
                if (new Version(latest) <= CurrentVersion) return null;

                string root = "https://github.com/" + Repo + "/releases/download/v" + latest + "/";
                string sums = web.DownloadString(root + "SHA256SUMS");
                Match h = Regex.Match(sums, "^([0-9a-fA-F]{64}) [ *]FanSwitch\\.exe\\s*$", RegexOptions.Multiline);
                if (!h.Success) throw new Exception("The release has no checksum for FanSwitch.exe.");

                byte[] data = web.DownloadData(root + "FanSwitch.exe");
                string hash;
                using (var sha = SHA256.Create())
                    hash = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
                if (!hash.Equals(h.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("The downloaded file does not match its checksum.");

                File.WriteAllBytes(fresh, data);
                if (File.Exists(old)) File.Delete(old);
                File.Move(exe, old);
                try { File.Move(fresh, exe); }
                catch { File.Move(old, exe); throw; }
                return latest;
            }
        }

        private static void RestoreOld()
        {
            string exe = Application.ExecutablePath;
            if (!File.Exists(exe + ".old")) return;
            if (File.Exists(exe)) File.Delete(exe);
            File.Move(exe + ".old", exe);
        }

        private static void StartUpdate()
        {
            lock (_lock) { if (_busy) return; }
            _miUpdate.Enabled = false;
            _miUpdate.Text = "Updating...";
            new Thread(() =>
            {
                string installed = null, error = null;
                try { installed = InstallUpdate(); }
                catch (Exception e) { error = e.Message; }
                _menu.BeginInvoke((MethodInvoker)(() => UpdateDone(installed, error)));
            }) { IsBackground = true }.Start();
        }

        private static void UpdateDone(string installed, string error)
        {
            _miUpdate.Enabled = true;
            _miUpdate.Text = "Check for updates";
            if (error == null && installed != null)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = false });
                    _quit = true;
                    Application.Exit();
                    return;
                }
                catch (Exception e)
                {
                    // The new file is blocked (antivirus, company policy): keep the old one.
                    error = e.Message;
                    try { RestoreOld(); } catch { }
                }
            }
            if (error != null)
                _tray.ShowBalloonTip(5000, "FanSwitch", "The update was not installed. " + error, ToolTipIcon.Error);
            else
                _tray.ShowBalloonTip(3000, "FanSwitch", "You already have the latest version (" + CurrentVersion + ").", ToolTipIcon.Info);
        }

        // The previous exe may still be closing when this one starts.
        private static void CleanOldExe()
        {
            string old = Application.ExecutablePath + ".old";
            for (int i = 0; i < 10 && File.Exists(old); i++)
            {
                try { File.Delete(old); } catch { Thread.Sleep(1000); }
            }
        }

        // ---------- icon ----------

        private static Icon BuildIcon(Color color)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                using (var brush = new SolidBrush(color))
                using (var pen = new Pen(color, 2.5f))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    g.DrawEllipse(pen, 2, 2, 27, 27);

                    GraphicsState st = g.Save();
                    g.TranslateTransform(16, 16);
                    for (int i = 0; i < 3; i++)
                    {
                        g.RotateTransform(120);
                        g.FillEllipse(brush, -3.5f, -12.5f, 8f, 10f);
                    }
                    g.Restore(st);
                    g.FillEllipse(brush, 13, 13, 6, 6);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        // ---------- ui ----------

        private static void BuildMenu()
        {
            _miStatus  = new ToolStripMenuItem("Checking...") { Enabled = false };
            _miFull    = new ToolStripMenuItem("Full speed");
            _miAuto    = new ToolStripMenuItem("Automatic  (BIOS controlled)");
            _miStartup = new ToolStripMenuItem("Start with Windows");
            _miExit    = new ToolStripMenuItem("Exit");

            _miFull.Click += (s, e) => { lock (_lock) { if (!_busy) _request = "Enabled"; } Notify(); };
            _miAuto.Click += (s, e) => { lock (_lock) { if (!_busy) _request = "Disabled"; } Notify(); };

            _miStartup.Click += (s, e) =>
            {
                bool enable = !_miStartup.Checked;
                SetStartup(enable);
                _miStartup.Checked = StartupEnabled();
                _tray.ShowBalloonTip(3000, "FanSwitch",
                    _miStartup.Checked ? "FanSwitch will start with Windows."
                                       : "FanSwitch will no longer start with Windows.",
                    ToolTipIcon.Info);
            };

            _miUpdate = new ToolStripMenuItem("Check for updates");
            _miUpdate.Click += (s, e) => StartUpdate();

            _miExit.Click += (s, e) => { _quit = true; Application.Exit(); };

            _menu = new ContextMenuStrip();
            _menu.Items.AddRange(new ToolStripItem[]
            {
                _miStatus,
                new ToolStripSeparator(),
                _miFull,
                _miAuto,
                new ToolStripSeparator(),
                _miStartup,
                _miUpdate,
                new ToolStripSeparator(),
                _miExit
            });

            _miStartup.Checked = StartupEnabled();
        }

        private static void Notify()
        {
            UpdateUi();
            _tray.ShowBalloonTip(3000, "FanSwitch",
                "Applying to BIOS, this takes about 10 seconds.", ToolTipIcon.Info);
        }

        private static void UpdateUi()
        {
            FanState state; bool busy; int rpm, temp;
            lock (_lock) { state = _state; busy = _busy; rpm = _rpm; temp = _temp; }

            string reading = rpm > 0
                ? rpm + " RPM, " + (temp > 0 ? temp + " C" : "-")
                : "no sensor data";

            if (busy)
            {
                _tray.Icon = _icoBusy;
                _tray.Text = "FanSwitch - applying...";
                _miStatus.Text = "Applying to BIOS (~10s)";
                _miFull.Enabled = _miAuto.Enabled = false;
                return;
            }

            switch (state)
            {
                case FanState.Full:
                    _tray.Icon = _icoFull;
                    _tray.Text = Trim("Fan: full speed\n" + reading);
                    _miStatus.Text = "Full speed - " + reading;
                    _miFull.Checked = true; _miAuto.Checked = false;
                    _miFull.Enabled = false; _miAuto.Enabled = true;
                    break;

                case FanState.Automatic:
                    _tray.Icon = _icoAuto;
                    _tray.Text = Trim("Fan: automatic\n" + reading);
                    _miStatus.Text = "Automatic - " + reading;
                    _miFull.Checked = false; _miAuto.Checked = true;
                    _miFull.Enabled = true; _miAuto.Enabled = false;
                    break;

                case FanState.Checking:
                    _tray.Icon = _icoBusy;
                    _tray.Text = "FanSwitch - reading BIOS";
                    _miStatus.Text = "Reading BIOS...";
                    _miFull.Enabled = _miAuto.Enabled = false;
                    break;

                case FanState.Unsupported:
                    _tray.Icon = _icoError;
                    _tray.Text = "FanSwitch - not supported on this model";
                    _miStatus.Text = "This BIOS does not expose FanCtrlOvrd";
                    _miFull.Enabled = _miAuto.Enabled = false;
                    break;

                case FanState.NoAdmin:
                    _tray.Icon = _icoError;
                    _tray.Text = "FanSwitch - administrator rights required";
                    _miStatus.Text = "Administrator rights required";
                    _miFull.Enabled = _miAuto.Enabled = false;
                    break;

                case FanState.NoCctk:
                    _tray.Icon = _icoError;
                    _tray.Text = "FanSwitch - cctk.exe not found";
                    _miStatus.Text = "Dell Command Configure not installed";
                    _miFull.Enabled = _miAuto.Enabled = false;
                    break;

                default:
                    _tray.Icon = _icoError;
                    _tray.Text = "FanSwitch - BIOS access failed";
                    _miStatus.Text = "BIOS access failed";
                    _miFull.Enabled = _miAuto.Enabled = true;
                    break;
            }
        }

        // NotifyIcon.Text throws above 63 characters.
        private static string Trim(string s)
        {
            return s.Length > 62 ? s.Substring(0, 62) : s;
        }
    }
}
