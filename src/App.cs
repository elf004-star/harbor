using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Windows.Networking.Connectivity;

namespace Harbor
{
    internal static class App
    {
        internal static readonly string Data = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HarborHotspot");
        internal static readonly string Loader = Path.Combine(Data, "WebView2-1.0.4402.50");
        const string ShowEvent = @"Local\HarborHotspot.Open.2B067AB7";

        [DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr context);

        static byte[] Resource(string name)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            using (var copy = new MemoryStream())
            {
                stream.CopyTo(copy);
                return copy.ToArray();
            }
        }

        public static string Page()
        {
            return Encoding.UTF8.GetString(Resource("index.html"))
                .Replace("/*STYLE*/", Encoding.UTF8.GetString(Resource("style.css")))
                .Replace("/*SCRIPT*/", Encoding.UTF8.GetString(Resource("panel.js")));
        }

        [STAThread]
        static void Main(string[] options)
        {
            // Scheduled maintenance must never signal a running panel or load WebView2.
            if (options.Length == 1 && options[0] == StartupTasks.Watch)
            {
                Environment.ExitCode = Task.Run(() => HotspotWatchdog.Run()).GetAwaiter().GetResult();
                return;
            }
            if (options.Length == 1 && options[0] == StartupTasks.DisableLegacy)
            {
                try { new StartupTasks().DisableLegacyTask(); }
                catch (Exception) { Environment.ExitCode = 1; }
                return;
            }
            bool background = options.Length == 1 && options[0] == StartupTasks.Background;
            SetProcessDpiAwarenessContext(new IntPtr(-4));
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool first;
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent, out first))
            {
                if (!first) { if (!background) show.Set(); return; }
                try
                {
                    Directory.CreateDirectory(Loader);
                    string path = Path.Combine(Loader, "WebView2Loader.dll");
                    byte[] loader = Resource("WebView2Loader.dll");
                    if (!File.Exists(path) || !File.ReadAllBytes(path).SequenceEqual(loader))
                        File.WriteAllBytes(path, loader);
                    AppDomain.CurrentDomain.AssemblyResolve += (sender, args) => {
                        string name = new AssemblyName(args.Name).Name;
                        if (name == "Microsoft.Web.WebView2.Core" || name == "Microsoft.Web.WebView2.WinForms")
                            return Assembly.Load(Resource(name + ".dll"));
                        return null;
                    };
                    Start(show, background);
                }
                catch (Exception ex) { MessageBox.Show(ex.Message, "热点管家", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void Start(EventWaitHandle show, bool background)
        {
            CoreWebView2Environment.SetLoaderDllFolderPath(Loader);
            using (var monitor = new Manager(Data))
            using (var window = new PanelWindow(monitor, show, background))
                Application.Run(window);
        }
    }

    internal sealed class PanelWindow : Form
    {
        readonly Manager manager;
        readonly EventWaitHandle show;
        readonly WebView2 web = new WebView2 { Dock = DockStyle.Fill };
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1000 };
        volatile bool closing;
        bool background;
        bool reading, refreshAgain, ready, notified, watchingNetwork;
        int ticks, networkRefreshQueued;

        public PanelWindow(Manager manager, EventWaitHandle show, bool background)
        {
            this.manager = manager;
            this.show = show;
            this.background = background;
            Text = "热点管家";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            BackColor = Color.FromArgb(245, 247, 249);
            StartPosition = FormStartPosition.Manual;
            Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
            float scale;
            using (var graphics = CreateGraphics()) scale = graphics.DpiX / 96f;
            MinimumSize = new Size((int)(600 * scale), (int)(490 * scale));
            Size = new Size(Math.Min((int)(1200 * scale), area.Width - 30),
                            Math.Min((int)(875 * scale), area.Height - 30));
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
            Controls.Add(web);
            tray.Icon = Icon;
            tray.Text = "热点管家";
            tray.DoubleClick += (s, e) => Restore();
            tray.ContextMenuStrip = new ContextMenuStrip();
            tray.ContextMenuStrip.Items.Add("打开热点管家", null, (s, e) => Restore());
            tray.ContextMenuStrip.Items.Add("退出并解除控制", null, (s, e) => Quit());
            tray.Visible = true;
            Shown += Initialize;
            timer.Tick += (s, e) => {
                if (show.WaitOne(0)) Restore();
                if (ticks++ % 2 == 0) RefreshDevices();
                manager.Tick();
                Send(true, "");
            };
            FormClosing += (s, e) => {
                if (!closing && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    Hide();
                    if (!notified)
                    {
                        tray.ShowBalloonTip(3000, Text, "正在托盘中计量。右键托盘图标可退出并解除控制。", ToolTipIcon.Info);
                        notified = true;
                    }
                    return;
                }
                closing = true;
                if (watchingNetwork) NetworkInformation.NetworkStatusChanged -= NetworkStatusChanged;
                timer.Stop();
                timer.Dispose();
                tray.Visible = false;
                tray.Dispose();
            };
        }

        // Application.Run always shows its main form. In the background, meter without
        // a window and leave WebView2 unloaded until the panel is first opened.
        protected override void SetVisibleCore(bool value)
        {
            if (background)
            {
                background = false;
                if (!IsHandleCreated) CreateHandle();
                StartMetering();
                return;
            }
            base.SetVisibleCore(value);
        }

        void StartMetering()
        {
            if (timer.Enabled) return;
            WatchNetwork();
            RefreshDevices();
            timer.Start();
        }

        void Quit() { closing = true; Close(); }

        void Restore()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            Send(false, "");
        }

        async void Initialize(object sender, EventArgs e)
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(App.Data, "WebView"));
                if (closing) return;
                await web.EnsureCoreWebView2Async(env);
                var core = web.CoreWebView2;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.AreHostObjectsAllowed = false;
                core.NewWindowRequested += (s, args) => args.Handled = true;
                core.NavigationStarting += (s, args) => {
                    if (args.Uri != "about:blank" && !args.Uri.StartsWith("data:text/html")) args.Cancel = true;
                };
                core.WebMessageReceived += Receive;
                core.NavigationCompleted += (s, args) => {
                    ready = args.IsSuccess;
                    if (ready) Send(false, "");
                };
                core.NavigateToString(App.Page());
                StartMetering();
                if (manager.LoadNotice != null)
                    MessageBox.Show(this, manager.LoadNotice, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show("启动面板失败\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                Quit();
            }
        }

        void WatchNetwork()
        {
            try
            {
                NetworkInformation.NetworkStatusChanged += NetworkStatusChanged;
                watchingNetwork = true;
            }
            // The periodic refresh remains available if WinRT notifications are unavailable.
            catch (COMException) { }
            catch (UnauthorizedAccessException) { }
        }

        void NetworkStatusChanged(object sender)
        {
            var change = sender as NetworkStateChangeEventDetails;
            if (closing || (change != null && !change.HasNewTetheringClientCount &&
                !change.HasNewTetheringOperationalState)) return;
            if (Interlocked.Exchange(ref networkRefreshQueued, 1) != 0) return;
            try
            {
                BeginInvoke((Action)(() => {
                    Interlocked.Exchange(ref networkRefreshQueued, 0);
                    RefreshDevices(true);
                }));
            }
            catch (InvalidOperationException)
            {
                Interlocked.Exchange(ref networkRefreshQueued, 0);
            }
        }

        async void RefreshDevices(bool networkChanged = false)
        {
            if (closing) return;
            if (reading)
            {
                refreshAgain |= networkChanged;
                return;
            }
            reading = true;
            try
            {
                do
                {
                    refreshAgain = false;
                    Hotspot current = null;
                    string error = "";
                    string adapter = manager.HotspotAdapterId;
                    try { current = await Task.Run(() => Hotspot.Read(adapter)); }
                    catch (Exception ex) { error = "无法读取热点 · " + ex.Message; }
                    if (closing) return;
                    manager.Sync(current, error);
                    Send(false, "");
                }
                while (refreshAgain && !closing);
            }
            finally { reading = false; }
        }

        void Receive(object sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            int? slotSaveRequest = null;
            int? deviceSaveRequest = null;
            try
            {
                var edit = new JavaScriptSerializer().Deserialize<Edit>(args.WebMessageAsJson);
                if (edit.action == "quit") { BeginInvoke((Action)Quit); return; }
                if (edit.action == "refresh") { RefreshDevices(); return; }
                if (edit.action == "settings")
                {
                    Process.Start(new ProcessStartInfo("ms-settings:network-mobilehotspot") { UseShellExecute = true });
                    return;
                }
                if (edit.action == "readStartup")
                {
                    object result;
                    try { result = new StartupTasks().Read(edit.request); }
                    catch (Exception ex)
                    {
                        result = new { type = "startup", request = edit.request, error = ex.Message };
                    }
                    web.CoreWebView2.PostWebMessageAsJson(new JavaScriptSerializer().Serialize(result));
                    return;
                }
                if (edit.action == "previewSlots")
                {
                    if (!closing && ready)
                        web.CoreWebView2.PostWebMessageAsJson(manager.PreviewSlots(edit));
                    return;
                }
                if (edit.action == "previewFixedIp")
                {
                    if (!closing && ready)
                        web.CoreWebView2.PostWebMessageAsJson(manager.PreviewFixedIp(edit));
                    return;
                }
                if (edit.action == "slots") slotSaveRequest = edit.request;
                if (edit.action == "device") deviceSaveRequest = edit.request;
                manager.Change(edit, () => new StartupTasks().Apply(edit));
                Send(false, "已保存", slotSaveRequest, deviceSaveRequest);
            }
            catch (Exception ex) { Send(false, "保存失败 · " + ex.Message, slotSaveRequest, deviceSaveRequest); }
        }

        void Send(bool sample, string message, int? slotSaveRequest = null, int? deviceSaveRequest = null)
        {
            if (!closing && ready)
                web.CoreWebView2.PostWebMessageAsJson(manager.Snapshot(sample, message, slotSaveRequest, deviceSaveRequest));
        }
    }
}
