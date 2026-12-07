using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BssTray
{
    // Прямое управление ядром xray.exe из трея без v2rayN.exe.
    // Ядро запускается один раз; сервер и правила блокировки меняются через API работающего ядра
    // (HandlerService и RoutingService). Порт не закрывается ни на миг: открытые соединения доживают
    // на прежнем сервере, новые сразу идут через новый.
    internal sealed class DirectCore : IDisposable
    {
        private const string ProxyPrefix = "proxy-";
        // Сколько прежний сервер остаётся в ядре после переключения, чтобы открытые соединения закончились сами.
        private static readonly TimeSpan RetireDelay = TimeSpan.FromSeconds(30);
        private static readonly object versionSync = new object();
        private static string cachedVersionPath;
        private static string cachedVersionText;
        private readonly object sync = new object();
        private readonly string statePath;
        private Process process;
        private int pid;
        private int port;
        private int apiPort;
        private int generation;
        private string exePath;
        private string activeId;
        private string[] blocked = new string[0];
        private bool blockedKnown = true;
        private ProxyTest lastTest;
        private bool lastSwitchSeamless;

        // statePath: файл, по которому новый экземпляр трея подхватывает уже работающее ядро. null — без сохранения (тесты).
        internal DirectCore(string statePath = null) { this.statePath = statePath; }

        internal bool IsAlive
        {
            get
            {
                lock (sync)
                {
                    if (process == null) return false;
                    try
                    {
                        if (!process.HasExited) return true;
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                    CleanupLocked();
                }
                DeleteState();
                return false;
            }
        }

        internal bool IsAliveFor(string v2rayExe)
        {
            if (string.IsNullOrEmpty(v2rayExe) || !IsAlive) return false;
            lock (sync)
            {
                return process != null && string.Equals(exePath, v2rayExe, StringComparison.OrdinalIgnoreCase);
            }
        }

        internal int Pid { get { lock (sync) { return pid; } } }
        internal int Port { get { lock (sync) { return port; } } }
        internal string ActiveId { get { lock (sync) { return activeId; } } }
        internal bool HasApi { get { lock (sync) { return apiPort > 0; } } }
        // Результат сетевой проверки профиля перед последним переключением (null, если проверки не было).
        internal ProxyTest LastTest { get { lock (sync) { return lastTest; } } }
        // Последнее переключение прошло внутри работающего ядра, без разрыва соединения.
        internal bool LastSwitchSeamless { get { lock (sync) { return lastSwitchSeamless; } } }

        internal bool MatchesBlocked(string[] expected)
        {
            lock (sync)
            {
                if (!blockedKnown) return false;
                if (expected == null) return blocked.Length == 0;
                return blocked.SequenceEqual(expected, StringComparer.Ordinal);
            }
        }

        internal static Dictionary<string, object> BuildConfig(int listenPort, Dictionary<string, object> proxyOutbound, string[] blockedDomains)
        {
            return BuildConfig(listenPort, 0, "proxy", proxyOutbound, blockedDomains);
        }

        internal static Dictionary<string, object> BuildConfig(int listenPort, int api, string proxyTag,
            Dictionary<string, object> proxyOutbound, string[] blockedDomains)
        {
            var outbound = new Dictionary<string, object>(proxyOutbound);
            outbound["tag"] = proxyTag;
            var config = Json.Object(
                "log", Json.Object("loglevel", "none", "access", "none", "dnsLog", false),
                "inbounds", new[]
                {
                    Json.Object(
                        "tag", "socks",
                        "listen", "127.0.0.1",
                        "port", listenPort,
                        "protocol", "mixed",
                        "settings", Json.Object("auth", "noauth", "udp", true),
                        "sniffing", Json.Object("enabled", true, "destOverride", new[] { "http", "tls", "quic" }, "routeOnly", true))
                },
                "outbounds", new[]
                {
                    outbound,
                    Json.Object("tag", "direct", "protocol", "freedom"),
                    Json.Object("tag", "block", "protocol", "blackhole")
                },
                "routing", Json.Object("domainStrategy", "IPIfNonMatch", "rules", Rules(blockedDomains, proxyTag)));
            if (api > 0)
                config["api"] = Json.Object("tag", "api", "listen", "127.0.0.1:" + api.ToString(CultureInfo.InvariantCulture),
                    "services", new[] { "HandlerService", "RoutingService" });
            return config;
        }

        private static object[] Rules(string[] blockedDomains, string proxyTag)
        {
            var rules = new List<object>();
            if (blockedDomains != null && blockedDomains.Length > 0)
            {
                var domains = new[] { V2ray.ManagedMarker }.Concat(blockedDomains.Select(x => "domain:" + x)).ToArray();
                rules.Add(Json.Object("type", "field", "ruleTag", "bss-block", "outboundTag", "block", "domain", domains));
            }
            // Локальные адреса идут напрямую, чтобы не мешать корпоративной сети и локальным службам.
            rules.Add(Json.Object("type", "field", "ruleTag", "bss-local", "outboundTag", "direct",
                "ip", new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "127.0.0.0/8", "169.254.0.0/16", "::1/128", "fc00::/7", "fe80::/10" }));
            // Всё остальное — через текущий сервер. Явное правило позволяет переключать сервер, не трогая порядок outbounds.
            rules.Add(Json.Object("type", "field", "ruleTag", "bss-proxy", "network", "tcp,udp", "outboundTag", proxyTag));
            return rules.ToArray();
        }

        // Запускает прямое ядро или переключает его на выбранный профиль.
        // verifyNetwork: новый профиль сначала проверяется на временном порту, текущее подключение при этом не трогается.
        internal void StartOrSwitch(V2ray app, string targetId, Settings settings, bool verifyNetwork = true)
        {
            if (app == null) throw new AppNotice("Не найден v2rayN.");
            if (!File.Exists(app.XrayPath))
                throw new AppNotice("Не найден Xray в папке v2rayN.");

            var guiConfig = app.ReadConfig();
            if (string.IsNullOrEmpty(targetId))
                targetId = Json.String(guiConfig, "IndexId");
            if (string.IsNullOrEmpty(targetId))
                throw new AppNotice("Выберите профиль в настройках v2rayN.");

            var row = app.ReadProfileRow(targetId);
            if (row == null)
                throw new AppNotice("Выбранный профиль больше не существует в v2rayN.");

            // Совместимость профиля проверяется до любых изменений.
            var outbound = CoreProbe.Outbound(row, guiConfig);
            int listenPort = app.GetLocalPort(guiConfig);
            string[] blockedDomains = Domains.Names(settings);

            ProxyTest test = null;
            if (verifyNetwork)
            {
                test = PreVerify(app.XrayPath, outbound, blockedDomains);
                if (!test.Probes.Any(x => x != null && x.Passed) && test.Probes.Any(x => x != null))
                    throw new AppNotice("Профиль не ответил на проверку. Текущее подключение не тронуто.");
            }

            bool unknown;
            int rayPid = V2rayProcess.FindPid(app.Exe, out unknown);
            if (rayPid == 0 && !unknown && CanHotSwap(app, listenPort))
            {
                if (HotSwap(app, targetId, outbound, blockedDomains))
                {
                    lock (sync) { lastTest = test; lastSwitchSeamless = true; }
                    app.TryWriteActiveWhenStopped(targetId);
                    SaveState();
                    V2rayProcess.Note("Профиль переключён внутри работающего ядра Xray без разрыва: " + targetId);
                    return;
                }
                V2rayProcess.Note("API ядра Xray не ответил, перезапускаем ядро");
            }

            string previousId = null;
            lock (sync)
            {
                if (process != null && !string.IsNullOrEmpty(activeId) && activeId != targetId &&
                    string.Equals(exePath, app.Exe, StringComparison.OrdinalIgnoreCase))
                    previousId = activeId;
            }

            // Если запущен v2rayN.exe — один раз аккуратно завершаем его, чтобы освободить порт.
            if (rayPid > 0)
            {
                V2rayProcess.EnsureControllable(rayPid);
                if (previousId == null)
                {
                    string runningId = Json.String(guiConfig, "IndexId");
                    if (!string.IsNullOrEmpty(runningId) && runningId != targetId) previousId = runningId;
                }
                V2rayProcess.Note("Переход на прямое ядро Xray: остановка v2rayN.exe");
                app.Stop();
            }

            try
            {
                LaunchCore(app, targetId, listenPort, outbound, blockedDomains);
                lock (sync) { lastTest = test; lastSwitchSeamless = false; }
                app.TryWriteActiveWhenStopped(targetId);
                SaveState();
                V2rayProcess.Note("Прямое ядро Xray запущено: профиль " + targetId + ", порт " + listenPort + ", PID " + Pid);
            }
            catch (Exception ex)
            {
                if (!(ex is AppNotice || ex is IOException || ex is InvalidOperationException ||
                      ex is ArgumentException || ex is System.ComponentModel.Win32Exception))
                    throw;
                V2rayProcess.Note("Сбой прямого запуска профиля " + targetId + ": " + ex.Message);
                Stop();
                if (!string.IsNullOrEmpty(previousId))
                {
                    try
                    {
                        var prevRow = app.ReadProfileRow(previousId);
                        if (prevRow != null)
                        {
                            LaunchCore(app, previousId, listenPort, CoreProbe.Outbound(prevRow, guiConfig), blockedDomains);
                            app.TryWriteActiveWhenStopped(previousId);
                            SaveState();
                            V2rayProcess.Note("Прежний профиль " + previousId + " восстановлен в прямом ядре Xray");
                            throw new AppNotice("Не удалось запустить новый профиль. Прежний профиль восстановлен.");
                        }
                    }
                    catch (AppNotice) { throw; }
                    catch (Exception restoreEx)
                    {
                        V2rayProcess.Note("Не удалось восстановить прежний профиль: " + restoreEx.Message);
                    }
                }
                if (ex is AppNotice) throw;
                throw new AppNotice("Не удалось запустить профиль в Xray.");
            }
        }

        // Правила блокировки в работающем ядре меняются через API без перезапуска; без API — быстрым перезапуском ядра.
        internal bool ReloadRules(V2ray app, Settings settings)
        {
            if (app == null || !IsAliveFor(app.Exe)) return false;
            string[] blockedDomains = Domains.Names(settings);
            int api, gen;
            string currentId;
            lock (sync) { api = apiPort; gen = generation; currentId = activeId; }
            if (api > 0 && Api(app.XrayPath, api, "adrules", RulesJson(blockedDomains, ProxyPrefix + gen), null))
            {
                lock (sync) { blocked = (string[])blockedDomains.Clone(); blockedKnown = true; }
                SaveState();
                V2rayProcess.Note("Правила блокировки применены в ядре Xray без перезапуска (" + blockedDomains.Length + " шт.)");
                return true;
            }
            if (string.IsNullOrEmpty(currentId)) return false;
            var guiConfig = app.ReadConfig();
            var row = app.ReadProfileRow(currentId);
            if (row == null) return false;
            LaunchCore(app, currentId, app.GetLocalPort(guiConfig), CoreProbe.Outbound(row, guiConfig), blockedDomains);
            SaveState();
            V2rayProcess.Note("Правила блокировки применены перезапуском ядра Xray (" + blockedDomains.Length + " шт.)");
            return true;
        }

        private bool CanHotSwap(V2ray app, int listenPort)
        {
            if (!IsAliveFor(app.Exe)) return false;
            lock (sync) { return apiPort > 0 && port == listenPort && V2rayProcess.ListenPid(listenPort) == pid; }
        }

        private bool HotSwap(V2ray app, string targetId, Dictionary<string, object> outbound, string[] blockedDomains)
        {
            int api, gen, corePid;
            lock (sync) { api = apiPort; gen = generation; corePid = pid; }
            string oldTag = ProxyPrefix + gen;
            string newTag = ProxyPrefix + (gen + 1);
            var next = new Dictionary<string, object>(outbound);
            next["tag"] = newTag;
            if (!Api(app.XrayPath, api, "ado", Json.Write(Json.Object("outbounds", new[] { next })), null))
                return false;
            if (!Api(app.XrayPath, api, "adrules", RulesJson(blockedDomains, newTag), null))
            {
                Api(app.XrayPath, api, "rmo", null, newTag);
                return false;
            }
            lock (sync)
            {
                generation = gen + 1;
                activeId = targetId;
                blocked = (string[])blockedDomains.Clone();
                blockedKnown = true;
            }
            Retire(app.XrayPath, api, corePid, oldTag);
            return true;
        }

        // Прежний сервер убирается из ядра чуть позже: соединения, открытые через него, успевают закончиться сами.
        private void Retire(string xray, int api, int corePid, string tag)
        {
            Task.Delay(RetireDelay).ContinueWith(delegate
            {
                string current;
                lock (sync)
                {
                    if (pid != corePid || apiPort != api) return;
                    current = ProxyPrefix + generation;
                }
                if (tag != current) Api(xray, api, "rmo", null, tag);
            }, TaskScheduler.Default);
        }

        private static string RulesJson(string[] blockedDomains, string proxyTag)
        {
            return Json.Write(Json.Object("routing", Json.Object("rules", Rules(blockedDomains, proxyTag))));
        }

        // Вызов API работающего ядра через «xray api …». Конфигурация передаётся через stdin, на диск не пишется.
        private static bool Api(string xray, int api, string command, string stdinJson, string argument)
        {
            string args = "api " + command + " -s=127.0.0.1:" + api.ToString(CultureInfo.InvariantCulture) + " -t=3 " +
                (stdinJson != null ? "stdin:" : argument);
            try
            {
                using (var call = new Process
                {
                    StartInfo = new ProcessStartInfo(xray, args)
                    {
                        WorkingDirectory = Path.GetDirectoryName(xray),
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = stdinJson != null,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    }
                })
                {
                    call.OutputDataReceived += delegate { };
                    call.ErrorDataReceived += delegate { };
                    call.Start();
                    call.BeginOutputReadLine();
                    call.BeginErrorReadLine();
                    if (stdinJson != null)
                    {
                        byte[] bytes = AtomicFile.Utf8.GetBytes(stdinJson);
                        try
                        {
                            Stream input = call.StandardInput.BaseStream;
                            input.Write(bytes, 0, bytes.Length);
                            input.Flush();
                            input.Close();
                        }
                        finally { Array.Clear(bytes, 0, bytes.Length); }
                    }
                    if (!call.WaitForExit(6000))
                    {
                        try { call.Kill(); } catch (InvalidOperationException) { }
                        return false;
                    }
                    call.WaitForExit();
                    return call.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)) throw;
                return false;
            }
        }

        private void LaunchCore(V2ray app, string profileId, int listenPort, Dictionary<string, object> outbound, string[] blockedDomains)
        {
            Stop();
            int holder = V2rayProcess.ListenPid(listenPort);
            if (holder > 0)
            {
                // Оставшееся без хозяина ядро из папки v2rayN (например, после аварийного завершения трея) освобождает порт.
                bool rayUnknown;
                if (string.Equals(V2rayProcess.ImagePath(holder), app.XrayPath, StringComparison.OrdinalIgnoreCase) &&
                    V2rayProcess.FindPid(app.Exe, out rayUnknown) == 0 && !rayUnknown)
                {
                    V2rayProcess.Note("Завершаем оставшееся ядро Xray (PID " + holder + ") на порту " + listenPort);
                    KillQuietly(holder);
                }
            }
            if (!V2rayProcess.WaitFor(delegate { return V2rayProcess.ListenPid(listenPort) == 0; }, 2500))
                throw new AppNotice("Порт " + listenPort + " занят другим процессом.");

            int api = CoreProbe.FreePort();
            var started = StartCore(app.XrayPath, BuildConfig(listenPort, api, ProxyPrefix + "1", outbound, blockedDomains));
            bool listening = V2rayProcess.WaitFor(delegate
            {
                return started.HasExited || V2rayProcess.ListenPid(listenPort) == started.Id;
            }, CoreProbe.StartTimeoutMs);
            if (!listening || started.HasExited || V2rayProcess.ListenPid(listenPort) != started.Id)
            {
                try { if (!started.HasExited) { started.Kill(); started.WaitForExit(2000); } } catch (InvalidOperationException) { }
                started.Dispose();
                throw new AppNotice("Ядро Xray не открыло порт " + listenPort + ".");
            }

            lock (sync)
            {
                process = started;
                pid = started.Id;
                port = listenPort;
                apiPort = api;
                generation = 1;
                exePath = app.Exe;
                activeId = profileId;
                blocked = blockedDomains == null ? new string[0] : (string[])blockedDomains.Clone();
                blockedKnown = true;
            }
        }

        // Ядро без перенаправления вывода: оно не зависит от трея и переживает его перезапуск.
        private static Process StartCore(string xray, Dictionary<string, object> config)
        {
            var started = new Process
            {
                StartInfo = new ProcessStartInfo(xray, "run -config stdin: -format json")
                {
                    WorkingDirectory = Path.GetDirectoryName(xray),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true
                }
            };
            try
            {
                started.Start();
                byte[] bytes = AtomicFile.Utf8.GetBytes(Json.Write(config));
                try
                {
                    Stream input = started.StandardInput.BaseStream;
                    input.Write(bytes, 0, bytes.Length);
                    input.Flush();
                    input.Close();
                }
                finally { Array.Clear(bytes, 0, bytes.Length); }
                return started;
            }
            catch
            {
                try { if (!started.HasExited) started.Kill(); } catch (InvalidOperationException) { }
                started.Dispose();
                throw;
            }
        }

        // Проверка нового профиля на временном порту, пока текущее подключение продолжает работать.
        // Все сайты проверяются параллельно, не дольше 2,5 с.
        private static ProxyTest PreVerify(string xrayPath, Dictionary<string, object> proxyOutbound, string[] blockedDomains)
        {
            int tempPort = CoreProbe.FreePort();
            var probeOutbound = new Dictionary<string, object>(proxyOutbound);
            probeOutbound["tag"] = "proxy";
            var probeConfig = Json.Object(
                "log", Json.Object("loglevel", "none", "access", "none"),
                "inbounds", new[] { Json.Object("listen", "127.0.0.1", "port", tempPort, "protocol", "socks") },
                "outbounds", new[] { probeOutbound });
            using (var probeProc = StartCore(xrayPath, probeConfig))
            {
                try
                {
                    bool listening = V2rayProcess.WaitFor(delegate
                    {
                        return probeProc.HasExited || V2rayProcess.ListenPid(tempPort) == probeProc.Id;
                    }, CoreProbe.StartTimeoutMs);
                    if (!listening || probeProc.HasExited || V2rayProcess.ListenPid(tempPort) != probeProc.Id)
                        throw new AppNotice("Не удалось запустить проверку профиля. Текущее подключение не тронуто.");
                    var probes = new Probe[Network.Targets.Length];
                    var work = new List<Task>();
                    for (int i = 0; i < Network.Targets.Length; i++)
                    {
                        int index = i;
                        if (Network.AnyBlocked(new Uri(Network.Targets[i]).Host, blockedDomains)) continue;
                        work.Add(Task.Run(delegate
                        {
                            probes[index] = CoreProbe.ProbePort(tempPort, Network.Targets[index], 2500, CancellationToken.None);
                        }));
                    }
                    Task.WaitAll(work.ToArray());
                    return new ProxyTest { Probes = probes };
                }
                finally
                {
                    try
                    {
                        if (!probeProc.HasExited)
                        {
                            probeProc.Kill();
                            probeProc.WaitForExit(2000);
                        }
                    }
                    catch (InvalidOperationException) { }
                }
            }
        }

        // Подхват ядра, которое уже слушает порт v2rayN (например, после перезапуска трея).
        // Профиль и API берутся из файла состояния, если он относится к этому же процессу.
        internal bool TryAdopt(V2ray app, int listenPort)
        {
            if (app == null || IsAlive) return false;
            int holder = V2rayProcess.ListenPid(listenPort);
            if (holder <= 0) return false;
            if (!string.Equals(V2rayProcess.ImagePath(holder), app.XrayPath, StringComparison.OrdinalIgnoreCase)) return false;
            bool unknown;
            if (V2rayProcess.FindPid(app.Exe, out unknown) != 0 || unknown) return false;

            Process adopted;
            DateTime started;
            try
            {
                adopted = Process.GetProcessById(holder);
                started = adopted.StartTime.ToUniversalTime();
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }

            int api = 0, gen = 1;
            string id = null;
            string[] known = null;
            var state = ReadState();
            if (state != null && Json.Number(state, "Pid") == holder &&
                string.Equals(Json.String(state, "Exe"), app.Exe, StringComparison.OrdinalIgnoreCase))
            {
                DateTime saved;
                if (DateTime.TryParse(Json.String(state, "Started"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out saved) &&
                    Math.Abs((saved.ToUniversalTime() - started).TotalSeconds) < 2)
                {
                    api = Json.Number(state, "Api");
                    gen = Math.Max(1, Json.Number(state, "Gen"));
                    id = Json.String(state, "Id");
                    var list = Json.Get(state, "Blocked");
                    if (list != null) known = Json.Array(list).OfType<string>().ToArray();
                }
            }
            if (string.IsNullOrEmpty(id))
            {
                try { id = Json.String(app.ReadConfig(), "IndexId"); }
                catch (IOException) { }
                catch (ArgumentException) { }
            }

            lock (sync)
            {
                if (process != null) { adopted.Dispose(); return false; }
                process = adopted;
                pid = holder;
                port = listenPort;
                apiPort = api;
                generation = gen;
                exePath = app.Exe;
                activeId = id;
                blocked = known ?? new string[0];
                blockedKnown = known != null;
                lastTest = null;
                lastSwitchSeamless = false;
            }
            V2rayProcess.Note("Подхвачено работающее ядро Xray: PID " + holder + ", профиль " + id + (api > 0 ? ", API доступен" : ", без API"));
            return true;
        }

        internal void Stop()
        {
            Process toStop;
            int prevPort;
            int prevPid;
            lock (sync)
            {
                toStop = process;
                prevPort = port;
                prevPid = pid;
                process = null;
                pid = 0;
                port = 0;
                apiPort = 0;
                generation = 0;
                exePath = null;
                activeId = null;
                blocked = new string[0];
                blockedKnown = true;
            }
            if (toStop == null) return;
            DeleteState();
            try
            {
                if (!toStop.HasExited)
                {
                    toStop.Kill();
                    toStop.WaitForExit(2000);
                }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            finally { toStop.Dispose(); }

            if (prevPort > 0 && prevPid > 0)
                V2rayProcess.WaitFor(delegate { return V2rayProcess.ListenPid(prevPort) != prevPid; }, 1500);
        }

        internal static string ResolveXrayPath(Settings settings)
        {
            if (settings != null && !string.IsNullOrEmpty(settings.XrayExe) && File.Exists(settings.XrayExe))
                return Path.GetFullPath(settings.XrayExe);
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string localBin = Path.Combine(baseDir, @"bin\xray.exe");
            if (File.Exists(localBin)) return localBin;
            string localRoot = Path.Combine(baseDir, "xray.exe");
            if (File.Exists(localRoot)) return localRoot;
            var legacy = V2ray.Discover(settings == null ? null : settings.V2rayExe);
            if (legacy != null && File.Exists(legacy.XrayPath)) return legacy.XrayPath;
            return null;
        }

        internal static string ReadXrayVersion(string xrayPath)
        {
            if (string.IsNullOrEmpty(xrayPath) || !File.Exists(xrayPath)) return "";
            lock (versionSync)
            {
                if (string.Equals(cachedVersionPath, xrayPath, StringComparison.OrdinalIgnoreCase) && cachedVersionText != null)
                    return cachedVersionText;
            }
            string ver = "";
            try
            {
                var res = Commands.Run(xrayPath, 3000, "version");
                string first = (res.Output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                var m = System.Text.RegularExpressions.Regex.Match(first, @"Xray\s+([0-9][0-9A-Za-z.\-]+)");
                if (m.Success) ver = m.Groups[1].Value;
            }
            catch (AppNotice) { }
            catch (System.ComponentModel.Win32Exception) { }
            catch (IOException) { }
            lock (versionSync) { cachedVersionPath = xrayPath; cachedVersionText = ver; }
            return ver;
        }

        // Автономный запуск или горячее переключение профиля напрямую из SubscriptionStore (без v2rayN).
        internal void StartOrSwitchStandalone(string xrayPath, int listenPort, SubscriptionStore subs,
            string targetId, Settings settings, bool verifyNetwork = true)
        {
            if (string.IsNullOrEmpty(xrayPath) || !File.Exists(xrayPath))
                throw new AppNotice("Не найден xray.exe. Положите его в папку bin\\ рядом с программой или укажите путь в настройках.");
            if (subs == null)
                throw new AppNotice("Хранилище подписок не инициализировано.");

            bool hadExplicitTarget = !string.IsNullOrEmpty(targetId);
            if (!hadExplicitTarget && settings != null)
            {
                targetId = settings.ActiveProfileId ?? settings.PrimaryId;
                hadExplicitTarget = !string.IsNullOrEmpty(targetId);
            }
            var row = subs.FindRow(targetId);
            if (row == null)
            {
                // Не переключаем молча на случайный сервер в другой стране, если прежний сервер пропал из подписки.
                if (hadExplicitTarget)
                    throw new AppNotice("Выбранный сервер больше недоступен в подписке. Выберите другой сервер в списке.");
                var all = subs.GetProxyProfiles();
                if (all.Count > 0)
                {
                    targetId = all[0].Id;
                    row = subs.FindRow(targetId);
                }
            }
            if (row == null)
                throw new AppNotice("Нет доступных серверов. Добавьте подписку или импортируйте профили.");

            var outbound = CoreProbe.Outbound(row, null);
            string[] blockedDomains = Domains.Names(settings);

            ProxyTest test = null;
            if (verifyNetwork)
            {
                test = PreVerify(xrayPath, outbound, blockedDomains);
                if (!test.Probes.Any(x => x != null && x.Passed) && test.Probes.Any(x => x != null))
                    throw new AppNotice("Сервер не ответил на проверку. Текущее подключение не тронуто.");
            }

            if (CanHotSwapStandalone(listenPort))
            {
                if (HotSwapCore(xrayPath, targetId, outbound, blockedDomains))
                {
                    lock (sync) { lastTest = test; lastSwitchSeamless = true; }
                    SaveState();
                    V2rayProcess.Note("Сервер переключён через API Xray без разрыва: " + targetId);
                    return;
                }
                V2rayProcess.Note("API ядра Xray не ответил, перезапускаем ядро");
            }

            string previousId = null;
            lock (sync)
            {
                if (process != null && !string.IsNullOrEmpty(activeId) && activeId != targetId)
                    previousId = activeId;
            }

            try
            {
                LaunchCoreStandalone(xrayPath, targetId, listenPort, outbound, blockedDomains);
                lock (sync) { lastTest = test; lastSwitchSeamless = false; }
                SaveState();
                V2rayProcess.Note("Ядро Xray запущено: профиль " + targetId + ", порт " + listenPort + ", PID " + Pid);
            }
            catch (Exception ex)
            {
                if (!(ex is AppNotice || ex is IOException || ex is InvalidOperationException ||
                      ex is ArgumentException || ex is System.ComponentModel.Win32Exception))
                    throw;
                V2rayProcess.Note("Сбой запуска Xray для профиля " + targetId + ": " + ex.Message);
                Stop();
                if (!string.IsNullOrEmpty(previousId))
                {
                    try
                    {
                        var prevRow = subs.FindRow(previousId);
                        if (prevRow != null)
                        {
                            LaunchCoreStandalone(xrayPath, previousId, listenPort, CoreProbe.Outbound(prevRow, null), blockedDomains);
                            SaveState();
                            throw new AppNotice("Не удалось запустить новый сервер. Прежний сервер восстановлен.");
                        }
                    }
                    catch (AppNotice) { throw; }
                    catch (Exception restoreEx) { V2rayProcess.Note("Не удалось восстановить прежний сервер: " + restoreEx.Message); }
                }
                if (ex is AppNotice) throw;
                throw new AppNotice("Не удалось запустить сервер в Xray.");
            }
        }

        internal bool ReloadRulesStandalone(string xrayPath, int listenPort, SubscriptionStore subs, Settings settings)
        {
            if (string.IsNullOrEmpty(xrayPath) || !File.Exists(xrayPath) || !IsAlive) return false;
            string[] blockedDomains = Domains.Names(settings);
            int api, gen;
            string currentId;
            lock (sync) { api = apiPort; gen = generation; currentId = activeId; }
            if (api > 0 && Api(xrayPath, api, "adrules", RulesJson(blockedDomains, ProxyPrefix + gen), null))
            {
                lock (sync) { blocked = (string[])blockedDomains.Clone(); blockedKnown = true; }
                SaveState();
                V2rayProcess.Note("Правила блокировки применены в Xray через API (" + blockedDomains.Length + " шт.)");
                return true;
            }
            if (string.IsNullOrEmpty(currentId) || subs == null) return false;
            var row = subs.FindRow(currentId);
            if (row == null) return false;
            LaunchCoreStandalone(xrayPath, currentId, listenPort, CoreProbe.Outbound(row, null), blockedDomains);
            SaveState();
            V2rayProcess.Note("Правила блокировки применены перезапуском ядра Xray (" + blockedDomains.Length + " шт.)");
            return true;
        }

        internal bool TryAdoptStandalone(string xrayPath, int listenPort, SubscriptionStore subs, Settings settings)
        {
            if (IsAlive) return true;
            int holder = V2rayProcess.ListenPid(listenPort);
            if (holder <= 0) return false;
            string holderPath = V2rayProcess.ImagePath(holder);
            if (string.IsNullOrEmpty(holderPath) ||
                !string.Equals(Path.GetFileName(holderPath), "xray.exe", StringComparison.OrdinalIgnoreCase))
                return false;

            var state = ReadState();
            string savedExe = state == null ? null : Json.String(state, "Exe");
            string fullHolder = SafeFullPath(holderPath);
            string fullExpected = SafeFullPath(xrayPath);
            string fullSaved = SafeFullPath(savedExe);
            bool pathMatches = (!string.IsNullOrEmpty(fullExpected) && string.Equals(fullHolder, fullExpected, StringComparison.OrdinalIgnoreCase)) ||
                               (!string.IsNullOrEmpty(fullSaved) && string.Equals(fullHolder, fullSaved, StringComparison.OrdinalIgnoreCase));
            if (!pathMatches)
                return false;

            Process adopted;
            DateTime started;
            try
            {
                adopted = Process.GetProcessById(holder);
                started = adopted.StartTime.ToUniversalTime();
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }

            int api = 0, gen = 1;
            string id = null;
            string[] known = null;
            if (state != null && Json.Number(state, "Pid") == holder)
            {
                DateTime saved;
                if (DateTime.TryParse(Json.String(state, "Started"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out saved) &&
                    Math.Abs((saved.ToUniversalTime() - started).TotalSeconds) < 2)
                {
                    api = Json.Number(state, "Api");
                    gen = Math.Max(1, Json.Number(state, "Gen"));
                    id = Json.String(state, "Id");
                    var list = Json.Get(state, "Blocked");
                    if (list != null) known = Json.Array(list).OfType<string>().ToArray();
                }
            }
            if (string.IsNullOrEmpty(id) && settings != null)
                id = settings.ActiveProfileId ?? settings.PrimaryId;

            lock (sync)
            {
                if (process != null) { adopted.Dispose(); return true; }
                process = adopted;
                pid = holder;
                port = listenPort;
                apiPort = api;
                generation = gen;
                exePath = string.IsNullOrEmpty(xrayPath) ? holderPath : xrayPath;
                activeId = id ?? "";
                blocked = known ?? new string[0];
                blockedKnown = known != null;
                lastTest = null;
                lastSwitchSeamless = false;
            }
            V2rayProcess.Note("Подхвачено работающее ядро Xray: PID " + holder + ", профиль " + id + (api > 0 ? ", API доступен" : ", без API"));
            return true;
        }

        internal V2rayState InspectStandalone(string xrayPath, int listenPort, SubscriptionStore subs, Settings settings, bool network)
        {
            var state = new V2rayState
            {
                XrayPath = xrayPath,
                XrayVersion = ReadXrayVersion(xrayPath),
                ListenPort = listenPort,
                Profiles = subs == null ? new List<ProxyProfile>() : subs.GetProxyProfiles(),
                ActiveId = settings == null ? null : (settings.ActiveProfileId ?? settings.PrimaryId),
                RulesSaved = true
            };
            if (string.IsNullOrEmpty(xrayPath) || !File.Exists(xrayPath))
            {
                state.Error = "Не найден xray.exe";
                return state;
            }
            string[] blockedDomains = Domains.Names(settings);
            if (!IsAlive) TryAdoptStandalone(xrayPath, listenPort, subs, settings);
            if (!IsAlive) return state;

            int corePid = Pid;
            string coreId = ActiveId;
            if (corePid <= 0 || V2rayProcess.ListenPid(listenPort) != corePid) return state;

            state.DirectMode = true;
            state.CorePid = corePid;
            if (!string.IsNullOrEmpty(coreId)) state.ActiveId = coreId;
            state.ActiveConfirmed = true;
            state.RulesReady = MatchesBlocked(blockedDomains) || blockedDomains.Length == 0;
            if (network)
                state.ActiveTest = CoreProbe.NetworkTest(listenPort, blockedDomains);
            return state;
        }

        private bool CanHotSwapStandalone(int listenPort)
        {
            if (!IsAlive) return false;
            lock (sync) { return apiPort > 0 && port == listenPort && V2rayProcess.ListenPid(listenPort) == pid; }
        }

        private bool HotSwapCore(string xrayPath, string targetId, Dictionary<string, object> outbound, string[] blockedDomains)
        {
            int api, gen, corePid;
            lock (sync) { api = apiPort; gen = generation; corePid = pid; }
            string oldTag = ProxyPrefix + gen;
            string newTag = ProxyPrefix + (gen + 1);
            var next = new Dictionary<string, object>(outbound);
            next["tag"] = newTag;
            if (!Api(xrayPath, api, "ado", Json.Write(Json.Object("outbounds", new[] { next })), null))
                return false;
            if (!Api(xrayPath, api, "adrules", RulesJson(blockedDomains, newTag), null))
            {
                Api(xrayPath, api, "rmo", null, newTag);
                return false;
            }
            lock (sync)
            {
                generation = gen + 1;
                activeId = targetId;
                blocked = (string[])blockedDomains.Clone();
                blockedKnown = true;
            }
            Retire(xrayPath, api, corePid, oldTag);
            return true;
        }

        private void LaunchCoreStandalone(string xrayPath, string profileId, int listenPort, Dictionary<string, object> outbound, string[] blockedDomains)
        {
            Stop();
            int holder = V2rayProcess.ListenPid(listenPort);
            if (holder > 0)
            {
                string holderPath = V2rayProcess.ImagePath(holder);
                if (!string.IsNullOrEmpty(holderPath) &&
                    string.Equals(Path.GetFileName(holderPath), "xray.exe", StringComparison.OrdinalIgnoreCase))
                {
                    V2rayProcess.Note("Завершаем прежнее ядро Xray (PID " + holder + ") на порту " + listenPort);
                    KillQuietly(holder);
                }
            }
            if (!V2rayProcess.WaitFor(delegate { return V2rayProcess.ListenPid(listenPort) == 0; }, 2500))
                throw new AppNotice("Порт " + listenPort + " занят другим процессом.");

            int api = CoreProbe.FreePort();
            var started = StartCore(xrayPath, BuildConfig(listenPort, api, ProxyPrefix + "1", outbound, blockedDomains));
            bool listening = V2rayProcess.WaitFor(delegate
            {
                return started.HasExited || V2rayProcess.ListenPid(listenPort) == started.Id;
            }, CoreProbe.StartTimeoutMs);
            if (!listening || started.HasExited || V2rayProcess.ListenPid(listenPort) != started.Id)
            {
                try { if (!started.HasExited) { started.Kill(); started.WaitForExit(2000); } } catch (InvalidOperationException) { }
                started.Dispose();
                throw new AppNotice("Ядро Xray не открыло порт " + listenPort + ".");
            }

            lock (sync)
            {
                process = started;
                pid = started.Id;
                port = listenPort;
                apiPort = api;
                generation = 1;
                exePath = xrayPath;
                activeId = profileId;
                blocked = blockedDomains == null ? new string[0] : (string[])blockedDomains.Clone();
                blockedKnown = true;
            }
        }

        // Отпустить ядро, не останавливая его: следующий экземпляр трея подхватит его по файлу состояния.
        internal void Detach()
        {
            SaveState();
            lock (sync)
            {
                if (process != null)
                {
                    try { process.Dispose(); } catch (InvalidOperationException) { }
                }
                process = null;
                pid = 0;
                port = 0;
                apiPort = 0;
                exePath = null;
                activeId = null;
            }
        }

        private void SaveState()
        {
            if (statePath == null) return;
            Dictionary<string, object> state;
            lock (sync)
            {
                if (process == null) return;
                string started;
                try { started = process.StartTime.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture); }
                catch (InvalidOperationException) { return; }
                catch (System.ComponentModel.Win32Exception) { return; }
                state = Json.Object("Pid", pid, "Started", started, "Exe", exePath, "Port", port, "Api", apiPort,
                    "Gen", generation, "Id", activeId ?? "");
                if (blockedKnown) state["Blocked"] = blocked;
            }
            try { AtomicFile.Write(statePath, Json.Write(state)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private Dictionary<string, object> ReadState()
        {
            if (statePath == null || !File.Exists(statePath)) return null;
            try { return Json.ReadFile(statePath); }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is ArgumentException || ex is InvalidOperationException ||
                      ex is UnauthorizedAccessException)) throw;
                return null;
            }
        }

        private static string SafeFullPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            try { return Path.GetFullPath(path.Trim()); }
            catch (ArgumentException) { return ""; }
            catch (IOException) { return ""; }
            catch (NotSupportedException) { return ""; }
        }

        private void DeleteState()
        {
            if (statePath == null) return;
            try { if (File.Exists(statePath)) File.Delete(statePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static void KillQuietly(int target)
        {
            try
            {
                using (var stale = Process.GetProcessById(target))
                {
                    if (!stale.HasExited) { stale.Kill(); stale.WaitForExit(2000); }
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private void CleanupLocked()
        {
            if (process != null)
            {
                try { process.Dispose(); } catch (InvalidOperationException) { }
            }
            process = null;
            pid = 0;
            port = 0;
            apiPort = 0;
            generation = 0;
            exePath = null;
            activeId = null;
            blocked = new string[0];
            blockedKnown = true;
        }

        public void Dispose() { Stop(); }
    }
}
