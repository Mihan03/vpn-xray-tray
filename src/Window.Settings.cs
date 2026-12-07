using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace BssTray
{
    internal sealed partial class TrayWindow
    {
        private void RenderVpn()
        {
            Header("Windows VPN", Page.Home);
            TextAt(canvas, "Системные VPN-подключения Windows. Выберите профиль или добавьте новый.",
                20, 62, 438, 38, 10.5f, Quiet);
            TextAt(canvas, "Подключения · " + vpn.Count, 20, 108, 430, 26, 12, Ink, true);
            int top = 138;
            for (int i = 0; i < vpn.Count; i++)
            {
                var entry = vpn[i];
                bool chosen = selection != null && selection.Key.Equals(entry.Key, StringComparison.OrdinalIgnoreCase);
                var row = CardAt(canvas, LeftEdge, top, ContentWidth, 68);
                var pick = ButtonAt(row, chosen ? "◉" : "○", 9, 15, 34, 35, delegate { ChooseVpn(entry, true); }, false, true, 15);
                pick.ForeColor = chosen ? Accent : Quiet;
                pick.AccessibleName = "Выбрать " + entry.Name;
                pick.AccessibleDescription = chosen ? "Сейчас используется" : "Не используется";
                TextAt(row, entry.ToString(), 52, 8, 319, 25, 12, Ink);
                string state = chosen ? "✓ Используется" : "⊖ Не используется";
                if (entry.Connected) state += " · подключён";
                TextAt(row, state, 52, 35, 319, 22, 10f, chosen ? Good : Quiet, true);
                var remove = ButtonAt(row, "", 392, 14, 42, 37, delegate { DeleteVpn(entry); }, false, true);
                remove.Font = IconFont(13);
                hints.SetToolTip(remove, "Удалить профиль из Windows");
                remove.AccessibleName = "Удалить " + entry.Name;
                top += 72;
            }
            if (vpn.Count == 0)
            {
                TextAt(canvas, vpnError ?? "В Windows пока нет VPN-подключений.", 20, top, 425, 28, 10.5f, Quiet);
                top += 32;
            }
            ButtonAt(canvas, "＋ Добавить подключение", LeftEdge, top + 6, ContentWidth, 42, delegate { Navigate(Page.NewVpn); })
                .AccessibleName = "Добавить подключение";
            top += 58;

            // Универсальная проверка связи через VPN: авто (шлюз/DNS) или свой хост/IP.
            var checkCard = CardAt(canvas, LeftEdge, top, ContentWidth, 124);
            TextAt(checkCard, "Проверка связи через VPN", 14, 10, 320, 22, 11, Ink, true);
            var hostInput = InputAt(checkCard, 14, 38, 300, "авто: шлюз или DNS VPN", "Адрес для проверки VPN", 34);
            hostInput.Text = settings.VpnPingHost ?? "";
            var savePing = ButtonAt(checkCard, "Сохранить", 322, 38, 112, 34, delegate
            {
                if (processing) return;
                settings.VpnPingHost = string.IsNullOrWhiteSpace(hostInput.Text) ? null : hostInput.Text.Trim();
                if (!TrySave()) return;
                notice.Set(string.IsNullOrEmpty(settings.VpnPingHost)
                    ? "Проверка VPN: автоматически (шлюз / DNS)."
                    : "Адрес проверки VPN сохранён: " + settings.VpnPingHost, false);
                Render();
                RefreshAsync(true);
            }, false, false, 10f);
            savePing.AccessibleName = "Сохранить адрес проверки VPN";
            TextAt(checkCard, "Оставьте пустым для авто-пинга шлюза или DNS VPN, либо укажите свой IP / домен.",
                14, 78, 420, 38, 9.5f, Quiet);

            if (notice.Text != null)
                TextAt(canvas, notice.Text, 20, top + 134, 438, 54, 10, notice.IsError ? Bad : Quiet);
        }

        private void DeleteVpn(VpnEntry entry)
        {
            if (processing) return;
            if (MessageBox.Show(this, "Профиль «" + entry.Name + "» будет удалён из VPN-подключений Windows.",
                "Удалить подключение?", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
                return;
            RunAction("Удалить VPN-подключение «" + entry.Name + "»", delegate
            {
                WindowsVpn.Delete(entry);
                return "Профиль удалён из Windows.";
            }, delegate
            {
                if (settings.VpnKey == entry.Key)
                {
                    settings.VpnKey = null;
                    TrySave();
                }
            });
        }

        private void RenderNewVpn()
        {
            Header("Новое подключение", Page.Vpn);
            var name = InputLine("Имя подключения", "например, work-vpn", 58);
            var server = InputLine("Имя или адрес сервера", "vpn.example.com", 132);
            TextAt(canvas, "Тип VPN", 20, 206, 440, 22, 11, Ink, true);
            var tunnel = ComboAt(canvas, 20, 232, 440, new object[] { "Автоматически", "IKEv2", "SSTP", "L2TP/IPsec", "PPTP" });
            tunnel.AccessibleName = "Тип VPN";
            TextAt(canvas, "Способ входа", 20, 280, 440, 22, 11, Ink, true);
            string[] authIds = WindowsVpn.AuthMethods(WindowsVpn.Tunnels[0]);
            var auth = ComboAt(canvas, 20, 306, 440, authIds.Select(id => (object)WindowsVpn.AuthTitle(id)).ToArray());
            auth.AccessibleName = "Способ входа";
            var user = InputLine("Имя пользователя (необязательно)", "", 354);
            Action syncUser = delegate { user.Enabled = auth.SelectedIndex >= 0 && authIds[auth.SelectedIndex] == "MSChapv2"; };
            auth.SelectedIndexChanged += delegate { syncUser(); };
            tunnel.SelectedIndexChanged += delegate
            {
                string previous = auth.SelectedIndex >= 0 ? authIds[auth.SelectedIndex] : null;
                authIds = WindowsVpn.AuthMethods(WindowsVpn.Tunnels[tunnel.SelectedIndex]);
                auth.Items.Clear();
                auth.Items.AddRange(authIds.Select(id => (object)WindowsVpn.AuthTitle(id)).ToArray());
                auth.SelectedIndex = Math.Max(0, Array.IndexOf(authIds, previous));
                syncUser();
            };
            TextAt(canvas, "ⓘ Windows запрашивает пароль при подключении.", 20, 428, 435, 32, 10f, Quiet);
            ButtonAt(canvas, "Сохранить", 20, 482, 210, 42, delegate
            {
                string nameValue = name.Text, serverValue = server.Text, userValue = user.Text;
                string tunnelValue = WindowsVpn.Tunnels[tunnel.SelectedIndex];
                string authValue = authIds[auth.SelectedIndex];
                VpnEntry saved = null;
                RunAction("Добавить VPN-подключение «" + nameValue.Trim() + "»", delegate
                {
                    saved = WindowsVpn.Create(nameValue, serverValue, tunnelValue, authValue, userValue);
                    return "Подключение добавлено в Windows.";
                }, delegate
                {
                    settings.VpnKey = saved.Key;
                    TrySave();
                    page = Page.Vpn;
                });
            }, true);
            ButtonAt(canvas, "Отмена", 250, 482, 210, 42, delegate { Navigate(Page.Vpn); });
        }

        private InputField InputLine(string label, string placeholder, int y)
        {
            TextAt(canvas, label, 20, y, 440, 22, 11, Ink, true);
            return InputAt(canvas, 20, y + 26, 440, placeholder, label);
        }

        private sealed class RayForm
        {
            internal Label PingNote;
            internal Button PingButton;
            internal ProfilePicker ActivePicker;
            internal List<ProxyProfile> Profiles = new List<ProxyProfile>();
            internal string XrayPath;
        }

        private void CancelPing()
        {
            var cts = pingCancel;
            if (cts == null) return;
            pingCancel = null;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }

        private List<ProxyProfile> ApplyPingCache(IEnumerable<ProxyProfile> profiles, string key)
        {
            DateTime now = DateTime.UtcNow;
            var list = profiles.Select(x => new ProxyProfile
            {
                Id = x.Id, Name = x.Name, Kind = x.Kind, PingMs = x.PingMs,
                SubId = x.SubId, SubName = x.SubName, Protocol = x.Protocol,
                UsageSeconds = x.UsageSeconds, UsageScore = x.UsageScore
            }).ToList();
            foreach (var item in list)
            {
                if (pingCache != null && key != null && string.Equals(pingCacheFor, key, StringComparison.OrdinalIgnoreCase))
                {
                    int cached;
                    if (pingCache.TryGetValue(item.Id, out cached))
                        item.PingMs = cached;
                }
                if (usage != null && !Silent)
                {
                    long sec;
                    double score;
                    usage.Get(item.Id, now, out sec, out score);
                    if (sec > 0) { item.UsageSeconds = sec; item.UsageScore = score; }
                }
            }
            return ProxyProfile.SortByPing(list);
        }

        private static string PingSummary(List<ProxyProfile> profiles)
        {
            if (profiles == null || profiles.Count == 0) return "";
            int ok = 0, tested = 0, best = int.MaxValue;
            foreach (var p in profiles)
            {
                if (p.PingMs == 0) continue;
                tested++;
                if (p.PingMs > 0) { ok++; if (p.PingMs < best) best = p.PingMs; }
            }
            if (tested == 0) return "Пинг по YouTube · по возрастанию";
            return ok == 0
                ? "YouTube не ответил (" + tested + " из " + profiles.Count + ")"
                : "Ответили " + ok + " из " + profiles.Count + " · от " + best + " мс";
        }

        private void RenderRaySettings()
        {
            CancelPing();
            Header("Подписки и серверы", Page.Home);

            var subList = subs.GetSubscriptions();
            string xrayPath = DirectCore.ResolveXrayPath(settings);
            var profiles = subs.HasData ? subs.GetProxyProfiles() : ray.Profiles;
            var sorted = ApplyPingCache(profiles, xrayPath ?? "standalone");

            var updAll = ButtonAt(canvas, "↻ Обновить все", 322, 16, 138, 34, delegate { RefreshAllSubscriptions(); }, false, false, 10f);
            updAll.AccessibleName = "Обновить все подписки";
            updAll.Enabled = subList.Any(x => x.Enabled && LinkParser.IsSubscriptionUrl(x.Url));

            int y = 62;
            int activeSubs = subList.Count(x => x.Enabled);
            TextAt(canvas, "Подписки", 20, y, 200, 22, 11.5f, Ink, true);
            var countLbl = TextAt(canvas, subList.Count == 0 ? "нет подписок" : activeSubs + " активны · " + sorted.Count + " серв.",
                220, y + 1, 240, 20, 9.5f, Quiet);
            countLbl.TextAlign = ContentAlignment.TopRight;
            y += 28;

            if (subList.Count == 0)
            {
                var emptyCard = CardAt(canvas, LeftEdge, y, ContentWidth, 72);
                TextAt(emptyCard, "Подписок пока нет. Добавьте URL подписки, вставьте ссылку сервера или выполните оффлайн-импорт из v2rayN.",
                    14, 14, 420, 44, 10f, Quiet);
                y += 80;
            }
            else
            {
                for (int i = 0; i < subList.Count; i++)
                {
                    var item = subList[i];
                    int cardH = item.HasTraffic ? 88 : 66;
                    var sc = CardAt(canvas, LeftEdge, y, ContentWidth, cardH);
                    string title = string.IsNullOrEmpty(item.Name) ? "Подписка" : item.Name;
                    TextAt(sc, title, 14, 9, 260, 22, 11.5f, item.Enabled ? Ink : Quiet, true);

                    var sRef = ButtonAt(sc, "↻", 342, 7, 28, 28, delegate { RefreshSingleSubscription(item); }, false, false, 11.5f);
                    sRef.AccessibleName = "Обновить подписку " + title;
                    hints.SetToolTip(sRef, "Обновить подписку");
                    sRef.Enabled = LinkParser.IsSubscriptionUrl(item.Url);

                    var sTog = ButtonAt(sc, item.Enabled ? "⏸" : "▶", 374, 7, 28, 28, delegate
                    {
                        subs.ToggleSubscription(item.Id);
                        ray.Profiles = subs.GetProxyProfiles();
                        Render();
                    }, false, false, 10f);
                    sTog.AccessibleName = (item.Enabled ? "Отключить подписку " : "Включить подписку ") + title;
                    hints.SetToolTip(sTog, item.Enabled ? "Временно отключить" : "Включить");

                    var sDel = ButtonAt(sc, "✕", 406, 7, 28, 28, delegate { DeleteSubscription(item); }, false, false, 10f);
                    sDel.AccessibleName = "Удалить подписку " + title;
                    hints.SetToolTip(sDel, "Удалить подписку");

                    int working = subs.WorkingCountForSub(item.Id);
                    string countText = working > 0
                        ? working + " рабочих из " + item.ServerCount
                        : "серверов: " + item.ServerCount;
                    string metaRight = !string.IsNullOrEmpty(item.LastError) ? item.LastError :
                        item.HasTraffic ? item.ExpireLabel(Russian) :
                        item.AutoUpdate ? "авто · 24 ч" : (string.IsNullOrEmpty(item.UpdatedAt) ? "импорт" : FormatUpdated(item.UpdatedAt));

                    if (item.HasTraffic)
                    {
                        TextAt(sc, item.TrafficLabel(), 14, 34, 210, 18, 9.5f, Quiet);
                        var expLbl = TextAt(sc, metaRight, 230, 34, 204, 18, 9.5f, !string.IsNullOrEmpty(item.LastError) ? Bad : Quiet);
                        expLbl.TextAlign = ContentAlignment.TopRight;
                        sc.Controls.Add(new TrafficBar
                        {
                            Bounds = R(14, 55, 420, 5), BackColor = sc.BackColor,
                            TrackColor = BorderColor, FillColor = item.TrafficRatio() > 0.85f ? Warning : Accent,
                            Ratio = item.TrafficRatio()
                        });
                        TextAt(sc, countText, 14, 65, 220, 18, 9f, Quiet);
                        var updLbl = TextAt(sc, string.IsNullOrEmpty(item.UpdatedAt) ? "" : FormatUpdated(item.UpdatedAt), 240, 65, 194, 18, 9f, Quiet);
                        updLbl.TextAlign = ContentAlignment.TopRight;
                    }
                    else
                    {
                        TextAt(sc, countText + (item.Enabled ? "" : " · выключена"), 14, 38, 220, 20, 9.5f, Quiet);
                        var rightLbl = TextAt(sc, metaRight, 240, 38, 194, 20, 9.5f, !string.IsNullOrEmpty(item.LastError) ? Bad : Quiet);
                        rightLbl.TextAlign = ContentAlignment.TopRight;
                    }
                    y += cardH + 6;
                }
            }

            // Кнопки добавления / вставки / оффлайн-импорта из v2rayN.
            var addBtn = ButtonAt(canvas, "+ Подписка", LeftEdge, y + 2, 138, 34, delegate { addSubDraft = ""; Navigate(Page.AddSub); }, false, false, 10f);
            addBtn.AccessibleName = "Добавить подписку";
            var pasteBtn = ButtonAt(canvas, "Вставить ссылку", LeftEdge + 146, y + 2, 146, 34, PasteServerOrSub, false, false, 10f);
            pasteBtn.AccessibleName = "Вставить ссылку из буфера";
            var importBtn = ButtonAt(canvas, "Импорт v2rayN", LeftEdge + 300, y + 2, 148, 34, ImportFromV2rayAction, false, false, 10f);
            importBtn.AccessibleName = "Импорт из v2rayN";
            hints.SetToolTip(importBtn, "Оффлайн-перенос подписок и профилей из локальной базы v2rayN без запросов в сеть");
            y += 46;

            // Активный сервер и YouTube-пинг.
            var srvCard = CardAt(canvas, LeftEdge, y, ContentWidth, 128);
            TextAt(srvCard, "Активный сервер", 14, 10, 300, 22, 11, Ink, true);
            string currentId = !string.IsNullOrEmpty(ray.ActiveId) ? ray.ActiveId : settings.ActiveProfileId;
            var picker = ProfilePickerAt(srvCard, 14, 36, 420, sorted, currentId);
            picker.AccessibleName = "Активный сервер";
            picker.GetAliveOnly = delegate { return pickerAliveOnly; };
            picker.SetAliveOnly = delegate(bool v) { pickerAliveOnly = v; };
            picker.GetFrequentOnly = delegate { return pickerFrequentOnly; };
            picker.SetFrequentOnly = delegate(bool v) { pickerFrequentOnly = v; };
            picker.GetSortMode = delegate { return pickerSort; };
            picker.SetSortMode = delegate(ProfileSort v) { pickerSort = v; };

            var form = new RayForm { ActivePicker = picker, Profiles = sorted, XrayPath = xrayPath };
            form.PingButton = ButtonAt(srvCard, "Проверить пинг", 14, 82, 150, 34, delegate { TogglePing(form); }, false, false, 10f);
            form.PingButton.AccessibleName = "Проверить пинг серверов";
            form.PingButton.Enabled = sorted.Count > 0 && !string.IsNullOrEmpty(xrayPath);
            form.PingNote = TextAt(srvCard, PingSummary(sorted), 174, 82, 260, 34, 9.5f,
                sorted.Any(x => x.PingMs > 0) ? Good : Quiet);
            y += 138;

            // Строка ядра Xray и порта.
            var coreCard = CardAt(canvas, LeftEdge, y, ContentWidth, 46);
            string ver = !string.IsNullOrEmpty(ray.XrayVersion) ? "Xray " + ray.XrayVersion :
                !string.IsNullOrEmpty(xrayPath) ? "Xray найден" : "Xray не найден";
            TextAt(coreCard, "Ядро: " + ver + " · порт " + settings.EffectivePort, 14, 12, 300, 22, 10.5f, Ink);
            var coreCfg = ButtonAt(coreCard, "Настроить…", 332, 8, 102, 30, delegate { Navigate(Page.CoreSettings); }, false, false, 10f);
            coreCfg.AccessibleName = "Настроить ядро Xray и порт";
            y += 56;

            var doneBtn = ButtonAt(canvas, "Применить", LeftEdge, y, 218, 40, delegate
            {
                if (processing) return;
                CancelPing();
                picker.CloseDropDown();
                var chosen = picker.SelectedProfile;
                if (chosen != null)
                {
                    bool needSwitch = chosen.Id != ray.ActiveId || !ray.Running;
                    settings.ActiveProfileId = chosen.Id;
                    TrySave();
                    if (needSwitch && ray.Running)
                    {
                        page = Page.Home;
                        SwitchTo(chosen.Id);
                        return;
                    }
                }
                Navigate(Page.Home);
            }, true);
            doneBtn.AccessibleName = "Применить выбранный сервер";
            ButtonAt(canvas, "Назад", LeftEdge + 230, y, 218, 40, delegate
            {
                picker.CloseDropDown();
                Navigate(Page.Home);
            }).AccessibleName = "Вернуться на главный экран";

            if (notice.Text != null)
                TextAt(canvas, notice.Text, 20, y + 48, 438, 52, 10, notice.IsError ? Bad : Quiet);
        }

        private void RenderAddSub()
        {
            Header("Добавить подписку", Page.RaySettings);
            var card = CardAt(canvas, LeftEdge, 62, ContentWidth, 272);
            TextAt(card, "Ссылка на подписку или сервер", 14, 12, 420, 22, 11, Ink, true);
            var urlBox = InputAt(card, 14, 38, 420, "https://... или vless://... / hy2://...", "Ссылка на подписку или сервер", 36);
            urlBox.Text = addSubDraft ?? "";
            TextAt(card, "Поддерживаются URL подписок (Base64 / текст) и одиночные ссылки vless://, hy2://, vmess://, trojan://, ss://.",
                14, 78, 420, 34, 9.5f, Quiet);

            TextAt(card, "Название (необязательно)", 14, 122, 420, 22, 11, Ink, true);
            var nameBox = InputAt(card, 14, 148, 420, "Определится из подписки автоматически", "Название подписки", 36);

            var autoChk = new FilterCheck
            {
                Bounds = R(14, 198, 420, 26), Text = "Обновлять автоматически раз в сутки",
                Checked = false, Zoom = scale, Font = Typeface(10),
                BackColor = card.BackColor, Fore = Ink, Border = FieldBorder, Accent = Accent, CheckInk = AccentInk,
                AccessibleName = "Обновлять подписку автоматически раз в сутки"
            };
            card.Controls.Add(autoChk);
            TextAt(card, "Подписка загрузится по нажатию «Добавить».", 14, 232, 420, 24, 9.5f, Quiet);

            var add = ButtonAt(canvas, "Добавить", LeftEdge, 352, 218, 42, delegate
            {
                if (processing) return;
                string raw = urlBox.Text.Trim();
                string title = nameBox.Text.Trim();
                bool auto = autoChk.Checked;
                if (raw.Length == 0)
                {
                    MessageBox.Show(this, "Вставьте ссылку на подписку или сервер.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (LinkParser.IsSingleServerLink(raw))
                {
                    try
                    {
                        var added = subs.AddSingleLink(raw, title);
                        ray.Profiles = subs.GetProxyProfiles();
                        addSubDraft = "";
                        notice.Set("Сервер «" + added.Name + "» добавлен.", false);
                        Navigate(Page.RaySettings);
                    }
                    catch (AppNotice ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                    return;
                }
                if (!LinkParser.IsSubscriptionUrl(raw))
                {
                    MessageBox.Show(this, "Ссылка не распознана. Укажите URL подписки (https://...) или ссылку сервера (vless://, hy2://...).", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                int proxyPort = ray.Running ? settings.EffectivePort : 0;
                RunAction("Загрузка подписки", delegate
                {
                    string subId = LinkParser.StableId(raw);
                    var fetched = SubscriptionFetcher.Fetch(raw, subId, title, proxyPort);
                    var item = new SubscriptionItem
                    {
                        Id = subId,
                        Name = string.IsNullOrEmpty(title) ? fetched.Title : title,
                        Url = raw,
                        Enabled = true,
                        AutoUpdate = auto,
                        UpdatedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                        UploadBytes = fetched.UploadBytes,
                        DownloadBytes = fetched.DownloadBytes,
                        TotalBytes = fetched.TotalBytes,
                        ExpireUnix = fetched.ExpireUnix,
                        ServerCount = fetched.Profiles.Count
                    };
                    subs.ReplaceSubscription(item, fetched.Profiles);
                    return "Подписка «" + item.Name + "» добавлена · серверов: " + fetched.Profiles.Count + ".";
                }, delegate
                {
                    addSubDraft = "";
                    ray.Profiles = subs.GetProxyProfiles();
                    page = Page.RaySettings;
                }, false, "Загружаем подписку…");
            }, true);
            add.AccessibleName = "Сохранить и загрузить подписку";
            ButtonAt(canvas, "Отмена", LeftEdge + 230, 352, 218, 42, delegate { addSubDraft = ""; Navigate(Page.RaySettings); });
        }

        private void RenderCoreSettings()
        {
            Header("Ядро Xray и порт", Page.RaySettings);
            var card = CardAt(canvas, LeftEdge, 62, ContentWidth, 232);
            TextAt(card, "Расположение xray.exe (необязательно)", 14, 12, 420, 22, 11, Ink, true);
            var pathBox = InputAt(card, 14, 38, 324, "авто: bin\\xray.exe рядом с программой", "Расположение xray.exe", 34);
            pathBox.Text = settings.XrayExe ?? "";
            var browse = ButtonAt(card, "Обзор…", 346, 38, 88, 34, delegate
            {
                using (var dialog = new OpenFileDialog { Filter = "xray.exe|xray.exe|Все файлы|*.*", CheckFileExists = true })
                    if (dialog.ShowDialog(this) == DialogResult.OK) pathBox.Text = dialog.FileName;
            }, false, false, 10f);
            browse.AccessibleName = "Выбрать файл xray.exe";
            string resolved = DirectCore.ResolveXrayPath(settings);
            TextAt(card, string.IsNullOrEmpty(resolved) ? "Текущий путь: не найден" : "Сейчас используется: " + resolved,
                14, 78, 420, 34, 9f, Quiet);

            TextAt(card, "Локальный порт SOCKS / HTTP", 14, 124, 420, 22, 11, Ink, true);
            var portBox = InputAt(card, 14, 150, 160, "10808", "Локальный порт", 34);
            portBox.Text = settings.EffectivePort.ToString(CultureInfo.InvariantCulture);
            TextAt(card, "Системный PAC Windows автоматически использует этот порт.", 14, 192, 420, 24, 9.5f, Quiet);

            ButtonAt(canvas, "Сохранить", LeftEdge, 312, 218, 42, delegate
            {
                if (processing) return;
                int nextPort;
                if (!int.TryParse(portBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out nextPort) ||
                    nextPort < 1024 || nextPort > 65535)
                {
                    MessageBox.Show(this, "Укажите порт от 1024 до 65535.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                string customXray = pathBox.Text.Trim();
                if (customXray.Length > 0 && !File.Exists(customXray))
                {
                    MessageBox.Show(this, "Файл xray.exe по указанному пути не найден.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                settings.XrayExe = customXray.Length == 0 ? null : customXray;
                settings.SocksPort = nextPort;
                if (!TrySave()) return;
                SyncSystemPac();
                notice.Set("Настройки ядра сохранены.", false);
                Navigate(Page.RaySettings);
                RefreshAsync(true);
            }, true).AccessibleName = "Сохранить настройки ядра Xray";
            ButtonAt(canvas, "Отмена", LeftEdge + 230, 312, 218, 42, delegate { Navigate(Page.RaySettings); });
        }

        private void PasteServerOrSub()
        {
            if (processing) return;
            string clip = "";
            try { if (Clipboard.ContainsText()) clip = Clipboard.GetText().Trim(); }
            catch (System.Runtime.InteropServices.ExternalException) { }
            if (clip.Length == 0)
            {
                notice.Set("Буфер обмена пуст.", true);
                Render();
                return;
            }
            if (LinkParser.IsSingleServerLink(clip))
            {
                try
                {
                    var added = subs.AddSingleLink(clip);
                    ray.Profiles = subs.GetProxyProfiles();
                    notice.Set("Сервер «" + added.Name + "» добавлен из буфера.", false);
                    Render();
                }
                catch (AppNotice ex) { notice.Set(ex.Message, true); Render(); }
                return;
            }
            if (LinkParser.IsSubscriptionUrl(clip))
            {
                addSubDraft = clip;
                Navigate(Page.AddSub);
                return;
            }
            notice.Set("В буфере нет ссылки сервера или URL подписки.", true);
            Render();
        }

        private void ImportFromV2rayAction()
        {
            if (processing) return;
            RunAction("Оффлайн-импорт из v2rayN", delegate
            {
                var res = subs.ImportFromV2ray(settings.V2rayExe);
                if (!string.IsNullOrEmpty(res.ActiveId)) settings.ActiveProfileId = res.ActiveId;
                if (res.LocalPort >= 1024 && res.LocalPort <= 65535) settings.SocksPort = res.LocalPort;
                store.Save(settings);
                return "Импортировано: подписок " + res.Subscriptions + ", серверов " + res.Profiles + " (оффлайн, без запросов в сеть).";
            }, delegate
            {
                ray.Profiles = subs.GetProxyProfiles();
                if (!string.IsNullOrEmpty(settings.ActiveProfileId)) ray.ActiveId = settings.ActiveProfileId;
            }, false, "Импортируем данные из v2rayN…");
        }

        private void DeleteSubscription(SubscriptionItem item)
        {
            if (processing || item == null) return;
            if (MessageBox.Show(this, "Удалить подписку «" + item.Name + "» и все её серверы (" + item.ServerCount + " шт.)?",
                "Удалить подписку?", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
                return;
            subs.RemoveSubscription(item.Id);
            ray.Profiles = subs.GetProxyProfiles();
            notice.Set("Подписка «" + item.Name + "» удалена.", false);
            Render();
        }

        private void RefreshSingleSubscription(SubscriptionItem item)
        {
            if (processing || item == null || !LinkParser.IsSubscriptionUrl(item.Url)) return;
            int proxyPort = ray.Running ? settings.EffectivePort : 0;
            RunAction("Обновление подписки «" + item.Name + "»", delegate
            {
                var fetched = SubscriptionFetcher.Fetch(item.Url, item.Id, item.Name, proxyPort);
                item.Name = string.IsNullOrEmpty(item.Name) || item.Name == "import_sub" ? fetched.Title : item.Name;
                item.UpdatedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                item.UploadBytes = fetched.UploadBytes;
                item.DownloadBytes = fetched.DownloadBytes;
                item.TotalBytes = fetched.TotalBytes;
                item.ExpireUnix = fetched.ExpireUnix;
                item.LastError = null;
                subs.ReplaceSubscription(item, fetched.Profiles);
                return "Подписка «" + item.Name + "» обновлена · серверов: " + fetched.Profiles.Count + ".";
            }, delegate { ray.Profiles = subs.GetProxyProfiles(); }, false, "Обновляем «" + item.Name + "»…");
        }

        private void RefreshAllSubscriptions()
        {
            if (processing) return;
            var targets = subs.GetSubscriptions().Where(s => s.Enabled && LinkParser.IsSubscriptionUrl(s.Url)).ToList();
            if (targets.Count == 0)
            {
                notice.Set("Нет активных подписок с URL для обновления.", false);
                Render();
                return;
            }
            int proxyPort = ray.Running ? settings.EffectivePort : 0;
            RunAction("Обновление всех подписок", delegate
            {
                int ok = 0, failed = 0, totalServers = 0;
                foreach (var item in targets)
                {
                    try
                    {
                        var fetched = SubscriptionFetcher.Fetch(item.Url, item.Id, item.Name, proxyPort);
                        item.Name = string.IsNullOrEmpty(item.Name) || item.Name == "import_sub" ? fetched.Title : item.Name;
                        item.UpdatedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                        item.UploadBytes = fetched.UploadBytes;
                        item.DownloadBytes = fetched.DownloadBytes;
                        item.TotalBytes = fetched.TotalBytes;
                        item.ExpireUnix = fetched.ExpireUnix;
                        item.LastError = null;
                        subs.ReplaceSubscription(item, fetched.Profiles);
                        ok++;
                        totalServers += fetched.Profiles.Count;
                    }
                    catch (AppNotice ex)
                    {
                        item.LastError = ex.Message;
                        failed++;
                    }
                }
                return failed == 0
                    ? "Обновлено подписок: " + ok + " · серверов: " + totalServers + "."
                    : "Обновлено: " + ok + ", с ошибкой: " + failed + ".";
            }, delegate { ray.Profiles = subs.GetProxyProfiles(); }, false, "Обновляем подписки…");
        }

        // Автообновление срабатывает только для тех подписок, у которых пользователь сам включил AutoUpdate.
        private void TryAutoUpdateSubscriptions()
        {
            if (processing || Silent) return;
            DateTime now = DateTime.UtcNow;
            var due = subs.GetSubscriptions().Where(delegate(SubscriptionItem s)
            {
                if (!s.Enabled || !s.AutoUpdate || !LinkParser.IsSubscriptionUrl(s.Url)) return false;
                DateTime last;
                if (!DateTime.TryParse(s.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out last)) return true;
                return now - last.ToUniversalTime() >= TimeSpan.FromHours(24);
            }).ToList();
            if (due.Count == 0) return;
            int proxyPort = ray.Running ? settings.EffectivePort : 0;
            Task.Run(delegate
            {
                foreach (var item in due)
                {
                    try
                    {
                        var fetched = SubscriptionFetcher.Fetch(item.Url, item.Id, item.Name, proxyPort);
                        item.UpdatedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                        item.UploadBytes = fetched.UploadBytes;
                        item.DownloadBytes = fetched.DownloadBytes;
                        item.TotalBytes = fetched.TotalBytes;
                        item.ExpireUnix = fetched.ExpireUnix;
                        item.LastError = null;
                        subs.ReplaceSubscription(item, fetched.Profiles);
                        log.Write("Автообновление подписки «" + item.Name + "»: серверов " + fetched.Profiles.Count);
                    }
                    catch (AppNotice ex)
                    {
                        log.Write("Автообновление подписки «" + item.Name + "» не удалось: " + ex.Message);
                    }
                }
            });
        }

        private string FormatUpdated(string iso)
        {
            DateTime dt;
            if (!DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dt)) return "";
            var age = DateTime.UtcNow - dt.ToUniversalTime();
            if (age.TotalMinutes < 2) return "только что";
            if (age.TotalMinutes < 60) return ((int)age.TotalMinutes) + " мин назад";
            if (age.TotalHours < 24) return ((int)age.TotalHours) + " ч назад";
            return dt.ToLocalTime().ToString("d MMM", Russian);
        }

        private async void TogglePing(RayForm form)
        {
            if (processing || Silent) return;
            if (pingCancel != null)
            {
                CancelPing();
                if (!form.PingButton.IsDisposed) form.PingButton.Text = "Проверить пинг";
                if (!form.PingNote.IsDisposed)
                {
                    form.PingNote.Text = "Проверка остановлена.";
                    form.PingNote.ForeColor = Quiet;
                }
                return;
            }
            string xrayPath = form.XrayPath;
            if (string.IsNullOrEmpty(xrayPath) || !File.Exists(xrayPath)) return;
            var rows = subs.AllRows();
            if (rows.Count == 0) return;

            var cts = new System.Threading.CancellationTokenSource();
            pingCancel = cts;
            form.PingButton.Text = "Остановить";
            form.PingNote.Text = "Запускаем проверку…";
            form.PingNote.ForeColor = Quiet;
            long lastReport = 0;
            var watch = System.Diagnostics.Stopwatch.StartNew();

            Dictionary<string, int> results = null;
            string error = null;
            bool canceled = false;
            try
            {
                results = await Task.Run(delegate
                {
                    return CoreProbe.PingAll(xrayPath, rows, null, cts.Token, delegate(int done, int total)
                    {
                        long now = watch.ElapsedMilliseconds;
                        if (done < total && now - System.Threading.Interlocked.Read(ref lastReport) < 100) return;
                        System.Threading.Interlocked.Exchange(ref lastReport, now);
                        if (IsDisposed || form.PingNote.IsDisposed || cts.IsCancellationRequested) return;
                        try
                        {
                            BeginInvoke(new MethodInvoker(delegate
                            {
                                if (IsDisposed || form.PingNote.IsDisposed || pingCancel != cts) return;
                                form.PingNote.Text = "YouTube-пинг: " + done + " из " + total + "…";
                            }));
                        }
                        catch (InvalidOperationException) { }
                    });
                });
            }
            catch (OperationCanceledException) { canceled = true; }
            catch (Exception ex) { error = Friendly(ex, "Пинг серверов Xray"); }
            finally
            {
                if (pingCancel == cts)
                {
                    pingCancel = null;
                    cts.Dispose();
                }
            }

            if (IsDisposed || form.PingButton.IsDisposed) return;
            form.PingButton.Text = "Проверить пинг";
            if (canceled)
            {
                form.PingNote.Text = PingSummary(form.Profiles);
                form.PingNote.ForeColor = form.Profiles.Any(x => x.PingMs > 0) ? Good : Quiet;
                return;
            }
            if (error != null)
            {
                form.PingNote.Text = error;
                form.PingNote.ForeColor = Bad;
                return;
            }
            subs.SavePings(results);
            pingCache = new Dictionary<string, int>(results, StringComparer.Ordinal);
            pingCacheFor = xrayPath;

            var sel = form.ActivePicker.SelectedProfile;
            form.Profiles = ApplyPingCache(subs.GetProxyProfiles(), xrayPath);
            form.ActivePicker.SetProfiles(form.Profiles, sel == null ? null : sel.Id);
            ray.Profiles = form.Profiles;
            form.PingNote.Text = PingSummary(form.Profiles);
            form.PingNote.ForeColor = form.Profiles.Any(x => x.PingMs > 0) ? Good : Quiet;
            log.Write("YouTube-пинг серверов за " + (watch.ElapsedMilliseconds / 1000.0).ToString("0.0", Russian) +
                " с (" + results.Count + " шт.): " + form.PingNote.Text);
        }
    }
}
