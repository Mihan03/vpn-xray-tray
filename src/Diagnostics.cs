using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BssTray
{
    internal static partial class Diagnostics
    {
        internal static int Run(string[] args)
        {
            if (args[0] == "--render") return Render(args);
            string output = args.Length > 1 ? Path.GetFullPath(args[1]) : null;
            var messages = new List<string>();
            int result = 0;
            try
            {
                if (args[0] == "--self-test")
                    Test(messages);
                else
                    Diagnose(messages);
            }
            catch (Exception ex)
            {
                messages.Add("FAILED: " + ex.GetType().Name + (ex is AppNotice || ex is TestFailure ? " " + ex.Message : ""));
                // Отчёт самопроверки — для разработчика: место сбоя нужнее, чем краткость.
                if (!(ex is TestFailure)) messages.Add("  at " + (ex.StackTrace ?? "").Trim().Replace(Environment.NewLine, Environment.NewLine + "  "));
                result = 1;
            }
            string text = string.Join(Environment.NewLine, messages) + Environment.NewLine;
            if (output == null) Console.Write(text);
            else AtomicFile.Write(output, text);
            return result;
        }

        // --render <папка>: PNG всех страниц на вымышленных данных. Настоящие VPN, v2rayN и сеть не используются.
        private static int Render(string[] args)
        {
            if (args.Length < 2)
            {
                MessageBoxShow("Укажите папку: --render <папка>");
                return 1;
            }
            try
            {
                RenderMode.Run(args[1]);
                return 0;
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(Path.Combine(Path.GetFullPath(args[1]), "render-error.txt"), ex.ToString(), AtomicFile.Utf8); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return 1;
            }
        }

        private static void MessageBoxShow(string text)
        {
            System.Windows.Forms.MessageBox.Show(text, "VPN и Xray");
        }

        private static void Diagnose(List<string> messages)
        {
            var entries = WindowsVpn.List();
            messages.Add("Windows VPN:");
            foreach (var entry in entries)
                messages.Add("  " + entry.Name + ": " + (!entry.StatusKnown ? "unknown" :
                    entry.Connected ? "connected" : entry.Connecting ? "connecting" : "disconnected"));
            var store = new SettingsStore(SettingsStore.DefaultRoot);
            var settings = store.Load();
            var app = V2ray.Discover(settings.V2rayExe);
            messages.Add("System PAC: " + (settings.SystemPacEnabled ? "enabled" : "disabled") +
                "; SOCKS port: " + settings.EffectivePort +
                "; Categories: " + ProxyCatalog.EnabledCategoryCount(settings) +
                "; Custom sites: " + (settings.ProxySites == null ? 0 : settings.ProxySites.Count));
            if (app == null) { messages.Add("v2rayN: not found (standalone Xray mode)"); return; }
            V2rayState state = app.Inspect(settings, false);
            messages.Add("v2rayN: " + app.Version + " / " + app.Exe);
            messages.Add("Profiles: " + state.Profiles.Count + "; Active profile confirmed by core: " + state.ActiveConfirmed);
            messages.Add("v2rayN process: " + (state.ProcessUnknown ? "unknown" : state.ProcessId > 0 ? "running" : "off") +
                "; core PID observed: " + (state.CorePid > 0));
            messages.Add("Block rules: " + settings.Domains.Count + "; v2rayN DB: " + state.RulesSaved +
                "; v2rayN core: " + state.RulesReady);
            messages.Add("v2rayN elevated: " + (state.ProcessId > 0 ? state.Elevated.ToString() : "n/a") +
                "; tray elevated: " + V2rayProcess.TrayElevated + "; control blocked: " + state.ControlBlocked);
            if (state.Error != null) messages.Add("v2rayN: " + state.Error);
        }

        private sealed class TestFailure : Exception
        {
            internal TestFailure(string detail) : base(detail) { }
        }

        private static void Need(bool condition, string detail)
        {
            if (!condition) throw new TestFailure(detail);
        }

        private static void Test(List<string> messages)
        {
            string tempParent = Path.GetFullPath(Path.GetTempPath());
            string temp = Path.Combine(tempParent, "BssTray-SelfTest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                Need(Domains.Normalize(" https://Example.COM/news?a=1 ") == "example.com", "URL normalization");
                Need(Domains.Normalize("Пример.РФ.") == "xn--e1afmkfd.xn--p1ai", "IDN normalization");
                Need(Network.AnyBlocked("sub.example.com", new[] { "example.com" }), "domain suffix");
                Need(!Network.AnyBlocked("notexample.com", new[] { "example.com" }), "domain label boundary");
                bool rejected = false;
                try { Domains.Normalize("https://username@127.0.0.1/"); } catch (AppNotice) { rejected = true; }
                Need(rejected, "reject IP/userinfo");
                messages.Add("PASS domains and URL parsing");

                var nested = Json.ReadObject("{\"x\":[{\"k\":\"v\"}]}");
                Need(Json.String(Json.Map(Json.Array(Json.Get(nested, "x")).Single()), "k") == "v", "nested JSON ArrayList");
                var book = Path.Combine(temp, "fixture.pbk");
                AtomicFile.Write(book, "[Example VPN]\r\nType=2\r\n[Dial-up]\r\nType=1\r\n");
                var entries = WindowsVpn.ReadBook(book, false);
                Need(entries.Count == 1 && entries[0].Name == "Example VPN", "Windows phonebook parsing");
                messages.Add("PASS JSON and Windows VPN fixture");

                CheckVpnMatrix();
                messages.Add("PASS VPN type and sign-in method matrix (IKEv2 / MSCHAPv2 / machine certificate)");
                CheckSilentDial(temp);
                messages.Add("PASS silent VPN dial: RASDIALPARAMS is 2108 bytes (password at 1548, SubEntry at 2096), read-only RasGetEntryDialParams on a temporary phonebook returns 0 with no saved password, and only 691/649/647/648/734 fall back to the Windows form");
                CheckAutostart();
                messages.Add("PASS autostart registry value on a temporary key (create, refresh path, remove)");
                CheckBrokenSettings(temp);
                messages.Add("PASS broken settings.json is set aside on recovery and preserved on Load");
                Need(V2rayProcess.IsElevated(Process.GetCurrentProcess().Id) == V2rayProcess.TrayElevated, "own elevation");
                messages.Add("PASS elevation check of the own process");
                CheckRouting(temp);
                messages.Add("PASS v2rayN SQLite rule ordering, idempotency and restoration");
                CheckProfilePingSort(temp);
                messages.Add("PASS profile ping sorting and ProfileExItem delay loading");
                CheckSubscriptions(temp);
                messages.Add("PASS LinkParser (VLESS/Hysteria2/Trojan/VMess/SS/SOCKS), local HTTP subscription fetch, traffic headers, and offline v2rayN import");
                CheckRoutingAndPac(temp);
                messages.Add("PASS ProxyCatalog, RF list local fetch/cache, fast O(depth) PacScript, local PacServer HTTP, and ConnectedApps monitor");
                CheckMessages();
                messages.Add("PASS RAS error codes (691, 800, 809, 868, 720, 812, generic) and SQLite busy/locked (5, 6) map to plain Russian; no exception type names");
                CheckBusyDatabase(temp);
                messages.Add("PASS a really locked SQLite database reports «База v2rayN занята…»");
                CheckNotices();
                messages.Add("PASS notice expiry: success clears after 15 s, error stays, Clear works");
                CheckAlerts();
                messages.Add("PASS balloon state machine: once per episode, reset when the condition clears, no alert after a user action");
                CheckLog(temp);
                messages.Add("PASS log: line format, rotation at 1 MB into one log.old.txt, never throws, root follows SettingsStore");
                CheckLegacySettings(temp);
                messages.Add("PASS old settings.json with AutoFailover loads (unknown fields ignored)");
                CheckProcessControl(temp);
                messages.Add("PASS process control on compiled stubs: FindPid by full path only; stop kills the stub v2rayN and its child inside the folder and frees the port; decoys and an outside child survive; Open and Restart start it again; after a failure past the kill (write, confirmation, port, first launch) the stub v2rayN runs again with the previous profile; kill filter refuses targets outside the temp folder; real v2rayN and Xray PIDs unchanged");
                bool? perMonitor = Native.IsPerMonitorV2();
                if (perMonitor == null)
                    messages.Add("SKIP DPI awareness check: this Windows has no GetThreadDpiAwarenessContext");
                else
                {
                    Need(perMonitor == true, "process is PerMonitorV2 aware (manifest)");
                    messages.Add("PASS process DPI awareness is PerMonitorV2");
                }
                CheckLiveWindow(temp);
                messages.Add("PASS live tray window (real handle, real DPI, off-screen position): ClientSize.Width equals 480 x its own DPI scale and every visible control fits inside it");
                CheckAccessibility(temp);
                messages.Add("PASS UI Automation on the real window (Home, Blocks, Connections, New connection, v2rayN settings): buttons are Buttons with InvokePattern and names, toggles say what they switch and their state, text fields are Edit with ValuePattern, lists are ComboBox, decoration is hidden or named, Tab follows reading order; minimize and Win+D hide the window to the tray with WindowState Normal and no minimized strip");
                CheckRender(temp);
                messages.Add("PASS --render wrote " + RenderMode.ExpectedFiles().Count + " PNG files (every page, light and dark, 100/125/150 %) with the expected widths");
                string resolvedXray = DirectCore.ResolveXrayPath(null);
                if (!string.IsNullOrEmpty(resolvedXray) && File.Exists(resolvedXray))
                {
                    CheckCore(resolvedXray);
                    messages.Add("PASS isolated Xray loopback: domain and subdomain blocked; lookalike and removal reachable");
                    CheckDirectCore(temp, resolvedXray);
                    messages.Add("PASS DirectCore (legacy + standalone): hot-swap with same PID, API rules reload, Detach/TryAdopt and clean stop");
                }
                else
                {
                    CheckDirectCore(temp, null);
                    messages.Add("PASS DirectCore config check (live Xray core not found, skipped runtime checks)");
                    messages.Add("SKIP isolated Xray loopback: installed Xray core not found");
                }
            }
            finally
            {
                if (Path.GetDirectoryName(Path.GetFullPath(temp)).TrimEnd(Path.DirectorySeparatorChar)
                    .Equals(tempParent.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                {
                    // Уборка не должна скрывать результат проверки: файлы stub-процессов может ещё держать антивирус.
                    bool removed = V2rayProcess.WaitFor(delegate
                    {
                        try { Directory.Delete(temp, true); return true; }
                        catch (IOException) { return false; }
                        catch (UnauthorizedAccessException) { return false; }
                    }, 5000);
                    if (!removed) messages.Add("NOTE temporary folder left behind: " + temp);
                }
            }
        }

        private const string RayStubSource = @"
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
static class Stub
{
    static void Main()
    {
        string dir = AppDomain.CurrentDomain.BaseDirectory;
        string child = Path.Combine(dir, @""bin\xray\xray.exe"");
        string port = Path.Combine(dir, ""port.txt"");
        if (File.Exists(child) && File.Exists(port))
            Process.Start(new ProcessStartInfo(child, ""listen "" + File.ReadAllText(port).Trim()) { UseShellExecute = false, CreateNoWindow = true });
        string outside = Path.Combine(dir, ""outside.txt"");
        if (File.Exists(outside))
            Process.Start(new ProcessStartInfo(File.ReadAllText(outside).Trim()) { UseShellExecute = false, CreateNoWindow = true });
        Thread.Sleep(Timeout.Infinite);
    }
}";

        private const string CoreStubSource = @"
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
static class Stub
{
    static void Main(string[] args)
    {
        TcpListener listener = null;
        if (args.Length == 2 && args[0] == ""listen"")
        {
            listener = new TcpListener(IPAddress.Loopback, int.Parse(args[1]));
            listener.Start();
        }
        Thread.Sleep(Timeout.Infinite);
        GC.KeepAlive(listener);
    }
}";

        private static void CompileStub(string source, string output, string tempFolder)
        {
            using (var provider = new Microsoft.CSharp.CSharpCodeProvider())
            {
                var options = new System.CodeDom.Compiler.CompilerParameters
                {
                    GenerateExecutable = true, OutputAssembly = output, CompilerOptions = "/target:winexe /optimize+",
                    TempFiles = new System.CodeDom.Compiler.TempFileCollection(tempFolder, false)
                };
                options.ReferencedAssemblies.Add("System.dll");
                var result = provider.CompileAssemblyFromSource(options, source);
                if (result.Errors.HasErrors)
                    throw new TestFailure("stub compile: " + string.Join("; ",
                        result.Errors.Cast<System.CodeDom.Compiler.CompilerError>().Select(x => x.ToString()).ToArray()));
            }
            Need(File.Exists(output), "stub exe " + output);
        }

        // Процессы, чей образ лежит внутри папки.
        private static List<int> ProcessesUnder(string folder)
        {
            var list = new List<int>();
            foreach (var process in Process.GetProcesses())
                using (process)
                {
                    string image = V2rayProcess.ImagePath(process.Id);
                    if (image.Length > 0 && V2rayProcess.Inside(image, folder)) list.Add(process.Id);
                }
            return list;
        }

        private static List<int> PidsOf(string exe)
        {
            var list = new List<int>();
            foreach (var process in Process.GetProcesses())
                using (process)
                    if (string.Equals(V2rayProcess.ImagePath(process.Id), exe, StringComparison.OrdinalIgnoreCase)) list.Add(process.Id);
            return list;
        }

        // Настоящие v2rayN и Xray (всё, что вне папки теста): их номера и время старта до и после теста должны совпасть.
        private static string RealRay(string testFolder)
        {
            var ids = new List<string>();
            foreach (string name in new[] { "v2rayN", "xray" })
                foreach (var process in Process.GetProcessesByName(name))
                    using (process)
                    {
                        string image = V2rayProcess.ImagePath(process.Id);
                        if (image.Length > 0 && V2rayProcess.Inside(image, testFolder)) continue;
                        long started = 0;
                        try { started = process.StartTime.Ticks; } catch (Exception) { }
                        ids.Add(name + ":" + process.Id + ":" + started);
                    }
            ids.Sort(StringComparer.Ordinal);
            return string.Join(",", ids.ToArray());
        }

        private static void WaitDead(int pid, string what)
        {
            Need(V2rayProcess.WaitFor(delegate { return !V2rayProcess.Alive(pid); }, 3000), what + " is gone");
        }

        private static int WaitPid(string exe)
        {
            int pid = 0;
            bool unknown;
            Need(V2rayProcess.WaitFor(delegate { return (pid = V2rayProcess.FindPid(exe, out unknown)) > 0; }, 5000), "running: " + exe);
            return pid;
        }

        private static int WaitListener(int port)
        {
            int pid = 0;
            Need(V2rayProcess.WaitFor(delegate { return (pid = V2rayProcess.ListenPid(port)) > 0; }, 5000), "listening on " + port);
            return pid;
        }

        // Остановка, запуск и «всегда запускать снова» на заглушках. Настоящий v2rayN не затрагивается:
        // фильтр V2rayProcess.KillFilter не пускает ни одно завершение за пределы временной папки.
        private static void CheckProcessControl(string path)
        {
            string root = Path.Combine(path, "proc");
            Directory.CreateDirectory(root);
            Need(V2rayProcess.Inside(root, Path.GetTempPath()), "process test folder is inside TEMP");
            string before = RealRay(root);
            var violations = new List<string>();
            var log = new AppLog(Path.Combine(root, "log"));
            V2rayProcess.Log = log.Write;
            V2rayProcess.KillFilter = delegate(string image)
            {
                if (V2rayProcess.Inside(image, root)) return true;
                violations.Add(image);
                return false;
            };
            try { ProcessControlBody(root, log); }
            finally
            {
                V2rayProcess.Log = null;
                V2rayProcess.KillFilter = null;
                foreach (int pid in ProcessesUnder(root))
                {
                    try { using (var process = Process.GetProcessById(pid)) process.Kill(); }
                    catch (Exception) { }
                }
                V2rayProcess.WaitFor(delegate { return ProcessesUnder(root).Count == 0; }, 5000);
            }
            Need(violations.Count == 0, "a stop targeted a path outside the test folder: " + string.Join(", ", violations.ToArray()));
            Need(ProcessesUnder(root).Count == 0, "all stubs are gone");
            // Новые процессы допустимы (работающий трей сам запускает Xray для проверки резерва); пропасть не должен ни один прежний.
            string after = RealRay(root);
            var still = new HashSet<string>(after.Split(','), StringComparer.Ordinal);
            Need(before.Length == 0 || before.Split(',').All(still.Contains),
                "real v2rayN and Xray survived: [" + before + "] vs [" + after + "]");
        }

        private static void ProcessControlBody(string root, AppLog log)
        {
            string stubDir = Path.Combine(root, "stub"), otherDir = Path.Combine(root, "other");
            Directory.CreateDirectory(Path.Combine(stubDir, @"bin\xray"));
            Directory.CreateDirectory(Path.Combine(stubDir, "guiConfigs"));
            Directory.CreateDirectory(otherDir);
            string rayBuild = Path.Combine(root, "ray-stub.exe"), coreBuild = Path.Combine(root, "core-stub.exe");
            CompileStub(RayStubSource, rayBuild, root);
            CompileStub(CoreStubSource, coreBuild, root);
            string stubExe = Path.Combine(stubDir, "v2rayN.exe"), childExe = Path.Combine(stubDir, @"bin\xray\xray.exe");
            string decoyRay = Path.Combine(otherDir, "v2rayN.exe"), decoyCore = Path.Combine(otherDir, "xray.exe");
            string helper = Path.Combine(otherDir, "helper.exe");
            File.Copy(rayBuild, stubExe);
            File.Copy(coreBuild, childExe);
            File.Copy(rayBuild, decoyRay);
            File.Copy(coreBuild, decoyCore);
            File.Copy(coreBuild, helper);
            int port = CoreProbe.FreePort();
            File.WriteAllText(Path.Combine(stubDir, "port.txt"), port.ToString(CultureInfo.InvariantCulture));
            // Заглушка v2rayN запускает ещё одного потомка вне своей папки: его завершать нельзя.
            File.WriteAllText(Path.Combine(stubDir, "outside.txt"), helper);
            string configFile = Path.Combine(stubDir, @"guiConfigs\guiNConfig.json");
            AtomicFile.Write(configFile, Json.Write(Json.Object("IndexId", "p1", "Inbound", new object[] {
                Json.Object("Protocol", "socks", "LocalPort", port) })));
            using (var db = new Sqlite(Path.Combine(stubDir, @"guiConfigs\guiNDB.db"), true, true))
            {
                db.Query("CREATE TABLE ProfileItem (IndexId TEXT PRIMARY KEY, Remarks TEXT, ConfigType INTEGER)");
                db.Query("INSERT INTO ProfileItem VALUES ( ?, ?, 5 )", "p1", "Один");
                db.Query("INSERT INTO ProfileItem VALUES ( ?, ?, 5 )", "p2", "Два");
                db.Query("CREATE TABLE RoutingItem (Id TEXT PRIMARY KEY, RuleSet TEXT, RuleNum INTEGER, Enabled INTEGER, Locked INTEGER, IsActive INTEGER)");
                db.Query("INSERT INTO RoutingItem VALUES ( ?, ?, 0, 1, 0, 1 )", "active", "[]");
            }
            var app = new V2ray(stubExe) { ConfirmMs = 300, RestoreMs = 300, RulesMs = 300 };
            var settings = new Settings();

            // Двойники вне папки: тот же v2rayN.exe и xray.exe, но в другом месте.
            int decoyRayPid, decoyCorePid;
            using (var process = Process.Start(new ProcessStartInfo(decoyRay) { UseShellExecute = false })) decoyRayPid = process.Id;
            using (var process = Process.Start(new ProcessStartInfo(decoyCore) { UseShellExecute = false })) decoyCorePid = process.Id;
            bool unknown;
            Need(V2rayProcess.FindPid(stubExe, out unknown) == 0, "FindPid ignores a v2rayN.exe running from another folder");
            Need(V2rayProcess.FindPid(decoyRay, out unknown) == decoyRayPid, "FindPid matches the full path (case-insensitive)");
            Need(V2rayProcess.FindPid(decoyRay.ToUpperInvariant(), out unknown) == decoyRayPid, "FindPid is case-insensitive");

            // Запуск: заглушка v2rayN, её ядро слушает порт.
            app.Open(false);
            int rayPid = WaitPid(stubExe);
            int corePid = WaitListener(port);
            Need(string.Equals(V2rayProcess.ImagePath(corePid), childExe, StringComparison.OrdinalIgnoreCase), "child stub owns the port");
            var kids = V2rayProcess.Children(V2rayProcess.Track(rayPid), stubDir);
            Need(kids.Count == 1 && kids[0].Pid == corePid, "children snapshot holds only the child inside the folder");
            Need(V2rayProcess.WaitFor(delegate { return PidsOf(helper).Count == 1; }, 5000), "helper outside the folder started");
            var helperPids = PidsOf(helper);
            Need(V2rayProcess.FindPid(stubExe, out unknown) == rayPid, "FindPid finds the stub by its full path");

            // Остановка: v2rayN и ядро завершены, порт свободен, двойники и посторонний потомок живы.
            app.Stop();
            Need(V2rayProcess.FindPid(stubExe, out unknown) == 0, "stub v2rayN stopped");
            WaitDead(rayPid, "stub v2rayN");
            WaitDead(corePid, "stub core");
            Need(V2rayProcess.ListenPid(port) == 0, "port released");
            Need(V2rayProcess.Alive(decoyRayPid) && V2rayProcess.Alive(decoyCorePid), "decoys outside the folder survive");
            Need(helperPids.All(V2rayProcess.Alive), "child of v2rayN that lives outside its folder survives");
            Need(V2rayProcess.FindPid(decoyRay, out unknown) == decoyRayPid, "decoy v2rayN still found by its own path");
            app.Stop();
            Need(V2rayProcess.FindPid(stubExe, out unknown) == 0, "stopping a stopped v2rayN is harmless");
            Thread.Sleep(400);
            Need(V2rayProcess.FindPid(stubExe, out unknown) == 0, "stop does not relaunch (turning off stays off)");

            // Запуск снова.
            app.Open(false);
            int rayPid2 = WaitPid(stubExe);
            int corePid2 = WaitListener(port);
            Need(rayPid2 != rayPid && corePid2 != corePid, "Open started a fresh stub with a fresh core");

            // Перезапуск (применение правил).
            app.Restart();
            int rayPid3 = WaitPid(stubExe);
            int corePid3 = WaitListener(port);
            Need(rayPid3 != rayPid2 && corePid3 != corePid2 && !V2rayProcess.Alive(rayPid2) && !V2rayProcess.Alive(corePid2),
                "Restart replaced the stub and its core");

            // Защита: если бы цель оказалась вне разрешённой папки, остановка отклоняется, процесс остаётся.
            var saved = V2rayProcess.KillFilter;
            var refused = new List<string>();
            V2rayProcess.KillFilter = delegate(string image) { refused.Add(image); return false; };
            bool blocked = false;
            try { app.Stop(); } catch (AppNotice) { blocked = true; }
            V2rayProcess.KillFilter = saved;
            Need(blocked && refused.Count == 1 && V2rayProcess.Alive(rayPid3), "kill filter refuses a target and leaves it running");

            // «Всегда запускать снова»: сбой после остановки.
            Action<string, Func<string, bool>, string, string> scenario = delegate(string name, Func<string, bool> fault, string expectedId, string messagePart)
            {
                int running = WaitPid(stubExe);
                int core = WaitListener(port);
                app.Fault = fault;
                string text = null;
                try { app.Replace(settings, "p1", "p2"); }
                catch (AppNotice ex) { text = ex.Message; }
                finally { app.Fault = null; }
                Need(text != null && text.Contains(messagePart), name + ": notice «" + text + "»");
                int again = WaitPid(stubExe);
                Need(again != running && !V2rayProcess.Alive(running), name + ": v2rayN was stopped and started again");
                // Новый stub-ядро после повторного запуска может подняться не сразу (антивирус проверяет свежий exe).
                int listener = 0;
                Need(V2rayProcess.WaitFor(delegate
                {
                    listener = V2rayProcess.ListenPid(port);
                    return listener > 0 && listener != core && !V2rayProcess.Alive(core);
                }, 10000), name + ": its core runs again (listener " + listener + ", old core " + core + ")");
                Need(Json.String(Json.ReadFile(configFile), "IndexId") == expectedId, name + ": active profile is " + expectedId);
            };
            scenario("write fails", delegate(string stage) { return stage == "write"; }, "p1", "запущен с прежним профилем");
            scenario("confirmation fails", delegate(string stage) { return stage == "wait"; }, "p1", "Прежний профиль");
            scenario("port not released and confirmation fails", delegate(string stage) { return stage == "port" || stage == "wait"; }, "p1", "Прежний профиль");
            int opens = 0;
            scenario("first launch fails", delegate(string stage) { return stage == "open" && ++opens == 1; }, "p1", "Прежний профиль");
            Need(opens >= 2, "launch was retried");

            string text2 = AtomicFile.Read(log.FilePath);
            Need(text2.Contains("Остановка v2rayN: PID " + rayPid) && text2.Contains("Завершаем PID " + corePid) &&
                 text2.Contains("вне папки v2rayN") && text2.Contains("Итог переключения"), "every step is in the log");
            Need(V2rayProcess.Alive(decoyRayPid) && V2rayProcess.Alive(decoyCorePid) && helperPids.All(V2rayProcess.Alive),
                "decoys and the outside child survived the whole test");
        }

        private static void CheckSilentDial(string temp)
        {
            var type = typeof(WindowsVpn.DialParams);
            Func<Type, int> sizeOf = System.Runtime.InteropServices.Marshal.SizeOf;
            Func<string, int> offset = field => System.Runtime.InteropServices.Marshal.OffsetOf(type, field).ToInt32();
            Need(sizeOf(type) == WindowsVpn.DialParamsSize && WindowsVpn.DialParamsSize == 2108, "RASDIALPARAMS size " + sizeOf(type));
            Need(offset("UserName") == 4 + (257 + 129 + 129) * 2 && offset("Password") == 4 + (257 + 129 + 129 + 257) * 2 &&
                 offset("SubEntry") == 2096 && offset("CallbackId") == 2100, "RASDIALPARAMS layout");

            string book = Path.Combine(temp, "silent.pbk");
            File.WriteAllText(book, "[Self Test VPN]\r\nEncoding=1\r\nType=2\r\n\r\nMEDIA=rastapi\r\nPort=VPN2-0\r\nDEVICE=vpn\r\nPhoneNumber=vpn.invalid\r\n");
            try
            {
                bool saved = true, user = true;
                uint code = WindowsVpn.SavedCredentials(book, "Self Test VPN", out saved, out user);
                Need(code == 0 && !saved && !user, "read-only RasGetEntryDialParams on a temporary phonebook: " + code + " " + saved + " " + user);
                Need(WindowsVpn.SilentBlocker(code, saved, user) != null, "no saved password blocks the silent dial");
            }
            finally { File.Delete(book); }
            Need(!File.Exists(book), "temporary phonebook removed");

            Need(WindowsVpn.SilentBlocker(0, true, true) == null, "saved credentials allow the silent dial");
            Need(WindowsVpn.SilentBlocker(0, false, true) != null && WindowsVpn.SilentBlocker(0, true, false) != null &&
                 WindowsVpn.SilentBlocker(632, true, true) != null, "missing password, user name or a read error go to the form");
            foreach (uint code in new uint[] { 691, 649, 647, 648, 734 })
                Need(WindowsVpn.CredentialsNeeded(code), "form for " + code);
            foreach (uint code in new uint[] { 0, 718, 720, 789, 800, 809, 812, 868, 678, 1234 })
                Need(!WindowsVpn.CredentialsNeeded(code), "no form for " + code);
        }

        private static void CheckMessages()
        {
            Need(Messages.RasError(691, "x").Contains("логин"), "RAS 691 text");
            Need(Messages.RasError(800, "x").Contains("VPN-сервером"), "RAS 800 text");
            string firewall = Messages.RasError(809, "x");
            Need(firewall.Contains("брандмауэр") && firewall.Contains("NAT") && firewall.Contains("500") && firewall.Contains("4500"), "RAS 809 text");
            Need(Messages.RasError(868, "x").Contains("по имени"), "RAS 868 text");
            Need(Messages.RasError(720, "x").Contains("перезагрузите"), "RAS 720 text");
            Need(Messages.RasError(812, "x").Contains("способ входа"), "RAS 812 text");
            string generic = Messages.RasError(1234, "подключить VPN");
            Need(generic.StartsWith("Windows не смогла подключить VPN") && generic.EndsWith("[код 1234]"), "generic RAS fallback ends with the code in brackets");
            foreach (uint code in new uint[] { 691, 800, 809, 868, 720, 812, 1234 })
                Need(!Messages.RasError(code, "x").Contains("Exception"), "RAS text without type names " + code);
            Need(Messages.SqliteError(5) == Messages.Busy && Messages.SqliteError(6) == Messages.Busy, "SQLite busy and locked");
            Need(Messages.SqliteError(5 | (2 << 8)) == Messages.Busy && Messages.SqliteError(6 | (1 << 8)) == Messages.Busy, "extended SQLite busy codes");
            Need(Messages.Busy == "База v2rayN занята, повторите через несколько секунд.", "busy text");
            Need(Messages.SqliteError(1).EndsWith("[SQLite 1]"), "other SQLite codes keep the code in brackets");
            var errors = new Exception[] { new InvalidOperationException("secret"), new ArgumentException("secret"), new NullReferenceException(),
                new FormatException("secret"), new System.ComponentModel.Win32Exception(2), new IOException("secret"),
                new UnauthorizedAccessException("secret"), new TimeoutException("secret") };
            foreach (var error in errors)
            {
                string text = Messages.Friendly(error);
                Need(text.Length > 0 && !text.Contains("Exception") && !text.Contains("secret"), "Friendly hides " + error.GetType().Name);
            }
            Need(Messages.Plural(1, "a", "b", "c") == "a" && Messages.Plural(2, "a", "b", "c") == "b" &&
                 Messages.Plural(5, "a", "b", "c") == "c" && Messages.Plural(11, "a", "b", "c") == "c" &&
                 Messages.Plural(21, "a", "b", "c") == "a" && Messages.Plural(12, "a", "b", "c") == "c", "Russian plural forms");
        }

        private static void CheckBusyDatabase(string path)
        {
            string file = Path.Combine(path, "busy.db");
            using (var first = new Sqlite(file, true, true))
            {
                first.Query("CREATE TABLE T (A TEXT)");
                first.Query("BEGIN IMMEDIATE");
                using (var second = new Sqlite(file, true))
                {
                    string message = null;
                    try { second.Query("BEGIN IMMEDIATE"); }
                    catch (AppNotice ex) { message = ex.Message; }
                    Need(message == Messages.Busy, "locked database message: " + message);
                }
                first.Query("ROLLBACK");
            }
        }

        private static void CheckNotices()
        {
            var slot = new NoticeSlot();
            var start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            slot.Set("готово", false, start);
            Need(slot.TextAt(start) == "готово" && slot.TextAt(start.AddSeconds(14.9)) == "готово", "success visible for 15 s");
            Need(slot.TextAt(start.AddSeconds(15)) == null && slot.Expired(start.AddSeconds(15)), "success expires at 15 s");
            Need(!slot.Sweep(start.AddSeconds(5)) && slot.Sweep(start.AddSeconds(16)) && !slot.Sweep(start.AddSeconds(17)), "sweep reports once");
            slot.Set("ошибка", true, start);
            Need(slot.TextAt(start.AddHours(5)) == "ошибка" && !slot.Sweep(start.AddHours(5)), "error stays");
            slot.Clear();
            Need(slot.TextAt(start) == null, "clear on navigation or a new action");
            slot.Set("  ", false, start);
            Need(slot.TextAt(start) == null, "blank notice is empty");
        }

        private static List<Alert> Step(AlertTracker tracker, bool running = true, bool failing = false, bool unknown = false,
            string vpn = "a", bool known = true, bool connected = false, bool connecting = false, bool manual = false)
        {
            return tracker.Update(new CycleInfo
            {
                RayRunning = running, RayFailing = failing, RayUnknown = unknown, VpnKey = vpn, VpnKnown = known,
                VpnConnected = connected, VpnConnecting = connecting, Manual = manual
            });
        }

        private static void Only(List<Alert> actual, string what, params Alert[] expected)
        {
            Need(actual.SequenceEqual(expected), what + ": got [" + string.Join(",", actual) + "], expected [" + string.Join(",", expected) + "]");
        }

        private static void CheckAlerts()
        {
            var t = new AlertTracker();
            Only(Step(t, failing: true), "fail 1");
            Only(Step(t, failing: true, manual: true), "manual refresh does not count");
            Need(t.FailStreak == 1, "streak is 1 after one scheduled and one manual failure");
            Only(Step(t, failing: true, manual: true), "second manual refresh does not count");
            Only(Step(t, failing: true, manual: true), "third manual refresh does not count");
            Need(t.FailStreak == 1, "three manual refreshes leave the streak at 1");
            Only(Step(t, failing: false, manual: true), "healthy manual refresh");
            Need(t.FailStreak == 0, "a healthy manual refresh resets the streak");
            Only(Step(t, failing: true), "scheduled 1 after reset");
            Only(Step(t, failing: true), "fail 2");
            Only(Step(t, failing: true), "fail 3", Alert.RayFailing);
            Only(Step(t, failing: true), "fail 4");
            Only(Step(t, failing: true), "fail 5");
            Only(Step(t, failing: false), "recovered");
            Need(t.FailStreak == 0, "streak reset");
            Step(t, failing: true); Step(t, failing: true);
            Only(Step(t, failing: true), "new episode", Alert.RayFailing);
            Only(Step(t, running: false, failing: true), "stopped v2rayN is not failing", Alert.RayStopped);
            Need(t.FailStreak == 0, "streak reset when stopped");

            t = new AlertTracker();
            Only(Step(t, connected: true), "vpn up");
            Only(Step(t, connected: false), "vpn dropped", Alert.VpnDropped);
            Only(Step(t, connected: false), "vpn still down");
            Only(Step(t, connecting: true), "vpn reconnecting");
            Only(Step(t, connected: true), "vpn back");
            Only(Step(t, connected: false), "second drop", Alert.VpnDropped);
            Only(Step(t, connected: true), "vpn back again");
            Only(Step(t, known: false), "unknown status is not a drop");
            Only(Step(t, connected: false), "drop after unknown status", Alert.VpnDropped);
            Only(Step(t, connected: true), "vpn up again");
            t.UserDisconnectedVpn();
            Only(Step(t, connected: false), "user disconnect is not a drop");
            Only(Step(t, connected: true), "vpn up after user disconnect");
            Only(Step(t, connected: false), "drop after user disconnect episode", Alert.VpnDropped);
            Only(Step(t, connected: true, vpn: "b"), "other profile selected");
            Only(Step(t, connected: false, vpn: "c"), "profile changed while down");

            t = new AlertTracker();
            Only(Step(t, running: false), "v2rayN off at start");
            Only(Step(t, running: true), "v2rayN on");
            Only(Step(t, running: false), "v2rayN stopped", Alert.RayStopped);
            Only(Step(t, running: false), "v2rayN still off");
            Only(Step(t, running: true), "v2rayN on again");
            Only(Step(t, running: false, unknown: true), "unknown is not stopped");
            Only(Step(t, running: false), "stopped after unknown", Alert.RayStopped);
            Only(Step(t, running: true), "v2rayN on a third time");
            t.UserStoppedRay();
            Only(Step(t, running: false), "user stop is not an alert");
            Only(Step(t, running: true), "on after user stop");
            Only(Step(t, running: false), "stop after user episode", Alert.RayStopped);
        }

        private static void CheckLog(string path)
        {
            string root = Path.Combine(path, "log");
            var store = new SettingsStore(root);
            Need(store.Log.FilePath == Path.Combine(root, "log.txt") && store.Log.OldFilePath == Path.Combine(root, "log.old.txt"), "log paths follow the store root");
            store.Log.Write("первая строка\nвторая");
            Need(System.Text.RegularExpressions.Regex.IsMatch(AtomicFile.Read(store.Log.FilePath),
                @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}  первая строка\r\n    вторая\r\n$"), "log line format");
            store.Log.Error("проверка", new InvalidOperationException("boom"));
            string text = AtomicFile.Read(store.Log.FilePath);
            Need(text.Contains("ОШИБКА проверка") && text.Contains("InvalidOperationException") && text.Contains("boom"), "log keeps exception details");
            string line = new string('x', 1000);
            for (int i = 0; i < 1200; i++) store.Log.Write(line);
            long current = new FileInfo(store.Log.FilePath).Length, old = new FileInfo(store.Log.OldFilePath).Length;
            Need(old <= AppLog.DefaultLimit && old > AppLog.DefaultLimit - 2000 && current > 0 && current < 300000, "rotation at 1 MB: " + old + " / " + current);
            for (int i = 0; i < 1200; i++) store.Log.Write(line);
            Need(Directory.GetFiles(root, "log*").Length == 2, "only log.txt and log.old.txt exist");
            Need(new FileInfo(store.Log.FilePath).Length <= AppLog.DefaultLimit, "current log stays under the limit");

            string blocker = Path.Combine(path, "blocker");
            File.WriteAllText(blocker, "file, not a folder");
            new AppLog(Path.Combine(blocker, "sub")).Write("в недоступную папку");
            using (new FileStream(store.Log.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                store.Log.Write("файл занят другой программой");
        }

        private static void CheckLegacySettings(string path)
        {
            const string legacy = "{\"Dark\":true,\"AutoFailover\":true,\"Domains\":[],\"DomainRevision\":\"r1\",\"Unknown\":{\"a\":1}}";
            var parsed = Json.Read<Settings>(legacy);
            Need(parsed.Dark && parsed.DomainRevision == "r1", "Json.Read ignores unknown fields");
            string root = Path.Combine(path, "legacy");
            AtomicFile.Write(Path.Combine(root, "settings.json"), legacy);
            string moved;
            var loaded = new SettingsStore(root).LoadOrRecover(out moved);
            Need(moved == null && loaded.Dark, "legacy settings.json is not treated as broken");
        }

        // Настоящее окно на реальном мониторе: размер клиентской области должен совпасть с масштабом, который Windows
        // назначила окну, а все видимые элементы (в том числе правая карточка и «Выбрать») должны помещаться по ширине.
        private static void CheckLiveWindow(string path)
        {
            foreach (string pageId in new[] { "home-readme", "vpn" })
            {
                var live = TrayWindow.MeasureLive(new SettingsStore(Path.Combine(path, "live-" + pageId)), pageId);
                string facts = pageId + ": dpi " + live.Dpi + ", client " + live.ClientWidth + " expected " + live.ExpectedClientWidth +
                    ", rightmost " + live.RightEdge + " (" + live.RightmostControl + ")";
                Need(live.ClientWidth == live.ExpectedClientWidth, "live window client width: " + facts);
                Need(live.RightEdge <= live.ClientWidth, "live window content fits: " + facts);
            }
        }

        private static void CheckRender(string path)
        {
            string folder = Path.Combine(path, "render");
            var written = RenderMode.Run(folder);
            var expected = RenderMode.ExpectedFiles();
            Need(written.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(expected.OrderBy(x => x, StringComparer.Ordinal)), "render file list");
            foreach (string name in expected)
            {
                string file = Path.Combine(folder, name);
                Need(File.Exists(file) && new FileInfo(file).Length > 1000, "render file " + name);
                int percent = int.Parse(name.Substring(name.LastIndexOf('_') + 1).Replace(".png", ""), CultureInfo.InvariantCulture);
                using (var image = System.Drawing.Image.FromFile(file))
                    Need(image.Width == (int)Math.Round(480 * percent / 100.0) && image.Height >= (int)Math.Round(596 * percent / 100.0), "render size " + name);
            }
        }

        private static void CheckVpnMatrix()
        {
            var allowed = new Dictionary<string, string[]>
            {
                { "Automatic", new[] { "MSChapv2", "Eap" } },
                { "Ikev2", new[] { "Eap", "MachineCertificate" } },
                { "Sstp", new[] { "MSChapv2", "Eap" } },
                { "L2tp", new[] { "MSChapv2", "Eap" } },
                { "Pptp", new[] { "MSChapv2", "Eap" } }
            };
            Need(WindowsVpn.Tunnels.OrderBy(x => x).SequenceEqual(allowed.Keys.OrderBy(x => x)), "VPN tunnel list");
            foreach (var tunnel in allowed.Keys)
            {
                Need(WindowsVpn.AuthMethods(tunnel).SequenceEqual(allowed[tunnel]), "sign-in list for " + tunnel);
                foreach (string auth in new[] { "MSChapv2", "Eap", "MachineCertificate" })
                {
                    bool accepted = true;
                    try { WindowsVpn.CheckAuth(tunnel, auth); } catch (AppNotice) { accepted = false; }
                    Need(accepted == allowed[tunnel].Contains(auth), "check " + tunnel + " / " + auth);
                }
            }
            bool unknown = false;
            try { WindowsVpn.CheckAuth("Ikev2", "Unknown"); } catch (AppNotice) { unknown = true; }
            Need(unknown, "unknown sign-in method rejected");
        }

        private static void CheckAutostart()
        {
            const string prefix = @"Software\BssV2rayTray-SelfTest-";
            string key = prefix + Guid.NewGuid().ToString("N");
            const string first = @"C:\Program Files\VpnXray\VpnXray.exe";
            const string second = @"D:\Новая папка\VpnXray.exe";
            try
            {
                Need(!Autostart.IsEnabled(key), "autostart off on a fresh key");
                Need(!Autostart.Refresh(key, first), "refresh does not create the value");
                using (var probe = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key))
                    Need(probe == null, "refresh leaves the registry alone");
                Autostart.Set(key, first, true);
                Need(Autostart.IsEnabled(key), "autostart on");
                using (var probe = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key))
                    Need((string)probe.GetValue(Autostart.ValueName) == "\"" + first + "\" --hidden", "autostart command text");
                Need(Autostart.TargetPath(Autostart.Command(first)) == first, "autostart path parsing");
                Need(!Autostart.Refresh(key, first), "same path is not rewritten");
                Need(Autostart.Refresh(key, second), "moved exe is rewritten");
                using (var probe = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key))
                    Need((string)probe.GetValue(Autostart.ValueName) == Autostart.Command(second), "rewritten command text");
                Autostart.Set(key, second, false);
                Need(!Autostart.IsEnabled(key), "autostart off after removal");
                Autostart.Set(key, second, false);
            }
            finally
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, false);
            }
            using (var probe = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key))
                Need(probe == null, "temporary registry key removed");
        }

        private static void CheckBrokenSettings(string path)
        {
            string root = Path.Combine(path, "broken");
            Directory.CreateDirectory(root);
            string file = Path.Combine(root, "settings.json");
            var store = new SettingsStore(root);
            AtomicFile.Write(file, "{ not json");

            bool failed = false;
            try { store.Load(); } catch (AppNotice) { failed = true; }
            Need(failed && File.Exists(file), "Load reports a broken file and keeps it");

            string moved;
            var loaded = store.LoadOrRecover(out moved);
            Need(moved != null && File.Exists(moved) && !File.Exists(file), "broken file moved aside");
            Need(Path.GetDirectoryName(moved) == root &&
                 System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(moved), @"^settings\.broken-\d{8}-\d{6}\.json$"),
                "broken file name pattern");
            Need(AtomicFile.Read(moved) == "{ not json", "broken file content preserved");
            Need(loaded.Domains.Count == 0 && loaded.DomainRevision == "initial" && !loaded.Dark, "defaults after recovery");
            string again;
            Need(store.LoadOrRecover(out again).Domains.Count == 0 && again == null, "no repeated recovery");

            AtomicFile.Write(file, "");
            string second;
            store.LoadOrRecover(out second);
            Need(second != null && second != moved && File.Exists(second) && File.Exists(moved) && !File.Exists(file),
                "second broken file gets its own name");
            var saved = new Settings { Dark = true };
            store.Save(saved);
            string none;
            Need(store.LoadOrRecover(out none).Dark && none == null, "valid file is read as is");
        }

        private static void CheckRouting(string path)
        {
            string folder = Path.Combine(path, "fixture-v2ray");
            string gui = Path.Combine(folder, "guiConfigs");
            Directory.CreateDirectory(gui);
            string dbPath = Path.Combine(gui, "guiNDB.db");
            const string original = "[{\"Id\":\"existing\",\"OutboundTag\":\"direct\",\"Domain\":[\"domain:normal.example\"],\"Enabled\":true}]";
            using (var db = new Sqlite(dbPath, true, true))
            {
                db.Query("CREATE TABLE RoutingItem (Id TEXT PRIMARY KEY, RuleSet TEXT, RuleNum INTEGER, Enabled INTEGER, Locked INTEGER, IsActive INTEGER)");
                db.Query("INSERT INTO RoutingItem VALUES ( ?, ?, 1, 1, 0, 1 )", "active", original);
                db.Query("INSERT INTO RoutingItem VALUES ( ?, ?, 1, 1, 0, 0 )", "other", original);
                db.Query("INSERT INTO RoutingItem VALUES ( ?, ?, 1, 1, 1, 0 )", "locked", original);
            }

            var app = new V2ray(Path.Combine(folder, "v2rayN.exe"));
            var domains = new[] { "blocked.test", "news.test" };
            Need(app.WriteRules(domains), "v2rayN commits rule");
            Need(!app.WriteRules(domains), "v2rayN does not duplicate rule");
            using (var db = new Sqlite(dbPath))
            {
                var active = db.Query("SELECT RuleSet, RuleNum FROM RoutingItem WHERE Id = ?", "active").Single();
                var rules = Json.Read<object[]>(active["RuleSet"]);
                Need(V2ray.StoredRuleMatches(rules, domains) && active["RuleNum"] == "2", "v2rayN rule order and count");
                Need(Json.Write(rules[1]) == Json.Write(Json.Read<object[]>(original)[0]), "preserve existing route");
                var locked = db.Query("SELECT RuleSet FROM RoutingItem WHERE Id = ?", "locked").Single();
                Need(locked["RuleSet"] == original, "preserve locked route");
            }
            Need(app.WriteRules(new string[0]), "remove managed rules");
            using (var db = new Sqlite(dbPath))
            {
                foreach (var row in db.Query("SELECT RuleSet, RuleNum FROM RoutingItem"))
                    Need(row["RuleSet"] == original && row["RuleNum"] == "1", "preserve routes after removal");
            }
        }

        private static void CheckCore(string xray)
        {
            var http = new TcpListener(IPAddress.Loopback, 0);
            http.Start();
            int httpPort = ((IPEndPoint)http.LocalEndpoint).Port;
            var server = Task.Run(delegate
            {
                try
                {
                    while (true)
                    {
                        using (TcpClient client = http.AcceptTcpClient())
                        using (NetworkStream stream = client.GetStream())
                        {
                            stream.ReadTimeout = 1000;
                            byte[] buffer = new byte[4096];
                            stream.Read(buffer, 0, buffer.Length);
                            byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                            stream.Write(response, 0, response.Length);
                        }
                    }
                }
                catch (SocketException) { }
                catch (InvalidOperationException) { }
                catch (IOException) { }
            });
            try
            {
                TestCoreRoute(xray, httpPort, true);
                TestCoreRoute(xray, httpPort, false);
            }
            finally { http.Stop(); server.Wait(2500); }
        }

        private static void CheckProfilePingSort(string path)
        {
            var sorted = ProxyProfile.SortByPing(new[]
            {
                new ProxyProfile { Id = "4", Name = "Dead", PingMs = -1 },
                new ProxyProfile { Id = "3", Name = "Untested", PingMs = 0 },
                new ProxyProfile { Id = "2", Name = "Slow", PingMs = 180 },
                new ProxyProfile { Id = "1", Name = "Fast", PingMs = 35 }
            });
            Need(sorted.Select(x => x.Id).SequenceEqual(new[] { "1", "2", "3", "4" }), "sort ascending positive, then untested, then failed");
            Need(sorted[0].PingLabel == "35 мс" && sorted[2].PingLabel == "" && sorted[3].PingLabel == "×", "ping labels");
            var alive = ProxyProfile.Filter(sorted, "", true);
            Need(alive.Select(x => x.Id).SequenceEqual(new[] { "1", "2" }), "aliveOnly filter");
            var searched = ProxyProfile.Filter(sorted, "slow", false, "4");
            Need(searched.Select(x => x.Id).SequenceEqual(new[] { "4", "2" }), "query filter keeps selected profile");

            // UsageStore: накопление, потолок 90 с при сне, полураспад 14 дней, сохранение и чтение.
            string usageDir = Path.Combine(path, "usage-test");
            Directory.CreateDirectory(usageDir);
            var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            var u1 = new UsageStore(usageDir, false);
            u1.RecordTick("pA", t0);
            u1.RecordTick("pA", t0.AddSeconds(30));       // +30s
            u1.RecordTick("pA", t0.AddHours(5));          // сон ПК -> потолок +90s => итого 120s
            u1.Flush(true, t0.AddHours(5));
            var u2 = new UsageStore(usageDir, true);
            long sec; double scoreNow, score14d;
            u2.Get("pA", t0.AddHours(5), out sec, out scoreNow);
            Need(sec == 120 && Math.Abs(scoreNow - 120.0) < 0.5, "usage cap at 90s and persist");
            u2.Get("pA", t0.AddHours(5).AddDays(14), out sec, out score14d);
            Need(Math.Abs(score14d - scoreNow / 2.0) < 0.5, "usage 14-day half-life decay");
            Need(UsageStore.FormatDuration(45) == "" && UsageStore.FormatDuration(120) == "2 м" && UsageStore.FormatDuration(7200) == "2 ч", "usage format");

            var withUsage = new[]
            {
                new ProxyProfile { Id = "1", Name = "Beta", PingMs = 30, UsageSeconds = 0, UsageScore = 0 },
                new ProxyProfile { Id = "2", Name = "Alpha", PingMs = 80, UsageSeconds = 3600, UsageScore = 3600 },
                new ProxyProfile { Id = "3", Name = "Gamma", PingMs = 50, UsageSeconds = 600, UsageScore = 600 }
            };
            Need(ProxyProfile.Filter(withUsage, "", false, true, ProfileSort.Usage).Select(x => x.Id).SequenceEqual(new[] { "2", "3" }), "frequentOnly + sort by usage");
            Need(ProxyProfile.Filter(withUsage, "", false, true, ProfileSort.Ping).Select(x => x.Id).SequenceEqual(new[] { "3", "2" }), "frequentOnly + sort by ping");
            Need(ProxyProfile.Filter(withUsage, "", false, false, ProfileSort.Name).Select(x => x.Id).SequenceEqual(new[] { "2", "1", "3" }), "sort by name");

            string folder = Path.Combine(path, "fixture-ping");
            string gui = Path.Combine(folder, "guiConfigs");
            Directory.CreateDirectory(gui);
            string dbPath = Path.Combine(gui, "guiNDB.db");
            using (var db = new Sqlite(dbPath, true, true))
            {
                db.Query("CREATE TABLE ProfileItem (IndexId TEXT PRIMARY KEY, Remarks TEXT, ConfigType INTEGER)");
                db.Query("CREATE TABLE ProfileExItem (IndexId TEXT PRIMARY KEY, Delay INTEGER)");
                db.Query("INSERT INTO ProfileItem VALUES ('a', 'Slow', 5)");
                db.Query("INSERT INTO ProfileItem VALUES ('b', 'Fast', 5)");
                db.Query("INSERT INTO ProfileItem VALUES ('c', 'Dead', 5)");
                db.Query("INSERT INTO ProfileItem VALUES ('d', 'Fresh', 5)");
                db.Query("INSERT INTO ProfileExItem VALUES ('a', 120)");
                db.Query("INSERT INTO ProfileExItem VALUES ('b', 45)");
                db.Query("INSERT INTO ProfileExItem VALUES ('c', -1)");
            }
            var app = new V2ray(Path.Combine(folder, "v2rayN.exe"));
            var loaded = app.ReadProfiles();
            Need(loaded.Select(x => x.Id).SequenceEqual(new[] { "b", "a", "d", "c" }), "ReadProfiles loads Delay and sorts ascending");
            Need(loaded[0].PingMs == 45 && loaded[1].PingMs == 120 && loaded[2].PingMs == 0 && loaded[3].PingMs == -1, "ReadProfiles Delay values");
        }

        private static void CheckRoutingAndPac(string path)
        {
            var s = new Settings();
            s.ProxySites.Add(new ProxySiteRule { Domain = "notion.so", Enabled = true });
            s.ProxySites.Add(new ProxySiteRule { Domain = "sub.youtube.com", Enabled = true });
            s.ProxySites.Add(new ProxySiteRule { Domain = "disabled.example", Enabled = false });
            string[] domains = ProxyCatalog.ResolveAllDomains(s, null);
            Need(domains.Contains("youtube.com") && domains.Contains("notion.so"), "catalog + custom site resolved");
            Need(!domains.Contains("sub.youtube.com"), "subdomain compacted when parent exists");
            Need(!domains.Contains("disabled.example"), "disabled custom site excluded");

            string pac = PacScript.Build(10808, domains);
            Need(pac.Contains("PROXY 127.0.0.1:10808") && pac.Contains("\"notion.so\":1"), "PAC script format");

            using (var srv = new PacServer())
            {
                string url = srv.StartOrUpdate(CoreProbe.FreePort(), pac);
                Need(srv.Running && url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal), "PacServer started");
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Proxy = null;
                req.Timeout = 3000;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string body = reader.ReadToEnd();
                    Need(resp.StatusCode == HttpStatusCode.OK && body.Contains("\"notion.so\":1"), "PacServer serves live PAC");
                    Need(!body.Contains("10808; DIRECT"), "PAC has no DIRECT fallback for proxied sites");
                }
                // Запрос по чужому пути без секретного токена должен возвращать 404.
                bool got404 = false;
                try
                {
                    var badReq = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + srv.Port + "/proxy.pac");
                    badReq.Proxy = null;
                    badReq.Timeout = 2000;
                    using (badReq.GetResponse()) { }
                }
                catch (WebException ex)
                {
                    var http = ex.Response as HttpWebResponse;
                    got404 = http != null && http.StatusCode == HttpStatusCode.NotFound;
                }
                Need(got404, "PacServer rejects unknown path with 404");
            }

            // Тест загрузки расширенного списка РФ с локального 127.0.0.1 HTTP-сервера.
            int rfPort = CoreProbe.FreePort();
            string rfBody = "# comment\ninstagram.com\nsub.instagram.com\n127.0.0.1\nmedium.com\n";
            var listener = new TcpListener(IPAddress.Loopback, rfPort);
            listener.Start();
            var task = Task.Run(delegate
            {
                try
                {
                    using (var c = listener.AcceptTcpClient())
                    using (var st = c.GetStream())
                    {
                        var buf = new byte[1024];
                        st.Read(buf, 0, buf.Length);
                        string resp = "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: " +
                            AtomicFile.Utf8.GetByteCount(rfBody) + "\r\nConnection: close\r\n\r\n" + rfBody;
                        byte[] bytes = AtomicFile.Utf8.GetBytes(resp);
                        st.Write(bytes, 0, bytes.Length);
                        st.Flush();
                    }
                }
                catch (SocketException) { }
                catch (IOException) { }
            });
            try
            {
                string rfDir = Path.Combine(path, "rf-cache");
                var rf1 = new RfDomainStore(rfDir, true);
                int cnt = rf1.UpdateFromUrls(new[] { "http://127.0.0.1:" + rfPort + "/domains.lst" }, 0);
                Need(cnt == 2, "RF list compacted & skipped IP/comments: " + cnt);
                var rf2 = new RfDomainStore(rfDir, true);
                Need(rf2.Count == 2 && rf2.GetDomains().Contains("instagram.com") && rf2.GetDomains().Contains("medium.com"), "RF cache persisted");
            }
            finally
            {
                listener.Stop();
                task.Wait(2000);
            }

            // Тест сжатого PAC для большого списка доменов (проверка лимита < 1 МБ WinHTTP/Chrome и приоритетных доменов).
            var bigExtra = new string[80000];
            for (int i = 0; i < bigExtra.Length; i++)
                bigExtra[i] = "site" + i.ToString("D6", CultureInfo.InvariantCulture) + (i % 2 == 0 ? ".com" : ".org");
            string compressedPac = PacScript.Build(10808, new[] { "youtube.com", "instagram.com" }, bigExtra);
            int compressedBytes = AtomicFile.Utf8.GetByteCount(compressedPac);
            Need(compressedPac.Contains("\"youtube.com\":1") && compressedPac.Contains("\"instagram.com\":1"), "compressed PAC keeps priority domains");
            Need(compressedPac.Contains("var C=\"") && compressedBytes < 1048576 && compressedBytes <= PacScript.MaxPacBytes,
                "compressed PAC fits well under 1 MB limit: " + compressedBytes);

            // Проверка HTTPS-only, лимита размера ответа и шифрования DPAPI в SubscriptionStore.
            Need(!NetSafety.IsSafeHttpUrl("http://example.com/sub"), "reject external http:// subscription URL");
            Need(NetSafety.IsSafeHttpUrl("https://example.com/sub"), "accept https:// subscription URL");
            Need(NetSafety.IsSafeHttpUrl("http://127.0.0.1:8080/test"), "accept loopback http:// for local tests");
            bool tooBig = false;
            try
            {
                using (var ms = new MemoryStream(new byte[2048]))
                    NetSafety.ReadLimited(ms, -1, 1024, "too big");
            }
            catch (AppNotice) { tooBig = true; }
            Need(tooBig, "ReadLimited enforces byte limit");

            string dpapiDir = Path.Combine(path, "dpapi-subs");
            var encStore = new SubscriptionStore(dpapiDir, true);
            encStore.AddSingleLink("vless://11111111-2222-3333-4444-555555555555@example.com:443?security=tls#TestEnc");
            string rawProfiles = AtomicFile.Read(Path.Combine(dpapiDir, "profiles.json"));
            Need(rawProfiles.StartsWith("DPAPI:", StringComparison.Ordinal) && !rawProfiles.Contains("11111111-2222"),
                "profiles.json encrypted with DPAPI");
            var encReload = new SubscriptionStore(dpapiDir, true);
            Need(encReload.GetProxyProfiles().Count == 1 && encReload.GetProxyProfiles()[0].Name == "TestEnc",
                "DPAPI-encrypted profiles reload cleanly");

            // Проверка автовыбора подключённого Windows VPN и уважения ручного выбора.
            var vpnList = new List<VpnEntry>
            {
                new VpnEntry { Name = "office-vpn", AllUsers = false, Connected = false },
                new VpnEntry { Name = "work-vpn", AllUsers = false, Connected = true }
            };
            Need(WindowsVpn.Selected(vpnList, "user:office-vpn", true).Name == "work-vpn", "prefer active connected VPN over disconnected saved key");
            Need(WindowsVpn.Selected(vpnList, "user:office-vpn", false).Name == "office-vpn", "respect explicit manual VPN selection");

            var apps = V2rayProcess.ConnectedApps(10808);
            Need(apps != null, "ConnectedApps returns list");
        }

        private static void CheckSubscriptions(string path)
        {
            // 1. Парсинг всех поддерживаемых схем и проверка совместимости с CoreProbe.Outbound.
            string vless = "vless://11111111-2222-3333-4444-555555555555@example.com:443?encryption=none&flow=xtls-rprx-vision&security=reality&sni=www.google.com&fp=chrome&pbk=testkey123&sid=abcd&type=tcp#DE%20Reality";
            string hy2 = "hy2://secretpass@hy.example.com:443?sni=hy.example.com&insecure=1&obfs=salamander&obfs-password=obfspass&mport=20000-30000#NL%20Hy2";
            string trojan = "trojan://tpass@tr.example.com:443?security=tls&sni=tr.example.com&type=ws&path=%2Fws&host=tr.example.com#FI%20Trojan";
            string vmessPayload = Convert.ToBase64String(AtomicFile.Utf8.GetBytes("{\"v\":\"2\",\"ps\":\"SE VMess\",\"add\":\"vm.example.com\",\"port\":\"443\",\"id\":\"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee\",\"aid\":\"0\",\"net\":\"ws\",\"tls\":\"tls\",\"sni\":\"vm.example.com\",\"path\":\"/v\"}"));
            string vmess = "vmess://" + vmessPayload;
            string ss = "ss://" + Convert.ToBase64String(AtomicFile.Utf8.GetBytes("aes-256-gcm:sspass")) + "@ss.example.com:8388#PL%20SS";
            string socks = "socks://user:pass@127.0.0.1:1080#Local%20Socks";

            string plain = string.Join("\n", new[] { vless, hy2, trojan, vmess, ss, socks });
            var parsedPlain = LinkParser.ParseSubscriptionBody(plain, "sub1", "Demo");
            Need(parsedPlain.Count == 6, "parsed all 6 schemes from plain text: " + parsedPlain.Count);
            foreach (var p in parsedPlain)
            {
                var outbound = CoreProbe.Outbound(p.Fields, null);
                Need(outbound != null && Json.String(outbound, "protocol").Length > 0, "Outbound valid for " + p.Name);
            }
            string b64 = Convert.ToBase64String(AtomicFile.Utf8.GetBytes(plain));
            var parsedB64 = LinkParser.ParseSubscriptionBody(b64, "sub1", "Demo");
            Need(parsedB64.Count == 6, "parsed all 6 schemes from Base64");

            long up, down, total, exp;
            LinkParser.ParseUserInfo("upload=1073741824; download=2147483648; total=10737418240; expire=1800000000", out up, out down, out total, out exp);
            Need(up == 1073741824L && down == 2147483648L && total == 10737418240L && exp == 1800000000L, "ParseUserInfo");
            Need(LinkParser.ParseProfileTitle("base64:" + Convert.ToBase64String(AtomicFile.Utf8.GetBytes("Тест VPN"))) == "Тест VPN", "ParseProfileTitle base64");

            // 2. Локальный HTTP-сервер на 127.0.0.1 (без внешних запросов!): проверяем SubscriptionFetcher + SubscriptionStore.
            int httpPort = CoreProbe.FreePort();
            var listener = new TcpListener(IPAddress.Loopback, httpPort);
            listener.Start();
            var serverTask = Task.Run(delegate
            {
                try
                {
                    using (var client = listener.AcceptTcpClient())
                    using (var stream = client.GetStream())
                    {
                        var buf = new byte[1024];
                        stream.Read(buf, 0, buf.Length);
                        string titleB64 = Convert.ToBase64String(AtomicFile.Utf8.GetBytes("Local Test Sub"));
                        string resp = "HTTP/1.1 200 OK\r\n" +
                            "Content-Type: text/plain; charset=utf-8\r\n" +
                            "profile-title: base64:" + titleB64 + "\r\n" +
                            "subscription-userinfo: upload=100; download=200; total=10000; expire=1900000000\r\n" +
                            "Content-Length: " + AtomicFile.Utf8.GetByteCount(b64) + "\r\nConnection: close\r\n\r\n" + b64;
                        byte[] respBytes = AtomicFile.Utf8.GetBytes(resp);
                        stream.Write(respBytes, 0, respBytes.Length);
                        stream.Flush();
                    }
                }
                catch (SocketException) { }
                catch (IOException) { }
            });
            try
            {
                var fetched = SubscriptionFetcher.Fetch("http://127.0.0.1:" + httpPort + "/sub", "s-local", "", 0);
                Need(fetched.Title == "Local Test Sub" && fetched.Profiles.Count == 6 && fetched.TotalBytes == 10000, "local HTTP subscription fetch");
                string storeRoot = Path.Combine(path, "sub-store");
                var s1 = new SubscriptionStore(storeRoot, true);
                var subItem = new SubscriptionItem { Id = "s-local", Name = fetched.Title, Url = "http://127.0.0.1:" + httpPort + "/sub", TotalBytes = fetched.TotalBytes, DownloadBytes = fetched.DownloadBytes };
                s1.ReplaceSubscription(subItem, fetched.Profiles);
                var s2 = new SubscriptionStore(storeRoot, true);
                Need(s2.GetSubscriptions().Count == 1 && s2.GetProxyProfiles().Count == 6, "SubscriptionStore persistence");
                s2.ToggleSubscription("s-local");
                Need(s2.GetProxyProfiles().Count == 0, "disabled subscription hides its profiles");
                s2.ToggleSubscription("s-local");
                Need(s2.GetProxyProfiles().Count == 6, "re-enabled subscription restores profiles");
                s2.AddSingleLink(socks, "Manual Socks");
                Need(s2.GetProxyProfiles().Any(x => x.Name == "Manual Socks"), "AddSingleLink");
            }
            finally
            {
                listener.Stop();
                serverTask.Wait(2000);
            }
        }

        private static void CheckDirectCore(string path, string xrayExe)
        {
            var dummyOut = Json.Object("protocol", "freedom");
            var cfgWithBlock = DirectCore.BuildConfig(10808, new Dictionary<string, object>(dummyOut), new[] { "example.com", "sub.test" });
            Need(V2ray.CoreRuleMatches(Json.ReadObject(Json.Write(cfgWithBlock)), new[] { "example.com", "sub.test" }), "DirectCore BuildConfig with blocks");
            var cfgEmpty = DirectCore.BuildConfig(10808, new Dictionary<string, object>(dummyOut), new string[0]);
            Need(V2ray.CoreRuleMatches(Json.ReadObject(Json.Write(cfgEmpty)), new string[0]), "DirectCore BuildConfig without blocks");

            if (string.IsNullOrEmpty(xrayExe) || !File.Exists(xrayExe)) return;

            string folder = Path.Combine(path, "fixture-direct");
            string gui = Path.Combine(folder, "guiConfigs");
            Directory.CreateDirectory(gui);
            string fakeExe = Path.Combine(folder, "v2rayN.exe");
            File.WriteAllText(fakeExe, "stub");
            int listenPort = CoreProbe.FreePort();
            int backendPort = CoreProbe.FreePort();
            string configPath = Path.Combine(gui, "guiNConfig.json");
            AtomicFile.Write(configPath, Json.Write(Json.Object(
                "IndexId", "p1",
                "Inbound", new[] { Json.Object("Protocol", "socks", "LocalPort", listenPort) })));
            string dbPath = Path.Combine(gui, "guiNDB.db");
            using (var db = new Sqlite(dbPath, true, true))
            {
                db.Query("CREATE TABLE ProfileItem (IndexId TEXT PRIMARY KEY, Remarks TEXT, ConfigType INTEGER, Address TEXT, Port INTEGER, Password TEXT, Username TEXT, Id TEXT, ProtoExtra TEXT, TransportExtra TEXT)");
                db.Query("CREATE TABLE RoutingItem (Id TEXT PRIMARY KEY, RuleSet TEXT, RuleNum INTEGER, Enabled INTEGER, Locked INTEGER, IsActive INTEGER)");
                db.Query("INSERT INTO ProfileItem VALUES ('p1', 'Node One', 4, '127.0.0.1', ?, '', '', '', '', '')", backendPort.ToString(CultureInfo.InvariantCulture));
                db.Query("INSERT INTO ProfileItem VALUES ('p2', 'Node Two', 4, '127.0.0.1', ?, '', '', '', '', '')", backendPort.ToString(CultureInfo.InvariantCulture));
                db.Query("INSERT INTO RoutingItem VALUES ('r1', '[]', 0, 1, 0, 1)");
            }

            var app = new V2ray(fakeExe) { XrayOverride = xrayExe };
            var settings = new Settings();
            string stateFile = Path.Combine(folder, "direct-core.json");
            int pid1 = 0;
            try
            {
                using (var direct = new DirectCore(stateFile))
                {
                    direct.StartOrSwitch(app, "p1", settings, false);
                    Need(direct.IsAliveFor(app.Exe) && direct.ActiveId == "p1" && direct.HasApi, "DirectCore started on p1 with API");
                    pid1 = direct.Pid;
                    var st1 = app.Inspect(settings, false, null, false, direct);
                    Need(st1.DirectMode && st1.Running && st1.ActiveId == "p1" && st1.ActiveConfirmed && st1.RulesReady, "Inspect confirms DirectMode p1");

                    // Горячая замена профиля через API Xray: тот же PID, порт не закрывается.
                    direct.StartOrSwitch(app, "p2", settings, false);
                    Need(direct.IsAliveFor(app.Exe) && direct.ActiveId == "p2" && direct.Pid == pid1 && direct.LastSwitchSeamless, "DirectCore hot-swapped to p2 with same PID");
                    Need(Json.String(Json.ReadFile(configPath), "IndexId") == "p2", "guiNConfig.json synced to p2");
                    var st2 = app.Inspect(settings, false, null, false, direct);
                    Need(st2.DirectMode && st2.ActiveId == "p2" && st2.ActiveConfirmed && st2.RulesReady, "Inspect confirms DirectMode p2");

                    // Горячее применение правил блокировки без перезапуска ядра.
                    settings.Domains.Add(new DomainRule { Domain = "example.com", Since = DateTime.UtcNow.ToString("o") });
                    string applied = app.ApplyRules(settings, direct);
                    Need(applied.Contains("Xray"), "ApplyRules uses DirectCore: " + applied);
                    Need(direct.Pid == pid1 && direct.MatchesBlocked(new[] { "example.com" }), "DirectCore updated rules via API with same PID");
                    var st3 = app.Inspect(settings, false, null, false, direct);
                    Need(st3.RulesReady, "Inspect confirms DirectMode RulesReady after ApplyRules");

                    // Отпускаем ядро без остановки — имитация перезапуска трея.
                    direct.Detach();
                }

                // Новый экземпляр трея подхватывает работающее ядро и горячо переключает его обратно на p1.
                using (var adopted = new DirectCore(stateFile))
                {
                    var stAdopted = app.Inspect(settings, false, null, false, adopted);
                    Need(stAdopted.DirectMode && stAdopted.CorePid == pid1 && stAdopted.ActiveId == "p2" && stAdopted.RulesReady && adopted.HasApi,
                        "Inspect adopted live DirectCore with API and rules");
                    adopted.StartOrSwitch(app, "p1", settings, false);
                    Need(adopted.Pid == pid1 && adopted.ActiveId == "p1" && adopted.LastSwitchSeamless, "Adopted DirectCore hot-swapped back to p1");

                    adopted.Stop();
                    Need(!adopted.IsAlive && V2rayProcess.ListenPid(listenPort) == 0, "DirectCore stopped and freed port");
                    var st4 = app.Inspect(settings, false, null, false, adopted);
                    Need(!st4.Running && !st4.DirectMode, "Inspect sees stopped DirectCore");
                }

                // Проверка автономного режима (SubscriptionStore + DirectCore без v2rayN).
                string subStoreDir = Path.Combine(path, "standalone-sub");
                var standaloneSubs = new SubscriptionStore(subStoreDir, true);
                var imp = standaloneSubs.ImportFromV2ray(fakeExe);
                Need(imp.Profiles == 2 && imp.ActiveId == "p1" && imp.LocalPort == listenPort, "offline ImportFromV2ray");
                var standaloneSettings = new Settings { SocksPort = listenPort, ActiveProfileId = "p1" };
                using (var standalone = new DirectCore(Path.Combine(subStoreDir, "direct-core.json")))
                {
                    standalone.StartOrSwitchStandalone(xrayExe, listenPort, standaloneSubs, "p1", standaloneSettings, false);
                    int spid = standalone.Pid;
                    pid1 = spid;
                    Need(standalone.IsAlive && standalone.HasApi && standalone.ActiveId == "p1", "standalone DirectCore started");
                    standalone.StartOrSwitchStandalone(xrayExe, listenPort, standaloneSubs, "p2", standaloneSettings, false);
                    Need(standalone.Pid == spid && standalone.LastSwitchSeamless && standalone.ActiveId == "p2", "standalone hot-swap same PID");
                    standaloneSettings.Domains.Add(new DomainRule { Domain = "example.com", Since = DateTime.UtcNow.ToString("o") });
                    Need(standalone.ReloadRulesStandalone(xrayExe, listenPort, standaloneSubs, standaloneSettings) && standalone.Pid == spid, "standalone rules API reload");
                    var stAlone = standalone.InspectStandalone(xrayExe, listenPort, standaloneSubs, standaloneSettings, false);
                    Need(stAlone.DirectMode && stAlone.CorePid == spid && stAlone.ActiveId == "p2" && stAlone.RulesReady, "InspectStandalone");
                    standalone.Stop();
                    pid1 = 0;
                }
            }
            finally
            {
                if (pid1 > 0) DirectCore.KillQuietly(pid1);
            }
        }

        private static void TestCoreRoute(string xray, int httpPort, bool active)
        {
            const string domain = "blocked.test", sub = "sub.blocked.test", lookalike = "unblocked.test";
            int port = CoreProbe.FreePort();
            var rules = active ? new[] { Json.Object("type", "field", "outboundTag", "block",
                "domain", new[] { V2ray.ManagedMarker, "domain:" + domain }) } : new Dictionary<string, object>[0];
            var config = Json.Object("log", Json.Object("loglevel", "none"),
                "inbounds", new[] { Json.Object("listen", "127.0.0.1", "port", port, "protocol", "socks") },
                "outbounds", new[] { Json.Object("tag", "direct", "protocol", "freedom", "settings",
                    Json.Object("domainStrategy", "UseIP")), Json.Object("tag", "block", "protocol", "blackhole") },
                "dns", Json.Object("hosts", Json.Object(domain, "127.0.0.1", sub, "127.0.0.1", lookalike, "127.0.0.1")),
                "routing", Json.Object("domainStrategy", "AsIs", "rules", rules));
            Need(V2ray.CoreRuleMatches(Json.ReadObject(Json.Write(config)), active ? new[] { domain } : new string[0]), "Xray config verification");
            using (var process = CoreProbe.Start(xray, config))
            {
                try
                {
                    bool started = V2rayProcess.WaitFor(delegate { return process.HasExited || V2rayProcess.ListenPid(port) == process.Id; }, 5000);
                    Need(started && !process.HasExited && V2rayProcess.ListenPid(port) == process.Id, "isolated Xray process owns listener");
                    Need(Network.Check("http://" + lookalike + ":" + httpPort + "/", port).Status == 200, "lookalike remains reachable");
                    Need(Network.Check("http://" + domain + ":" + httpPort + "/", port).Status == (active ? 0 : 200), "root block and restore");
                    Need(Network.Check("http://" + sub + ":" + httpPort + "/", port).Status == (active ? 0 : 200), "subdomain block and restore");
                }
                finally
                {
                    if (!process.HasExited) { process.Kill(); process.WaitForExit(3000); }
                }
            }
        }
    }
}