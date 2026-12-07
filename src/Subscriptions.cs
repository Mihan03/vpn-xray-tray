using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace BssTray
{
    internal sealed class SubscriptionItem
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Url { get; set; }
        public bool Enabled { get; set; }
        public bool AutoUpdate { get; set; }
        public string UpdatedAt { get; set; }
        public long UploadBytes { get; set; }
        public long DownloadBytes { get; set; }
        public long TotalBytes { get; set; }
        public long ExpireUnix { get; set; }
        public int ServerCount { get; set; }
        public string LastError { get; set; }

        public SubscriptionItem() { Enabled = true; }

        internal bool HasTraffic { get { return TotalBytes > 0; } }
        internal long UsedBytes { get { return Math.Max(0, UploadBytes) + Math.Max(0, DownloadBytes); } }

        internal float TrafficRatio()
        {
            if (TotalBytes <= 0) return 0f;
            double r = (double)UsedBytes / TotalBytes;
            if (r < 0) return 0f;
            if (r > 1) return 1f;
            return (float)r;
        }

        internal string TrafficLabel()
        {
            if (TotalBytes <= 0) return "";
            return FormatBytes(UsedBytes) + " / " + FormatBytes(TotalBytes);
        }

        internal string ExpireLabel(CultureInfo culture)
        {
            if (ExpireUnix <= 0) return "без срока";
            try
            {
                var dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(ExpireUnix).ToLocalTime();
                return "до " + dt.ToString("d MMM", culture ?? CultureInfo.InvariantCulture);
            }
            catch (ArgumentOutOfRangeException) { return ""; }
        }

        internal static string FormatBytes(long bytes)
        {
            if (bytes < 0) bytes = 0;
            double gb = bytes / (1024.0 * 1024.0 * 1024.0);
            if (gb >= 100) return Math.Round(gb).ToString("0", CultureInfo.InvariantCulture) + " ГБ";
            if (gb >= 1) return gb.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU")) + " ГБ";
            double mb = bytes / (1024.0 * 1024.0);
            if (mb >= 1) return Math.Round(mb).ToString("0", CultureInfo.InvariantCulture) + " МБ";
            return Math.Round(bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " КБ";
        }
    }

    internal sealed class StoredProfile
    {
        public string Id { get; set; }
        public string SubId { get; set; }
        public string SubName { get; set; }
        public string Name { get; set; }
        public int Kind { get; set; }
        public int PingMs { get; set; }
        public Dictionary<string, string> Fields { get; set; }

        public StoredProfile() { Fields = new Dictionary<string, string>(StringComparer.Ordinal); }

        internal string ProtocolLabel
        {
            get
            {
                string sec = CoreProbe.Value(Fields, "StreamSecurity");
                switch (Kind)
                {
                    case 5: return sec == "reality" ? "VLESS · Reality" : sec == "tls" ? "VLESS · TLS" : "VLESS";
                    case 7: return "Hysteria2";
                    case 1: return "VMess";
                    case 6: return "Trojan";
                    case 3: return "Shadowsocks";
                    case 4: return "SOCKS";
                    default: return "Прокси";
                }
            }
        }

        internal ProxyProfile ToProxyProfile()
        {
            return new ProxyProfile
            {
                Id = Id ?? "",
                Name = Name ?? "",
                Kind = Kind,
                PingMs = PingMs,
                SubId = SubId ?? "",
                SubName = SubName ?? "",
                Protocol = ProtocolLabel
            };
        }
    }

    internal sealed class SubscriptionFetchResult
    {
        internal string Title;
        internal long UploadBytes;
        internal long DownloadBytes;
        internal long TotalBytes;
        internal long ExpireUnix;
        internal List<StoredProfile> Profiles = new List<StoredProfile>();
    }

    internal sealed class ImportResult
    {
        internal int Subscriptions;
        internal int Profiles;
        internal string ActiveId;
        internal int LocalPort;
    }

    internal static class LinkParser
    {
        private static readonly string[] SupportedSchemes = { "vless://", "hysteria2://", "hy2://", "vmess://", "trojan://", "ss://", "socks://" };

        internal static bool IsSingleServerLink(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string s = text.Trim();
            for (int i = 0; i < SupportedSchemes.Length; i++)
                if (s.StartsWith(SupportedSchemes[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        internal static bool IsSubscriptionUrl(string text)
        {
            return NetSafety.IsSafeHttpUrl(text);
        }

        internal static List<StoredProfile> ParseSubscriptionBody(string raw, string subId, string subName)
        {
            var result = new List<StoredProfile>();
            if (string.IsNullOrWhiteSpace(raw)) return result;

            string text = raw.Trim();
            // Если тело не содержит прямых ссылок — пробуем декодировать Base64 (стандартный формат подписок).
            if (!ContainsKnownScheme(text))
            {
                string decoded = TryDecodeBase64(text);
                if (!string.IsNullOrEmpty(decoded)) text = decoded;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                var profile = ParseLink(line, subId, subName);
                if (profile != null && seen.Add(profile.Id))
                    result.Add(profile);
            }
            return result;
        }

        internal static StoredProfile ParseLink(string link, string subId, string subName)
        {
            if (string.IsNullOrWhiteSpace(link)) return null;
            string s = link.Trim();
            try
            {
                if (s.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
                    return ParseVless(s, subId, subName);
                if (s.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase))
                    return ParseHysteria2(s, subId, subName);
                if (s.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase))
                    return ParseTrojan(s, subId, subName);
                if (s.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
                    return ParseVmess(s, subId, subName);
                if (s.StartsWith("ss://", StringComparison.OrdinalIgnoreCase))
                    return ParseShadowsocks(s, subId, subName);
                if (s.StartsWith("socks://", StringComparison.OrdinalIgnoreCase))
                    return ParseSocks(s, subId, subName);
            }
            catch (FormatException) { }
            catch (ArgumentException) { }
            return null;
        }

        private static StoredProfile ParseVless(string link, string subId, string subName)
        {
            Uri uri = new Uri(link);
            string id = Unescape(uri.UserInfo);
            string host = uri.Host;
            int port = uri.Port;
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(host) || port < 1 || port > 65535) return null;

            var q = ParseQuery(uri.Query);
            string remarks = Fragment(uri, host + ":" + port);
            string type = First(Q(q, "type"), "tcp").ToLowerInvariant();
            string security = First(Q(q, "security"), "none").ToLowerInvariant();
            string sni = First(Q(q, "sni"), Q(q, "peer"));
            string fp = Q(q, "fp");
            string pbk = Q(q, "pbk");
            string sid = Q(q, "sid");
            string spx = Q(q, "spx");
            string flow = Q(q, "flow");
            string enc = First(Q(q, "encryption"), "none");
            string reqHost = First(Q(q, "host"), Q(q, "authority"));
            string path = First(Q(q, "path"), Q(q, "serviceName"));
            string headerType = First(Q(q, "headerType"), Q(q, "mode"));
            string alpn = Q(q, "alpn");
            bool insecure = IsTrue(Q(q, "allowInsecure")) || IsTrue(Q(q, "insecure"));

            var proto = Json.Object("VlessEncryption", enc);
            if (flow.Length > 0) proto["Flow"] = flow;
            var transport = new Dictionary<string, object>();
            if (type == "grpc")
            {
                if (Q(q, "serviceName").Length > 0) transport["GrpcServiceName"] = Q(q, "serviceName");
                if (Q(q, "authority").Length > 0) transport["GrpcAuthority"] = Q(q, "authority");
                if (Q(q, "mode").Length > 0) transport["GrpcMode"] = Q(q, "mode");
            }
            else if (type == "xhttp" || type == "splithttp")
            {
                type = "xhttp";
                if (Q(q, "mode").Length > 0) transport["XhttpMode"] = Q(q, "mode");
                if (Q(q, "extra").Length > 0) transport["XhttpExtra"] = Q(q, "extra");
            }
            if (reqHost.Length > 0) transport["Host"] = reqHost;
            if (path.Length > 0) transport["Path"] = path;

            var fields = BaseFields(5, remarks, host, port, id, "");
            fields["Network"] = type == "tcp" ? "raw" : type;
            fields["StreamSecurity"] = security == "none" ? "" : security;
            fields["Sni"] = sni;
            fields["Fingerprint"] = fp;
            fields["PublicKey"] = pbk;
            fields["ShortId"] = sid;
            fields["SpiderX"] = spx;
            fields["Flow"] = flow;
            fields["RequestHost"] = reqHost;
            fields["Path"] = path;
            fields["HeaderType"] = headerType;
            fields["Alpn"] = alpn;
            if (insecure) fields["AllowInsecure"] = "1";
            fields["ProtoExtra"] = Json.Write(proto);
            if (transport.Count > 0) fields["TransportExtra"] = Json.Write(transport);

            return MakeProfile(subId, subName, 5, remarks, fields, host + ":" + port + ":" + id + ":" + type + ":" + security);
        }

        private static StoredProfile ParseHysteria2(string link, string subId, string subName)
        {
            string normalized = link.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase)
                ? "hysteria2://" + link.Substring(6) : link;
            Uri uri = new Uri(normalized);
            string pass = Unescape(uri.UserInfo);
            string host = uri.Host;
            int port = uri.Port > 0 ? uri.Port : 443;
            if (string.IsNullOrEmpty(host) || port < 1 || port > 65535) return null;

            var q = ParseQuery(uri.Query);
            string remarks = Fragment(uri, host + ":" + port);
            string sni = First(Q(q, "sni"), Q(q, "peer"));
            bool insecure = IsTrue(Q(q, "insecure")) || IsTrue(Q(q, "allowInsecure"));
            string obfs = Q(q, "obfs");
            string obfsPass = Q(q, "obfs-password");
            string mport = First(Q(q, "mport"), Q(q, "ports"));
            string alpn = Q(q, "alpn");
            string pin = First(Q(q, "pinSHA256"), Q(q, "pinsha256"));

            var proto = new Dictionary<string, object>();
            if (obfs.Equals("salamander", StringComparison.OrdinalIgnoreCase) && obfsPass.Length > 0)
                proto["SalamanderPass"] = obfsPass;
            if (mport.Length > 0) proto["Ports"] = mport;

            var fields = BaseFields(7, remarks, host, port, pass, "");
            fields["Network"] = "hysteria";
            fields["StreamSecurity"] = "tls";
            fields["Sni"] = sni;
            fields["Alpn"] = alpn;
            fields["Ports"] = mport;
            if (pin.Length > 0) fields["CertSha"] = pin;
            if (insecure) fields["AllowInsecure"] = "1";
            if (proto.Count > 0) fields["ProtoExtra"] = Json.Write(proto);

            return MakeProfile(subId, subName, 7, remarks, fields, host + ":" + port + ":" + pass + ":" + mport);
        }

        private static StoredProfile ParseTrojan(string link, string subId, string subName)
        {
            Uri uri = new Uri(link);
            string pass = Unescape(uri.UserInfo);
            string host = uri.Host;
            int port = uri.Port > 0 ? uri.Port : 443;
            if (string.IsNullOrEmpty(pass) || string.IsNullOrEmpty(host) || port < 1 || port > 65535) return null;

            var q = ParseQuery(uri.Query);
            string remarks = Fragment(uri, host + ":" + port);
            string type = First(Q(q, "type"), "tcp").ToLowerInvariant();
            string security = First(Q(q, "security"), "tls").ToLowerInvariant();
            string sni = First(Q(q, "sni"), Q(q, "peer"), host);
            string fp = Q(q, "fp");
            string reqHost = First(Q(q, "host"), Q(q, "authority"));
            string path = First(Q(q, "path"), Q(q, "serviceName"));
            string alpn = Q(q, "alpn");
            bool insecure = IsTrue(Q(q, "allowInsecure")) || IsTrue(Q(q, "insecure"));

            var fields = BaseFields(6, remarks, host, port, pass, "");
            fields["Network"] = type == "tcp" ? "raw" : type;
            fields["StreamSecurity"] = security == "none" ? "" : security;
            fields["Sni"] = sni;
            fields["Fingerprint"] = fp;
            fields["RequestHost"] = reqHost;
            fields["Path"] = path;
            fields["Alpn"] = alpn;
            if (insecure) fields["AllowInsecure"] = "1";
            if (type == "grpc")
                fields["TransportExtra"] = Json.Write(Json.Object("GrpcServiceName", path, "GrpcAuthority", reqHost));

            return MakeProfile(subId, subName, 6, remarks, fields, host + ":" + port + ":" + pass + ":" + type);
        }

        private static StoredProfile ParseVmess(string link, string subId, string subName)
        {
            string b64 = link.Substring(8).Trim();
            string jsonText = TryDecodeBase64(b64);
            if (string.IsNullOrWhiteSpace(jsonText)) return null;
            var obj = Json.ReadObject(jsonText);
            string host = Json.String(obj, "add");
            int port = Json.Number(obj, "port");
            string id = Json.String(obj, "id");
            if (string.IsNullOrEmpty(host) || port < 1 || port > 65535 || string.IsNullOrEmpty(id)) return null;

            string remarks = First(Json.String(obj, "ps"), host + ":" + port);
            string net = First(Json.String(obj, "net"), "tcp").ToLowerInvariant();
            string tls = Json.String(obj, "tls").ToLowerInvariant();
            string scy = First(Json.String(obj, "scy"), "auto");
            string aid = First(Json.String(obj, "aid"), "0");
            string sni = First(Json.String(obj, "sni"), Json.String(obj, "host"));
            string reqHost = Json.String(obj, "host");
            string path = Json.String(obj, "path");
            string headerType = Json.String(obj, "type");
            string fp = Json.String(obj, "fp");
            string alpn = Json.String(obj, "alpn");

            var fields = BaseFields(1, remarks, host, port, id, "");
            fields["AlterId"] = aid;
            fields["Security"] = scy;
            fields["Network"] = net == "tcp" ? "raw" : net;
            fields["StreamSecurity"] = tls == "tls" ? "tls" : "";
            fields["Sni"] = sni;
            fields["RequestHost"] = reqHost;
            fields["Path"] = path;
            fields["HeaderType"] = headerType;
            fields["Fingerprint"] = fp;
            fields["Alpn"] = alpn;
            fields["ProtoExtra"] = Json.Write(Json.Object("VmessSecurity", scy));

            return MakeProfile(subId, subName, 1, remarks, fields, host + ":" + port + ":" + id + ":" + net);
        }

        private static StoredProfile ParseShadowsocks(string link, string subId, string subName)
        {
            string body = link.Substring(5);
            string remarks = "";
            int hash = body.IndexOf('#');
            if (hash >= 0) { remarks = Unescape(body.Substring(hash + 1)); body = body.Substring(0, hash); }
            int queryIdx = body.IndexOf('?');
            if (queryIdx >= 0) body = body.Substring(0, queryIdx);

            string method, pass, host;
            int port;
            int at = body.LastIndexOf('@');
            if (at >= 0)
            {
                string userInfo = body.Substring(0, at);
                string decoded = userInfo.Contains(":") ? Unescape(userInfo) : TryDecodeBase64(userInfo);
                if (string.IsNullOrEmpty(decoded)) return null;
                int colon = decoded.IndexOf(':');
                if (colon <= 0) return null;
                method = decoded.Substring(0, colon);
                pass = decoded.Substring(colon + 1);
                if (!SplitHostPort(body.Substring(at + 1), out host, out port)) return null;
            }
            else
            {
                string decoded = TryDecodeBase64(body);
                if (string.IsNullOrEmpty(decoded)) return null;
                int at2 = decoded.LastIndexOf('@');
                if (at2 <= 0) return null;
                string cred = decoded.Substring(0, at2);
                int colon = cred.IndexOf(':');
                if (colon <= 0) return null;
                method = cred.Substring(0, colon);
                pass = cred.Substring(colon + 1);
                if (!SplitHostPort(decoded.Substring(at2 + 1), out host, out port)) return null;
            }

            if (string.IsNullOrEmpty(remarks)) remarks = host + ":" + port;
            var fields = BaseFields(3, remarks, host, port, pass, "");
            fields["Security"] = method;
            fields["Network"] = "raw";
            fields["ProtoExtra"] = Json.Write(Json.Object("ShadowsocksMethod", method));
            return MakeProfile(subId, subName, 3, remarks, fields, host + ":" + port + ":" + method + ":" + pass);
        }

        private static StoredProfile ParseSocks(string link, string subId, string subName)
        {
            Uri uri = new Uri(link);
            string host = uri.Host;
            int port = uri.Port;
            if (string.IsNullOrEmpty(host) || port < 1 || port > 65535) return null;
            string user = "", pass = "";
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                string raw = uri.UserInfo.Contains(":") ? Unescape(uri.UserInfo) : (TryDecodeBase64(uri.UserInfo) ?? Unescape(uri.UserInfo));
                int colon = raw.IndexOf(':');
                if (colon >= 0) { user = raw.Substring(0, colon); pass = raw.Substring(colon + 1); }
                else user = raw;
            }
            string remarks = Fragment(uri, host + ":" + port);
            var fields = BaseFields(4, remarks, host, port, pass, user);
            fields["Network"] = "raw";
            return MakeProfile(subId, subName, 4, remarks, fields, host + ":" + port + ":" + user);
        }

        private static Dictionary<string, string> BaseFields(int kind, string remarks, string host, int port, string pass, string user)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "ConfigType", kind.ToString(CultureInfo.InvariantCulture) },
                { "Remarks", remarks },
                { "Address", host },
                { "Port", port.ToString(CultureInfo.InvariantCulture) },
                { "Password", pass },
                { "Id", pass },
                { "Username", user }
            };
        }

        private static StoredProfile MakeProfile(string subId, string subName, int kind, string remarks,
            Dictionary<string, string> fields, string fingerprint)
        {
            string id = StableId((subId ?? "") + "|" + kind + "|" + fingerprint + "|" + remarks);
            fields["IndexId"] = id;
            return new StoredProfile
            {
                Id = id,
                SubId = subId ?? "",
                SubName = subName ?? "",
                Name = remarks,
                Kind = kind,
                Fields = fields
            };
        }

        internal static string StableId(string input)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(AtomicFile.Utf8.GetBytes(input ?? ""));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        internal static void ParseUserInfo(string header, out long up, out long down, out long total, out long expire)
        {
            up = down = total = expire = 0;
            if (string.IsNullOrWhiteSpace(header)) return;
            foreach (string part in header.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string k = part.Substring(0, eq).Trim().ToLowerInvariant();
                string v = part.Substring(eq + 1).Trim();
                long num;
                if (!long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out num)) continue;
                if (k == "upload") up = num;
                else if (k == "download") down = num;
                else if (k == "total") total = num;
                else if (k == "expire") expire = num;
            }
        }

        internal static string ParseProfileTitle(string header)
        {
            if (string.IsNullOrWhiteSpace(header)) return "";
            string s = header.Trim();
            if (s.StartsWith("base64:", StringComparison.OrdinalIgnoreCase))
            {
                string dec = TryDecodeBase64(s.Substring(7).Trim());
                return string.IsNullOrWhiteSpace(dec) ? "" : dec.Trim();
            }
            return Unescape(s).Trim();
        }

        private static bool ContainsKnownScheme(string text)
        {
            for (int i = 0; i < SupportedSchemes.Length; i++)
                if (text.IndexOf(SupportedSchemes[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        internal static string TryDecodeBase64(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string clean = new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray())
                .Replace('-', '+').Replace('_', '/');
            int rem = clean.Length % 4;
            if (rem == 2) clean += "==";
            else if (rem == 3) clean += "=";
            else if (rem == 1) return null;
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(clean)); }
            catch (FormatException) { return null; }
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query)) return map;
            string trimmed = query.StartsWith("?", StringComparison.Ordinal) ? query.Substring(1) : query;
            foreach (string pair in trimmed.Split('&'))
            {
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=');
                if (eq < 0) map[Unescape(pair)] = "";
                else map[Unescape(pair.Substring(0, eq))] = Unescape(pair.Substring(eq + 1));
            }
            return map;
        }

        private static string Q(Dictionary<string, string> map, string key)
        {
            string v;
            return map.TryGetValue(key, out v) ? v : "";
        }

        private static string Fragment(Uri uri, string fallback)
        {
            string f = uri.Fragment;
            if (!string.IsNullOrEmpty(f) && f.StartsWith("#", StringComparison.Ordinal)) f = f.Substring(1);
            f = Unescape(f).Trim();
            return f.Length > 0 ? f : fallback;
        }

        private static string Unescape(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            try { return Uri.UnescapeDataString(text.Replace('+', ' ')); }
            catch (UriFormatException) { return text; }
        }

        private static bool SplitHostPort(string hostPort, out string host, out int port)
        {
            host = ""; port = 0;
            if (string.IsNullOrWhiteSpace(hostPort)) return false;
            string s = hostPort.Trim();
            int colon;
            if (s.StartsWith("[", StringComparison.Ordinal))
            {
                int close = s.IndexOf(']');
                if (close <= 0 || close + 2 >= s.Length || s[close + 1] != ':') return false;
                host = s.Substring(1, close - 1);
                return int.TryParse(s.Substring(close + 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out port) && port >= 1 && port <= 65535;
            }
            colon = s.LastIndexOf(':');
            if (colon <= 0) return false;
            host = s.Substring(0, colon);
            return int.TryParse(s.Substring(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out port) && port >= 1 && port <= 65535;
        }

        private static bool IsTrue(string v)
        {
            return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        private static string First(params string[] values)
        {
            for (int i = 0; i < values.Length; i++)
                if (!string.IsNullOrEmpty(values[i])) return values[i];
            return "";
        }
    }

    internal static class SubscriptionFetcher
    {
        private const int MaxSubscriptionBytes = 4 * 1024 * 1024;

        static SubscriptionFetcher()
        {
            NetSafety.ConfigureTls();
        }

        internal static SubscriptionFetchResult Fetch(string url, string subId, string fallbackName, int localProxyPort = 0)
        {
            if (!LinkParser.IsSubscriptionUrl(url))
                throw new AppNotice("Для безопасности поддерживаются только адреса подписки https://.");
            try
            {
                return FetchOnce(url, subId, fallbackName, 0);
            }
            catch (WebException)
            {
                if (localProxyPort > 0)
                {
                    try { return FetchOnce(url, subId, fallbackName, localProxyPort); }
                    catch (WebException ex2) { throw new AppNotice("Не удалось загрузить подписку: " + FriendlyWeb(ex2)); }
                }
                throw new AppNotice("Не удалось загрузить подписку. Проверьте адрес и доступ к сети.");
            }
        }

        private static SubscriptionFetchResult FetchOnce(string url, string subId, string fallbackName, int proxyPort)
        {
            NetSafety.ConfigureTls();
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 15000;
            req.ReadWriteTimeout = 15000;
            req.UserAgent = "v2rayN/7.24";
            req.AllowAutoRedirect = true;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            if (proxyPort > 0)
                req.Proxy = new WebProxy("127.0.0.1", proxyPort);
            else
                req.Proxy = null;

            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                if (resp.ResponseUri != null && !NetSafety.IsSafeHttpUrl(resp.ResponseUri.AbsoluteUri))
                    throw new AppNotice("Сервер перенаправил подписку на незащищённый HTTP.");
                string body;
                using (var stream = resp.GetResponseStream())
                    body = NetSafety.ReadLimited(stream, resp.ContentLength, MaxSubscriptionBytes,
                        "Ответ сервера подписки слишком большой (лимит 4 МБ).");
                var res = new SubscriptionFetchResult();
                string titleHeader = resp.Headers["profile-title"];
                res.Title = LinkParser.ParseProfileTitle(titleHeader);
                if (string.IsNullOrEmpty(res.Title)) res.Title = fallbackName;
                if (string.IsNullOrEmpty(res.Title))
                {
                    Uri uri;
                    res.Title = Uri.TryCreate(url, UriKind.Absolute, out uri) ? uri.Host : "Подписка";
                }
                LinkParser.ParseUserInfo(resp.Headers["subscription-userinfo"],
                    out res.UploadBytes, out res.DownloadBytes, out res.TotalBytes, out res.ExpireUnix);
                res.Profiles = LinkParser.ParseSubscriptionBody(body, subId, res.Title);
                if (res.Profiles.Count == 0)
                    throw new AppNotice("В подписке не найдено поддерживаемых серверов.");
                return res;
            }
        }

        private static string FriendlyWeb(WebException ex)
        {
            var http = ex.Response as HttpWebResponse;
            if (http != null) return "HTTP " + (int)http.StatusCode;
            return "сервер не ответил";
        }
    }

    internal sealed class SubscriptionStore
    {
        private readonly object sync = new object();
        private readonly string subsPath;
        private readonly string profilesPath;
        private readonly bool persist;
        private List<SubscriptionItem> subscriptions = new List<SubscriptionItem>();
        private List<StoredProfile> profiles = new List<StoredProfile>();

        internal SubscriptionStore(string root, bool persist = true)
        {
            this.persist = persist;
            subsPath = Path.Combine(root, "subscriptions.json");
            profilesPath = Path.Combine(root, "profiles.json");
            if (persist) Load();
        }

        internal bool HasData
        {
            get { lock (sync) { return subscriptions.Count > 0 || profiles.Count > 0; } }
        }

        internal List<SubscriptionItem> GetSubscriptions()
        {
            lock (sync) { return subscriptions.ToList(); }
        }

        internal SubscriptionItem FindSubscription(string subId)
        {
            if (string.IsNullOrEmpty(subId)) return null;
            lock (sync) { return subscriptions.FirstOrDefault(x => x.Id == subId); }
        }

        internal List<ProxyProfile> GetProxyProfiles()
        {
            lock (sync)
            {
                var disabled = new HashSet<string>(subscriptions.Where(s => !s.Enabled).Select(s => s.Id), StringComparer.Ordinal);
                return ProxyProfile.SortByPing(profiles
                    .Where(p => string.IsNullOrEmpty(p.SubId) || !disabled.Contains(p.SubId))
                    .Select(p => p.ToProxyProfile()));
            }
        }

        internal List<Dictionary<string, string>> AllRows()
        {
            lock (sync)
            {
                var disabled = new HashSet<string>(subscriptions.Where(s => !s.Enabled).Select(s => s.Id), StringComparer.Ordinal);
                return profiles
                    .Where(p => string.IsNullOrEmpty(p.SubId) || !disabled.Contains(p.SubId))
                    .Select(p => p.Fields)
                    .Where(f => f != null && f.Count > 0)
                    .ToList();
            }
        }

        internal Dictionary<string, string> FindRow(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            lock (sync)
            {
                var match = profiles.FirstOrDefault(p => p.Id == id);
                return match == null ? null : match.Fields;
            }
        }

        internal StoredProfile FindStored(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            lock (sync) { return profiles.FirstOrDefault(p => p.Id == id); }
        }

        internal int WorkingCountForSub(string subId)
        {
            lock (sync) { return profiles.Count(p => p.SubId == subId && p.PingMs > 0); }
        }

        internal void SavePings(Dictionary<string, int> pings)
        {
            if (pings == null || pings.Count == 0) return;
            lock (sync)
            {
                for (int i = 0; i < profiles.Count; i++)
                {
                    int ms;
                    if (pings.TryGetValue(profiles[i].Id, out ms))
                        profiles[i].PingMs = ms;
                }
                SaveLocked();
            }
        }

        internal void ReplaceSubscription(SubscriptionItem sub, List<StoredProfile> nextProfiles)
        {
            lock (sync)
            {
                var oldPings = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var old in profiles.Where(p => p.SubId == sub.Id))
                    if (old.PingMs != 0) oldPings[old.Id] = old.PingMs;

                foreach (var np in nextProfiles)
                {
                    np.SubId = sub.Id;
                    np.SubName = sub.Name;
                    int prevMs;
                    if (np.PingMs == 0 && oldPings.TryGetValue(np.Id, out prevMs)) np.PingMs = prevMs;
                }

                int idx = subscriptions.FindIndex(x => x.Id == sub.Id);
                if (idx >= 0) subscriptions[idx] = sub;
                else subscriptions.Add(sub);

                profiles.RemoveAll(p => p.SubId == sub.Id);
                profiles.AddRange(nextProfiles);
                sub.ServerCount = nextProfiles.Count;
                SaveLocked();
            }
        }

        internal StoredProfile AddSingleLink(string link, string customName = null)
        {
            var parsed = LinkParser.ParseLink(link, "", "Вручную");
            if (parsed == null)
                throw new AppNotice("Не удалось распознать ссылку сервера. Поддерживаются vless://, hy2://, vmess://, trojan://, ss://.");
            if (!string.IsNullOrWhiteSpace(customName))
            {
                parsed.Name = customName.Trim();
                parsed.Fields["Remarks"] = parsed.Name;
            }
            lock (sync)
            {
                profiles.RemoveAll(p => p.Id == parsed.Id);
                profiles.Insert(0, parsed);
                SaveLocked();
            }
            return parsed;
        }

        internal void ToggleSubscription(string subId)
        {
            lock (sync)
            {
                var sub = subscriptions.FirstOrDefault(x => x.Id == subId);
                if (sub == null) return;
                sub.Enabled = !sub.Enabled;
                SaveLocked();
            }
        }

        internal void RemoveSubscription(string subId)
        {
            lock (sync)
            {
                subscriptions.RemoveAll(x => x.Id == subId);
                profiles.RemoveAll(p => p.SubId == subId);
                SaveLocked();
            }
        }

        // Оффлайн-импорт подписок и уже загруженных профилей из локальной базы v2rayN (без сетевых запросов).
        internal ImportResult ImportFromV2ray(string v2rayExe)
        {
            var app = V2ray.Discover(v2rayExe);
            if (app == null)
                throw new AppNotice("Папка v2rayN с базой guiNDB.db не найдена.");
            string root = Path.GetDirectoryName(app.Exe);
            string dbPath = Path.Combine(root, @"guiConfigs\guiNDB.db");
            var guiConfig = app.ReadConfig();
            string activeId = Json.String(guiConfig, "IndexId");
            int localPort = app.GetLocalPort(guiConfig);

            var importedSubs = new List<SubscriptionItem>();
            var subNameById = new Dictionary<string, string>(StringComparer.Ordinal);
            var importedProfiles = new List<StoredProfile>();

            using (var db = new Sqlite(dbPath))
            {
                bool hasSub = db.Query("SELECT name FROM sqlite_master WHERE type='table' AND name='SubItem'").Count > 0;
                if (hasSub)
                {
                    foreach (var row in db.Query("SELECT Id, Remarks, Url, Enabled FROM SubItem"))
                    {
                        string id = CoreProbe.Value(row, "Id");
                        string url = CoreProbe.Value(row, "Url").Trim();
                        string name = CoreProbe.Value(row, "Remarks").Trim();
                        if (id.Length == 0) continue;
                        if (name.Length == 0) name = "Подписка";
                        subNameById[id] = name;
                        importedSubs.Add(new SubscriptionItem
                        {
                            Id = id,
                            Name = name,
                            Url = url,
                            Enabled = CoreProbe.Value(row, "Enabled") != "0",
                            AutoUpdate = false,
                            UpdatedAt = ""
                        });
                    }
                }

                var delays = new Dictionary<string, int>(StringComparer.Ordinal);
                bool hasEx = db.Query("SELECT name FROM sqlite_master WHERE type='table' AND name='ProfileExItem'").Count > 0;
                if (hasEx)
                {
                    foreach (var row in db.Query("SELECT IndexId, Delay FROM ProfileExItem"))
                        delays[CoreProbe.Value(row, "IndexId")] = CoreProbe.Int(row, "Delay");
                }

                foreach (var row in db.Query("SELECT * FROM ProfileItem"))
                {
                    string id = CoreProbe.Value(row, "IndexId");
                    if (id.Length == 0) continue;
                    string subId = CoreProbe.Value(row, "Subid");
                    string subName;
                    if (!subNameById.TryGetValue(subId, out subName)) subName = subId.Length > 0 ? "Подписка" : "Вручную";
                    int delay;
                    delays.TryGetValue(id, out delay);
                    importedProfiles.Add(new StoredProfile
                    {
                        Id = id,
                        SubId = subId,
                        SubName = subName,
                        Name = CoreProbe.Value(row, "Remarks"),
                        Kind = CoreProbe.Int(row, "ConfigType"),
                        PingMs = delay,
                        Fields = new Dictionary<string, string>(row, StringComparer.Ordinal)
                    });
                }
            }

            foreach (var s in importedSubs)
                s.ServerCount = importedProfiles.Count(p => p.SubId == s.Id);

            lock (sync)
            {
                foreach (var s in importedSubs)
                {
                    int idx = subscriptions.FindIndex(x => x.Id == s.Id || (!string.IsNullOrEmpty(s.Url) && x.Url == s.Url));
                    if (idx >= 0) subscriptions[idx] = s;
                    else subscriptions.Add(s);
                }
                var existing = new HashSet<string>(profiles.Select(p => p.Id), StringComparer.Ordinal);
                foreach (var p in importedProfiles)
                {
                    if (existing.Contains(p.Id))
                    {
                        int idx = profiles.FindIndex(x => x.Id == p.Id);
                        if (idx >= 0) profiles[idx] = p;
                    }
                    else
                    {
                        profiles.Add(p);
                        existing.Add(p.Id);
                    }
                }
                SaveLocked();
            }

            return new ImportResult
            {
                Subscriptions = importedSubs.Count,
                Profiles = importedProfiles.Count,
                ActiveId = activeId,
                LocalPort = localPort
            };
        }

        private const string DpapiPrefix = "DPAPI:";
        private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("BssV2rayTray.Subscriptions.v1");

        private static string ProtectText(string plain)
        {
            byte[] raw = AtomicFile.Utf8.GetBytes(plain ?? "");
            byte[] cipher = ProtectedData.Protect(raw, DpapiEntropy, DataProtectionScope.CurrentUser);
            return DpapiPrefix + Convert.ToBase64String(cipher);
        }

        private static string UnprotectText(string stored, out bool wasPlain)
        {
            wasPlain = false;
            if (string.IsNullOrEmpty(stored)) return "";
            if (!stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                wasPlain = true;
                return stored;
            }
            byte[] cipher = Convert.FromBase64String(stored.Substring(DpapiPrefix.Length).Trim());
            byte[] raw = ProtectedData.Unprotect(cipher, DpapiEntropy, DataProtectionScope.CurrentUser);
            return AtomicFile.Utf8.GetString(raw);
        }

        private void Load()
        {
            lock (sync)
            {
                bool migrate = false;
                try
                {
                    if (File.Exists(subsPath))
                    {
                        bool plain;
                        string json = UnprotectText(AtomicFile.Read(subsPath), out plain);
                        subscriptions = Json.Read<List<SubscriptionItem>>(json) ?? new List<SubscriptionItem>();
                        if (plain) migrate = true;
                    }
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is ArgumentException || ex is InvalidOperationException ||
                          ex is UnauthorizedAccessException || ex is CryptographicException || ex is FormatException)) throw;
                    subscriptions = new List<SubscriptionItem>();
                }
                try
                {
                    if (File.Exists(profilesPath))
                    {
                        bool plain;
                        string json = UnprotectText(AtomicFile.Read(profilesPath), out plain);
                        profiles = Json.Read<List<StoredProfile>>(json) ?? new List<StoredProfile>();
                        if (plain) migrate = true;
                    }
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException || ex is ArgumentException || ex is InvalidOperationException ||
                          ex is UnauthorizedAccessException || ex is CryptographicException || ex is FormatException)) throw;
                    profiles = new List<StoredProfile>();
                }
                if (migrate) SaveLocked();
            }
        }

        private void SaveLocked()
        {
            if (!persist) return;
            try
            {
                AtomicFile.Write(subsPath, ProtectText(Json.Write(subscriptions)));
                AtomicFile.Write(profilesPath, ProtectText(Json.Write(profiles)));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (CryptographicException) { }
        }
    }
}
