using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace BssTray
{
    internal sealed partial class TrayWindow
    {
        private void RenderBlocks()
        {
            Header("Сайты через прокси", Page.Home);

            int catCount = ProxyCatalog.EnabledCategoryCount(settings);
            string sitesTabText = "Сайты (" + catCount + (settings.RfListEnabled ? "+РФ" : "") + ")";
            string appsTabText = "Приложения (" + connectedApps.Count + ")";
            var tabSites = ButtonAt(canvas, sitesTabText, LeftEdge, 58, 218, 34, delegate
            {
                if (routingAppsTab) { routingAppsTab = false; Render(); }
            }, !routingAppsTab, false, 10.5f);
            tabSites.AccessibleName = "Вкладка Сайты";
            var tabApps = ButtonAt(canvas, appsTabText, LeftEdge + 230, 58, 218, 34, delegate
            {
                if (!routingAppsTab) { routingAppsTab = true; Render(); RefreshConnectedApps(); }
            }, routingAppsTab, false, 10.5f);
            tabApps.AccessibleName = "Вкладка Приложения";

            if (routingAppsTab) RenderRoutingApps();
            else RenderRoutingSites();
        }

        private void RenderRoutingSites()
        {
            int y = 102;
            // Расширенный список РФ (re:filter / antifilter).
            var rfCard = CardAt(canvas, LeftEdge, y, ContentWidth, 66);
            var rfChk = new FilterCheck
            {
                Bounds = R(12, 10, 310, 24), Text = "Расширенный список РФ",
                Checked = settings.RfListEnabled, Zoom = scale, Font = Typeface(10.5f, true),
                BackColor = rfCard.BackColor, Fore = Ink, Border = FieldBorder, Accent = Accent, CheckInk = AccentInk,
                AccessibleName = "Расширенный список РФ"
            };
            rfChk.Click += delegate { ToggleRfList(rfChk.Checked); };
            rfCard.Controls.Add(rfChk);

            var rfUpd = ButtonAt(rfCard, "↻ Обновить", 330, 8, 104, 28, delegate { UpdateRfList(false); }, false, false, 9.5f);
            rfUpd.AccessibleName = "Обновить список РФ";

            string rfSub = rfStore.Count > 0
                ? rfStore.Count.ToString("N0", Russian) + " доменов" +
                    (string.IsNullOrEmpty(settings.RfListUpdatedAt) ? "" : " · " + FormatUpdated(settings.RfListUpdatedAt))
                : "Кэш пуст — загрузится список заблокированных доменов при включении";
            TextAt(rfCard, rfSub, 34, 38, 400, 20, 9.5f, settings.RfListEnabled && rfStore.Count > 0 ? Good : Quiet);
            y += 76;

            // 10 базовых категорий в 2 колонки.
            bool rfActive = settings.RfListEnabled && rfStore.Count > 0;
            int enabledCats = ProxyCatalog.EnabledCategoryCount(settings);
            int fullInRfCount = 0;
            int extraEnabledCount = 0;
            if (rfActive)
            {
                for (int i = 0; i < ProxyCatalog.All.Length; i++)
                {
                    var c = ProxyCatalog.All[i];
                    if (ProxyCatalog.CoveredByRfCount(c, rfStore) == c.Domains.Length) fullInRfCount++;
                    else if (ProxyCatalog.IsEnabled(settings, c.Id)) extraEnabledCount++;
                }
            }
            TextAt(canvas, "Основные сервисы", 20, y, 200, 22, 11, Ink, true);
            string statText = rfActive
                ? "в РФ: " + fullInRfCount + " · дополняют: " + extraEnabledCount
                : "включено " + enabledCats + " из " + ProxyCatalog.All.Length;
            var catStat = TextAt(canvas, statText, 220, y + 1, 240, 20, 9.5f, Quiet);
            catStat.TextAlign = ContentAlignment.TopRight;
            y += 26;

            var catCard = CardAt(canvas, LeftEdge, y, ContentWidth, 162);
            for (int i = 0; i < ProxyCatalog.All.Length; i++)
            {
                var cat = ProxyCatalog.All[i];
                int col = i % 2;
                int row = i / 2;
                int coveredInRf = rfActive ? ProxyCatalog.CoveredByRfCount(cat, rfStore) : 0;
                bool fullInRf = rfActive && coveredInRf == cat.Domains.Length;
                bool isChecked = fullInRf || ProxyCatalog.IsEnabled(settings, cat.Id);
                var chk = new FilterCheck
                {
                    Bounds = R(12 + col * 214, 10 + row * 29, 206, 25),
                    Text = fullInRf ? cat.Title + " (РФ)" : cat.Title,
                    Checked = isChecked,
                    Enabled = !fullInRf,
                    Cursor = fullInRf ? Cursors.Default : Cursors.Hand,
                    Zoom = scale,
                    Font = Typeface(9.8f),
                    BackColor = catCard.BackColor,
                    Fore = fullInRf ? Quiet : Ink,
                    Border = FieldBorder,
                    Accent = Accent,
                    CheckInk = AccentInk,
                    AccessibleName = "Через прокси: " + cat.Title
                };
                string tip;
                if (fullInRf)
                {
                    tip = "Уже полностью входит в расширенный список РФ (" + coveredInRf + " из " + cat.Domains.Length +
                          " доменов). Чтобы управлять отдельно, выключите список РФ.";
                }
                else if (rfActive && coveredInRf > 0)
                {
                    string[] missing = ProxyCatalog.MissingInRf(cat, rfStore);
                    tip = "В списке РФ: " + coveredInRf + " из " + cat.Domains.Length + " доменов. " +
                          "Галочка добавит: " + string.Join(", ", missing.Take(4).ToArray()) + (missing.Length > 4 ? " и др." : "");
                }
                else
                {
                    tip = string.Join(", ", cat.Domains.Take(5).ToArray()) + (cat.Domains.Length > 5 ? " и др." : "");
                }
                hints.SetToolTip(chk, tip);
                var currentCat = cat;
                if (!fullInRf)
                    chk.Click += delegate { ToggleCategory(currentCat.Id, chk.Checked); };
                catCard.Controls.Add(chk);
            }
            y += 172;

            // Мои сайты через прокси.
            TextAt(canvas, "Мои сайты через прокси", 20, y, 240, 22, 11, Ink, true);
            var subHint = TextAt(canvas, "домен + поддомены", 260, y + 1, 200, 20, 9.5f, Quiet);
            subHint.TextAlign = ContentAlignment.TopRight;
            y += 26;

            blockInput = InputAt(canvas, LeftEdge, y, 316, "например, notion.so или figma.com", "Адрес сайта", 35);
            blockInput.Text = blockDraft;
            var addBtn = ButtonAt(canvas, "Добавить", LeftEdge + 324, y, 124, 35, AddProxySite, true, false, 10.5f);
            addBtn.AccessibleName = "Добавить сайт";
            blockInput.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; addBtn.PerformClick(); }
            };
            y += 44;

            if (blocksNotice.Text != null)
            {
                TextAt(canvas, blocksNotice.Text, 20, y, 438, 34, 9.5f, blocksNotice.IsError ? Bad : Quiet);
                y += 38;
            }

            var customList = settings.ProxySites ?? new System.Collections.Generic.List<ProxySiteRule>();
            foreach (var entry in customList.OrderByDescending(item => item.Since))
            {
                var row = CardAt(canvas, LeftEdge, y, ContentWidth, 42);
                var site = entry;
                var chk = new FilterCheck
                {
                    Bounds = R(12, 9, 368, 24),
                    Text = site.Domain,
                    Checked = site.Enabled,
                    Zoom = scale,
                    Font = Typeface(10.5f),
                    BackColor = row.BackColor,
                    Fore = site.Enabled ? Ink : Quiet,
                    Border = FieldBorder,
                    Accent = Accent,
                    CheckInk = AccentInk,
                    AccessibleName = "Включить сайт " + site.Domain
                };
                chk.Click += delegate { ToggleProxySite(site, chk.Checked); };
                row.Controls.Add(chk);
                var del = ButtonAt(row, "✕", 404, 6, 30, 30, delegate { RemoveProxySite(site); }, false, true, 10.5f);
                del.AccessibleName = "Удалить сайт " + site.Domain;
                hints.SetToolTip(del, "Удалить " + site.Domain);
                y += 46;
            }

            if (customList.Count == 0)
            {
                TextAt(canvas, "Добавьте любой сайт, который нужно открывать через Xray.", 20, y + 2, 436, 24, 9.5f, Quiet);
                y += 28;
            }

            string pacState = settings.SystemPacEnabled ? "✓ Windows PAC включён" : "Windows PAC выключен (см. вкладку «Приложения»)";
            TextAt(canvas, pacState, 20, y + 6, 436, 22, 9.5f, settings.SystemPacEnabled ? Good : Quiet);
        }

        private void RenderRoutingApps()
        {
            int y = 102;
            var pacCard = CardAt(canvas, LeftEdge, y, ContentWidth, 98);
            TextAt(pacCard, "Прокси для приложений Windows", 14, 12, 290, 22, 11.5f, Ink, true);
            ToggleAt(pacCard, 326, 8, settings.SystemPacEnabled, "Прокси для приложений Windows", ToggleSystemPac, true);
            TextAt(pacCard, "Chrome, Edge, Discord, IDE и Electron-приложения автоматически открывают выбранные сайты через Xray, остальные — напрямую (без прав администратора).",
                14, 42, 420, 48, 9.5f, Quiet);
            y += 108;

            TextAt(canvas, "Работают через Xray сейчас", 20, y, 250, 22, 11, Ink, true);
            var liveHint = TextAt(canvas, "обновляется каждые 3 с", 270, y + 1, 190, 20, 9f, Quiet);
            liveHint.TextAlign = ContentAlignment.TopRight;
            y += 26;

            if (connectedApps.Count == 0)
            {
                var empty = CardAt(canvas, LeftEdge, y, ContentWidth, 58);
                TextAt(empty, ray.Running
                    ? "Активных подключений к Xray сейчас нет. Откройте сайт из списка или приложение."
                    : "Прокси Xray выключен — включите его на главном экране.",
                    14, 12, 420, 36, 9.5f, Quiet);
                y += 66;
            }
            else
            {
                foreach (var app in connectedApps.Take(8))
                {
                    var row = CardAt(canvas, LeftEdge, y, ContentWidth, 46);
                    var dot = new StatusMarker
                    {
                        Bounds = R(14, 15, 16, 16), BackColor = row.BackColor,
                        ForeColor = Good, GlyphColor = IsDark ? System.Drawing.Color.Black : System.Drawing.Color.White,
                        Text = "✓", Filled = true
                    };
                    row.Controls.Add(dot);
                    TextAt(row, app.Name + ".exe", 38, 12, 240, 22, 11, Ink, true);
                    string cnt = app.Connections + " " + Messages.Plural(app.Connections, "соединение", "соединения", "соединений");
                    var cntLbl = TextAt(row, cnt, 280, 13, 154, 20, 9.5f, Good);
                    cntLbl.TextAlign = System.Drawing.ContentAlignment.TopRight;
                    y += 50;
                }
            }

            // Компактная строка ручной настройки (Telegram и др.).
            y += 6;
            var manualCard = CardAt(canvas, LeftEdge, y, ContentWidth, 48);
            string endpoint = "127.0.0.1:" + settings.EffectivePort.ToString(CultureInfo.InvariantCulture);
            TextAt(manualCard, "Для Telegram и др.: SOCKS5 / HTTP " + endpoint, 14, 14, 316, 20, 9.5f, Quiet);
            var copyBtn = ButtonAt(manualCard, "Копировать", 336, 9, 98, 30, delegate
            {
                try { Clipboard.SetText(endpoint); blocksNotice.Set("Скопировано: " + endpoint, false); }
                catch (System.Runtime.InteropServices.ExternalException) { blocksNotice.Set("Не удалось скопировать.", true); }
                Render();
            }, false, false, 9.5f);
            copyBtn.AccessibleName = "Скопировать адрес прокси";
            y += 56;

            if (blocksNotice.Text != null)
                TextAt(canvas, blocksNotice.Text, 20, y, 438, 42, 9.5f, blocksNotice.IsError ? Bad : Quiet);
        }

        private void CommitRoutingChange(string message)
        {
            settings.RoutingRevision = Guid.NewGuid().ToString("N");
            if (!TrySave()) return;
            SyncSystemPac();
            if (!string.IsNullOrEmpty(message)) blocksNotice.Set(message, false);
            Render();
        }

        private void ToggleCategory(string categoryId, bool enabled)
        {
            if (processing) return;
            ProxyCatalog.SetEnabled(settings, categoryId, enabled);
            CommitRoutingChange(null);
        }

        private void ToggleRfList(bool enabled)
        {
            if (processing) return;
            settings.RfListEnabled = enabled;
            if (enabled && rfStore.Count == 0 && !Silent)
            {
                UpdateRfList(true);
                return;
            }
            CommitRoutingChange(enabled ? "Расширенный список РФ включён." : "Расширенный список РФ выключен.");
        }

        private void UpdateRfList(bool enabling)
        {
            if (processing) return;
            int fallbackPort = ray.Running ? settings.EffectivePort : 0;
            RunAction("Обновление расширенного списка РФ", delegate
            {
                int count = rfStore.UpdateFromUrls(null, fallbackPort);
                return "Список РФ обновлён: " + count.ToString("N0", Russian) + " доменов.";
            }, delegate
            {
                if (enabling) settings.RfListEnabled = true;
                settings.RfListUpdatedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                settings.RoutingRevision = Guid.NewGuid().ToString("N");
                TrySave();
                SyncSystemPac();
            }, true, "Загружаем расширенный список РФ…");
        }

        private void ToggleSystemPac()
        {
            if (processing) return;
            settings.SystemPacEnabled = !settings.SystemPacEnabled;
            CommitRoutingChange(settings.SystemPacEnabled
                ? "Системный PAC Windows включён для браузеров и десктопных приложений."
                : "Системный PAC Windows выключен.");
        }

        private void AddProxySite()
        {
            if (processing || blockInput == null) return;
            blocksNotice.Clear();
            string domain;
            try { domain = Domains.Normalize(blockInput.Text); }
            catch (AppNotice ex) { blocksNotice.Set(ex.Message, true); Render(); if (blockInput != null) blockInput.Focus(); return; }
            if (settings.ProxySites == null) settings.ProxySites = new System.Collections.Generic.List<ProxySiteRule>();
            if (settings.ProxySites.Any(x => string.Equals(x.Domain, domain, StringComparison.OrdinalIgnoreCase)))
            {
                blocksNotice.Set("Этот сайт уже есть в списке.", true);
                Render();
                return;
            }
            settings.ProxySites.Add(new ProxySiteRule { Domain = domain, Enabled = true, Since = DateTime.UtcNow.ToString("o") });
            blockDraft = "";
            if (blockInput != null && !blockInput.IsDisposed) blockInput.Text = "";
            string addMsg = "Сайт " + domain + " добавлен для открытия через Xray.";
            var coveredCat = ProxyCatalog.FindCoveringCategory(settings, domain);
            if (coveredCat != null)
                addMsg = "Сайт " + domain + " уже входит в категорию «" + coveredCat.Title + "» — добавлен также в свои сайты.";
            else if (settings.RfListEnabled && rfStore.CoversDomain(domain))
                addMsg = "Сайт " + domain + " уже есть в списке РФ — добавлен как приоритетный в свои сайты.";
            CommitRoutingChange(addMsg);
        }

        private void ToggleProxySite(ProxySiteRule site, bool enabled)
        {
            if (processing || site == null) return;
            site.Enabled = enabled;
            CommitRoutingChange(null);
        }

        private void RemoveProxySite(ProxySiteRule site)
        {
            if (processing || site == null || settings.ProxySites == null) return;
            settings.ProxySites.RemoveAll(x => string.Equals(x.Domain, site.Domain, StringComparison.OrdinalIgnoreCase));
            CommitRoutingChange("Сайт " + site.Domain + " удалён из списка.");
        }
    }
}
