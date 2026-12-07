using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BssTray
{
    internal enum ProfileSort { Ping, Usage, Name }

    internal sealed class ProxyProfile
    {
        internal string Id;
        internal string Name;
        internal int Kind;
        internal string SubId;
        internal string SubName;
        internal string Protocol;
        // Задержка в миллисекундах: >0 — ответил, -1 — не ответил или не поддерживается, 0 — ещё не проверялся.
        internal int PingMs;
        // Накопленное время стабильной работы (сек) и взвешенный балл с затуханием за 14 дней.
        internal long UsageSeconds;
        internal double UsageScore;
        public override string ToString() { return string.IsNullOrEmpty(Name) ? "Без имени" : Name; }
        internal string PingLabel
        {
            get { return PingMs > 0 ? PingMs + " мс" : PingMs < 0 ? "×" : ""; }
        }
        internal bool IsFrequent { get { return UsageSeconds >= UsageStore.MinFrequentSeconds; } }
        internal string UsageLabel { get { return UsageStore.FormatDuration(UsageSeconds); } }

        internal static List<ProxyProfile> SortByPing(IEnumerable<ProxyProfile> items)
        {
            return Sort(items, ProfileSort.Ping);
        }

        internal static List<ProxyProfile> Sort(IEnumerable<ProxyProfile> items, ProfileSort mode)
        {
            if (mode == ProfileSort.Name)
            {
                return items
                    .OrderBy(x => x.Name ?? "", StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => x.Id ?? "", StringComparer.Ordinal)
                    .ToList();
            }
            if (mode == ProfileSort.Usage)
            {
                return items
                    .OrderByDescending(x => x.IsFrequent ? 1 : 0)
                    .ThenByDescending(x => x.UsageScore)
                    .ThenBy(x => x.PingMs > 0 ? 0 : x.PingMs == 0 ? 1 : 2)
                    .ThenBy(x => x.PingMs > 0 ? x.PingMs : int.MaxValue)
                    .ThenBy(x => x.Name ?? "", StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => x.Id ?? "", StringComparer.Ordinal)
                    .ToList();
            }
            return items
                .OrderBy(x => x.PingMs > 0 ? 0 : x.PingMs == 0 ? 1 : 2)
                .ThenBy(x => x.PingMs > 0 ? x.PingMs : int.MaxValue)
                .ThenByDescending(x => x.UsageScore)
                .ThenBy(x => x.Name ?? "", StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Id ?? "", StringComparer.Ordinal)
                .ToList();
        }

        internal static List<ProxyProfile> Filter(IEnumerable<ProxyProfile> items, string query, bool aliveOnly, string keepId = null)
        {
            return Filter(items, query, aliveOnly, false, ProfileSort.Ping, keepId);
        }

        internal static List<ProxyProfile> Filter(IEnumerable<ProxyProfile> items, string query, bool aliveOnly,
            bool frequentOnly, ProfileSort sortMode, string keepId = null)
        {
            string[] terms = string.IsNullOrWhiteSpace(query)
                ? new string[0]
                : query.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var list = new List<ProxyProfile>();
            ProxyProfile kept = null;
            foreach (var item in items)
            {
                bool matches = (!aliveOnly || item.PingMs > 0) &&
                    (!frequentOnly || item.IsFrequent) &&
                    MatchesTerms(item, terms);
                if (matches) list.Add(item);
                else if (keepId != null && item.Id == keepId) kept = item;
            }
            var sorted = Sort(list, sortMode);
            if (kept != null) sorted.Insert(0, kept);
            return sorted;
        }

        private static bool MatchesTerms(ProxyProfile item, string[] terms)
        {
            if (terms.Length == 0) return true;
            string hay = (item.Name ?? "") + " " + (item.SubName ?? "") + " " + (item.Protocol ?? "") + " " + (item.Id ?? "");
            for (int i = 0; i < terms.Length; i++)
                if (hay.IndexOf(terms[i], StringComparison.OrdinalIgnoreCase) < 0) return false;
            return true;
        }
    }

    internal sealed class ProxyTest
    {
        internal string Error;
        internal Probe[] Probes;
        internal bool Available
        {
            get { return Probes != null && Probes.Any(x => x != null) && Probes.All(x => x == null || x.Passed); }
        }
        internal long MedianMs
        {
            get
            {
                if (!Available) return 0;
                var values = Probes.Where(x => x != null).Select(x => x.Ms).OrderBy(x => x).ToArray();
                return values[values.Length / 2];
            }
        }
    }

    internal static class CoreProbe
    {
        internal static ProxyTest NetworkTest(int port, string[] blocked)
        {
            var work = Network.Targets.Select(url => Task.Run(delegate
            {
                if (Network.AnyBlocked(new Uri(url).Host, blocked)) return null;
                return port > 0 ? ProbePort(port, url, 4500, CancellationToken.None) : Network.Check(url, port);
            })).ToArray();
            Task.WaitAll(work);
            return new ProxyTest { Probes = work.Select(x => x.Result).ToArray() };
        }

        internal static int FreePort()
        {
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            try { return ((IPEndPoint)socket.LocalEndpoint).Port; }
            finally { socket.Stop(); }
        }

        // Xray на этой машине открывает порт за 2,5–3 с (антивирус проверяет exe при запуске), под нагрузкой дольше.
        internal const int StartTimeoutMs = 10000;

        internal static ProxyTest Check(string xray, Dictionary<string, string> profile,
            Dictionary<string, object> config, string[] blocked)
        {
            if (!File.Exists(xray))
                return new ProxyTest { Error = "Не найден xray.exe — проверьте настройки ядра Xray." };
            try
            {
                int port = FreePort();
                var outbound = Outbound(profile, config);
                var coreConfig = Json.Object("log", Json.Object("loglevel", "none"),
                    "inbounds", new[] { Json.Object("listen", "127.0.0.1", "port", port, "protocol", "socks") },
                    "outbounds", new[] { outbound });
                using (var process = Start(xray, coreConfig))
                {
                    try
                    {
                        bool listening = V2rayProcess.WaitFor(delegate
                        {
                            return process.HasExited || V2rayProcess.ListenPid(port) == process.Id;
                        }, StartTimeoutMs);
                        if (!listening || process.HasExited || V2rayProcess.ListenPid(port) != process.Id)
                            return new ProxyTest { Error = "Не удалось запустить проверку профиля." };
                        return NetworkTest(port, blocked);
                    }
                    finally
                    {
                        try
                        {
                            if (!process.HasExited)
                            {
                                process.Kill();
                                process.WaitForExit(2500);
                            }
                        }
                        catch (InvalidOperationException) { }
                    }
                }
            }
            catch (AppNotice ex) { return new ProxyTest { Error = ex.Message }; }
            catch (Exception ex)
            {
                if (!(ex is ArgumentException || ex is InvalidOperationException || ex is IOException ||
                      ex is System.ComponentModel.Win32Exception)) throw;
                return new ProxyTest { Error = "Не удалось проверить профиль." };
            }
        }

        // Быстрый массовый Real Ping через один процесс Xray на батч (как в v2rayN): по умолчанию проверяет TLS YouTube,
        // чтобы в топ попадали только серверы, через которые реально открываются YouTube и AI (отсеивая RU-узлы).
        internal static Dictionary<string, int> PingAll(string xray, List<Dictionary<string, string>> rows,
            Dictionary<string, object> config, CancellationToken cancel, Action<int, int> progress = null,
            string pingHost = "www.youtube.com", int pingPort = 443, string pingPath = "/generate_204",
            bool useTls = true, int timeoutMs = 3000)
        {
            if (!File.Exists(xray))
                throw new AppNotice("Не найден xray.exe — проверьте настройки ядра Xray.");
            var results = new Dictionary<string, int>(StringComparer.Ordinal);
            if (rows == null || rows.Count == 0) return results;

            int total = rows.Count;
            int done = 0;
            var ready = new List<Tuple<string, Dictionary<string, object>>>();
            for (int i = 0; i < rows.Count; i++)
            {
                string id = Value(rows[i], "IndexId");
                if (id.Length == 0) { done++; continue; }
                try
                {
                    var outbound = Outbound(rows[i], config);
                    ready.Add(Tuple.Create(id, outbound));
                }
                catch (AppNotice)
                {
                    results[id] = -1;
                    done++;
                }
                catch (ArgumentException)
                {
                    results[id] = -1;
                    done++;
                }
                catch (InvalidOperationException)
                {
                    results[id] = -1;
                    done++;
                }
            }
            if (progress != null && done > 0) progress(done, total);

            const int batchSize = 180;
            const int concurrency = 96;
            for (int offset = 0; offset < ready.Count; offset += batchSize)
            {
                cancel.ThrowIfCancellationRequested();
                int count = Math.Min(batchSize, ready.Count - offset);
                var batch = ready.GetRange(offset, count);
                PingBatch(xray, batch, concurrency, pingHost, pingPort, pingPath, useTls, timeoutMs, cancel,
                    results, ref done, total, progress);
            }
            return results;
        }

        private static void PingBatch(string xray, List<Tuple<string, Dictionary<string, object>>> batch, int concurrency,
            string pingHost, int pingPort, string pingPath, bool useTls, int timeoutMs, CancellationToken cancel,
            Dictionary<string, int> results, ref int done, int total, Action<int, int> progress)
        {
            cancel.ThrowIfCancellationRequested();
            int count = batch.Count;
            if (count == 0) return;

            var ports = ReservePorts(count);
            var inbounds = new object[count];
            var outbounds = new object[count];
            var rules = new object[count];
            for (int i = 0; i < count; i++)
            {
                string inTag = "in-" + i;
                string outTag = "out-" + i;
                batch[i].Item2["tag"] = outTag;
                inbounds[i] = Json.Object("listen", "127.0.0.1", "port", ports[i], "protocol", "socks", "tag", inTag);
                outbounds[i] = batch[i].Item2;
                rules[i] = Json.Object("type", "field", "inboundTag", new[] { inTag }, "outboundTag", outTag);
            }

            var coreConfig = Json.Object("log", Json.Object("loglevel", "none"),
                "inbounds", inbounds, "outbounds", outbounds,
                "routing", Json.Object("rules", rules));

            bool startedOk = false;
            var batchResults = new int[count];
            using (var process = Start(xray, coreConfig))
            {
                try
                {
                    int firstPort = ports[0], lastPort = ports[count - 1];
                    bool listening = V2rayProcess.WaitFor(delegate
                    {
                        return cancel.IsCancellationRequested || process.HasExited ||
                            V2rayProcess.ListenPid(firstPort) == process.Id && V2rayProcess.ListenPid(lastPort) == process.Id;
                    }, StartTimeoutMs);
                    cancel.ThrowIfCancellationRequested();
                    if (listening && !process.HasExited && V2rayProcess.ListenPid(firstPort) == process.Id)
                    {
                        startedOk = true;
                        int localDone = done;
                        using (var gate = new SemaphoreSlim(concurrency))
                        {
                            var tasks = new Task[count];
                            for (int i = 0; i < count; i++)
                            {
                                int idx = i;
                                tasks[idx] = PingOneAsync(gate, ports[idx], pingHost, pingPort, pingPath, useTls, timeoutMs, cancel,
                                    delegate(int ms)
                                    {
                                        batchResults[idx] = ms;
                                        int now = Interlocked.Increment(ref localDone);
                                        if (progress != null) progress(now, total);
                                    });
                            }
                            Task.WaitAll(tasks);
                        }
                        done = localDone;
                    }
                }
                finally
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill();
                            process.WaitForExit(2500);
                        }
                    }
                    catch (InvalidOperationException) { }
                }
            }

            if (startedOk)
            {
                for (int i = 0; i < count; i++)
                    results[batch[i].Item1] = batchResults[i];
                return;
            }

            // Если один из профилей в батче отклонён Xray — изолируем его делением пополам, не ломая пинг остальных.
            if (count == 1)
            {
                results[batch[0].Item1] = -1;
                done++;
                if (progress != null) progress(done, total);
                return;
            }
            int mid = count / 2;
            PingBatch(xray, batch.GetRange(0, mid), concurrency, pingHost, pingPort, pingPath, useTls, timeoutMs, cancel, results, ref done, total, progress);
            PingBatch(xray, batch.GetRange(mid, count - mid), concurrency, pingHost, pingPort, pingPath, useTls, timeoutMs, cancel, results, ref done, total, progress);
        }

        private static int[] ReservePorts(int count)
        {
            var listeners = new TcpListener[count];
            var ports = new int[count];
            try
            {
                for (int i = 0; i < count; i++)
                {
                    listeners[i] = new TcpListener(IPAddress.Loopback, 0);
                    listeners[i].Start();
                    ports[i] = ((IPEndPoint)listeners[i].LocalEndpoint).Port;
                }
                return ports;
            }
            finally
            {
                for (int i = 0; i < count; i++)
                    if (listeners[i] != null) try { listeners[i].Stop(); } catch (SocketException) { }
            }
        }

        internal static int PingPort(int socksPort, string host, int port, string path,
            bool useTls, int timeoutMs, CancellationToken cancel, bool acceptRestricted = false)
        {
            return PingSocksHttpAsync(socksPort, host, port, path, useTls, timeoutMs, cancel, acceptRestricted, null).GetAwaiter().GetResult();
        }

        // Одна проверка сайта через локальный SOCKS-порт без curl.exe: HTTP-код и полное время ответа.
        internal static Probe ProbePort(int socksPort, string url, int timeoutMs, CancellationToken cancel)
        {
            var uri = new Uri(url);
            var status = new int[1];
            var watch = Stopwatch.StartNew();
            int ms = PingSocksHttpAsync(socksPort, uri.Host, uri.Port, uri.PathAndQuery,
                uri.Scheme == Uri.UriSchemeHttps, timeoutMs, cancel, true, status).GetAwaiter().GetResult();
            watch.Stop();
            return ms > 0 ? new Probe { Status = status[0], Ms = Math.Max(1, watch.ElapsedMilliseconds) } : new Probe();
        }

        private static async Task PingOneAsync(SemaphoreSlim gate, int socksPort, string host, int port, string path,
            bool useTls, int timeoutMs, CancellationToken cancel, Action<int> onDone)
        {
            bool entered = false;
            try
            {
                await gate.WaitAsync(cancel).ConfigureAwait(false);
                entered = true;
                int ms = await PingSocksHttpAsync(socksPort, host, port, path, useTls, timeoutMs, cancel, false, null).ConfigureAwait(false);
                onDone(ms);
            }
            catch (OperationCanceledException) { onDone(-1); }
            finally
            {
                if (entered) gate.Release();
            }
        }

        private static async Task<int> PingSocksHttpAsync(int socksPort, string host, int port, string path,
            bool useTls, int timeoutMs, CancellationToken cancel, bool acceptRestricted, int[] status)
        {
            using (var client = new TcpClient())
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                linked.CancelAfter(timeoutMs);
                try
                {
                    using (linked.Token.Register(delegate { try { client.Close(); } catch (ObjectDisposedException) { } }))
                    {
                        await client.ConnectAsync(IPAddress.Loopback, socksPort).ConfigureAwait(false);
                        var raw = client.GetStream();
                        await raw.WriteAsync(new byte[] { 5, 1, 0 }, 0, 3, linked.Token).ConfigureAwait(false);
                        var greeting = new byte[2];
                        if (await ReadExactAsync(raw, greeting, 2, linked.Token).ConfigureAwait(false) != 2 ||
                            greeting[0] != 5 || greeting[1] != 0)
                            return -1;

                        byte[] hostBytes = Encoding.ASCII.GetBytes(host);
                        var req = new byte[7 + hostBytes.Length];
                        req[0] = 5; req[1] = 1; req[2] = 0; req[3] = 3; req[4] = (byte)hostBytes.Length;
                        Buffer.BlockCopy(hostBytes, 0, req, 5, hostBytes.Length);
                        req[5 + hostBytes.Length] = (byte)(port >> 8);
                        req[6 + hostBytes.Length] = (byte)(port & 0xFF);
                        await raw.WriteAsync(req, 0, req.Length, linked.Token).ConfigureAwait(false);

                        var repHead = new byte[4];
                        if (await ReadExactAsync(raw, repHead, 4, linked.Token).ConfigureAwait(false) != 4 || repHead[1] != 0)
                            return -1;
                        int skip = repHead[3] == 1 ? 6 : repHead[3] == 4 ? 18 : repHead[3] == 3 ? -1 : 0;
                        if (skip == -1)
                        {
                            var lenBuf = new byte[1];
                            if (await ReadExactAsync(raw, lenBuf, 1, linked.Token).ConfigureAwait(false) != 1) return -1;
                            skip = lenBuf[0] + 2;
                        }
                        if (skip > 0)
                        {
                            var dump = new byte[skip];
                            if (await ReadExactAsync(raw, dump, skip, linked.Token).ConfigureAwait(false) != skip) return -1;
                        }

                        if (useTls)
                        {
                            using (var ssl = new SslStream(raw, true))
                            {
                                await ssl.AuthenticateAsClientAsync(host, null, SslProtocols.Tls12, false).ConfigureAwait(false);
                                return await MeasureHttpHeadAsync(ssl, host, path, linked.Token, acceptRestricted, status).ConfigureAwait(false);
                            }
                        }
                        return await MeasureHttpHeadAsync(raw, host, path, linked.Token, acceptRestricted, status).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { return -1; }
                catch (ObjectDisposedException) { return -1; }
                catch (AuthenticationException) { return -1; }
                catch (SocketException) { return -1; }
                catch (IOException) { return -1; }
            }
        }

        private static async Task<int> MeasureHttpHeadAsync(Stream stream, string host, string path, CancellationToken cancel, bool acceptRestricted, int[] status)
        {
            var watch = Stopwatch.StartNew();
            byte[] httpReq = Encoding.ASCII.GetBytes("HEAD " + path + " HTTP/1.1\r\nHost: " + host + "\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(httpReq, 0, httpReq.Length, cancel).ConfigureAwait(false);
            var lineBuf = new byte[32];
            int n = await stream.ReadAsync(lineBuf, 0, lineBuf.Length, cancel).ConfigureAwait(false);
            watch.Stop();
            if (n < 12) return -1;
            string head = Encoding.ASCII.GetString(lineBuf, 0, n);
            if (!head.StartsWith("HTTP/1.", StringComparison.Ordinal)) return -1;
            int space1 = head.IndexOf(' ');
            if (space1 < 0) return -1;
            int space2 = head.IndexOf(' ', space1 + 1);
            string codeStr = space2 > space1 ? head.Substring(space1 + 1, space2 - space1 - 1) : head.Substring(space1 + 1).Trim();
            int code;
            if (!int.TryParse(codeStr, out code)) return -1;
            if (status != null && status.Length > 0) status[0] = code;
            bool ok = (code >= 200 && code < 400) || (acceptRestricted && (code == 401 || code == 403 || code == 429));
            if (!ok) return -1;
            return Math.Max(1, (int)watch.ElapsedMilliseconds);
        }

        private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken cancel)
        {
            int got = 0;
            while (got < count)
            {
                int n = await stream.ReadAsync(buffer, got, count - got, cancel).ConfigureAwait(false);
                if (n <= 0) return got;
                got += n;
            }
            return got;
        }

        internal static Process Start(string xray, Dictionary<string, object> config, bool validateOnly = false)
        {
            var process = new Process
            {
                StartInfo = new ProcessStartInfo(xray, "run " + (validateOnly ? "-test " : "") + "-config stdin: -format json")
                {
                    WorkingDirectory = Path.GetDirectoryName(xray),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            // Drain diagnostic output without writing potentially sensitive core details.
            process.OutputDataReceived += delegate { };
            process.ErrorDataReceived += delegate { };
            try
            {
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                byte[] bytes = AtomicFile.Utf8.GetBytes(Json.Write(config));
                try
                {
                    Stream input = process.StandardInput.BaseStream;
                    input.Write(bytes, 0, bytes.Length);
                    input.Flush();
                    input.Close();
                }
                finally { Array.Clear(bytes, 0, bytes.Length); }
                return process;
            }
            catch
            {
                try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
                process.Dispose();
                throw;
            }
        }

        internal static Dictionary<string, object> Outbound(Dictionary<string, string> profile, Dictionary<string, object> config)
        {
            var protocol = Extra(profile, "ProtoExtra");
            var transport = Extra(profile, "TransportExtra");
            string address = Value(profile, "Address");
            int port = Int(profile, "Port");
            string password = First(Value(profile, "Password"), Value(profile, "Id"));
            int kind = Int(profile, "ConfigType");
            if (address.Length == 0 || port < 1 || port > 65535)
                throw new AppNotice("Профиль не содержит адрес и порт сервера.");

            string name;
            Dictionary<string, object> outbound;
            switch (kind)
            {
                case 5:
                    name = "vless";
                    outbound = Vnext(address, port, Json.Object("id", password,
                        "encryption", First(Json.String(protocol, "VlessEncryption"), "none"),
                        "flow", First(Json.String(protocol, "Flow"), Value(profile, "Flow"))));
                    break;
                case 7:
                    name = "hysteria";
                    outbound = Json.Object("version", 2, "address", address, "port", port);
                    break;
                case 1:
                    name = "vmess";
                    outbound = Vnext(address, port, Json.Object("id", password, "alterId", Int(profile, "AlterId"),
                        "security", First(Json.String(protocol, "VmessSecurity"), Value(profile, "Security"), "auto")));
                    break;
                case 6:
                    name = "trojan";
                    outbound = Servers(address, port, "password", password);
                    break;
                case 3:
                    name = "shadowsocks";
                    outbound = Servers(address, port, "method",
                        First(Json.String(protocol, "ShadowsocksMethod"), Value(profile, "Security")), "password", password);
                    break;
                case 4:
                    name = "socks";
                    string user = Value(profile, "Username");
                    outbound = user.Length == 0 ? Servers(address, port) :
                        Servers(address, port, "users", new[] { Json.Object("user", user, "pass", password) });
                    break;
                default:
                    throw new AppNotice("Этот тип профиля нельзя проверить из трея.");
            }

            var stream = StreamSettings(profile, config, protocol, transport, password, kind);
            return Json.Object("tag", "proxy", "protocol", name, "settings", outbound, "streamSettings", stream);
        }

        private static Dictionary<string, object> StreamSettings(Dictionary<string, string> profile, Dictionary<string, object> config,
            Dictionary<string, object> protocol, Dictionary<string, object> transport, string password, int kind)
        {
            string network = kind == 7 ? "hysteria" : First(Value(profile, "Network"), "raw");
            if (network == "tcp") network = "raw";
            var stream = Json.Object("network", network);
            string host = First(Json.String(transport, "Host"), Value(profile, "RequestHost"));
            string path = First(Json.String(transport, "Path"), Value(profile, "Path"));
            string security = Value(profile, "StreamSecurity");
            string serverName = First(Value(profile, "Sni"), host.Split(',')[0]);
            string fingerprint = First(Value(profile, "Fingerprint"), Json.String(Json.Map(Json.Get(config, "CoreBasicItem")), "DefFingerprint"));

            if (security == "tls")
            {
                var tls = Json.Object("serverName", serverName);
                Add(tls, "fingerprint", fingerprint);
                Add(tls, "verifyPeerCertByName", Value(profile, "VerifyPeerCertByName"));
                string ech = Value(profile, "EchConfigList");
                if (ech.Length > 0) { tls["echConfigList"] = ech; tls["echForceQuery"] = "full"; }
                var alpn = Value(profile, "Alpn").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
                if (alpn.Length > 0) tls["alpn"] = alpn;
                string certificate = Value(profile, "Cert");
                if (certificate.Contains("-----BEGIN CERTIFICATE-----"))
                {
                    tls["certificates"] = new[] { Json.Object("certificate",
                        certificate.Replace("\r", "").Split('\n'), "usage", "verify") };
                    tls["disableSystemRoot"] = true;
                }
                else
                    Add(tls, "pinnedPeerCertSha256", Value(profile, "CertSha"));
                stream["security"] = security;
                stream["tlsSettings"] = tls;
            }
            else if (security == "reality")
            {
                var reality = Json.Object("serverName", serverName, "fingerprint", First(fingerprint, "chrome"),
                    "publicKey", Value(profile, "PublicKey"), "shortId", Value(profile, "ShortId"), "show", false);
                Add(reality, "spiderX", Value(profile, "SpiderX"));
                Add(reality, "mldsa65Verify", Value(profile, "Mldsa65Verify"));
                stream["security"] = security;
                stream["realitySettings"] = reality;
            }

            switch (network)
            {
                case "raw":
                    string header = First(Json.String(transport, "RawHeaderType"), Value(profile, "HeaderType"));
                    if (header == "http")
                        stream["rawSettings"] = Json.Object("header", Json.Object("type", "http", "request",
                            Json.Object("path", First(path, "/").Split(','), "headers", Json.Object("Host", host.Split(',')))));
                    break;
                case "grpc":
                    stream["grpcSettings"] = Json.Object(
                        "authority", First(Json.String(transport, "GrpcAuthority"), host),
                        "serviceName", First(Json.String(transport, "GrpcServiceName"), path),
                        "multiMode", First(Json.String(transport, "GrpcMode"), Value(profile, "HeaderType")) == "multi");
                    break;
                case "ws":
                case "httpupgrade":
                    stream[network + "Settings"] = Json.Object("host", host, "path", path);
                    break;
                case "xhttp":
                    var xhttp = Json.Object("host", host, "path", path);
                    Add(xhttp, "mode", First(Json.String(transport, "XhttpMode"), Value(profile, "HeaderType")));
                    var extra = Json.String(transport, "XhttpExtra");
                    if (extra.Length > 0) xhttp["extra"] = Json.ReadObject(extra);
                    stream["xhttpSettings"] = xhttp;
                    break;
                case "hysteria":
                    stream["hysteriaSettings"] = Json.Object("version", 2, "auth", password);
                    var finalMask = HysteriaMask(config, protocol, Value(profile, "Ports"));
                    if (finalMask.Count > 0) stream["finalmask"] = finalMask;
                    break;
                default:
                    throw new AppNotice("Для этого способа передачи проверка из трея недоступна.");
            }
            string custom = Value(profile, "Finalmask");
            if (custom.Length > 0)
                stream["finalmask"] = Json.ReadObject(custom);
            return stream;
        }

        private static Dictionary<string, object> HysteriaMask(Dictionary<string, object> config,
            Dictionary<string, object> protocol, string legacyPorts)
        {
            var defaults = Json.Map(Json.Get(config, "HysteriaItem"));
            int up = Json.Get(protocol, "UpMbps") == null ? Json.Number(defaults, "UpMbps") : Json.Number(protocol, "UpMbps");
            int down = Json.Get(protocol, "DownMbps") == null ? Json.Number(defaults, "DownMbps") : Json.Number(protocol, "DownMbps");
            var quic = Json.Object("congestion", up > 0 || down > 0 ? "brutal" : "bbr");
            if (up > 0) quic["brutalUp"] = up + "mbps";
            if (down > 0) quic["brutalDown"] = down + "mbps";
            string ports = First(Json.String(protocol, "Ports"), legacyPorts);
            var result = Json.Object("quicParams", quic);
            if (ports.IndexOfAny(new[] { ':', '-', ',' }) >= 0)
                quic["udpHop"] = Json.Object("ports", ports.Replace(':', '-'),
                    "interval", First(Json.String(protocol, "HopInterval"), Json.String(defaults, "HopInterval"), "30"));
            if (Json.String(protocol, "Hy2RealmUrl").Length > 0)
                throw new AppNotice("Этот профиль Hysteria2 нельзя проверить из трея.");
            string salamander = Json.String(protocol, "SalamanderPass");
            if (salamander.Length > 0)
            {
                var options = Json.Object("password", salamander);
                string geckoMin = Json.String(protocol, "GeckoMinPacketSize"), geckoMax = Json.String(protocol, "GeckoMaxPacketSize");
                if (geckoMin.Length > 0 || geckoMax.Length > 0) options["packetSize"] = geckoMin + "-" + geckoMax;
                result["udp"] = new[] { Json.Object("type", "salamander", "settings", options) };
            }
            return result;
        }

        private static Dictionary<string, object> Vnext(string address, int port, object user)
        {
            return Json.Object("vnext", new[] { Json.Object("address", address, "port", port, "users", new[] { user }) });
        }

        private static Dictionary<string, object> Servers(string address, int port, params object[] additional)
        {
            var record = Json.Object(additional);
            record["address"] = address;
            record["port"] = port;
            return Json.Object("servers", new[] { record });
        }

        private static Dictionary<string, object> Extra(Dictionary<string, string> profile, string key)
        {
            string value = Value(profile, key);
            return value.Length > 0 ? Json.ReadObject(value) : null;
        }

        private static void Add(Dictionary<string, object> value, string key, string item)
        {
            if (item.Length > 0) value[key] = item;
        }

        internal static string Value(Dictionary<string, string> row, string key)
        {
            string value;
            return row != null && row.TryGetValue(key, out value) ? value : "";
        }

        internal static int Int(Dictionary<string, string> row, string key)
        {
            int value;
            return int.TryParse(Value(row, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : 0;
        }

        private static string First(params string[] values)
        {
            return values.FirstOrDefault(x => !string.IsNullOrEmpty(x)) ?? "";
        }
    }
}