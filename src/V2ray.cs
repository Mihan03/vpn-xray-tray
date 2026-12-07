using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BssTray
{
    internal sealed class V2rayState
    {
        internal V2ray Installation;
        internal string XrayPath;
        internal string XrayVersion;
        internal int ListenPort = 10808;
        internal List<ProxyProfile> Profiles = new List<ProxyProfile>();
        internal string ActiveId;
        internal int ProcessId;
        internal int CorePid;
        internal bool DirectMode;
        internal bool ProcessUnknown;
        internal bool ActiveConfirmed;
        internal bool RulesReady;
        internal bool RulesSaved;
        internal bool Elevated;
        internal ProxyTest ActiveTest;
        internal ProxyTest OtherTest;
        internal DateTime OtherAt;
        internal string OtherId;
        internal string Error;
        internal ProxyProfile Active { get { return Profiles.FirstOrDefault(x => x.Id == ActiveId); } }
        internal bool Running { get { return ProcessId > 0 || DirectMode; } }
        internal bool HasCore { get { return !string.IsNullOrEmpty(XrayPath) || Installation != null; } }
        // v2rayN запущен от администратора, а трей нет: Windows не даёт управлять его окном.
        internal bool ControlBlocked { get { return ProcessId > 0 && Elevated && !V2rayProcess.TrayElevated; } }
    }

    internal sealed class ReserveCache
    {
        internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
        internal string Key;
        internal ProxyTest Test;
        internal DateTime At;
    }

    internal sealed class V2ray
    {
        internal const string ManagedTitle = "BSS VPN и v2rayN — блокировка сайтов";
        internal const string ManagedMarker = "full:bss-tray-managed-rule.invalid";
        internal const int DefaultPort = 10808;
        internal const string ElevatedNotice = "v2rayN запущен от имени администратора, поэтому управлять им из трея нельзя. " +
            "Снимите «Запускать от имени администратора» в свойствах v2rayN.exe или перезапустите v2rayN без прав администратора.";
        internal readonly string Exe;
        private readonly string root;
        private readonly string configPath;
        private readonly string dbPath;
        private readonly string corePath;
        private readonly string xrayPath;
        // Время ожидания подтверждения после запуска. Тесты сокращают.
        internal int ConfirmMs = 12000, RestoreMs = 10000, RulesMs = 12000;
        // Только для тестов: имитация сбоя на названном этапе (stop, port, write, open, wait) и путь к xray.exe. В приложении не заданы.
        internal Func<string, bool> Fault;
        internal string XrayOverride;

        internal V2ray(string exe)
        {
            Exe = Path.GetFullPath(exe);
            root = Path.GetDirectoryName(Exe);
            configPath = Path.Combine(root, @"guiConfigs\guiNConfig.json");
            dbPath = Path.Combine(root, @"guiConfigs\guiNDB.db");
            corePath = Path.Combine(root, @"binConfigs\config.json");
            xrayPath = Path.Combine(root, @"bin\xray\xray.exe");
        }

        internal static V2ray Discover(string chosenPath)
        {
            if (!string.IsNullOrEmpty(chosenPath))
            {
                var chosen = new V2ray(chosenPath);
                return chosen.IsInstalled ? chosen : null;
            }

            var candidates = new List<string>();
            foreach (var process in Process.GetProcessesByName("v2rayN"))
            {
                using (process)
                {
                    string path = V2rayProcess.ImagePath(process.Id);
                    if (path.Length > 0) candidates.Add(path);
                }
            }
            const string subpath = @"v2rayN-windows-64\v2rayN.exe";
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), subpath));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", subpath));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                @"Downloads\v2rayN-windows-64\v2rayN-windows-64\v2rayN.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"v2rayN\v2rayN.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"v2rayN\v2rayN.exe"));
            return candidates.Distinct(StringComparer.OrdinalIgnoreCase).Select(path => new V2ray(path)).FirstOrDefault(app => app.IsInstalled);
        }

        internal bool IsInstalled
        {
            get
            {
                return string.Equals(Path.GetFileName(Exe), "v2rayN.exe", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(Exe) && File.Exists(configPath) && File.Exists(dbPath);
            }
        }

        internal List<ProxyProfile> ReadProfiles() { return Profiles(); }

        internal Dictionary<string, int> PingProfiles(CancellationToken cancel, Action<int, int> progress = null, HashSet<string> onlyIds = null)
        {
            var config = Json.ReadFile(configPath);
            List<Dictionary<string, string>> rows;
            using (var db = new Sqlite(dbPath))
                rows = db.Query("SELECT * FROM ProfileItem");
            if (onlyIds != null)
                rows = rows.Where(r => onlyIds.Contains(CoreProbe.Value(r, "IndexId"))).ToList();
            return CoreProbe.PingAll(xrayPath, rows, config, cancel, progress);
        }

        internal string Version { get { return FileVersionInfo.GetVersionInfo(Exe).FileVersion; } }
        internal string XrayPath { get { return string.IsNullOrEmpty(XrayOverride) ? xrayPath : XrayOverride; } }
        internal Dictionary<string, object> ReadConfig() { return Json.ReadFile(configPath); }
        internal Dictionary<string, string> ReadProfileRow(string id) { return ProfileRow(id); }
        internal int GetLocalPort(Dictionary<string, object> config) { return LocalPort(config); }

        internal void TryWriteActiveWhenStopped(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            try
            {
                bool unknown;
                if (V2rayProcess.FindPid(Exe, out unknown) != 0 || unknown) return;
                if (ProfileRow(id) == null) return;
                var config = Json.ReadFile(configPath);
                if (Json.String(config, "IndexId") == id) return;
                config["IndexId"] = id;
                AtomicFile.Write(configPath, Json.Write(config));
            }
            catch (Exception ex)
            {
                if (!IsIntegrationError(ex)) throw;
                Note("Не удалось синхронизировать активный профиль в guiNConfig.json: " + ex.Message);
            }
        }

        internal V2rayState Inspect(Settings settings, bool network, ReserveCache cache = null, bool force = false, DirectCore direct = null)
        {
            var state = new V2rayState { Installation = this };
            try
            {
                var config = Json.ReadFile(configPath);
                state.ActiveId = Json.String(config, "IndexId");
                state.Profiles = Profiles();
                state.ProcessId = V2rayProcess.FindPid(Exe, out state.ProcessUnknown);
                string[] blocked = Domains.Names(settings);
                state.RulesSaved = RulesWritten(blocked);
                int port = LocalPort(config);

                if (state.ProcessId > 0)
                {
                    state.Elevated = V2rayProcess.IsElevated(state.ProcessId);
                    // Пользователь вручную запустил v2rayN.exe, пока работало прямое ядро Xray.
                    if (direct != null && direct.IsAliveFor(Exe))
                    {
                        bool heldPort = V2rayProcess.ListenPid(port) == direct.Pid;
                        Note("Обнаружен запущенный v2rayN.exe: остановка прямого ядра Xray");
                        direct.Stop();
                        // Если v2rayN.exe стартовал при занятом нами порте и остался без ядра — один раз перезапустим его.
                        if (heldPort && (!state.Elevated || V2rayProcess.TrayElevated) && ReadLiveCore(port, out state.CorePid) == null)
                        {
                            Note("v2rayN.exe стартовал при занятом порте: перезапускаем его для запуска ядра");
                            try
                            {
                                Stop();
                                Open(true);
                                V2rayProcess.WaitFor(delegate
                                {
                                    bool u;
                                    state.ProcessId = V2rayProcess.FindPid(Exe, out u);
                                    return state.ProcessId > 0 && ReadLiveCore(port, out state.CorePid) != null;
                                }, 8000);
                            }
                            catch (Exception ex)
                            {
                                if (!IsIntegrationError(ex)) throw;
                                Note("Перезапуск v2rayN после освобождения порта не удался: " + ex.Message);
                            }
                        }
                    }
                    var core = ReadLiveCore(port, out state.CorePid);
                    if (core != null)
                    {
                        state.ActiveConfirmed = MatchesLiveProfile(core, ProfileRow(state.ActiveId));
                        state.RulesReady = state.RulesSaved && CoreRuleMatches(core, blocked);
                    }
                }
                else if (direct != null && (direct.IsAliveFor(Exe) || direct.TryAdopt(this, port)))
                {
                    int directPid = direct.Pid;
                    string directId = direct.ActiveId;
                    if (directPid <= 0 || V2rayProcess.ListenPid(port) != directPid) return state;
                    state.DirectMode = true;
                    state.CorePid = directPid;
                    state.ActiveId = directId;
                    state.ActiveConfirmed = !string.IsNullOrEmpty(directId) && ProfileRow(directId) != null;
                    state.RulesReady = state.RulesSaved && direct.MatchesBlocked(blocked);
                }
                else
                {
                    return state;
                }
                if (!network) return state;

                string primary = settings.PrimaryId ?? state.ActiveId;
                state.OtherId = state.ActiveId == settings.ReserveId ? primary : settings.ReserveId;
                if (state.OtherId == state.ActiveId) state.OtherId = null;
                if (state.ActiveConfirmed)
                    state.ActiveTest = CoreProbe.NetworkTest(port, blocked);
                // Отдельное ядро для резерва запускаем, только если активный профиль не прошёл проверку,
                // иначе не чаще раза в пять минут. Кнопка ⟳ и F5 проверяют всё сразу.
                if (!string.IsNullOrEmpty(state.OtherId))
                {
                    string key = state.OtherId + "|" + settings.DomainRevision;
                    bool activeFailing = !state.ActiveConfirmed || state.ActiveTest == null ||
                        !state.ActiveTest.Available && state.ActiveTest.Probes.Any(x => x != null);
                    bool fresh = cache != null && cache.Test != null && cache.Key == key &&
                        DateTime.UtcNow - cache.At < ReserveCache.Lifetime;
                    if (!force && !activeFailing && fresh)
                    {
                        state.OtherTest = cache.Test;
                        state.OtherAt = cache.At;
                    }
                    else
                    {
                        state.OtherTest = TestProfile(state.OtherId, config, blocked);
                        state.OtherAt = DateTime.UtcNow;
                        if (cache != null)
                        {
                            cache.Key = key;
                            cache.Test = state.OtherTest;
                            cache.At = state.OtherAt;
                        }
                    }
                }

                if (state.DirectMode)
                {
                    if (!direct.IsAliveFor(Exe) ||
                        V2rayProcess.ListenPid(port) != state.CorePid ||
                        direct.ActiveId != state.ActiveId)
                    {
                        state.ActiveConfirmed = false;
                        state.RulesReady = false;
                        state.ActiveTest = null;
                        state.Error = "Профиль переключается. Обновите состояние.";
                    }
                }
                else
                {
                    bool unknown;
                    if (V2rayProcess.FindPid(Exe, out unknown) != state.ProcessId ||
                        V2rayProcess.ListenPid(port) != state.CorePid ||
                        Json.String(Json.ReadFile(configPath), "IndexId") != state.ActiveId)
                    {
                        state.ActiveConfirmed = false;
                        state.RulesReady = false;
                        state.ActiveTest = null;
                        state.Error = "v2rayN меняет профиль. Обновите состояние.";
                    }
                }
            }
            catch (Exception ex)
            {
                if (!IsIntegrationError(ex)) throw;
                state.Error = ex is AppNotice ? ex.Message : "Не удалось прочитать состояние v2rayN.";
            }
            return state;
        }

        private static bool IsIntegrationError(Exception ex)
        {
            return ex is AppNotice || ex is IOException || ex is ArgumentException ||
                ex is InvalidOperationException || ex is UnauthorizedAccessException ||
                ex is System.ComponentModel.Win32Exception;
        }

        private List<ProxyProfile> Profiles()
        {
            using (var db = new Sqlite(dbPath))
            {
                bool hasEx = db.Query("SELECT name FROM sqlite_master WHERE type='table' AND name='ProfileExItem'").Count > 0;
                var rows = hasEx
                    ? db.Query("SELECT p.IndexId, p.Remarks, p.ConfigType, COALESCE(e.Delay, 0) AS Delay FROM ProfileItem p LEFT JOIN ProfileExItem e ON p.IndexId = e.IndexId")
                    : db.Query("SELECT IndexId, Remarks, ConfigType FROM ProfileItem");
                return ProxyProfile.SortByPing(rows.Select(Profile));
            }
        }

        private static ProxyProfile Profile(Dictionary<string, string> row)
        {
            return new ProxyProfile
            {
                Id = row["IndexId"],
                Name = row["Remarks"],
                Kind = CoreProbe.Int(row, "ConfigType"),
                PingMs = CoreProbe.Int(row, "Delay")
            };
        }

        private Dictionary<string, string> ProfileRow(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            using (var db = new Sqlite(dbPath))
                return db.Query("SELECT * FROM ProfileItem WHERE IndexId = ?", id).FirstOrDefault();
        }

        private ProxyTest TestProfile(string id, Dictionary<string, object> config, string[] blocked)
        {
            var row = ProfileRow(id);
            if (row == null) return new ProxyTest { Error = "Выбранный профиль удалён из v2rayN." };
            return CoreProbe.Check(xrayPath, row, config, blocked);
        }

        internal void Open(bool visible)
        {
            V2rayProcess.Open(Exe, visible);
        }

        private void Check(string stage)
        {
            var fault = Fault;
            if (fault != null && fault(stage)) throw new IOException("Имитация сбоя: " + stage);
        }

        private static void Note(string text) { V2rayProcess.Note(text); }

        // Останавливает v2rayN процессом и ждёт, пока освободится порт SOCKS.
        internal void Stop()
        {
            var config = Json.ReadFile(configPath);
            int port = LocalPort(config);
            int corePid;
            ReadLiveCore(port, out corePid);
            int[] killed = V2rayProcess.Exit(Exe);
            Check("port");
            if ((corePid > 0 || killed.Length > 0) && !V2rayProcess.WaitFor(delegate
            {
                int listener = V2rayProcess.ListenPid(port);
                return listener == 0 || listener != corePid && !killed.Contains(listener);
            }, 5000))
            {
                Note("Порт " + port + " не освободился за 5 с");
                throw new AppNotice("v2rayN завершился, но ещё не освободил сетевой порт. Подождите несколько секунд и повторите.");
            }
            Note("Порт " + port + " свободен");
        }

        // Запускает v2rayN, если он не запущен. Две попытки, исключения наружу не выходят. true — процесс виден в системе.
        internal bool EnsureRunning(string why)
        {
            if (V2rayProcess.IsRunning(Exe)) return true;
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    Check("open");
                    Open(false);
                    if (V2rayProcess.WaitFor(delegate { return V2rayProcess.IsRunning(Exe); }, 4000))
                    {
                        Note("v2rayN запущен (" + why + ")");
                        return true;
                    }
                    Note("v2rayN не появился после запуска, попытка " + attempt);
                }
                catch (Exception ex)
                {
                    Note("Запуск v2rayN не удался, попытка " + attempt + ": " + ex.Message);
                }
            }
            Note("ОШИБКА: v2rayN не запущен (" + why + ")");
            return false;
        }

        // Остановка и запуск. Если процесс был завершён, запуск пробуется при любом сбое после этого.
        internal void Restart()
        {
            Exception failure = null;
            try
            {
                try { Stop(); }
                catch (Exception ex)
                {
                    if (V2rayProcess.IsRunning(Exe)) throw;
                    Note("v2rayN остановлен, но: " + ex.Message + " Запускаем его снова.");
                }
            }
            catch (Exception ex) { failure = ex; }
            bool started = EnsureRunning("перезапуск");
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            if (!started) throw new AppNotice("v2rayN остановлен, но не запустился. Запустите его вручную.");
        }

        internal void Switch(Settings settings, string target)
        {
            var config = Json.ReadFile(configPath);
            string original = Json.String(config, "IndexId");
            if (string.IsNullOrEmpty(target) || target == original) return;
            bool unclear;
            int runningPid = V2rayProcess.FindPid(Exe, out unclear);
            if (runningPid != 0) V2rayProcess.EnsureControllable(runningPid);
            var test = TestProfile(target, config, Domains.Names(settings));
            if (!test.Available)
                throw new AppNotice(test.Error ?? "Выбранный профиль не ответил на сетевые проверки. Активный профиль сохранён.");

            bool unknown;
            if (V2rayProcess.FindPid(Exe, out unknown) == 0)
                throw new AppNotice("Для переключения запустите v2rayN и обновите состояние.");
            Replace(settings, original, target);
        }

        // Остановка v2rayN, запись профиля, запуск и проверка. После остановки каждый путь заканчивается запуском v2rayN
        // с записанным новым или прежним профилем; результат попадает в журнал.
        internal void Replace(Settings settings, string original, string target)
        {
            Note("Переключение профиля " + original + " → " + target + ": остановка v2rayN");
            try
            {
                try { Stop(); }
                catch (Exception ex)
                {
                    if (V2rayProcess.IsRunning(Exe))
                    {
                        Note("Переключение прервано, v2rayN не остановлен: " + ex.Message);
                        throw;
                    }
                    Note("v2rayN остановлен, но: " + ex.Message + " Продолжаем и запускаем его снова.");
                }
                SwitchStopped(settings, original, target);
            }
            finally
            {
                // Последняя страховка: даже при непредвиденном сбое v2rayN не остаётся выключенным.
                EnsureRunning("после переключения");
            }
        }

        private void SwitchStopped(Settings settings, string original, string target)
        {
            bool wrote = false;
            try
            {
                Check("write");
                WriteActive(original, target);
                wrote = true;
                Note("В v2rayN записан профиль " + target);
            }
            catch (Exception ex)
            {
                if (!IsIntegrationError(ex)) throw;
                Note("Профиль " + target + " записать не удалось: " + ex.Message);
            }

            if (wrote)
            {
                try
                {
                    if (EnsureRunning("новый профиль"))
                    {
                        Check("wait");
                        if (WaitActive(target, settings))
                        {
                            Note("Переключение на " + target + " подтверждено");
                            return;
                        }
                    }
                    Note("Новый профиль не подтверждён");
                }
                catch (Exception ex)
                {
                    if (!IsIntegrationError(ex)) throw;
                    Note("Новый профиль не подтверждён: " + ex.Message);
                }
            }

            Note("Возврат к прежнему профилю " + original);
            bool rollbackFailed = false;
            if (wrote)
            {
                try { Stop(); }
                catch (Exception ex)
                {
                    if (!IsIntegrationError(ex)) throw;
                    Note("Остановка перед возвратом: " + ex.Message);
                }
                try
                {
                    WriteActive(target, original);
                    Note("В v2rayN возвращён профиль " + original);
                }
                catch (Exception ex)
                {
                    if (!IsIntegrationError(ex)) throw;
                    rollbackFailed = true;
                    Note("Вернуть профиль " + original + " не удалось: " + ex.Message);
                }
            }
            bool running = EnsureRunning("прежний профиль");
            bool restored = false;
            if (running && !rollbackFailed)
                restored = V2rayProcess.WaitFor(delegate
                {
                    var current = Inspect(settings, false);
                    return current.ActiveId == original && current.ActiveConfirmed;
                }, RestoreMs);
            Note("Итог переключения: v2rayN " + (running ? "запущен" : "НЕ запущен") + ", прежний профиль " +
                (restored ? "подтверждён" : "не подтверждён"));
            if (!running)
                throw new AppNotice("v2rayN остановлен и не запустился. Запустите его вручную из папки программы.");
            if (rollbackFailed)
                throw new AppNotice("Не удалось подтвердить переключение или восстановление. Проверьте v2rayN.");
            if (!wrote)
                throw new AppNotice("Не удалось записать выбранный профиль в v2rayN. v2rayN запущен с прежним профилем.");
            throw new AppNotice(restored
                ? "Новый профиль не подтвердил сетевые проверки. Прежний профиль восстановлен."
                : "Новый профиль не подтвердил проверку. Прежний профиль выбран, но v2rayN ещё не подтвердил его запуск.");
        }

        private bool WaitActive(string target, Settings settings)
        {
            int readPid = 0;
            int port = 0;
            if (!V2rayProcess.WaitFor(delegate
            {
                var current = Inspect(settings, false);
                if (!current.ActiveConfirmed || current.ActiveId != target)
                    return false;
                readPid = current.CorePid;
                port = LocalPort(Json.ReadFile(configPath));
                return true;
            }, ConfirmMs))
                return false;

            var test = CoreProbe.NetworkTest(port, Domains.Names(settings));
            return test.Available && V2rayProcess.ListenPid(port) == readPid &&
                Json.String(Json.ReadFile(configPath), "IndexId") == target;
        }

        private void WriteActive(string expected, string id)
        {
            bool unknown;
            if (V2rayProcess.FindPid(Exe, out unknown) != 0 || unknown)
                throw new AppNotice("v2rayN снова запущен. Обновите состояние перед переключением.");
            if (ProfileRow(id) == null)
                throw new AppNotice("Профиль больше не существует в v2rayN.");
            var config = Json.ReadFile(configPath);
            if (Json.String(config, "IndexId") != expected)
                throw new AppNotice("В v2rayN изменился активный профиль. Обновите состояние.");
            config["IndexId"] = id;
            AtomicFile.Write(configPath, Json.Write(config));
        }

        private static int LocalPort(Dictionary<string, object> config)
        {
            var inbound = Json.Array(Json.Get(config, "Inbound")).Select(Json.Map)
                .FirstOrDefault(x => Json.String(x, "Protocol").Equals("socks", StringComparison.OrdinalIgnoreCase));
            int port = Json.Number(inbound, "LocalPort");
            return port >= 1 && port <= 65535 ? port : DefaultPort;
        }

        private Dictionary<string, object> ReadLiveCore(int port, out int pid)
        {
            pid = 0;
            int listener = V2rayProcess.ListenPid(port);
            if (listener == 0 || !File.Exists(corePath)) return null;
            string imagePath = V2rayProcess.ImagePath(listener);
            if (imagePath.Length == 0 ||
                !imagePath.StartsWith(Path.Combine(root, "bin") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return null;
            try
            {
                using (var process = Process.GetProcessById(listener))
                {
                    var distance = process.StartTime.ToUniversalTime() - File.GetLastWriteTimeUtc(corePath);
                    if (distance < TimeSpan.FromSeconds(-2) || distance > TimeSpan.FromSeconds(30))
                        return null;
                }
                var core = Json.ReadFile(corePath);
                if (V2rayProcess.ListenPid(port) != listener) return null;
                pid = listener;
                return core;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (System.ComponentModel.Win32Exception) { return null; }
        }

        internal static bool MatchesLiveProfile(Dictionary<string, object> core, Dictionary<string, string> profile)
        {
            if (profile == null) return false;
            var outbound = Json.Array(Json.Get(core, "outbounds")).Select(Json.Map)
                .FirstOrDefault(x => Json.String(x, "tag") == "proxy");
            if (outbound == null) return false;
            string address = CoreProbe.Value(profile, "Address");
            int port = CoreProbe.Int(profile, "Port");
            string protocol = Json.String(outbound, "protocol");
            if (protocol.Length == 0) protocol = Json.String(outbound, "type");
            string expectedCredential = CoreProbe.Value(profile, "Password");
            if (expectedCredential.Length == 0)
                expectedCredential = CoreProbe.Value(profile, "Id");
            int kind = CoreProbe.Int(profile, "ConfigType");
            if (kind == 7 && (protocol == "hysteria" || protocol == "hysteria2"))
            {
                var stream = Json.Map(Json.Get(outbound, "streamSettings"));
                var transport = Json.Map(Json.Get(stream, "hysteriaSettings"));
                var endpoint = Json.Map(Json.Get(outbound, "settings"));
                if (endpoint != null)
                    return Endpoint(endpoint, address, port) && Json.String(transport, "auth") == expectedCredential;
                return Json.String(outbound, "server").Equals(address, StringComparison.OrdinalIgnoreCase) &&
                       Json.Number(outbound, "server_port") == port && Json.String(outbound, "password") == expectedCredential;
            }
            if ((kind == 1 && protocol == "vmess") || (kind == 5 && protocol == "vless"))
            {
                var endpoint = Json.Array(Json.Get(Json.Map(Json.Get(outbound, "settings")), "vnext")).Select(Json.Map).FirstOrDefault();
                if (endpoint == null)
                    return Json.String(outbound, "server").Equals(address, StringComparison.OrdinalIgnoreCase) &&
                        Json.Number(outbound, "server_port") == port && Json.String(outbound, "uuid") == expectedCredential;
                var user = Json.Array(Json.Get(endpoint, "users")).Select(Json.Map).FirstOrDefault();
                return Endpoint(endpoint, address, port) && Json.String(user, "id") == expectedCredential;
            }
            var server = Json.Array(Json.Get(Json.Map(Json.Get(outbound, "settings")), "servers")).Select(Json.Map).FirstOrDefault();
            if (server == null || !Endpoint(server, address, port)) return false;
            if (kind == 4 && protocol == "socks")
            {
                var user = Json.Array(Json.Get(server, "users")).Select(Json.Map).FirstOrDefault();
                return Json.String(user, "user") == CoreProbe.Value(profile, "Username") &&
                       Json.String(user, "pass") == expectedCredential;
            }
            return ((kind == 6 && protocol == "trojan") || (kind == 3 && protocol == "shadowsocks")) &&
                   Json.String(server, "password") == expectedCredential;
        }

        private static bool Endpoint(Dictionary<string, object> endpoint, string address, int port)
        {
            return Json.String(endpoint, "address").Equals(address, StringComparison.OrdinalIgnoreCase) &&
                Json.Number(endpoint, "port") == port;
        }

        // v2rayN собирает конфиг ядра из своей базы при запуске, поэтому записанные правила применяются перезапуском.
        // В режиме прямого ядра Xray правила применяются мгновенной перезагрузкой xray.exe (~0,25 с).
        internal string ApplyRules(Settings settings, DirectCore direct = null)
        {
            string[] requested = Domains.Names(settings);
            bool updated = WriteRules(requested);
            bool unknown;
            int processId = V2rayProcess.FindPid(Exe, out unknown);
            if (processId == 0)
            {
                if (direct != null && direct.IsAliveFor(Exe))
                {
                    if (!updated && direct.MatchesBlocked(requested))
                        return "Ядро Xray подтвердило применение правил.";
                    try
                    {
                        if (direct.ReloadRules(this, settings))
                            return "Правила применены в ядре Xray.";
                    }
                    catch (Exception ex)
                    {
                        if (!IsIntegrationError(ex)) throw;
                        Note("Применение правил в прямом ядре не удалось: " + ex.Message);
                        throw new AppNotice("Правила записаны, но не удалось обновить ядро Xray. " + Messages.Friendly(ex));
                    }
                }
                return unknown ? "Правила записаны. Windows не разрешила проверить запущенный v2rayN." :
                    "Правила записаны. v2rayN применит их при запуске.";
            }
            if (!updated && Inspect(settings, false).RulesReady)
                return "v2rayN подтвердил применение правил.";
            if (!V2rayProcess.TrayElevated && V2rayProcess.IsElevated(processId))
                return "Правила записаны, но не применены. " + ElevatedNotice;
            Note("Применение правил: перезапуск v2rayN");
            try { Restart(); }
            catch (Exception ex)
            {
                if (!IsIntegrationError(ex)) throw;
                Note("Применение правил не удалось: " + ex.Message);
                throw new AppNotice("Правила записаны, но v2rayN не удалось перезапустить. " + Messages.Friendly(ex));
            }
            bool applied = V2rayProcess.WaitFor(delegate { return Inspect(settings, false).RulesReady; }, RulesMs);
            Note("Применение правил: " + (applied ? "подтверждено" : "не подтверждено"));
            return applied ? "v2rayN перезапущен, правила применены." :
                "v2rayN перезапущен, но не подтвердил применение правил. Проверьте настройки маршрутизации в v2rayN.";
        }

        internal bool WriteRules(string[] domains)
        {
            using (var db = new Sqlite(dbPath, true))
            {
                db.Query("BEGIN IMMEDIATE");
                try
                {
                    var rows = db.Query("SELECT Id, RuleSet, Enabled, Locked, IsActive FROM RoutingItem");
                    if (domains.Length > 0 && !rows.Any(row => row["IsActive"] == "1" && Eligible(row)))
                        throw new AppNotice("Активная конфигурация маршрутизации v2rayN недоступна для записи.");
                    bool changed = false;
                    foreach (var row in rows)
                    {
                        bool eligible = Eligible(row);
                        string original = row["RuleSet"];
                        if (!eligible && original.IndexOf(ManagedTitle, StringComparison.Ordinal) < 0) continue;
                        var rules = string.IsNullOrWhiteSpace(original) ? new object[0] : Json.Read<object[]>(original);
                        string[] expected = eligible ? domains : new string[0];
                        if (StoredRuleMatches(rules, expected)) continue;
                        var next = ReplaceManagedRule(rules, expected);
                        db.Query("UPDATE RoutingItem SET RuleSet = ?, RuleNum = ? WHERE Id = ?",
                            Json.Write(next), next.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), row["Id"]);
                        changed = true;
                    }
                    db.Query("COMMIT");
                    return changed;
                }
                catch
                {
                    try { db.Query("ROLLBACK"); } catch (AppNotice) { }
                    throw;
                }
            }
        }

        private bool RulesWritten(string[] domains)
        {
            using (var db = new Sqlite(dbPath))
            {
                var rows = db.Query("SELECT Id, RuleSet, Enabled, Locked, IsActive FROM RoutingItem");
                var active = rows.FirstOrDefault(row => row["IsActive"] == "1");
                if (active == null) return false;
                string original = active["RuleSet"];
                var rules = string.IsNullOrWhiteSpace(original) ? new object[0] : Json.Read<object[]>(original);
                return StoredRuleMatches(rules, domains);
            }
        }

        private static bool Eligible(Dictionary<string, string> row)
        {
            return row["Enabled"] == "1" && row["Locked"] != "1";
        }

        private static bool IsManaged(object item)
        {
            return Json.String(Json.Map(item), "Remarks") == ManagedTitle;
        }

        internal static object[] ReplaceManagedRule(object[] rules, string[] domains)
        {
            var next = rules.Where(rule => !IsManaged(rule)).ToList();
            if (domains.Length > 0)
                next.Insert(0, Json.Object("Id", "bss-tray-domain-block", "OutboundTag", "block", "Enabled", true,
                    "Remarks", ManagedTitle, "Domain", ManagedDomains(domains)));
            return next.ToArray();
        }

        internal static bool StoredRuleMatches(object[] rules, string[] domains)
        {
            var managed = rules.Where(IsManaged).ToList();
            if (domains.Length == 0) return managed.Count == 0;
            if (managed.Count != 1 || !IsManaged(rules[0])) return false;
            var item = Json.Map(managed[0]);
            return Json.String(item, "OutboundTag") == "block" && Json.Boolean(item, "Enabled") &&
                Json.Array(Json.Get(item, "Domain")).OfType<string>().SequenceEqual(ManagedDomains(domains));
        }

        internal static bool CoreRuleMatches(Dictionary<string, object> core, string[] domains)
        {
            var routing = Json.Map(Json.Get(core, "routing"));
            if (routing != null)
            {
                var rules = Json.Array(Json.Get(routing, "rules")).Select(Json.Map).ToList();
                var blocks = rules.Where(x => Json.Array(Json.Get(x, "domain")).OfType<string>().Contains(ManagedMarker)).ToList();
                if (domains.Length == 0) return blocks.Count == 0;
                if (blocks.Count != 1 || Json.String(blocks[0], "outboundTag") != "block")
                    return false;
                bool blackhole = Json.Array(Json.Get(core, "outbounds")).Select(Json.Map).Any(item =>
                    Json.String(item, "tag") == "block" && Json.String(item, "protocol") == "blackhole");
                return blackhole && Json.Array(Json.Get(blocks[0], "domain")).OfType<string>().SequenceEqual(ManagedDomains(domains));
            }
            var route = Json.Map(Json.Get(core, "route"));
            if (route == null) return false;
            var entries = Json.Array(Json.Get(route, "rules")).Select(Json.Map);
            var marked = entries.Where(x => Json.Array(Json.Get(x, "domain")).OfType<string>().Contains("bss-tray-managed-rule.invalid")).ToList();
            if (domains.Length == 0) return marked.Count == 0;
            return marked.Count == 1 && Json.String(marked[0], "action") == "reject" &&
                Json.Array(Json.Get(marked[0], "domain_suffix")).OfType<string>().OrderBy(x => x, StringComparer.Ordinal)
                    .SequenceEqual(domains);
        }

        private static string[] ManagedDomains(string[] domains)
        {
            return new[] { ManagedMarker }.Concat(domains.Select(x => "domain:" + x)).ToArray();
        }
    }
}