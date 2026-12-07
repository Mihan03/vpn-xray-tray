using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace BssTray
{
    // Вымышленное состояние для режима --render. Настоящих VPN, v2rayN и сети здесь нет.
    internal sealed class RenderFixture
    {
        internal List<VpnEntry> Vpn = new List<VpnEntry>();
        internal string VpnKey;
        internal Probe VpnPing;
        internal string VpnPingLabel;
        internal V2rayState Ray = new V2rayState();
        internal string PrimaryId;
        internal List<DomainRule> Domains = new List<DomainRule>();
        internal List<ProxySiteRule> ProxySites = new List<ProxySiteRule>();
        internal List<ConnectedApp> Apps = new List<ConnectedApp>();
        internal bool SystemPacEnabled;
        internal bool RoutingAppsTab;
        internal string Notice;
        internal bool NoticeError;
        internal int FailStreak;
    }

    internal sealed partial class TrayWindow
    {
        internal static readonly string[] RenderPages =
        {
            "home-readme", "home-novpn", "home-error", "vpn", "vpn-empty", "newvpn", "blocks", "apps", "raysettings", "addsub"
        };

        private void LoadFixture(RenderFixture f)
        {
            settings.Domains = f.Domains;
            settings.ProxySites = f.ProxySites ?? new List<ProxySiteRule>();
            settings.EnabledCategories = ProxyCatalog.DefaultCategoryIds();
            settings.SystemPacEnabled = f.SystemPacEnabled;
            settings.ActiveProfileId = f.PrimaryId;
            settings.PrimaryId = f.PrimaryId;
            settings.VpnKey = f.VpnKey;
            settings.V2rayExe = null;
            vpn = f.Vpn;
            selection = WindowsVpn.Selected(vpn, settings.VpnKey);
            vpnPing = f.VpnPing;
            vpnPingLabel = f.VpnPingLabel;
            vpnError = null;
            ray = f.Ray;
            connectedApps = f.Apps ?? new List<ConnectedApp>();
            routingAppsTab = f.RoutingAppsTab;
            lastCheck = DateTime.Today.AddHours(12).AddMinutes(34);
            notice.Set(f.Notice, f.NoticeError);
            blocksNotice.Clear();
            alerts.Reset();
            for (int i = 0; i < f.FailStreak; i++)
                alerts.Update(new CycleInfo { RayRunning = true, RayFailing = true });
        }

        private static Page PageFor(string id)
        {
            return id.StartsWith("home", StringComparison.Ordinal) ? Page.Home :
                id == "vpn" || id == "vpn-empty" ? Page.Vpn : id == "newvpn" ? Page.NewVpn :
                id == "blocks" || id == "apps" ? Page.Blocks : id == "addsub" ? Page.AddSub : Page.RaySettings;
        }

        // DrawToBitmap печатает только дочерние окна, созданные у показанного окна. Поэтому окно показывается
        // за пределами экрана, прозрачным и без активации, и в трее не появляется.
        internal void ShowOffscreen()
        {
            MaximumSize = new Size(10000, 10000);
            Opacity = 0;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Show();
        }

        // Результат проверки реального (не --render) окна: размеры и самый правый видимый элемент.
        internal sealed class LiveLayout
        {
            internal int Dpi, ExpectedClientWidth, ClientWidth, RightEdge;
            internal string RightmostControl;
        }

        // Для --self-test: настоящее окно с реальным DPI монитора (не offscreen-режим --render), но без значка в трее,
        // таймера, сети, журнала и VPN. Показывается за пределами экрана без активации, состояние берётся из тестовых данных.
        internal static LiveLayout MeasureLive(SettingsStore store, string pageId)
        {
            using (var window = new TrayWindow(store, false, false, true))
            {
                window.StartPosition = FormStartPosition.Manual;
                window.Location = new Point(-32000, -32000);
                window.LoadFixture(RenderMode.For(pageId));
                window.page = PageFor(pageId);
                window.Render();
                window.Show();
                for (int i = 0; i < 20; i++) Application.DoEvents();
                var result = new LiveLayout { Dpi = Native.WindowDpi(window.Handle) };
                if (result.Dpi <= 0) result.Dpi = window.dpi;
                result.ExpectedClientWidth = (int)Math.Round(PageWidth * (result.Dpi / 96f));
                result.ClientWidth = window.ClientSize.Width;
                window.RightmostVisible(window, window, ref result.RightEdge, ref result.RightmostControl);
                window.Close();
                return result;
            }
        }

        // Для --self-test: то же настоящее окно за пределами экрана, но пока оно показано, inspect работает в фоновом потоке
        // (клиент UI Automation внутри процесса нельзя запускать в потоке окна). Поток окна всё это время обрабатывает сообщения.
        internal static T InspectLive<T>(SettingsStore store, string pageId, Func<IntPtr, T> inspect)
        {
            using (var window = new TrayWindow(store, false, false, true))
            {
                window.StartPosition = FormStartPosition.Manual;
                window.Location = new Point(-32000, -32000);
                window.LoadFixture(RenderMode.For(pageId));
                window.page = PageFor(pageId);
                window.Render();
                window.Show();
                for (int i = 0; i < 20; i++) Application.DoEvents();
                IntPtr handle = window.Handle;
                var work = System.Threading.Tasks.Task.Run(delegate { return inspect(handle); });
                if (!Pump(delegate { return work.IsCompleted; }, 180000)) throw new TimeoutException("UI Automation check did not finish");
                T result = work.GetAwaiter().GetResult();
                window.Close();
                return result;
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr[] handles, uint milliseconds, uint wakeMask, uint flags);

        // Настоящий цикл сообщений для окна, пока другой поток (или другой процесс) обращается к нему: ждёт сообщение, а не спит,
        // иначе каждый вызов UI Automation ждёт очередного пробуждения и проверка идёт минутами. true, если done стало true до limit.
        private static bool Pump(Func<bool> done, int limit)
        {
            var started = DateTime.UtcNow;
            while (!done())
            {
                if ((DateTime.UtcNow - started).TotalMilliseconds > limit) return false;
                MsgWaitForMultipleObjectsEx(0, null, 5, 0x04FF, 0x0004); // QS_ALLINPUT, MWMO_INPUTAVAILABLE
                Application.DoEvents();
            }
            return true;
        }

        // Для --self-test: порядок Tab на текущей странице. Пустой список — порядок совпадает с порядком чтения (сверху вниз, слева направо).
        internal static List<string> TabOrderProblems(SettingsStore store, string pageId, out string order)
        {
            using (var window = new TrayWindow(store, false, false, true))
            {
                window.StartPosition = FormStartPosition.Manual;
                window.Location = new Point(-32000, -32000);
                window.LoadFixture(RenderMode.For(pageId));
                window.page = PageFor(pageId);
                window.Render();
                window.Show();
                for (int i = 0; i < 20; i++) Application.DoEvents();
                var problems = new List<string>();
                var names = new List<string>();
                int tolerance = window.S(8);
                Control previous = null, current = window.GetNextControl(null, true);
                var seen = new HashSet<Control>();
                Rectangle before = Rectangle.Empty;
                while (current != null && seen.Add(current))
                {
                    if (current.TabStop && current.Visible && current.Enabled && current != window.canvas)
                    {
                        Rectangle now = window.RectangleToClient(current.RectangleToScreen(current.ClientRectangle));
                        string label = current.GetType().Name + " \"" + (string.IsNullOrEmpty(current.AccessibleName) ? current.Text : current.AccessibleName) + "\"";
                        names.Add(label);
                        if (previous != null)
                        {
                            // Переход из левой карточки-колонки в правую карточку того же ряда допустим.
                            bool nextColumnCard = previous.Parent is RoundedPanel && current.Parent is RoundedPanel &&
                                previous.Parent != current.Parent &&
                                Math.Abs(previous.Parent.Top - current.Parent.Top) <= tolerance &&
                                current.Parent.Left > previous.Parent.Left;
                            if (!nextColumnCard && (now.Top < before.Top - tolerance || Math.Abs(now.Top - before.Top) <= tolerance && now.Left < before.Left))
                                problems.Add("Tab goes from " + names[names.Count - 2] + " to " + label + ", which is earlier in reading order");
                        }
                        previous = current;
                        before = now;
                    }
                    current = window.GetNextControl(current, true);
                }
                order = string.Join(" > ", names);
                window.Close();
                return problems;
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);

        // Для --self-test: «Свернуть» (SC_MINIMIZE, как из заголовка окна и системного меню) и любое присвоение
        // WindowState = Minimized (так сворачивают Win+D и Win+M) прячут окно в трей, а не оставляют полоску.
        // Возвращает описание первой ошибки или null.
        internal static string CheckMinimizeToTray(SettingsStore store)
        {
            using (var window = new TrayWindow(store, false, false, true))
            {
                window.StartPosition = FormStartPosition.Manual;
                window.Location = new Point(-32000, -32000);
                window.LoadFixture(RenderMode.For("blocks"));
                window.page = Page.Blocks;
                window.Render();
                window.Show();
                for (int i = 0; i < 20; i++) Application.DoEvents();
                for (int round = 0; round < 2; round++)
                {
                    string how = round == 0 ? "SC_MINIMIZE" : "WindowState = Minimized";
                    if (round == 0) SendMessage(window.Handle, 0x0112, new IntPtr(0xF020), IntPtr.Zero);
                    else window.WindowState = FormWindowState.Minimized;
                    for (int i = 0; i < 30; i++) { Application.DoEvents(); System.Threading.Thread.Sleep(5); }
                    if (window.Visible) return how + ": window is still visible";
                    if (window.WindowState != FormWindowState.Normal) return how + ": WindowState is " + window.WindowState + ", not Normal";
                    if (IsIconic(window.Handle)) return how + ": the native window is still minimized (a caption strip would remain)";
                    window.ShowPanel(Page.Blocks);
                    for (int i = 0; i < 10; i++) Application.DoEvents();
                    if (!window.Visible || window.WindowState != FormWindowState.Normal || IsIconic(window.Handle))
                        return how + ": opening from the tray did not show a normal window";
                    if (window.page != Page.Blocks) return how + ": the current page was lost";
                    if (window.Width != window.S(PageWidth) + (window.Width - window.ClientSize.Width) || window.ClientSize.Width != window.S(PageWidth))
                        return how + ": the restored window changed size";
                }
                Rectangle work = Screen.FromPoint(Cursor.Position).WorkingArea;
                Point anchor = window.AnchorLocation();
                if (anchor.X + window.Width > work.Right || anchor.Y + window.Height > work.Bottom || anchor.X < work.Left || anchor.Y < work.Top)
                    return "the tray anchor position " + anchor + " is outside the working area " + work;
                window.Close();
                return null;
            }
        }

        private void RightmostVisible(Control parent, Control form, ref int edge, ref string name)
        {
            foreach (Control child in parent.Controls)
            {
                if (!child.Visible) continue;
                int right = form.RectangleToClient(child.RectangleToScreen(child.ClientRectangle)).Right;
                if (right > edge) { edge = right; name = child.GetType().Name + " \"" + child.Text + "\""; }
                RightmostVisible(child, form, ref edge, ref name);
            }
        }

        // Рисует страницу целиком (окно растягивается по высоте содержимого, чтобы ничего не обрезалось).
        internal Bitmap CaptureImage(RenderFixture fixture, string pageId, bool dark, float value, out int contentHeight)
        {
            LoadFixture(fixture);
            settings.Dark = dark;
            page = PageFor(pageId);
            blockDraft = "";
            ForceScale(value);
            canvas.AutoScroll = false;
            int bottom = 0;
            foreach (Control child in canvas.Controls) bottom = Math.Max(bottom, child.Bottom);
            int footerHeight = page == Page.Home ? footer.Height : 0;
            contentHeight = bottom + S(16) + footerHeight;
            ClientSize = new Size(S(PageWidth), Math.Max(S(PageHeight), contentHeight));
            PerformLayout();
            var result = new Bitmap(canvas.Width, canvas.Height + footerHeight);
            using (var graphics = Graphics.FromImage(result))
            {
                graphics.Clear(Surface);
                using (var part = new Bitmap(canvas.Width, canvas.Height))
                {
                    canvas.DrawToBitmap(part, new Rectangle(Point.Empty, canvas.Size));
                    graphics.DrawImage(part, 0, 0);
                }
                if (footerHeight > 0)
                    using (var part = new Bitmap(footer.Width, footer.Height))
                    {
                        footer.DrawToBitmap(part, new Rectangle(Point.Empty, footer.Size));
                        graphics.DrawImage(part, 0, canvas.Height);
                    }
            }
            return result;
        }
    }

    // Режим --render <папка>: все страницы в светлой и тёмной теме при масштабе 100, 125 и 150 % в PNG.
    internal static class RenderMode
    {
        internal static readonly float[] Scales = { 1f, 1.25f, 1.5f };

        internal static string FileName(string pageId, bool dark, float scale)
        {
            return pageId + "_" + (dark ? "dark" : "light") + "_" + (int)Math.Round(scale * 100) + ".png";
        }

        internal static List<string> ExpectedFiles()
        {
            var files = new List<string>();
            foreach (string pageId in TrayWindow.RenderPages)
                foreach (bool dark in new[] { false, true })
                    foreach (float scale in Scales)
                        files.Add(FileName(pageId, dark, scale));
            return files;
        }

        private static ProxyTest Passed(params int[] ms)
        {
            return new ProxyTest { Probes = ms.Select(x => new Probe { Status = 200, Ms = x }).ToArray() };
        }

        private static ProxyTest Failed()
        {
            return new ProxyTest { Probes = new[] { new Probe(), new Probe(), new Probe() } };
        }

        private static List<ProxyProfile> Profiles()
        {
            return new List<ProxyProfile>
            {
                new ProxyProfile { Id = "1", Name = "DE-Frankfurt-01", Kind = 5, PingMs = 42, SubName = "Demo Sub", Protocol = "VLESS · Reality" },
                new ProxyProfile { Id = "2", Name = "NL-Amsterdam-02", Kind = 7, PingMs = 84, SubName = "Demo Sub", Protocol = "Hysteria2" },
                new ProxyProfile { Id = "3", Name = "FI-Helsinki", Kind = 6, PingMs = -1, SubName = "Demo Sub", Protocol = "Trojan" }
            };
        }

        private static List<VpnEntry> Windows(bool connected)
        {
            return new List<VpnEntry>
            {
                new VpnEntry { Name = "work-vpn", Connected = connected, DurationMs = connected ? 8040000 : 0 },
                new VpnEntry { Name = "office-kz" }
            };
        }

        private static V2rayState Running(string active, ProxyTest test)
        {
            return new V2rayState
            {
                XrayPath = @"C:\Tools\bin\xray.exe", XrayVersion = "26.5.9", ListenPort = 10808,
                Profiles = Profiles(), ActiveId = active,
                DirectMode = true, CorePid = 4243, ActiveConfirmed = true, RulesReady = true, RulesSaved = true, ActiveTest = test
            };
        }

        private static List<DomainRule> Blocked()
        {
            return new List<DomainRule>
            {
                new DomainRule { Domain = "example.com", Since = new DateTime(2026, 11, 28, 9, 0, 0, DateTimeKind.Utc).ToString("o") },
                new DomainRule { Domain = "news.example.org", Since = new DateTime(2026, 12, 2, 15, 30, 0, DateTimeKind.Utc).ToString("o") }
            };
        }

        private static List<ProxySiteRule> SampleProxySites()
        {
            return new List<ProxySiteRule>
            {
                new ProxySiteRule { Domain = "notion.so", Enabled = true, Since = new DateTime(2026, 11, 28, 9, 0, 0, DateTimeKind.Utc).ToString("o") },
                new ProxySiteRule { Domain = "figma.com", Enabled = true, Since = new DateTime(2026, 12, 2, 15, 30, 0, DateTimeKind.Utc).ToString("o") }
            };
        }

        private static List<ConnectedApp> SampleApps()
        {
            return new List<ConnectedApp>
            {
                new ConnectedApp { Name = "chrome", Connections = 6 },
                new ConnectedApp { Name = "Antigravity", Connections = 4 },
                new ConnectedApp { Name = "Discord", Connections = 2 }
            };
        }

        private static RenderFixture Readme()
        {
            var ray = Running("1", Passed(42, 85, 110));
            return new RenderFixture
            {
                Vpn = Windows(true), VpnKey = "user:work-vpn", VpnPing = new Probe { Status = 200, Ms = 24 }, VpnPingLabel = "шлюз VPN",
                Ray = ray, PrimaryId = "1",
                Domains = Blocked(), ProxySites = SampleProxySites(), Apps = SampleApps(), SystemPacEnabled = true
            };
        }

        private static RenderFixture AppsView()
        {
            var f = Readme();
            f.RoutingAppsTab = true;
            return f;
        }

        private static RenderFixture NoVpn()
        {
            var ray = Running("1", Passed(42, 85, 110));
            return new RenderFixture
            {
                VpnKey = null, Ray = ray, PrimaryId = "1", Domains = Blocked(), ProxySites = SampleProxySites()
            };
        }

        private static RenderFixture Error()
        {
            var ray = Running("2", Failed());
            return new RenderFixture
            {
                Vpn = Windows(false), VpnKey = "user:work-vpn", Ray = ray,
                PrimaryId = "2", Domains = Blocked(), ProxySites = SampleProxySites(), FailStreak = 3,
                Notice = Messages.RasError(809, "подключить VPN"), NoticeError = true
            };
        }

        internal static RenderFixture For(string pageId)
        {
            if (pageId == "home-novpn" || pageId == "vpn-empty") return NoVpn();
            if (pageId == "home-error") return Error();
            if (pageId == "apps") return AppsView();
            return Readme();
        }

        // Возвращает имена записанных файлов. Реальные VPN, v2rayN и сеть не затрагиваются: окно получает готовое состояние.
        internal static List<string> Run(string folder)
        {
            folder = Path.GetFullPath(folder);
            Directory.CreateDirectory(folder);
            string root = Path.Combine(Path.GetTempPath(), "BssTray-Render-" + Guid.NewGuid().ToString("N"));
            var written = new List<string>();
            var report = new StringBuilder();
            try
            {
                using (var window = new TrayWindow(new SettingsStore(root), false, true))
                {
                    window.ShowOffscreen();
                    foreach (string pageId in TrayWindow.RenderPages)
                        foreach (bool dark in new[] { false, true })
                            foreach (float scale in Scales)
                            {
                                int content;
                                using (var image = window.CaptureImage(For(pageId), pageId, dark, scale, out content))
                                {
                                    string name = FileName(pageId, dark, scale);
                                    image.Save(Path.Combine(folder, name), ImageFormat.Png);
                                    written.Add(name);
                                    report.AppendLine(name + "  " + image.Width + "x" + image.Height + "  content=" + content);
                                }
                            }
                }
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
            File.WriteAllText(Path.Combine(folder, "render.txt"), report.ToString(), AtomicFile.Utf8);
            return written;
        }
    }
}
