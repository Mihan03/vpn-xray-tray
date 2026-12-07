using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace BssTray
{
    internal static class Json
    {
        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024, RecursionLimit = 150 };
        }

        internal static string Write(object value) { return Serializer().Serialize(value); }
        internal static T Read<T>(string text) { return Serializer().Deserialize<T>(text); }
        internal static Dictionary<string, object> ReadObject(string text)
        {
            return Read<Dictionary<string, object>>(text);
        }

        internal static Dictionary<string, object> Object(params object[] entries)
        {
            var result = new Dictionary<string, object>();
            for (int i = 0; i < entries.Length; i += 2)
                result.Add((string)entries[i], entries[i + 1]);
            return result;
        }

        internal static object Get(IDictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) ? value : null;
        }

        internal static Dictionary<string, object> Map(object value)
        {
            return value as Dictionary<string, object>;
        }

        internal static object[] Array(object value)
        {
            var list = value as IList;
            return list == null ? new object[0] : list.Cast<object>().ToArray();
        }

        internal static string String(IDictionary<string, object> map, string key)
        {
            return Convert.ToString(Get(map, key), CultureInfo.InvariantCulture) ?? "";
        }

        internal static int Number(IDictionary<string, object> map, string key)
        {
            int value;
            return int.TryParse(String(map, key), out value) ? value : 0;
        }

        internal static bool Boolean(IDictionary<string, object> map, string key)
        {
            bool value;
            return bool.TryParse(String(map, key), out value) && value;
        }

        internal static Dictionary<string, object> ReadFile(string path)
        {
            return ReadObject(AtomicFile.Read(path));
        }
    }

    internal static class AtomicFile
    {
        internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileEx(string existing, string target, int flags);

        internal static string Read(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Utf8, true))
                return reader.ReadToEnd();
        }

        internal static void Write(string path, string value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] data = Utf8.GetBytes(value);
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }
                const int replaceExisting = 0x1;
                const int writeThrough = 0x8;
                if (!MoveFileEx(temp, path, replaceExisting | writeThrough))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 5) throw new UnauthorizedAccessException("Windows denied atomic file replacement.");
                    throw new IOException("Atomic replacement failed (Windows " + error + ").");
                }
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
        }
    }

    internal sealed class DomainRule
    {
        public string Domain { get; set; }
        public string Since { get; set; }
    }

    internal sealed class Settings
    {
        public bool Dark { get; set; }
        public string VpnKey { get; set; }
        public string VpnPingHost { get; set; }
        public string V2rayExe { get; set; }
        public string XrayExe { get; set; }
        public int SocksPort { get; set; }
        public string ActiveProfileId { get; set; }
        public string PrimaryId { get; set; }
        public string ReserveId { get; set; }
        public List<string> EnabledCategories { get; set; }
        public List<ProxySiteRule> ProxySites { get; set; }
        public bool RfListEnabled { get; set; }
        public string RfListUpdatedAt { get; set; }
        public bool SystemPacEnabled { get; set; }
        public bool CoreWanted { get; set; }
        public string RoutingRevision { get; set; }
        public List<DomainRule> Domains { get; set; }
        public string DomainRevision { get; set; }

        public Settings()
        {
            SocksPort = 10808;
            EnabledCategories = ProxyCatalog.DefaultCategoryIds();
            ProxySites = new List<ProxySiteRule>();
            SystemPacEnabled = true;
            CoreWanted = true;
            RoutingRevision = "r1";
            Domains = new List<DomainRule>();
            DomainRevision = "initial";
        }

        internal int EffectivePort { get { return SocksPort >= 1 && SocksPort <= 65535 ? SocksPort : 10808; } }
    }

    internal sealed class SettingsStore
    {
        internal static readonly string DefaultRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BssV2rayTray");
        internal readonly string Root;
        private readonly string file;
        private readonly AppLog log;

        internal SettingsStore(string root)
        {
            Root = root;
            file = Path.Combine(root, "settings.json");
            log = new AppLog(root);
        }

        // Журнал лежит в той же папке, поэтому тесты с временной папкой пишут в свой журнал.
        internal AppLog Log { get { return log; } }

        internal Settings Load()
        {
            if (!File.Exists(file))
                return new Settings();
            try { return Parse(); }
            catch (Exception ex)
            {
                if (!(ex is IOException || IsBroken(ex))) throw;
                throw new AppNotice("Не удалось прочитать настройки приложения. Проверьте файл settings.json.");
            }
        }

        // Для окна трея: повреждённый файл откладывается рядом, приложение стартует с настройками по умолчанию.
        internal Settings LoadOrRecover(out string movedTo)
        {
            movedTo = null;
            if (!File.Exists(file))
                return new Settings();
            try { return Parse(); }
            catch (Exception ex)
            {
                if (ex is IOException) throw new AppNotice("Не удалось прочитать настройки приложения. Проверьте файл settings.json.");
                if (!IsBroken(ex)) throw;
            }
            try
            {
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string target = Path.Combine(Root, "settings.broken-" + stamp + ".json");
                for (int number = 2; File.Exists(target); number++)
                    target = Path.Combine(Root, "settings.broken-" + stamp + "-" + number + ".json");
                File.Move(file, target);
                movedTo = target;
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                throw new AppNotice("Файл settings.json повреждён, и его не удалось отложить. Проверьте права на папку " + Root + ".");
            }
            return new Settings();
        }

        private Settings Parse()
        {
            var value = Json.Read<Settings>(AtomicFile.Read(file));
            if (value == null || value.Domains == null || string.IsNullOrEmpty(value.DomainRevision))
                throw new FormatException();
            return value;
        }

        private static bool IsBroken(Exception ex)
        {
            return ex is ArgumentException || ex is InvalidOperationException || ex is FormatException;
        }

        internal void Save(Settings value)
        {
            AtomicFile.Write(file, Json.Write(value));
        }
    }

    internal sealed class AppNotice : Exception
    {
        internal AppNotice(string message) : base(message) { }
    }

    internal static class Domains
    {
        internal const int Limit = 1000;

        internal static string Normalize(string input)
        {
            var value = (input ?? "").Trim();
            Uri uri;
            if (value.IndexOf("://", StringComparison.Ordinal) >= 0)
            {
                if (!Uri.TryCreate(value, UriKind.Absolute, out uri) ||
                    (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
                    uri.UserInfo.Length != 0)
                    throw new AppNotice("Введите домен или адрес сайта HTTP(S).");
                value = uri.IdnHost;
            }
            value = value.TrimEnd('.');
            IPAddress ip;
            if (value.Length == 0 || value.IndexOfAny(new[] { '/', '\\', ':', '@', '*', '#', '?', ' ' }) >= 0 ||
                IPAddress.TryParse(value, out ip))
                throw new AppNotice("Введите домен, например example.com.");
            try { value = new IdnMapping().GetAscii(value).ToLowerInvariant().TrimEnd('.'); }
            catch (ArgumentException) { throw new AppNotice("Введите корректное доменное имя."); }
            if (value.Length > 253 || IPAddress.TryParse(value, out ip) ||
                !Regex.IsMatch(value, @"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$"))
                throw new AppNotice("Введите корректное доменное имя.");
            return value;
        }

        internal static string[] Names(Settings settings)
        {
            return settings.Domains.Select(item => item.Domain).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        }
    }

    internal sealed class CommandResult
    {
        internal int ExitCode;
        internal string Output;
        internal string Error;
        internal long ElapsedMs;
    }

    internal static class Commands
    {
        internal static string Quote(string value)
        {
            var result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char ch in value)
            {
                if (ch == '\\') { slashes++; continue; }
                result.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes);
                result.Append(ch);
                slashes = 0;
            }
            result.Append('\\', slashes * 2).Append('"');
            return result.ToString();
        }

        internal static CommandResult Run(string file, int timeout, params string[] arguments)
        {
            return RunWithEnv(file, timeout, null, arguments);
        }

        internal static CommandResult RunWithEnv(string file, int timeout, IDictionary<string, string> env, params string[] arguments)
        {
            var watch = Stopwatch.StartNew();
            var info = new ProcessStartInfo(file, string.Join(" ", arguments.Select(Quote)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = AtomicFile.Utf8,
                StandardErrorEncoding = AtomicFile.Utf8
            };
            if (env != null)
            {
                foreach (var kv in env)
                    info.EnvironmentVariables[kv.Key] = kv.Value ?? "";
            }
            using (var process = Process.Start(info))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(timeout))
                {
                    try { process.Kill(); process.WaitForExit(2000); } catch (InvalidOperationException) { }
                    throw new AppNotice("Системная команда не ответила вовремя.");
                }
                return new CommandResult
                {
                    ExitCode = process.ExitCode,
                    Output = output.GetAwaiter().GetResult(),
                    Error = error.GetAwaiter().GetResult(),
                    ElapsedMs = watch.ElapsedMilliseconds
                };
            }
        }
    }

    internal static class NetSafety
    {
        private const SecurityProtocolType Tls13 = (SecurityProtocolType)12288;

        // Строго TLS 1.2 / 1.3 без устаревших TLS 1.0 и 1.1.
        internal static void ConfigureTls()
        {
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | Tls13; }
            catch (NotSupportedException)
            {
                try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
                catch (NotSupportedException) { }
            }
        }

        // Разрешает только HTTPS (а для локальных тестов --self-test также loopback http://127.0.0.1 / localhost).
        internal static bool IsSafeHttpUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            Uri uri;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri)) return false;
            if (uri.Scheme == Uri.UriSchemeHttps) return true;
            if (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) return true;
            return false;
        }

        internal static string ReadLimited(Stream stream, long contentLength, int maxBytes, string tooBigMessage)
        {
            if (contentLength > maxBytes)
                throw new AppNotice(tooBigMessage);
            using (var ms = new MemoryStream())
            {
                var buffer = new byte[16384];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (ms.Length + read > maxBytes)
                        throw new AppNotice(tooBigMessage);
                    ms.Write(buffer, 0, read);
                }
                ms.Position = 0;
                using (var reader = new StreamReader(ms, Encoding.UTF8, true))
                    return reader.ReadToEnd();
            }
        }
    }

    internal sealed class Probe
    {
        internal int Status;
        internal long Ms;
        internal bool Passed
        {
            get { return (Status >= 200 && Status < 400) || Status == 401 || Status == 403 || Status == 429; }
        }
    }

    internal static class Network
    {
        internal static readonly string[] Targets = { "https://www.youtube.com/generate_204", "https://chatgpt.com/", "https://claude.ai/" };

        internal static Probe Check(string url, int proxyPort)
        {
            var args = new List<string> { "-q", "--silent", "--max-time", "5", "--connect-timeout", "4",
                "--head", "--output", "NUL", "--write-out", "%{http_code}", "--no-location" };
            if (proxyPort > 0)
                args.AddRange(new[] { "--noproxy", "", "--proxy", "socks5h://127.0.0.1:" + proxyPort });
            else
                args.AddRange(new[] { "--noproxy", "*", "--proxy", "" });
            args.Add(url);
            try
            {
                var result = Commands.Run(Path.Combine(Environment.SystemDirectory, "curl.exe"), 6500, args.ToArray());
                int code;
                return new Probe
                {
                    Status = result.ExitCode == 0 && int.TryParse(result.Output.Trim(), out code) ? code : 0,
                    Ms = result.ElapsedMs
                };
            }
            catch (Exception ex)
            {
                if (!(ex is AppNotice || ex is System.ComponentModel.Win32Exception)) throw;
                return new Probe();
            }
        }

        internal static bool AnyBlocked(string host, IEnumerable<string> blocked)
        {
            return blocked.Any(domain => host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
        }
    }
}