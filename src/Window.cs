using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace BssTray
{
    internal sealed partial class TrayWindow : Form
    {
        private const int PageWidth = 480;
        private const int PageHeight = 596;
        private const int LeftEdge = 16;
        private const int ContentWidth = 448;
        private const int CardWidth = 218;
        private const int WmDpiChanged = 0x02E0;
        private const int WmSize = 0x0005, WmSysCommand = 0x0112, ScMinimize = 0xF020, SizeMinimized = 1;
        private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
        private readonly SettingsStore store;
        private readonly AppLog log;
        private readonly Settings settings;
        private readonly bool offscreen;
        // Тестовое окно для --self-test: настоящая раскладка и DPI, но без значка в трее, таймера, сети и журнала.
        private readonly bool probe;
        private bool Silent { get { return offscreen || probe; } }
        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip vpnMenu;
        private readonly ContextMenuStrip rayMenu;
        private readonly ToolTip hints;
        private readonly Timer timer;
        private readonly Panel canvas;
        private readonly Label footer;
        private readonly Dictionary<string, Font> fonts = new Dictionary<string, Font>();
        private readonly NoticeSlot notice = new NoticeSlot();
        private readonly NoticeSlot blocksNotice = new NoticeSlot();
        private readonly AlertTracker alerts = new AlertTracker();
        private float scale = 1f;
        private bool scaleForced;
        private int dpi = 96;
        private ToolStripProfessionalRenderer menuRenderer;
        private bool menuRendererDark;
        private bool? titleDark;
        private bool? scrollbarsDark;
        private Page page = Page.Home;
        private List<VpnEntry> vpn = new List<VpnEntry>();
        private VpnEntry selection;
        private string manualVpnKey;
        private string lastConnectedVpnKey;
        private string vpnError;
        private Probe vpnPing;
        private string vpnPingLabel;
        private V2rayState ray = new V2rayState();
        private DateTime lastCheck;
        private bool refreshing;
        private bool refreshAgain;
        private bool forceAgain;
        private readonly DirectCore directCore;
        private readonly SubscriptionStore subs;
        private readonly RfDomainStore rfStore;
        private readonly PacServer pacServer = new PacServer();
        private readonly UsageStore usage;
        private List<ConnectedApp> connectedApps = new List<ConnectedApp>();
        private bool routingAppsTab;
        private Dictionary<string, int> pingCache;
        private string pingCacheFor;
        private System.Threading.CancellationTokenSource pingCancel;
        private bool pickerAliveOnly;
        private bool pickerFrequentOnly;
        private ProfileSort pickerSort = ProfileSort.Ping;
        private bool processing;
        private string busyLabel;
        private string rayActivity;
        private string rayTargetId;
        private string addSubDraft = "";
        private bool? lastRayOn;
        private bool? lastVpnOn;
        private bool quitting;
        private string blockDraft = "";
        private InputField blockInput;
        private DateTime lastAppsCheck;
        private Icon trayIcon;

        private enum Page { Home, Vpn, NewVpn, Blocks, RaySettings, AddSub, CoreSettings }

        internal TrayWindow(SettingsStore store, bool hidden, bool offscreen = false, bool probe = false)
        {
            this.store = store;
            this.offscreen = offscreen;
            this.probe = probe;
            log = store.Log;
            directCore = new DirectCore(Silent ? null : Path.Combine(store.Root, "direct-core.json"));
            subs = new SubscriptionStore(store.Root, !Silent);
            rfStore = new RfDomainStore(store.Root, !Silent);
            usage = new UsageStore(store.Root, !Silent);
            string brokenFile;
            settings = store.LoadOrRecover(out brokenFile);
            if (settings.EnabledCategories == null) settings.EnabledCategories = ProxyCatalog.DefaultCategoryIds();
            if (settings.ProxySites == null) settings.ProxySites = new List<ProxySiteRule>();
            if (!Silent)
                log.Write("Запуск приложения. Windows " + Environment.OSVersion.Version + ", параметры: " +
                    (hidden ? "--hidden" : "обычный запуск"));
            if (brokenFile != null)
            {
                notice.Set("Файл настроек был повреждён, приложение запущено с настройками по умолчанию. Старый файл сохранён как " +
                    Path.GetFileName(brokenFile) + " в папке " + store.Root + ".", true);
                log.Write("Восстановление настроек: повреждённый settings.json перенесён в " + brokenFile);
            }
            // До создания handle DeviceDpi даёт системный DPI, а не DPI монитора, где откроется окно.
            // Берём DPI монитора под курсором (там же окно будет привязано к краю экрана).
            int monitorDpi = Native.MonitorDpiAt(Cursor.Position);
            dpi = monitorDpi > 0 ? monitorDpi : Math.Max(96, DeviceDpi);
            scale = dpi / 96f;
            Text = "VPN и Xray";
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            Font = Typeface(9);
            ClientSize = new Size(S(PageWidth), FullHeight());
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
            if (!Silent) SetAnchorPosition();

            canvas = new CanvasPanel { Dock = DockStyle.Fill, AutoScroll = true };
            canvas.HandleCreated += delegate { SyncTheme(); };
            footer = new TextLabel
            {
                Dock = DockStyle.Bottom, Height = S(42), Font = Typeface(10), TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(S(LeftEdge + 4), 0, 0, 0)
            };
            Controls.Add(canvas);
            Controls.Add(footer);
            hints = new ToolTip { AutoPopDelay = 9000, InitialDelay = 400, ReshowDelay = 100, OwnerDraw = true };
            hints.Popup += delegate(object sender, PopupEventArgs e)
            {
                string text = hints.GetToolTip(e.AssociatedControl);
                Size size = TextRenderer.MeasureText(text, Typeface(9), new Size(S(340), 0),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                e.ToolTipSize = new Size(size.Width + S(16), size.Height + S(12));
            };
            hints.Draw += delegate(object sender, DrawToolTipEventArgs e)
            {
                using (var fill = new SolidBrush(ColorOf("#f7f7f7", "#3a3a3a")))
                    e.Graphics.FillRectangle(fill, e.Bounds);
                using (var pen = new Pen(FieldBorder))
                    e.Graphics.DrawRectangle(pen, 0, 0, e.Bounds.Width - 1, e.Bounds.Height - 1);
                TextRenderer.DrawText(e.Graphics, e.ToolTipText, Typeface(9),
                    new Rectangle(S(8), S(6), e.Bounds.Width - S(16), e.Bounds.Height - S(12)), Ink,
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            };

            if (!Silent) V2rayProcess.Log = log.Write;
            tray = new NotifyIcon { Text = Text, Icon = Icon, Visible = !Silent };
            vpnMenu = new ContextMenuStrip();
            rayMenu = new ContextMenuStrip();
            var trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add("Открыть", null, delegate { ShowPanel(Page.Home); });
            trayMenu.Items.Add("Проверить сейчас", null, delegate { RefreshAsync(true); });
            var quickServers = new ToolStripMenuItem("Серверы Xray");
            trayMenu.Items.Add(quickServers);
            trayMenu.Items.Add("Подписки и серверы", null, delegate { ShowPanel(Page.RaySettings); });
            trayMenu.Items.Add("Windows VPN", null, delegate { ShowPanel(Page.Vpn); });
            trayMenu.Items.Add("Сайты через прокси", null, delegate { ShowPanel(Page.Blocks); });
            trayMenu.Items.Add(new ToolStripSeparator());
            var autostart = new ToolStripMenuItem("Запускать вместе с Windows");
            autostart.Click += delegate { ToggleAutostart(autostart); };
            trayMenu.Items.Add(autostart);
            trayMenu.Items.Add("Открыть журнал", null, delegate { OpenLog(); });
            trayMenu.Opening += delegate
            {
                ShowAutostart(autostart);
                PopulateQuickServersMenu(quickServers);
            };
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("Выход", null, delegate { BeginInvoke(new MethodInvoker(ExitTray)); });
            tray.ContextMenuStrip = trayMenu;
            tray.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) ShowPanel(Page.Home);
            };
            // Нажатие на всплывающее уведомление открывает окно.
            tray.BalloonTipClicked += delegate { ShowPanel(Page.Home); };

            timer = new Timer { Interval = 1000 };
            timer.Tick += delegate
            {
                if (!refreshing && DateTime.Now - lastCheck >= TimeSpan.FromSeconds(30)) RefreshAsync(false, true);
                if ((page == Page.Blocks || page == Page.Home) && DateTime.UtcNow - lastAppsCheck >= TimeSpan.FromSeconds(3))
                {
                    lastAppsCheck = DateTime.UtcNow;
                    RefreshConnectedApps();
                }
                ExpireNotices();
            };
            Shown += delegate
            {
                if (Silent) return;
                if (hidden) Hide();
                try { Autostart.Refresh(Autostart.RunKey, Application.ExecutablePath); }
                catch (Exception ex) { if (!Autostart.IsRegistryFailure(ex)) throw; }
                SyncSystemPac();
                TryAutoStartAndRefresh();
                timer.Start();
            };
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (!quitting && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    Hide();
                }
            };
            FormClosed += delegate
            {
                CancelPing();
                if (!Silent && quitting) WindowsPac.DisableOwn(PacBackupPath);
                pacServer.Dispose();
                directCore.Dispose();
                if (!Silent) usage.Flush(true);
                timer.Dispose();
                hints.Dispose();
                tray.Visible = false;
                tray.ContextMenuStrip = null;
                tray.Dispose();
                trayMenu.Dispose();
                vpnMenu.Dispose();
                rayMenu.Dispose();
                if (trayIcon != null) trayIcon.Dispose();
                foreach (var font in fonts.Values) font.Dispose();
            };
            KeyPreview = true;
            KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.F5) { RefreshAsync(true); e.Handled = true; }
                if (e.KeyCode == Keys.Escape && !processing)
                {
                    if (page == Page.Home) Hide();
                    else if (page == Page.NewVpn) Navigate(Page.Vpn);
                    else if (page == Page.AddSub || page == Page.CoreSettings) Navigate(Page.RaySettings);
                    else Navigate(Page.Home);
                    e.Handled = true;
                }
            };
            Render();
        }

        // Высота окна при текущем масштабе: 672 пункта, но не выше рабочей области экрана.
        private int FullHeight()
        {
            if (offscreen) return S(PageHeight);
            return Math.Min(S(PageHeight), Screen.FromPoint(Cursor.Position).WorkingArea.Height - S(54));
        }

        // Масштаб = DPI / 96. Позже его можно пересчитать при переносе окна на другой монитор.
        private void ApplyScale(float value)
        {
            scale = value;
            Font = Typeface(9);
            footer.Font = Typeface(10);
            footer.Height = S(42);
            footer.Padding = new Padding(S(LeftEdge + 4), 0, 0, 0);
            ClientSize = new Size(S(PageWidth), FullHeight());
            Render();
        }

        // Для режима --render: масштаб задаётся явно, DPI монитора игнорируется.
        internal void ForceScale(float value)
        {
            scaleForced = true;
            ApplyScale(value);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (offscreen) return;
            titleDark = null;
            SyncTheme();
            // Размер, заданный во время создания handle, WinForms перезаписывает. Поэтому пересчёт откладывается.
            if (!scaleForced && (ActualDpi() != dpi || Math.Abs(scale - dpi / 96f) > 0.001f))
                BeginInvoke(new MethodInvoker(EnsureScale));
        }

        // DPI, который Windows назначила окну (0, если handle ещё нет или Windows не умеет отвечать).
        private int ActualDpi()
        {
            return IsHandleCreated ? Native.WindowDpi(Handle) : 0;
        }

        // Приводит масштаб и размер окна к тому, что Windows назначила окну; можно вызывать сколько угодно раз.
        private void EnsureScale()
        {
            if (IsDisposed || !IsHandleCreated || scaleForced || offscreen) return;
            int actual = ActualDpi();
            if (actual > 0) dpi = actual;
            if (Math.Abs(scale - dpi / 96f) > 0.001f) ApplyScale(dpi / 96f);
            if (ClientSize.Width != S(PageWidth))
                ClientSize = new Size(S(PageWidth), FullHeight());
            if (!Silent) SetAnchorPosition();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // Последняя проверка: после показа размер должен соответствовать масштабу, а окно не должно вылезать за экран.
            EnsureScale();
        }

        protected override void WndProc(ref Message m)
        {
            // «Свернуть» в заголовке и системном меню: у окна нет кнопки на панели задач, поэтому свёрнутое окно превратилось бы
            // в мелкую полоску над ней. Вместо сворачивания окно прячется в трей, как при закрытии.
            if (m.Msg == WmSysCommand && ((int)m.WParam.ToInt64() & 0xFFF0) == ScMinimize)
            {
                HideToTray();
                return;
            }
            base.WndProc(ref m);
            // Другие способы свернуть (Win+D, Win+M, WindowState = Minimized) SC_MINIMIZE не шлют: ловим сам размер окна.
            if (m.Msg == WmSize && m.WParam.ToInt64() == SizeMinimized && !quitting)
            {
                BeginInvoke(new MethodInvoker(HideToTray));
                return;
            }
            if (m.Msg != WmDpiChanged || offscreen || scaleForced) return;
            // Окно перенесли на монитор с другим масштабом: пересчитываем размеры и перерисовываем страницу.
            int newDpi = (int)(m.WParam.ToInt64() & 0xFFFF);
            if (newDpi <= 0) return;
            Rectangle suggested = Native.ReadRect(m.LParam);
            dpi = newDpi;
            Bounds = suggested;
            // Присвоение Bounds может вложенно вызвать ещё один WM_DPICHANGED (окно задевает соседний монитор).
            // Тогда dpi уже обновлён вложенным вызовом, а newDpi устарел: масштаб берём из актуального значения.
            int now = ActualDpi();
            if (now > 0) dpi = now;
            ApplyScale(dpi / 96f);
            Rectangle work = Screen.FromControl(this).WorkingArea;
            Location = new Point(Math.Max(work.Left, Math.Min(Left, work.Right - Width)),
                Math.Max(work.Top, Math.Min(Top, work.Bottom - Height)));
        }

        // Тёмный заголовок окна и полосы прокрутки следуют теме.
        private void SyncTheme()
        {
            if (offscreen) return;
            if (IsHandleCreated && titleDark != IsDark)
            {
                titleDark = IsDark;
                Native.DarkTitleBar(Handle, IsDark);
            }
            if (canvas != null && canvas.IsHandleCreated && scrollbarsDark != IsDark)
            {
                scrollbarsDark = IsDark;
                Native.DarkScrollbars(canvas.Handle, IsDark);
            }
        }

        protected override bool ShowWithoutActivation { get { return Silent; } }

        private void ExpireNotices()
        {
            DateTime now = DateTime.UtcNow;
            bool changed = notice.Sweep(now);
            changed |= blocksNotice.Sweep(now);
            if (changed && Visible && !processing && page != Page.NewVpn && page != Page.AddSub && page != Page.CoreSettings) Render();
        }

        private void ExitTray()
        {
            if (processing)
            {
                ShowPanel(page);
                MessageBox.Show(this, "Дождитесь завершения операции.", Text);
                return;
            }
            log.Write("Выход из приложения");
            quitting = true;
            Close();
        }

        // Окно прижато к правому нижнему углу рабочей области экрана, на котором сейчас курсор.
        private Point AnchorLocation()
        {
            Rectangle screen = Screen.FromPoint(Cursor.Position).WorkingArea;
            return new Point(Math.Max(screen.Left, screen.Right - Width - 12),
                Math.Max(screen.Top, screen.Bottom - Height - 12));
        }

        private void SetAnchorPosition() { Location = AnchorLocation(); }

        // Спрятать в трей и сбросить состояние «свёрнуто»: иначе при следующем показе окно вернулось бы свёрнутой полоской.
        private void HideToTray()
        {
            if (IsDisposed || quitting) return;
            if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
            Hide();
        }

        internal void RestoreFromSecondLaunch() { ShowPanel(Page.Home); }

        private void ShowPanel(Page target)
        {
            if (!Visible)
            {
                if (!Silent) SetAnchorPosition();
                Show();
            }
            WindowState = FormWindowState.Normal;
            Activate();
            Navigate(target);
        }

        private void Navigate(Page target)
        {
            if (processing && target != page) return;
            if (target != page)
            {
                if (page == Page.RaySettings) CancelPing();
                canvas.AutoScrollPosition = Point.Empty;
                notice.Clear();
                blocksNotice.Clear();
            }
            page = target;
            Render();
        }

        private sealed class VpnSnapshot
        {
            internal List<VpnEntry> Entries = new List<VpnEntry>();
            internal VpnEntry Selected;
            internal Probe Ping;
            internal string PingLabel;
            internal string Error;
        }

        private void ShowAutostart(ToolStripMenuItem item)
        {
            try { item.Checked = Autostart.IsEnabled(Autostart.RunKey); }
            catch (Exception ex) { if (!Autostart.IsRegistryFailure(ex)) throw; item.Checked = false; }
        }

        private void ToggleAutostart(ToolStripMenuItem item)
        {
            try
            {
                bool enable = !Autostart.IsEnabled(Autostart.RunKey);
                Autostart.Set(Autostart.RunKey, Application.ExecutablePath, enable);
                item.Checked = Autostart.IsEnabled(Autostart.RunKey);
                log.Write("Действие: автозапуск " + (item.Checked ? "включён" : "выключен"));
            }
            catch (Exception ex)
            {
                if (!Autostart.IsRegistryFailure(ex)) throw;
                string text = ex is AppNotice ? ex.Message : "Windows не разрешила изменить автозапуск.";
                log.Error("Автозапуск", ex);
                ShowPanel(page);
                MessageBox.Show(this, text, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OpenLog()
        {
            log.Write("Действие: открыть журнал");
            try
            {
                if (!File.Exists(log.FilePath)) log.Write("Журнал создан");
                if (!File.Exists(log.FilePath)) throw new AppNotice("Не удалось создать файл журнала. Проверьте права на папку " + store.Root + ".");
                using (Process.Start(new ProcessStartInfo(log.FilePath) { UseShellExecute = true })) { }
            }
            catch (Exception ex)
            {
                if (!(ex is AppNotice || ex is Win32Exception || ex is IOException)) throw;
                string text = ex is AppNotice ? ex.Message : "Windows не смогла открыть файл журнала: " + log.FilePath;
                log.Error("Открытие журнала", ex);
                ShowPanel(page);
                MessageBox.Show(this, text, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // force: проверить всё сразу, включая резерв (кнопка ⟳, F5, «Проверить сейчас»).
        // scheduled: плановая проверка раз в 30 с; только она считается в счётчике сбоев для уведомления.
        private async void RefreshAsync(bool force = false, bool scheduled = false)
        {
            if (processing || quitting) return;
            if (refreshing) { refreshAgain = true; forceAgain |= force; return; }
            refreshing = true;
            RefreshFooter();
            var snapshotSettings = Json.Read<Settings>(Json.Write(settings));
            string snapManualKey = manualVpnKey;
            string snapLastConnKey = lastConnectedVpnKey;
            var vpnCheck = Task.Run(delegate
            {
                var result = new VpnSnapshot();
                try
                {
                    result.Entries = WindowsVpn.List();
                    var activeConn = result.Entries.FirstOrDefault(x => x.Connected) ?? result.Entries.FirstOrDefault(x => x.Connecting);
                    string activeKey = activeConn == null ? null : activeConn.Key;
                    bool connChanged = !string.Equals(activeKey, snapLastConnKey, StringComparison.OrdinalIgnoreCase);
                    bool preferConn = string.IsNullOrEmpty(snapManualKey) || connChanged;
                    result.Selected = WindowsVpn.Selected(result.Entries, snapshotSettings.VpnKey, preferConn);
                    if (result.Selected != null && result.Selected.Connected)
                        result.Ping = WindowsVpn.CheckTunnel(result.Selected, snapshotSettings.VpnPingHost, out result.PingLabel);
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is AppNotice || ex is UnauthorizedAccessException)) throw;
                    log.Error("Чтение списка VPN", ex);
                    result.Error = ex is AppNotice ? ex.Message : "Не удалось прочитать список VPN Windows.";
                }
                return result;
            });
            var rayCheck = Task.Run(delegate
            {
                string xrayPath = DirectCore.ResolveXrayPath(snapshotSettings);
                return directCore.InspectStandalone(xrayPath, snapshotSettings.EffectivePort, subs, snapshotSettings, true);
            });
            var appsCheck = Task.Run(delegate
            {
                return V2rayProcess.ConnectedApps(snapshotSettings.EffectivePort);
            });

            try
            {
                await Task.WhenAll(vpnCheck, rayCheck, appsCheck);
                if (quitting || IsDisposed) return;
                vpn = vpnCheck.Result.Entries;
                var liveConn = vpn.FirstOrDefault(x => x.Connected) ?? vpn.FirstOrDefault(x => x.Connecting);
                string liveConnKey = liveConn == null ? null : liveConn.Key;
                bool connStateChanged = !string.Equals(liveConnKey, lastConnectedVpnKey, StringComparison.OrdinalIgnoreCase);
                lastConnectedVpnKey = liveConnKey;
                if (connStateChanged) manualVpnKey = null;
                bool preferConnected = string.IsNullOrEmpty(manualVpnKey);
                selection = WindowsVpn.Selected(vpn, settings.VpnKey, preferConnected);
                bool sameVpn = selection != null && vpnCheck.Result.Selected != null && selection.Key == vpnCheck.Result.Selected.Key;
                vpnPing = sameVpn ? vpnCheck.Result.Ping : null;
                vpnPingLabel = sameVpn ? vpnCheck.Result.PingLabel : null;
                vpnError = vpnCheck.Result.Error;
                ray = rayCheck.Result;
                connectedApps = appsCheck.Result ?? new List<ConnectedApp>();
                if (!Silent)
                {
                    bool rayHealthy = ray.Running && ray.ActiveConfirmed &&
                        ray.ActiveTest != null && ray.ActiveTest.Available && !string.IsNullOrEmpty(ray.ActiveId);
                    if (rayHealthy)
                    {
                        usage.RecordTick(ray.ActiveId, DateTime.UtcNow);
                        usage.Flush(false);
                    }
                    else
                        usage.ResetSession();
                }
                if (string.IsNullOrEmpty(settings.ActiveProfileId) && ray.Active != null)
                {
                    settings.ActiveProfileId = ray.ActiveId;
                    store.Save(settings);
                }
                lastCheck = DateTime.Now;
                UpdateTray();
                CheckAlerts(!scheduled);
                if (page == Page.Home || page == Page.Vpn || page == Page.Blocks)
                    Render();
                if (!Silent && scheduled) TryAutoUpdateSubscriptions();
            }
            catch (Exception ex)
            {
                if (quitting || IsDisposed) return;
                lastCheck = DateTime.Now;
                notice.Set(Friendly(ex, "Проверка состояния"), true);
                if (page == Page.Home || page == Page.Vpn || page == Page.Blocks) Render();
            }
            finally
            {
                refreshing = false;
                if (!quitting && !IsDisposed)
                {
                    RefreshFooter();
                    if (refreshAgain && !processing)
                    {
                        bool again = forceAgain;
                        refreshAgain = false;
                        forceAgain = false;
                        RefreshAsync(again);
                    }
                }
            }
        }

        private string PacBackupPath { get { return Path.Combine(store.Root, "windows-proxy-backup.json"); } }

        // Если Xray был включён (CoreWanted) и есть сохранённый профиль, но после перезагрузки ядро ещё не запущено — поднимаем его автоматически.
        private async void TryAutoStartAndRefresh()
        {
            if (Silent || quitting) return;
            string xrayPath = DirectCore.ResolveXrayPath(settings);
            int listenPort = settings.EffectivePort;
            bool shouldStart = settings.CoreWanted && !string.IsNullOrEmpty(xrayPath) && File.Exists(xrayPath) &&
                !string.IsNullOrEmpty(settings.ActiveProfileId) && subs.FindRow(settings.ActiveProfileId) != null;
            if (shouldStart)
            {
                var snapSettings = Json.Read<Settings>(Json.Write(settings));
                await Task.Run(delegate
                {
                    try
                    {
                        if (!directCore.IsAlive && !directCore.TryAdoptStandalone(xrayPath, listenPort, subs, snapSettings))
                        {
                            directCore.StartOrSwitchStandalone(xrayPath, listenPort, subs, snapSettings.ActiveProfileId, snapSettings, false);
                            log.Write("Автозапуск Xray при старте приложения: профиль " + snapSettings.ActiveProfileId);
                        }
                    }
                    catch (Exception ex)
                    {
                        if (!(ex is AppNotice || ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception)) throw;
                        log.Write("Автозапуск Xray не выполнен: " + ex.Message);
                    }
                });
            }
            if (!quitting && !IsDisposed) RefreshAsync();
        }

        private void SyncSystemPac()
        {
            if (Silent) return;
            try
            {
                if (settings.SystemPacEnabled)
                {
                    string[] priority = ProxyCatalog.ResolvePriorityDomains(settings);
                    string[] extra = settings.RfListEnabled ? rfStore.GetDomains() : null;
                    string script = PacScript.Build(settings.EffectivePort, priority, extra);
                    string rev = string.IsNullOrEmpty(settings.RoutingRevision) ? "r1" : settings.RoutingRevision;
                    string url = pacServer.StartOrUpdate(0, script, rev);
                    WindowsPac.Enable(url, PacBackupPath);
                }
                else
                {
                    WindowsPac.DisableOwn(PacBackupPath);
                    pacServer.Stop();
                }
            }
            catch (Exception ex)
            {
                if (!(ex is AppNotice || ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)) throw;
                log.Error("Системный PAC Windows", ex);
            }
        }

        private void RefreshConnectedApps()
        {
            if (Silent || processing) return;
            int port = settings.EffectivePort;
            Task.Run(delegate { return V2rayProcess.ConnectedApps(port); }).ContinueWith(delegate(Task<List<ConnectedApp>> t)
            {
                if (t.IsFaulted || quitting || IsDisposed) return;
                var next = t.Result ?? new List<ConnectedApp>();
                try
                {
                    BeginInvoke(new MethodInvoker(delegate
                    {
                        if (quitting || IsDisposed || processing) return;
                        bool changed = next.Count != connectedApps.Count ||
                            !next.Select(x => x.Name + ":" + x.Connections).SequenceEqual(connectedApps.Select(x => x.Name + ":" + x.Connections));
                        connectedApps = next;
                        if (changed && Visible && (page == Page.Home || (page == Page.Blocks && routingAppsTab)))
                            Render();
                    }));
                }
                catch (InvalidOperationException) { }
            }, TaskScheduler.Default);
        }

        // name попадает в журнал: что сделал пользователь и чем закончилось.
        private async void RunAction(string name, Func<string> action, Action onSuccess = null, bool blocks = false, string statusText = null)
        {
            if (processing || quitting) return;
            processing = true;
            busyLabel = statusText;
            notice.Clear();
            blocksNotice.Clear();
            log.Write("Действие: " + name);
            RefreshFooter();
            if (page == Page.Home && rayActivity != null) Render();
            while (refreshing && !quitting) await Task.Delay(40);
            if (quitting) return;
            try
            {
                string message = await Task.Run(action);
                if (quitting || IsDisposed) return;
                rayActivity = null;
                rayTargetId = null;
                if (onSuccess != null) onSuccess();
                (blocks ? blocksNotice : notice).Set(message, false);
                log.Write("Результат: " + name + " — готово" + (string.IsNullOrEmpty(message) ? "" : ". " + message));
            }
            catch (Exception ex)
            {
                if (quitting || IsDisposed) return;
                rayActivity = null;
                rayTargetId = null;
                string text = Friendly(ex, name);
                (blocks ? blocksNotice : notice).Set(text, true);
                log.Write("Результат: " + name + " — ошибка. " + text);
                if (page == Page.NewVpn || page == Page.AddSub || page == Page.CoreSettings)
                    MessageBox.Show(this, text, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                processing = false;
                busyLabel = null;
                rayActivity = null;
                rayTargetId = null;
                if (!quitting && !IsDisposed)
                {
                    RefreshFooter();
                    if (page != Page.NewVpn && page != Page.AddSub && page != Page.CoreSettings) Render();
                    RefreshAsync();
                }
            }
        }

        // Человеческий текст для окна. Подробности исключения идут только в журнал.
        private string Friendly(Exception ex, string context)
        {
            if (ex is AppNotice) log.Write("Сообщение (" + context + "): " + ex.Message);
            else log.Error(context, ex);
            return Messages.Friendly(ex);
        }

        private void Render()
        {
            bool frozen = canvas.IsHandleCreated && !offscreen;
            if (frozen) Native.FreezeRedraw(canvas.Handle, true);
            canvas.SuspendLayout();
            Point scroll = canvas.AutoScrollPosition;
            try
            {
                if (blockInput != null && !blockInput.IsDisposed) blockDraft = blockInput.Text;
                bool focusBlock = blockInput != null && !blockInput.IsDisposed && blockInput.Focused;
                int position = focusBlock ? blockInput.SelectionStart : 0;
                blockInput = null;
                hints.RemoveAll();
                while (canvas.Controls.Count != 0) canvas.Controls[0].Dispose();
                BackColor = canvas.BackColor = Surface;
                footer.BackColor = ColorOf("#ededed", "#202020");
                footer.ForeColor = Quiet;
                footer.Visible = page == Page.Home;
                AccentTheme();
                SyncTheme();
                switch (page)
                {
                    case Page.Home: RenderHome(); break;
                    case Page.Blocks: RenderBlocks(); break;
                    case Page.Vpn: RenderVpn(); break;
                    case Page.NewVpn: RenderNewVpn(); break;
                    case Page.RaySettings: RenderRaySettings(); break;
                    case Page.AddSub: RenderAddSub(); break;
                    case Page.CoreSettings: RenderCoreSettings(); break;
                }
                AssignTabOrder(canvas);
                canvas.AutoScrollPosition = new Point(0, -scroll.Y);
                if (focusBlock && blockInput != null)
                {
                    blockInput.Focus();
                    blockInput.SelectionStart = Math.Min(blockInput.TextLength, position);
                }
            }
            finally
            {
                canvas.ResumeLayout(false);
                if (frozen) Native.FreezeRedraw(canvas.Handle, false);
            }
            RefreshFooter();
        }

        private void RefreshFooter()
        {
            string core = !string.IsNullOrEmpty(ray.XrayVersion) ? " · Xray " + ray.XrayVersion + " (:" + ray.ListenPort + ")" : "";
            footer.Text = processing ? (busyLabel ?? "Выполняется действие…") :
                refreshing ? "Проверка каждые 30 с · проверяем…" :
                lastCheck == default(DateTime) ? "Проверка каждые 30 с" + core :
                "Проверка каждые 30 с · " + lastCheck.ToString("HH:mm", Russian) + core;
        }

        private bool TrySave()
        {
            try { store.Save(settings); return true; }
            catch (Exception ex)
            {
                MessageBox.Show(this, Friendly(ex, "Сохранение настроек"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        // Всплывающие уведомления в трее: не чаще одного раза за эпизод (см. AlertTracker).
        private void CheckAlerts(bool manual)
        {
            var cycle = new CycleInfo
            {
                RayRunning = ray.Running,
                RayUnknown = ray.ProcessUnknown,
                RayFailing = RayFailing(),
                Manual = manual,
                VpnKey = selection == null ? null : selection.Key,
                VpnKnown = selection != null && selection.StatusKnown && vpnError == null,
                VpnConnected = selection != null && selection.Connected,
                VpnConnecting = selection != null && selection.Connecting
            };
            foreach (Alert alert in alerts.Update(cycle)) Notify(alert);
        }

        private void Notify(Alert alert)
        {
            string title, text;
            if (alert == Alert.RayFailing)
            {
                title = "Прокси Xray не отвечает";
                text = "Сервер «" + ProfileName(ray.ActiveId) + "» не прошёл проверку " + AlertTracker.FailLimit + " раза подряд. Откройте окно, чтобы выбрать другой.";
            }
            else if (alert == Alert.VpnDropped)
            {
                title = "Windows VPN отключился";
                text = "Подключение «" + (selection == null ? "" : selection.Name) + "» оборвалось. Нажмите, чтобы открыть окно.";
            }
            else
            {
                title = "Прокси Xray остановлен";
                text = "Прокси Xray перестал работать. Сайты через прокси не откроются, пока он выключен.";
            }
            log.Write("Уведомление: " + title + ". " + text);
            if (Silent) return;
            tray.ShowBalloonTip(10000, title, text.Length > 250 ? text.Substring(0, 250) : text, ToolTipIcon.Warning);
        }
    }
}
