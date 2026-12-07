using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace BssTray
{
    internal sealed partial class TrayWindow
    {
        private void RenderHome()
        {
            TextAt(canvas, "Подключения", 20, 15, 300, 30, 15, Ink, true);
            string overall;
            Color overallColor;
            Overall(out overall, out overallColor);
            TextAt(canvas, overall, 20, 45, 349, 24, 11, overallColor, true);
            var refresh = ButtonAt(canvas, "⟳", 376, 20, 37, 36, delegate { RefreshAsync(true); }, false, true, 17);
            hints.SetToolTip(refresh, "Проверить сейчас (F5)");
            refresh.AccessibleName = "Проверить сейчас";
            var theme = ButtonAt(canvas, IsDark ? "☀" : "☾", 424, 20, 37, 36, ToggleTheme, false, true, 15);
            hints.SetToolTip(theme, IsDark ? "Светлая тема" : "Тёмная тема");
            theme.AccessibleName = IsDark ? "Светлая тема" : "Тёмная тема";

            var vpnCard = CardAt(canvas, LeftEdge, 82, CardWidth, 256);
            var rayCard = CardAt(canvas, LeftEdge + CardWidth + 12, 82, CardWidth, 256,
                RayFailing() ? ColorOf("#fcf1f0", "#3b2828") : Card,
                RayFailing() ? ColorOf("#f4aaa4", "#754540") : BorderColor);
            RenderVpnCard(vpnCard);
            RenderRayCard(rayCard);

            int next = 352;
            var lockCard = CardAt(canvas, LeftEdge, next, ContentWidth, 76);
            var open = ButtonAt(lockCard, "", 1, 1, ContentWidth - 2, 74, delegate { Navigate(Page.Blocks); }, false, true);
            open.AccessibleName = "Сайты через прокси…";
            int catCount = ProxyCatalog.EnabledCategoryCount(settings);
            int customCount = settings.ProxySites == null ? 0 : settings.ProxySites.Count(x => x != null && x.Enabled);
            string summary = catCount + " " + Messages.Plural(catCount, "сервис", "сервиса", "сервисов") +
                (settings.RfListEnabled ? " + РФ" : "") +
                (customCount > 0 ? " + " + customCount + " своих" : "") +
                " · " + (settings.SystemPacEnabled ? "Windows PAC вкл" : "Windows PAC выкл");
            string appsLine = connectedApps.Count > 0
                ? "Сейчас: " + string.Join(" · ", connectedApps.Take(4).Select(a => a.Name + " (" + a.Connections + ")").ToArray())
                : ray.Running ? "Подключённых приложений пока нет" : "Сайты, список РФ и десктопные приложения";
            open.AccessibleDescription = summary + ". " + appsLine;
            OverlayGlyph(open, "", 14, 22, 33, 29);
            OverlayText(open, "Сайты через прокси", 48, 8, 350, 22, 12, Ink);
            OverlayText(open, summary, 48, 30, 360, 18, 9.5f, settings.SystemPacEnabled ? Good : Quiet);
            OverlayText(open, appsLine, 48, 49, 365, 18, 9.5f, connectedApps.Count > 0 ? Accent : Quiet);
            OverlayGlyph(open, "", ContentWidth - 30, 22, 22, 30);
            next += 88;
            if (notice.Text != null)
                TextAt(canvas, notice.Text, 20, next, 438, 72, 10, notice.IsError ? Bad : Quiet);
        }

        private void ToggleTheme()
        {
            if (processing) return;
            settings.Dark = !settings.Dark;
            if (!TrySave()) settings.Dark = !settings.Dark;
            log.Write("Действие: " + (settings.Dark ? "тёмная" : "светлая") + " тема");
            Render();
            UpdateTray();
        }

        // Windows VPN не настроен: список подключений прочитан без ошибок, но в нём пусто.
        private bool VpnNotConfigured
        {
            get { return lastCheck != default(DateTime) && vpnError == null && vpn.Count == 0; }
        }

        private void Overall(out string text, out Color color)
        {
            bool online = selection != null && selection.Connected;
            bool validVpn = selection != null && selection.StatusKnown && !selection.Connecting;
            bool v2healthy = ray.ActiveConfirmed && ray.ActiveTest != null && ray.ActiveTest.Available;
            bool v2attention = !v2healthy && ray.Running;
            bool unconfigured = VpnNotConfigured;
            if (lastCheck == default(DateTime)) { text = "◌ Проверяем подключения"; color = Quiet; }
            else if (!unconfigured && (!validVpn || vpnError != null)) { text = "⚠ Состояние Windows VPN неизвестно"; color = Warning; }
            else if (unconfigured && !v2attention) { text = "⊖ Windows VPN не настроен"; color = Quiet; }
            else if (!online && !ray.Running && ray.HasCore) { text = "⊖ Подключения выключены"; color = Quiet; }
            else if (v2attention) { text = "⚠ Требует внимания: Прокси Xray"; color = Warning; }
            else if (online && (vpnPing == null || !vpnPing.Passed)) { text = "⚠ Требует внимания: Windows VPN"; color = Warning; }
            else if (online && v2healthy) { text = "✓ Всё работает"; color = Good; }
            else if (!online && v2healthy) { text = "⊖ Windows VPN выключен"; color = Quiet; }
            else { text = !ray.HasCore ? "⚠ Xray не найден" : "⊖ Прокси Xray выключен"; color = !ray.HasCore ? Warning : Quiet; }
        }

        private void RenderVpnCard(Panel card)
        {
            bool unconfigured = VpnNotConfigured;
            TextAt(card, "Windows VPN", 14, 14, 190, 26, 13, Ink, true);
            var selector = ButtonAt(card, unconfigured ? "Добавить подключение" :
                selection == null ? "Выбрать профиль" : selection.Name, 14, 44, 190, 39,
                delegate
                {
                    if (unconfigured) Navigate(Page.NewVpn);
                    else SelectVpnMenu(card);
                }, unconfigured, false, unconfigured ? 10 : 11);
            selector.AccessibleName = unconfigured ? "Добавить подключение Windows VPN" : "Выбрать профиль Windows VPN";
            if (!unconfigured && selection != null) selector.AccessibleDescription = "Сейчас выбран: " + selection.Name;
            if (!unconfigured) ((SmoothButton)selector).Chevron = true;
            bool connected = selection != null && selection.Connected;
            bool connecting = selection != null && selection.Connecting;
            bool known = selection != null && selection.StatusKnown;
            string state = connected ? "Подключён" : connecting ? "Подключается" : known ? "Выключен" :
                unconfigured ? "Не настроен" : "Нет данных";
            StatusAt(card, state, connected ? Good : Quiet, connected ? "✓" : connecting ? "◌" : "−", 14, 93);
            string pingText = !connected ? "⊖ Пинг не проверяется" :
                vpnPing != null && vpnPing.Passed ? "✓ Пинг проходит · " + vpnPing.Ms + " мс" : "× Пинг не проходит";
            TextAt(card, pingText, 14, 134, 195, 25, 10.5f, !connected ? Quiet : vpnPing != null && vpnPing.Passed ? Good : Bad, true);
            string via = !string.IsNullOrEmpty(vpnPingLabel) ? vpnPingLabel + " · " : "";
            string duration = connected ? via + Duration(selection.DurationMs) :
                vpnError ?? (unconfigured ? "Нет VPN в Windows" :
                vpn.Any(x => x.Connected) ? "Активен другой профиль" :
                known ? "Нажмите переключатель" : "Состояние неизвестно");
            TextAt(card, duration, 14, 160, 190, 28, 9.5f, Quiet);
            Line(card, 14, 199, 190, BorderColor);
            bool vpnOn = connected || connecting;
            ToggleAt(card, 16, 210, vpnOn, "Windows VPN", ToggleVpn, known, lastVpnOn);
            lastVpnOn = vpnOn;
            var cfgVpn = ButtonAt(card, "", 175, 210, 30, 30, delegate { Navigate(Page.Vpn); }, false, true, 13);
            cfgVpn.Font = IconFont(12);
            hints.SetToolTip(cfgVpn, "Настройки Windows VPN");
            cfgVpn.AccessibleName = "Настройки Windows VPN";
        }

        private string Duration(long ms)
        {
            if (ms <= 0) return "в сети";
            var elapsed = TimeSpan.FromMilliseconds(ms);
            int hours = (int)elapsed.TotalHours;
            return "в сети " + (hours > 0 ? hours + " ч " : "") + elapsed.Minutes + " мин";
        }

        private void SelectVpnMenu(Panel card)
        {
            while (vpnMenu.Items.Count > 0) vpnMenu.Items[0].Dispose();
            foreach (var entry in vpn)
            {
                string label = entry.ToString() + (entry.Connected ? " · подключён" : entry.Connecting ? " · подключается" : "");
                var option = new ToolStripMenuItem(label)
                {
                    Checked = selection != null && selection.Key.Equals(entry.Key, StringComparison.OrdinalIgnoreCase)
                };
                var selectedEntry = entry;
                option.Click += delegate { BeginInvoke(new MethodInvoker(delegate { ChooseVpn(selectedEntry, false); })); };
                vpnMenu.Items.Add(option);
            }
            if (vpn.Count > 0) vpnMenu.Items.Add(new ToolStripSeparator());
            vpnMenu.Items.Add("Управление подключениями…", null,
                delegate { BeginInvoke(new MethodInvoker(delegate { Navigate(Page.Vpn); })); });
            AccentTheme();
            var anchor = new Point(card.Width * 14 / CardWidth, card.Height * 83 / 256);
            vpnMenu.Show(card.PointToScreen(anchor));
        }

        private void ChooseVpn(VpnEntry entry, bool remain)
        {
            if (processing) return;
            string previous = settings.VpnKey;
            settings.VpnKey = entry.Key;
            if (!TrySave()) { settings.VpnKey = previous; return; }
            log.Write("Действие: выбран VPN «" + entry.Name + "»");
            manualVpnKey = entry.Key;
            selection = entry;
            vpnPing = null;
            vpnPingLabel = null;
            if (!remain) page = Page.Home;
            lastCheck = default(DateTime);
            Render();
            RefreshAsync();
        }

        private void ToggleVpn()
        {
            if (selection == null || !selection.StatusKnown)
            {
                Navigate(Page.Vpn);
                return;
            }
            var current = selection;
            bool disconnect = current.Connected || current.Connecting;
            bool switching = !disconnect && vpn.Any(x => (x.Connected || x.Connecting) &&
                !x.Key.Equals(current.Key, StringComparison.OrdinalIgnoreCase));
            if (switching) alerts.UserDisconnectedVpn();
            RunAction((disconnect ? "Отключить" : switching ? "Переключить" : "Подключить") + " Windows VPN «" + current.Name + "»", delegate
            {
                if (disconnect) WindowsVpn.Disconnect(current);
                else
                {
                    var stopped = WindowsVpn.DisconnectOthers(current, log.Write);
                    WindowsVpn.Connect(current, log.Write);
                    if (stopped.Count > 0)
                        return "Переключено: «" + string.Join(", ", stopped.ToArray()) + "» → «" + current.Name + "».";
                }
                return null;
            }, delegate
            {
                manualVpnKey = null;
                if (disconnect) alerts.UserDisconnectedVpn();
                else SyncSystemPac();
            }, false,
                disconnect ? "Отключаем VPN…" : switching ? "Переключаем VPN…" : "Подключаем VPN…");
        }

        private string ProfileName(string id)
        {
            if (string.IsNullOrEmpty(id)) return "Выбрать сервер";
            var entry = ray.Profiles.FirstOrDefault(x => x.Id == id);
            if (entry != null) return entry.ToString();
            return "Сервер не выбран";
        }

        private bool RayFailing()
        {
            return ray.Running && (!ray.ActiveConfirmed ||
                ray.ActiveTest != null && !ray.ActiveTest.Available && ray.ActiveTest.Probes.Any(x => x != null));
        }

        private void RenderRayCard(Panel card)
        {
            TextAt(card, "Прокси Xray", 14, 14, 185, 26, 13, Ink, true);
            bool busy = !string.IsNullOrEmpty(rayActivity);
            bool online = ray.Running;
            bool healthy = online && ray.ActiveConfirmed && ray.ActiveTest != null && ray.ActiveTest.Available;
            bool skipped = online && ray.ActiveConfirmed && ray.ActiveTest != null && ray.ActiveTest.Probes.All(x => x == null);
            bool failing = !busy && online && !healthy && !skipped;
            string status = busy ? rayActivity : healthy ? "Работает" : skipped ? "Без проверок" :
                online ? "Нет ответа" : "Выключен";
            StatusAt(card, status, busy ? Accent : healthy ? Good : failing ? Bad : Quiet,
                busy ? "◌" : healthy ? "✓" : failing ? "×" : "−", 14, 46);

            string shownId = !string.IsNullOrEmpty(rayTargetId) ? rayTargetId : ray.ActiveId;
            var shownProfile = ray.Profiles.FirstOrDefault(x => x.Id == shownId) ?? ray.Active;
            string selectorText = !ray.HasCore ? "Настроить Xray" :
                ray.Profiles.Count == 0 ? "Добавить подписку" :
                shownProfile == null ? "Выбрать сервер" :
                shownProfile.ToString() + (shownProfile.PingMs > 0 ? " · " + shownProfile.PingLabel : "");
            var selector = ButtonAt(card, selectorText, 14, 77, 190, 31, delegate
            {
                if (!ray.HasCore || ray.Profiles.Count == 0) Navigate(Page.RaySettings);
                else SelectRayMenu(card);
            }, false, false, 10.5f);
            selector.AccessibleName = "Выбрать сервер Xray";
            if (shownProfile != null)
            {
                string tip = shownProfile.ToString() +
                    (!string.IsNullOrEmpty(shownProfile.SubName) ? " (" + shownProfile.SubName + ")" : "") +
                    (shownProfile.PingMs > 0 ? " · " + shownProfile.PingLabel : "");
                selector.AccessibleDescription = "Сейчас выбран: " + tip;
                hints.SetToolTip(selector, tip);
            }
            ((SmoothButton)selector).Chevron = true;

            string subMeta = shownProfile == null ? "сервер" :
                (!string.IsNullOrEmpty(shownProfile.SubName) ? shownProfile.SubName : "Вручную") +
                (!string.IsNullOrEmpty(shownProfile.Protocol) ? " · " + shownProfile.Protocol : "");
            TextAt(card, subMeta, 14, 110, 190, 16, 9f, Quiet);

            RenderProbes(card);

            var activeSub = shownProfile != null ? subs.FindSubscription(shownProfile.SubId) : null;
            if (!string.IsNullOrEmpty(ray.Error))
                TextAt(card, ray.Error, 14, 155, 190, 38, 9.5f, Quiet);
            else if (failing && alerts.FailStreak >= 2)
                TextAt(card, "Не отвечает уже " + alerts.FailStreak + " " +
                    Messages.Plural(alerts.FailStreak, "проверку", "проверки", "проверок") + " подряд", 14, 155, 190, 38, 9.5f, Bad);
            else if (activeSub != null && activeSub.HasTraffic)
            {
                TextAt(card, "Трафик", 14, 156, 70, 16, 9f, Quiet);
                var val = TextAt(card, activeSub.TrafficLabel(), 84, 156, 120, 16, 9f, Quiet);
                val.TextAlign = ContentAlignment.TopRight;
                card.Controls.Add(new TrafficBar
                {
                    Bounds = R(14, 177, 190, 5), BackColor = card.BackColor,
                    TrackColor = BorderColor, FillColor = activeSub.TrafficRatio() > 0.85f ? Warning : Accent,
                    Ratio = activeSub.TrafficRatio()
                });
            }
            else if (!online && !busy)
                hints.SetToolTip(TextAt(card, "Пока прокси выключен, сайты через Xray не откроются", 14, 155, 190, 38, 9.5f, Quiet),
                    "Выбранные сайты в браузерах и приложениях идут через локальный Xray.");

            Line(card, 14, 199, 190, BorderColor);
            ToggleAt(card, 16, 210, online, "Прокси Xray", ToggleRay, ray.HasCore && (online || ray.Profiles.Count > 0), lastRayOn);
            lastRayOn = online;
            var config = ButtonAt(card, "", 139, 210, 30, 30, delegate { Navigate(Page.RaySettings); }, false, true, 13);
            config.Font = IconFont(12);
            hints.SetToolTip(config, "Подписки и серверы");
            config.AccessibleName = "Подписки и серверы";
            var updSubs = ButtonAt(card, "⟳", 175, 210, 30, 30, delegate { RefreshAllSubscriptions(); }, false, true, 15);
            hints.SetToolTip(updSubs, "Обновить подписки");
            updSubs.AccessibleName = "Обновить подписки";
        }

        private void RenderProbes(Panel card)
        {
            var probes = ray.ActiveTest == null ? null : ray.ActiveTest.Probes;
            for (int i = 0; i < Network.Targets.Length; i++)
            {
                Probe actual = probes == null ? null : probes[i];
                var marker = new StatusMarker
                {
                    Bounds = R(14 + i * 19, 132, 16, 19), BackColor = card.BackColor,
                    ForeColor = actual == null ? Quiet : actual.Passed ? Good : Bad,
                    GlyphColor = IsDark ? Color.Black : Color.White,
                    Text = actual == null ? "" : actual.Passed ? "✓" : "×",
                    Filled = actual != null, Square = true
                };
                card.Controls.Add(marker);
                string host = new Uri(Network.Targets[i]).Host;
                string result = actual == null ? "не проверен" : actual.Status == 0 ? "нет ответа" :
                    "HTTP " + actual.Status + (actual.Status == 401 || actual.Status == 403 || actual.Status == 429
                    ? " · сервер ответил, доступ ограничен" : "") + " · " + actual.Ms + " мс";
                marker.AccessibleName = host + " — " + result;
                hints.SetToolTip(marker, marker.AccessibleName);
            }
            TextAt(card, probes == null ? "нет данных" : ray.ActiveTest.Available ? "сайты ответили" :
                probes.All(x => x == null) ? "пропущены" : "сбой проверки",
                74, 129, 132, 24, 10, Quiet);
        }

        private List<ProxyProfile> TopQuickProfiles(int maxUsed, int maxExtra)
        {
            var sorted = ApplyPingCache(ray.Profiles, ray.XrayPath);
            var shown = new List<ProxyProfile>();
            var added = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(ray.ActiveId))
            {
                var cur = sorted.FirstOrDefault(x => x.Id == ray.ActiveId);
                if (cur != null && added.Add(cur.Id)) shown.Add(cur);
            }
            int freqAdded = 0;
            foreach (var p in ProxyProfile.Sort(sorted.Where(x => x.IsFrequent), ProfileSort.Usage))
            {
                if (freqAdded >= maxUsed) break;
                if (added.Add(p.Id)) { shown.Add(p); freqAdded++; }
            }
            int extra = 0;
            foreach (var p in sorted)
            {
                if (extra >= maxExtra) break;
                if (added.Add(p.Id)) { shown.Add(p); extra++; }
            }
            return shown;
        }

        private void PopulateQuickServersMenu(ToolStripMenuItem parent)
        {
            while (parent.DropDownItems.Count > 0) parent.DropDownItems[0].Dispose();
            var shown = TopQuickProfiles(3, 5);
            if (shown.Count == 0)
            {
                var empty = new ToolStripMenuItem("Нет серверов") { Enabled = false };
                parent.DropDownItems.Add(empty);
                return;
            }
            foreach (var entry in shown)
            {
                string name = entry.ToString();
                if (name.Length > 36) name = name.Substring(0, 35) + "…";
                string meta = entry.PingMs > 0 ? entry.PingLabel + " · " : "";
                var item = new ToolStripMenuItem(meta + name) { Checked = entry.Id == ray.ActiveId };
                var chosen = entry;
                item.Click += delegate { BeginInvoke(new MethodInvoker(delegate { QuickSwitchRay(chosen); })); };
                parent.DropDownItems.Add(item);
            }
        }

        private void SelectRayMenu(Panel card)
        {
            while (rayMenu.Items.Count > 0) rayMenu.Items[0].Dispose();
            var shown = TopQuickProfiles(3, 7);
            foreach (var entry in shown)
            {
                string name = entry.ToString();
                if (name.Length > 38) name = name.Substring(0, 37) + "…";
                string meta = (entry.PingMs > 0 ? entry.PingLabel + " · " : entry.PingMs < 0 ? "× · " : "") +
                    (entry.IsFrequent ? entry.UsageLabel + " · " : "");
                string sub = !string.IsNullOrEmpty(entry.SubName) ? " (" + entry.SubName + ")" : "";
                var option = new ToolStripMenuItem(meta + name + sub) { Checked = entry.Id == ray.ActiveId };
                var chosen = entry;
                option.Click += delegate { BeginInvoke(new MethodInvoker(delegate { QuickSwitchRay(chosen); })); };
                rayMenu.Items.Add(option);
            }
            if (shown.Count > 0) rayMenu.Items.Add(new ToolStripSeparator());
            rayMenu.Items.Add("Все серверы и подписки…", null,
                delegate { BeginInvoke(new MethodInvoker(delegate { Navigate(Page.RaySettings); })); });
            AccentTheme();
            var anchor = new Point(card.Width * 14 / CardWidth, card.Height * 108 / 256);
            rayMenu.Show(card.PointToScreen(anchor));
        }

        private void QuickSwitchRay(ProxyProfile chosen)
        {
            if (processing || chosen == null) return;
            if (ray.Running && chosen.Id == ray.ActiveId) return;
            SwitchTo(chosen.Id);
        }

        private void ToggleRay()
        {
            string xrayPath = DirectCore.ResolveXrayPath(settings);
            if (string.IsNullOrEmpty(xrayPath)) { Navigate(Page.RaySettings); return; }
            bool running = ray.Running;
            string startTarget = !string.IsNullOrEmpty(ray.ActiveId) ? ray.ActiveId : settings.ActiveProfileId;
            int listenPort = settings.EffectivePort;
            rayActivity = running ? "Выключаем…" : "Включаем…";
            rayTargetId = running ? null : startTarget;
            RunAction(running ? "Выключить Xray" : "Включить Xray", delegate
            {
                if (running) directCore.Stop();
                else directCore.StartOrSwitchStandalone(xrayPath, listenPort, subs, startTarget, settings, false);
                return null;
            }, delegate
            {
                if (running)
                {
                    alerts.UserStoppedRay();
                    ray.DirectMode = false;
                    ray.ProcessId = 0;
                    ray.CorePid = 0;
                    ray.ActiveConfirmed = false;
                    ray.ActiveTest = null;
                    ray.Error = null;
                    settings.CoreWanted = false;
                    TrySave();
                }
                else if (directCore.IsAlive)
                {
                    ray.DirectMode = true;
                    ray.CorePid = directCore.Pid;
                    ray.ActiveId = directCore.ActiveId;
                    ray.ActiveConfirmed = true;
                    ray.Error = null;
                    settings.ActiveProfileId = directCore.ActiveId;
                    settings.CoreWanted = true;
                    TrySave();
                }
                UpdateTray();
            }, false, running ? "Выключаем прокси…" : "Запускаем прокси…");
        }

        private void SwitchTo(string target)
        {
            string xrayPath = DirectCore.ResolveXrayPath(settings);
            if (string.IsNullOrEmpty(xrayPath) || string.IsNullOrEmpty(target)) return;
            int listenPort = settings.EffectivePort;
            string from = ProfileName(ray.ActiveId), to = ProfileName(target);
            rayActivity = "Переключаем…";
            rayTargetId = target;
            RunAction("Переключение сервера: «" + from + "» → «" + to + "»", delegate
            {
                directCore.StartOrSwitchStandalone(xrayPath, listenPort, subs, target, settings, true);
                return directCore.LastSwitchSeamless
                    ? "Переключено на «" + to + "» без разрыва соединения."
                    : "Сервер «" + to + "» подключён и отвечает.";
            }, delegate
            {
                if (!Silent) { usage.ResetSession(); usage.Flush(true); }
                settings.ActiveProfileId = target;
                settings.CoreWanted = true;
                TrySave();
                if (directCore.IsAlive)
                {
                    ray.DirectMode = true;
                    ray.ProcessId = 0;
                    ray.CorePid = directCore.Pid;
                    ray.ActiveId = target;
                    ray.ActiveConfirmed = true;
                    ray.Error = null;
                    if (directCore.LastTest != null) ray.ActiveTest = directCore.LastTest;
                    UpdateTray();
                }
            }, false, "Проверяем и переключаем на «" + to + "»…");
        }
    }
}
