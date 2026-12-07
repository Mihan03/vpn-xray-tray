using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace BssTray
{
    internal sealed class ProxySiteRule
    {
        public string Domain { get; set; }
        public bool Enabled { get; set; }
        public string Since { get; set; }

        public ProxySiteRule() { Enabled = true; }
    }

    internal sealed class ProxyCategory
    {
        internal readonly string Id;
        internal readonly string Title;
        internal readonly bool DefaultOn;
        internal readonly string[] Domains;

        internal ProxyCategory(string id, string title, bool defaultOn, params string[] domains)
        {
            Id = id;
            Title = title;
            DefaultOn = defaultOn;
            Domains = domains;
        }
    }

    internal static class ProxyCatalog
    {
        internal static readonly ProxyCategory[] All =
        {
            new ProxyCategory("youtube", "YouTube", true,
                "youtube.com", "youtu.be", "youtube-nocookie.com", "googlevideo.com",
                "ytimg.com", "ggpht.com", "youtubei.googleapis.com", "youtube.googleapis.com"),
            new ProxyCategory("chatgpt", "ChatGPT / OpenAI", true,
                "chatgpt.com", "openai.com", "chat.com", "oaistatic.com",
                "oaiusercontent.com", "oaistatsig.com", "cdn.openaimerge.com", "sora.com"),
            new ProxyCategory("claude", "Claude", true,
                "claude.ai", "claude.com", "anthropic.com", "claudeusercontent.com"),
            new ProxyCategory("gemini", "Gemini / AI", true,
                "gemini.google.com", "bard.google.com", "gemini.google", "aistudio.google.com",
                "gemini-pa.googleapis.com", "generativelanguage.googleapis.com",
                "geminiweb-pa.clients6.google.com", "gemini.gstatic.com", "gemini.app.google",
                "deepmind.google", "notebooklm.google.com", "labs.google", "perplexity.ai"),
            new ProxyCategory("discord", "Discord", true,
                "discord.com", "discord.gg", "discordapp.com", "discordapp.net",
                "discord.media", "discordcdn.com", "discordstatus.com", "discord.co"),
            new ProxyCategory("meta", "Instagram / Meta", false,
                "instagram.com", "cdninstagram.com", "facebook.com", "fb.com",
                "fbcdn.net", "threads.net", "messenger.com"),
            new ProxyCategory("twitter", "X (Twitter)", false,
                "x.com", "twitter.com", "twimg.com", "t.co", "tweetdeck.com"),
            new ProxyCategory("media", "Spotify / SoundCloud", false,
                "spotify.com", "scdn.co", "spotifycdn.com", "soundcloud.com",
                "sndcdn.com", "netflix.com", "nflxvideo.net", "twitch.tv", "ttvnw.net"),
            new ProxyCategory("it", "IT · LinkedIn, Medium", false,
                "linkedin.com", "licdn.com", "medium.com", "canva.com", "patreon.com",
                "notion.so", "figma.com", "docker.io", "quay.io", "speedtest.net",
                "ntc.party", "proton.me", "protonvpn.com"),
            new ProxyCategory("trackers", "Трекеры · RuTracker", false,
                "rutracker.org", "rutracker.net", "nnmclub.to", "rutor.info",
                "rutor.is", "flibusta.is", "kinozal.tv", "lostfilm.tv")
        };

        internal static List<string> DefaultCategoryIds()
        {
            return All.Where(c => c.DefaultOn).Select(c => c.Id).ToList();
        }

        internal static bool IsEnabled(Settings settings, string categoryId)
        {
            if (settings == null || settings.EnabledCategories == null)
                return All.Any(c => c.Id == categoryId && c.DefaultOn);
            return settings.EnabledCategories.Contains(categoryId, StringComparer.OrdinalIgnoreCase);
        }

        internal static void SetEnabled(Settings settings, string categoryId, bool enabled)
        {
            if (settings.EnabledCategories == null)
                settings.EnabledCategories = DefaultCategoryIds();
            settings.EnabledCategories.RemoveAll(x => string.Equals(x, categoryId, StringComparison.OrdinalIgnoreCase));
            if (enabled) settings.EnabledCategories.Add(categoryId);
        }

        internal static int EnabledCategoryCount(Settings settings)
        {
            int n = 0;
            for (int i = 0; i < All.Length; i++)
                if (IsEnabled(settings, All[i].Id)) n++;
            return n;
        }

        // Сколько доменов категории уже покрыто расширенным списком РФ (учитывает родительские домены).
        internal static int CoveredByRfCount(ProxyCategory cat, RfDomainStore rf)
        {
            if (cat == null || rf == null || rf.Count == 0) return 0;
            int n = 0;
            for (int i = 0; i < cat.Domains.Length; i++)
                if (rf.CoversDomain(cat.Domains[i])) n++;
            return n;
        }

        internal static string[] MissingInRf(ProxyCategory cat, RfDomainStore rf)
        {
            if (cat == null) return new string[0];
            if (rf == null || rf.Count == 0) return cat.Domains;
            return cat.Domains.Where(d => !rf.CoversDomain(d)).ToArray();
        }

        internal static ProxyCategory FindCoveringCategory(Settings settings, string domain)
        {
            if (string.IsNullOrWhiteSpace(domain)) return null;
            string d = domain.Trim().ToLowerInvariant().TrimEnd('.');
            for (int i = 0; i < All.Length; i++)
            {
                if (!IsEnabled(settings, All[i].Id)) continue;
                for (int j = 0; j < All[i].Domains.Length; j++)
                {
                    string rule = All[i].Domains[j];
                    if (d == rule || d.EndsWith("." + rule, StringComparison.Ordinal))
                        return All[i];
                }
            }
            return null;
        }

        // Собирает приоритетные домены (категории + свои сайты) без расширенного списка РФ.
        internal static string[] ResolvePriorityDomains(Settings settings)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < All.Length; i++)
            {
                if (!IsEnabled(settings, All[i].Id)) continue;
                for (int j = 0; j < All[i].Domains.Length; j++)
                    set.Add(All[i].Domains[j]);
            }
            if (settings != null && settings.ProxySites != null)
            {
                foreach (var site in settings.ProxySites)
                {
                    if (site != null && site.Enabled && !string.IsNullOrWhiteSpace(site.Domain))
                        set.Add(site.Domain.Trim().ToLowerInvariant());
                }
            }
            return Compact(set);
        }

        // Собирает итоговый список уникальных доменов для маршрутизации через прокси (категории + свои сайты + список РФ).
        internal static string[] ResolveAllDomains(Settings settings, string[] rfDomains)
        {
            var set = new HashSet<string>(ResolvePriorityDomains(settings), StringComparer.Ordinal);
            if (settings != null && settings.RfListEnabled && rfDomains != null)
            {
                for (int i = 0; i < rfDomains.Length; i++)
                    if (!string.IsNullOrEmpty(rfDomains[i])) set.Add(rfDomains[i]);
            }
            return Compact(set);
        }

        // Убирает поддомены, если родительский домен уже есть в наборе (ускоряет PAC и экономит память).
        internal static string[] Compact(IEnumerable<string> input)
        {
            var unique = new HashSet<string>(StringComparer.Ordinal);
            foreach (string raw in input)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string d = raw.Trim().ToLowerInvariant().TrimEnd('.');
                if (d.Length > 0) unique.Add(d);
            }
            var kept = new List<string>(unique.Count);
            foreach (string d in unique)
            {
                bool covered = false;
                int dot = d.IndexOf('.');
                while (dot >= 0 && dot + 1 < d.Length)
                {
                    string parent = d.Substring(dot + 1);
                    if (unique.Contains(parent)) { covered = true; break; }
                    dot = d.IndexOf('.', dot + 1);
                }
                if (!covered) kept.Add(d);
            }
            kept.Sort(StringComparer.Ordinal);
            return kept.ToArray();
        }
    }

    internal sealed class RfDomainStore
    {
        internal static readonly string[] DefaultUrls =
        {
            "https://raw.githubusercontent.com/1andrevich/Re-filter-lists/main/domains_all.lst",
            "https://community.antifilter.download/list/domains.lst"
        };

        private readonly object sync = new object();
        private readonly string cachePath;
        private readonly bool persist;
        private string[] domains = new string[0];
        private HashSet<string> domainSet = new HashSet<string>(StringComparer.Ordinal);

        internal RfDomainStore(string root, bool persist = true)
        {
            this.persist = persist;
            cachePath = Path.Combine(root, "rf-domains.txt");
            if (persist) Load();
        }

        internal int Count { get { lock (sync) { return domains.Length; } } }

        internal string[] GetDomains()
        {
            lock (sync) { return domains; }
        }

        internal bool CoversDomain(string domain)
        {
            if (string.IsNullOrWhiteSpace(domain)) return false;
            string h = domain.Trim().ToLowerInvariant().TrimEnd('.');
            lock (sync)
            {
                if (domainSet.Count == 0) return false;
                while (true)
                {
                    if (domainSet.Contains(h)) return true;
                    int dot = h.IndexOf('.');
                    if (dot < 0 || dot + 1 >= h.Length) return false;
                    h = h.Substring(dot + 1);
                }
            }
        }

        internal int UpdateFromUrls(string[] urls, int fallbackProxyPort = 0)
        {
            string[] list = urls == null || urls.Length == 0 ? DefaultUrls : urls;
            Exception lastErr = null;
            for (int i = 0; i < list.Length; i++)
            {
                try
                {
                    string body = Download(list[i], fallbackProxyPort);
                    string[] parsed = ParseDomainList(body);
                    if (parsed.Length == 0) continue;
                    lock (sync)
                    {
                        domains = parsed;
                        domainSet = new HashSet<string>(parsed, StringComparer.Ordinal);
                        SaveLocked();
                    }
                    return parsed.Length;
                }
                catch (AppNotice ex) { lastErr = ex; }
                catch (WebException ex) { lastErr = ex; }
                catch (IOException ex) { lastErr = ex; }
            }
            if (lastErr is AppNotice) throw (AppNotice)lastErr;
            throw new AppNotice("Не удалось загрузить расширенный список РФ. Проверьте подключение к сети.");
        }

        internal static string[] ParseDomainList(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return new string[0];
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (string rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == '!' || line[0] == '/') continue;
                int hash = line.IndexOf('#');
                if (hash >= 0) line = line.Substring(0, hash).Trim();
                if (line.StartsWith("domain:", StringComparison.OrdinalIgnoreCase)) line = line.Substring(7);
                else if (line.StartsWith("full:", StringComparison.OrdinalIgnoreCase)) line = line.Substring(5);
                line = line.Trim().TrimStart('.').TrimEnd('.').ToLowerInvariant();
                if (line.Length < 4 || line.Length > 253 || line.IndexOf('.') < 1) continue;
                if (!PacScript.IsAsciiDomain(line)) continue;
                IPAddress ip;
                if (IPAddress.TryParse(line, out ip)) continue;
                found.Add(line);
            }
            return ProxyCatalog.Compact(found);
        }

        private static string Download(string url, int fallbackProxyPort)
        {
            try { return DownloadOnce(url, 0); }
            catch (WebException)
            {
                if (fallbackProxyPort > 0)
                    return DownloadOnce(url, fallbackProxyPort);
                throw;
            }
        }

        private const int MaxRfDownloadBytes = 16 * 1024 * 1024;

        private static string DownloadOnce(string url, int proxyPort)
        {
            if (!NetSafety.IsSafeHttpUrl(url))
                throw new AppNotice("Для безопасности список доменов загружается только по HTTPS.");
            NetSafety.ConfigureTls();
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 15000;
            req.ReadWriteTimeout = 15000;
            req.UserAgent = "VPN-Xray-Tray/1.0";
            req.AllowAutoRedirect = true;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            req.Proxy = proxyPort > 0 ? new WebProxy("127.0.0.1", proxyPort) : null;
            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                if (resp.ResponseUri != null && !NetSafety.IsSafeHttpUrl(resp.ResponseUri.AbsoluteUri))
                    throw new AppNotice("Сервер перенаправил загрузку списка доменов на незащищённый HTTP.");
                using (var stream = resp.GetResponseStream())
                    return NetSafety.ReadLimited(stream, resp.ContentLength, MaxRfDownloadBytes,
                        "Файл расширенного списка слишком большой (лимит 16 МБ).");
            }
        }

        private void Load()
        {
            lock (sync)
            {
                try
                {
                    if (File.Exists(cachePath))
                    {
                        domains = ParseDomainList(AtomicFile.Read(cachePath));
                        domainSet = new HashSet<string>(domains, StringComparer.Ordinal);
                    }
                }
                catch (IOException) { domains = new string[0]; domainSet = new HashSet<string>(StringComparer.Ordinal); }
                catch (UnauthorizedAccessException) { domains = new string[0]; domainSet = new HashSet<string>(StringComparer.Ordinal); }
            }
        }

        private void SaveLocked()
        {
            if (!persist) return;
            try { AtomicFile.Write(cachePath, string.Join("\n", domains)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static class PacScript
    {
        // Лимит WinHTTP (WinHttpAutoProxySvc) и Chrome (kMaxPacFileSizeBytes) — 1 МБ (1 048 576 байт).
        // Держим жёсткий запас до 900 КБ, чтобы файл никогда не отвергался Windows или браузером.
        internal const int MaxPacBytes = 900 * 1024;
        private const int CompressThreshold = 250;
        private const int PrefixBase = 64; // '@' = 0, 'A' = 1, ..., '[' = 27 (не пересекается с [a-z0-9.-], кавычками и '\')
        private const int MaxPrefixLen = 27;

        internal static bool IsAsciiDomain(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            bool hasDot = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '.') { hasDot = true; continue; }
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-') continue;
                return false;
            }
            return hasDot && s[0] != '.' && s[s.Length - 1] != '.';
        }

        // Быстрый O(глубина поддоменов) PAC-скрипт с хеш-таблицей.
        // Для больших списков (>250 доменов, например 75 000 доменов РФ) сжимает домены по TLD + префиксам (~2.4x компактнее).
        internal static string Build(int socksPort, string[] domains)
        {
            if (domains == null || domains.Length <= CompressThreshold)
                return BuildFlat(socksPort, domains);
            return Build(socksPort, null, domains);
        }

        internal static string Build(int socksPort, string[] priorityDomains, string[] extraDomains)
        {
            int extraCount = extraDomains == null ? 0 : extraDomains.Length;
            int prioCount = priorityDomains == null ? 0 : priorityDomains.Length;
            if (extraCount == 0 && prioCount <= CompressThreshold)
                return BuildFlat(socksPort, priorityDomains);

            int port = socksPort >= 1 && socksPort <= 65535 ? socksPort : 10808;
            var prioSet = new HashSet<string>(StringComparer.Ordinal);
            var directList = new List<string>(prioCount);
            if (priorityDomains != null)
            {
                for (int i = 0; i < priorityDomains.Length; i++)
                {
                    string d = NormalizeItem(priorityDomains[i]);
                    if (d.Length > 0 && prioSet.Add(d)) directList.Add(d);
                }
            }
            directList.Sort(StringComparer.Ordinal);

            var byTld = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (extraDomains != null)
            {
                for (int i = 0; i < extraDomains.Length; i++)
                {
                    string d = NormalizeItem(extraDomains[i]);
                    if (d.Length == 0 || prioSet.Contains(d)) continue;
                    if (!IsAsciiDomain(d))
                    {
                        if (prioSet.Add(d)) directList.Add(d);
                        continue;
                    }
                    int dot = d.LastIndexOf('.');
                    if (dot <= 0 || dot + 1 >= d.Length) continue;
                    string tld = d.Substring(dot + 1);
                    string name = d.Substring(0, dot);
                    List<string> bucket;
                    if (!byTld.TryGetValue(tld, out bucket))
                    {
                        bucket = new List<string>();
                        byTld[tld] = bucket;
                    }
                    bucket.Add(name);
                }
            }

            if (byTld.Count == 0)
                return BuildFlat(socksPort, directList.ToArray());

            var sb = new StringBuilder(Math.Min(MaxPacBytes, Math.Max(4096, extraCount * 10)));
            // Без fallback DIRECT: если Xray не работает, сайты из списка не утекут напрямую / через Windows VPN.
            sb.Append("var P=\"PROXY 127.0.0.1:").Append(port.ToString(CultureInfo.InvariantCulture))
              .Append("; SOCKS5 127.0.0.1:").Append(port.ToString(CultureInfo.InvariantCulture))
              .Append("\";\nvar S={");
            for (int i = 0; i < directList.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(EscapeJs(directList[i])).Append("\":1");
            }
            sb.Append("};\nvar C=\"");

            // Резервируем место под декодер и FindProxyForURL (~650 байт).
            int budget = MaxPacBytes - 1024;
            // Сначала кладём самые крупные зоны (.com, .ru, .net, .org...), чтобы при гипотетическом переполнении сохранились главные TLD.
            var orderedTlds = byTld.OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            for (int t = 0; t < orderedTlds.Count; t++)
            {
                string tld = orderedTlds[t].Key;
                List<string> names = orderedTlds[t].Value;
                names.Sort(StringComparer.Ordinal);
                if (sb.Length + tld.Length + 4 >= budget) break;
                sb.Append(tld).Append(':');
                string prev = "";
                for (int i = 0; i < names.Count; i++)
                {
                    string w = names[i];
                    if (w == prev) continue;
                    int max = Math.Min(Math.Min(prev.Length, w.Length), MaxPrefixLen);
                    int p = 0;
                    while (p < max && prev[p] == w[p]) p++;
                    int addLen = 1 + (w.Length - p);
                    if (sb.Length + addLen + 2 >= budget) break;
                    sb.Append((char)(PrefixBase + p)).Append(w, p, w.Length - p);
                    prev = w;
                }
                sb.Append(';');
                if (sb.Length + 4 >= budget) break;
            }

            sb.Append("\";\n");
            sb.Append("(function(){\n");
            sb.Append("  var g=C.split(';');\n");
            sb.Append("  for(var i=0;i<g.length;i++){\n");
            sb.Append("    var s=g[i];if(!s)continue;\n");
            sb.Append("    var c=s.indexOf(':');if(c<1)continue;\n");
            sb.Append("    var t='.'+s.slice(0,c),b=s.slice(c+1),prev=\"\",j=0,n=b.length;\n");
            sb.Append("    while(j<n){\n");
            sb.Append("      var p=b.charCodeAt(j++)-64,st=j;\n");
            sb.Append("      while(j<n){var x=b.charCodeAt(j);if(x>=64&&x<=91)break;j++;}\n");
            sb.Append("      prev=prev.slice(0,p)+b.slice(st,j);\n");
            sb.Append("      S[prev+t]=1;\n");
            sb.Append("    }\n");
            sb.Append("  }\n");
            sb.Append("})();\n");
            AppendFindProxy(sb);
            return sb.ToString();
        }

        private static string BuildFlat(int socksPort, string[] domains)
        {
            int port = socksPort >= 1 && socksPort <= 65535 ? socksPort : 10808;
            var sb = new StringBuilder(Math.Max(512, (domains == null ? 0 : domains.Length) * 20));
            // Без fallback DIRECT: сайты из списка идут строго через Xray (fail-closed).
            sb.Append("var P=\"PROXY 127.0.0.1:").Append(port.ToString(CultureInfo.InvariantCulture))
              .Append("; SOCKS5 127.0.0.1:").Append(port.ToString(CultureInfo.InvariantCulture))
              .Append("\";\nvar S={");
            if (domains != null)
            {
                for (int i = 0; i < domains.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append('"').Append(EscapeJs(domains[i])).Append("\":1");
                }
            }
            sb.Append("};\n");
            AppendFindProxy(sb);
            return sb.ToString();
        }

        private static void AppendFindProxy(StringBuilder sb)
        {
            sb.Append("function FindProxyForURL(url,host){\n");
            sb.Append("  if(!host)return \"DIRECT\";\n");
            sb.Append("  host=host.toLowerCase();\n");
            sb.Append("  if(host.charAt(host.length-1)==='.')host=host.slice(0,-1);\n");
            sb.Append("  var h=host;\n");
            sb.Append("  while(true){\n");
            sb.Append("    if(S[h]===1)return P;\n");
            sb.Append("    var d=h.indexOf('.');\n");
            sb.Append("    if(d<0)return \"DIRECT\";\n");
            sb.Append("    h=h.slice(d+1);\n");
            sb.Append("  }\n");
            sb.Append("}\n");
        }

        private static string NormalizeItem(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? "" : value.Trim().ToLowerInvariant().TrimEnd('.');
        }

        private static string EscapeJs(string value)
        {
            return (value ?? "").Replace("\\", "").Replace("\"", "");
        }
    }
}
