using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace BssTray
{
    // Процесс v2rayN: поиск по полному пути, остановка вместе с ядром из его папки, запуск.
    internal sealed class ConnectedApp
    {
        internal string Name;
        internal int Connections;
    }

    internal static class V2rayProcess
    {
        // Процесс, за которым следим: PID сам по себе недостаточен, номера переиспользуются.
        internal sealed class Tracked
        {
            internal int Pid;
            internal DateTime Started;
            internal string Path;
        }

#pragma warning disable 0649
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            internal uint Size;
            internal uint Usage;
            internal uint ProcessId;
            internal IntPtr DefaultHeap;
            internal uint ModuleId;
            internal uint Threads;
            internal uint ParentProcessId;
            internal int PriorityBase;
            internal uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            internal string ExeFile;
        }
#pragma warning restore 0649

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int id);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern bool GetExitCodeProcess(IntPtr process, out int code);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint process);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW", SetLastError = true)]
        private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW", SetLastError = true)]
        private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returned);

        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref uint size, bool order, uint family, int tableClass, uint reserved);

        // Куда писать шаги остановки и запуска. Окно подставляет свой журнал, тесты — свой.
        internal static Action<string> Log;

        // Тесты: фильтр образов, которые разрешено завершать. Вернул false — процесс не трогаем.
        internal static Func<string, bool> KillFilter;

        internal static void Note(string text)
        {
            var log = Log;
            if (log != null) log(text);
        }

        internal static string ImagePath(int pid)
        {
            IntPtr handle = OpenProcess(0x1000, false, pid);
            if (handle == IntPtr.Zero)
                return "";
            try
            {
                var buffer = new StringBuilder(32768);
                int size = buffer.Capacity;
                return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString() : "";
            }
            finally { CloseHandle(handle); }
        }

        internal static bool TrayElevated
        {
            get
            {
                using (var self = Process.GetCurrentProcess())
                    return IsElevated(self.Id);
            }
        }

        // Завершить процесс с более высокими правами из обычного приложения Windows не даёт.
        internal static bool IsElevated(int pid)
        {
            const uint queryLimited = 0x1000;
            const uint tokenQuery = 0x8;
            const int tokenElevation = 20;
            const int accessDenied = 5;
            const int stillActive = 259;
            IntPtr process = OpenProcess(queryLimited, false, pid);
            if (process == IntPtr.Zero)
                return false;
            try
            {
                IntPtr token;
                if (!OpenProcessToken(process, tokenQuery, out token))
                {
                    int error = Marshal.GetLastWin32Error();
                    int code;
                    return error == accessDenied && GetExitCodeProcess(process, out code) && code == stillActive;
                }
                try
                {
                    int elevated, returned;
                    return GetTokenInformation(token, tokenElevation, out elevated, 4, out returned) && elevated != 0;
                }
                finally { CloseHandle(token); }
            }
            finally { CloseHandle(process); }
        }

        private static string Normalize(string path)
        {
            try { return Path.GetFullPath(path); }
            catch (ArgumentException) { return path; }
            catch (NotSupportedException) { return path; }
            catch (PathTooLongException) { return path; }
        }

        // v2rayN ищется только по полному пути образа (без учёта регистра): процесс с таким же именем из другой папки не подходит.
        internal static int FindPid(string executable, out bool accessUnknown)
        {
            accessUnknown = false;
            if (string.IsNullOrEmpty(executable)) return 0;
            string wanted = Normalize(executable);
            int session;
            using (var self = Process.GetCurrentProcess()) session = self.SessionId;
            foreach (var process in Process.GetProcessesByName("v2rayN"))
            {
                using (process)
                {
                    if (process.SessionId != session) continue;
                    string path = ImagePath(process.Id);
                    if (path.Length == 0) accessUnknown = true;
                    if (string.Equals(Normalize(path), wanted, StringComparison.OrdinalIgnoreCase))
                        return process.Id;
                }
            }
            return 0;
        }

        internal static bool IsRunning(string executable)
        {
            bool unknown;
            return FindPid(executable, out unknown) > 0;
        }

        internal static int ListenPid(int port)
        {
            if (port <= 0) return 0;
            uint size = 0;
            const uint afInet = 2;
            const int tcpTableOwnerPidListener = 3;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, afInet, tcpTableOwnerPidListener, 0);
            for (int attempt = 0; size > 0 && attempt < 3; attempt++)
            {
                IntPtr buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    uint code = GetExtendedTcpTable(buffer, ref size, false, afInet, tcpTableOwnerPidListener, 0);
                    if (code == 122) continue;
                    if (code != 0) return 0;
                    int count = Marshal.ReadInt32(buffer), wildcard = 0;
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr row = IntPtr.Add(buffer, 4 + 24 * i);
                        int address = Marshal.ReadInt32(row, 4);
                        int localPort = Marshal.ReadByte(row, 8) * 256 + Marshal.ReadByte(row, 9);
                        if (localPort != port) continue;
                        if (address == 0x0100007f) return Marshal.ReadInt32(row, 20);
                        if (address == 0) wildcard = Marshal.ReadInt32(row, 20);
                    }
                    return wildcard;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            return 0;
        }

        // Живой список приложений Windows, подключённых к локальному порту прокси (127.0.0.1:<proxyPort>).
        internal static List<ConnectedApp> ConnectedApps(int proxyPort)
        {
            var counts = new Dictionary<int, int>();
            if (proxyPort <= 0) return new List<ConnectedApp>();
            uint size = 0;
            const uint afInet = 2;
            const int tcpTableOwnerPidConnections = 4;
            int ownPid = Process.GetCurrentProcess().Id;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, afInet, tcpTableOwnerPidConnections, 0);
            for (int attempt = 0; size > 0 && attempt < 3; attempt++)
            {
                IntPtr buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    uint code = GetExtendedTcpTable(buffer, ref size, false, afInet, tcpTableOwnerPidConnections, 0);
                    if (code == 122) continue;
                    if (code != 0) break;
                    int count = Marshal.ReadInt32(buffer);
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr row = IntPtr.Add(buffer, 4 + 24 * i);
                        int state = Marshal.ReadInt32(row, 0);
                        // 3 = SYN_SENT, 5 = ESTABLISHED, 8 = CLOSE_WAIT
                        if (state != 5 && state != 3 && state != 8) continue;
                        int remoteAddr = Marshal.ReadInt32(row, 12);
                        int remotePort = Marshal.ReadByte(row, 16) * 256 + Marshal.ReadByte(row, 17);
                        int localPort = Marshal.ReadByte(row, 8) * 256 + Marshal.ReadByte(row, 9);
                        if (remoteAddr != 0x0100007f || remotePort != proxyPort || localPort == proxyPort) continue;
                        int pid = Marshal.ReadInt32(row, 20);
                        if (pid <= 4 || pid == ownPid) continue;
                        int cur;
                        counts.TryGetValue(pid, out cur);
                        counts[pid] = cur + 1;
                    }
                    break;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }

            var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in counts)
            {
                string name = null;
                try
                {
                    using (var p = Process.GetProcessById(kv.Key))
                        name = p.ProcessName;
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                if (string.IsNullOrEmpty(name) || name.Equals("xray", StringComparison.OrdinalIgnoreCase)) continue;
                int cur;
                byName.TryGetValue(name, out cur);
                byName[name] = cur + kv.Value;
            }

            return byName
                .Select(kv => new ConnectedApp { Name = kv.Key, Connections = kv.Value })
                .OrderByDescending(x => x.Connections)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        internal static void Open(string exe, bool visible)
        {
            if (!File.Exists(exe))
                throw new AppNotice("Укажите расположение v2rayN.exe в настройках.");
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe),
                WindowStyle = visible ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden
            };
            using (Process.Start(info)) { }
            Note("Запуск v2rayN: " + exe);
        }

        // Пары (процесс, родитель) на момент вызова.
        private static List<KeyValuePair<int, int>> ProcessTable()
        {
            var table = new List<KeyValuePair<int, int>>();
            IntPtr snapshot = CreateToolhelp32Snapshot(0x2, 0);
            if (snapshot == new IntPtr(-1))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
                for (bool more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
                    table.Add(new KeyValuePair<int, int>((int)entry.ProcessId, (int)entry.ParentProcessId));
            }
            finally { CloseHandle(snapshot); }
            return table;
        }

        internal static Tracked Track(int pid)
        {
            try
            {
                using (var process = Process.GetProcessById(pid))
                {
                    string path = ImagePath(pid);
                    if (path.Length == 0) return null;
                    return new Tracked { Pid = pid, Started = process.StartTime, Path = path };
                }
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (Win32Exception) { return null; }
        }

        internal static bool Inside(string path, string root)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root)) return false;
            string folder = Normalize(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Normalize(path).StartsWith(folder, StringComparison.OrdinalIgnoreCase);
        }

        // Дочерние процессы (и их потомки), чей образ лежит внутри папки v2rayN. Остальные не попадают в список никогда.
        internal static List<Tracked> Children(Tracked parent, string root)
        {
            var found = new List<Tracked>();
            var table = ProcessTable();
            var queue = new Queue<Tracked>();
            queue.Enqueue(parent);
            while (queue.Count > 0)
            {
                var owner = queue.Dequeue();
                foreach (var row in table.Where(x => x.Value == owner.Pid && x.Key != owner.Pid))
                {
                    if (row.Key == parent.Pid || found.Any(x => x.Pid == row.Key)) continue;
                    var child = Track(row.Key);
                    if (child == null)
                    {
                        Note("Дочерний процесс " + row.Key + " пропущен: образ недоступен");
                        continue;
                    }
                    if (child.Started < owner.Started) continue;
                    if (!Inside(child.Path, root))
                    {
                        Note("Дочерний процесс " + child.Pid + " вне папки v2rayN, не трогаем: " + child.Path);
                        continue;
                    }
                    found.Add(child);
                    queue.Enqueue(child);
                }
            }
            return found;
        }

        // true, если процесс завершён (или его уже нет). Тот же PID с другим временем старта или образом считается чужим процессом.
        private static bool Terminate(Tracked item, int waitMs)
        {
            Process process;
            try { process = Process.GetProcessById(item.Pid); }
            catch (ArgumentException) { return true; }
            using (process)
            {
                try
                {
                    if (process.HasExited) return true;
                    if (process.StartTime != item.Started ||
                        !string.Equals(Normalize(ImagePath(item.Pid)), Normalize(item.Path), StringComparison.OrdinalIgnoreCase))
                    {
                        Note("PID " + item.Pid + " уже принадлежит другому процессу, пропускаем");
                        return true;
                    }
                }
                catch (InvalidOperationException) { return true; }
                catch (Win32Exception) { return true; }

                var filter = KillFilter;
                if (filter != null && !filter(item.Path))
                {
                    Note("ОТКАЗ: " + item.Path + " вне разрешённой папки");
                    throw new AppNotice("Остановка отклонена: процесс вне разрешённой папки.");
                }
                Note("Завершаем PID " + item.Pid + ": " + item.Path);
                try { process.Kill(); }
                catch (InvalidOperationException) { return true; }
                catch (Win32Exception ex)
                {
                    bool gone;
                    try { gone = process.HasExited; } catch (InvalidOperationException) { gone = true; }
                    if (!gone)
                    {
                        Note("Не удалось завершить PID " + item.Pid + ": " + ex.Message + " (код " + ex.NativeErrorCode + ")");
                        if (ex.NativeErrorCode == 5)
                            throw new AppNotice(IsElevated(item.Pid) ? V2ray.ElevatedNotice :
                                "Windows не разрешила завершить процесс " + Path.GetFileName(item.Path) + ". Проверьте права v2rayN.");
                        throw new AppNotice("Не удалось завершить процесс " + Path.GetFileName(item.Path) + ". Повторите действие.");
                    }
                }
                try { return process.WaitForExit(waitMs); }
                catch (Win32Exception) { return !Alive(item.Pid); }
            }
        }

        // Останавливает v2rayN и его дочерние процессы из его же папки. Возвращает номера завершённых процессов.
        internal static int[] Exit(string exe)
        {
            bool unknown;
            int pid = FindPid(exe, out unknown);
            if (pid == 0)
            {
                if (unknown) throw new AppNotice("Windows не разрешил определить процесс v2rayN.");
                Note("Остановка v2rayN: процесс не запущен");
                return new int[0];
            }
            EnsureControllable(pid);
            string root = Path.GetDirectoryName(Normalize(exe));
            var main = Track(pid);
            if (main == null)
                throw new AppNotice("Windows не разрешила прочитать сведения о процессе v2rayN.");
            // Список дочерних процессов снимаем до первого завершения: потом связь с родителем теряется.
            var children = Children(main, root);
            Note("Остановка v2rayN: PID " + pid + ", дочерних процессов в его папке: " + children.Count +
                (children.Count == 0 ? "" : " (" + string.Join(", ", children.Select(x => x.Pid + " " + Path.GetFileName(x.Path)).ToArray()) + ")"));
            var done = new List<int>();
            if (!Terminate(main, 5000))
                throw new AppNotice("v2rayN не завершился за 5 секунд. Повторите действие.");
            done.Add(pid);
            Note("v2rayN завершён");
            foreach (var child in children)
            {
                if (!Terminate(child, 5000))
                    throw new AppNotice("v2rayN завершён, но его ядро " + Path.GetFileName(child.Path) + " ещё работает. Повторите действие.");
                done.Add(child.Pid);
            }
            Note("Дочерние процессы завершены");
            return done.ToArray();
        }

        internal static void EnsureControllable(int pid)
        {
            if (!TrayElevated && IsElevated(pid))
                throw new AppNotice(V2ray.ElevatedNotice);
        }

        internal static bool Alive(int pid)
        {
            try
            {
                using (var process = Process.GetProcessById(pid))
                    return !process.HasExited;
            }
            catch (ArgumentException) { return false; }
        }

        internal static bool WaitFor(Func<bool> condition, int ms)
        {
            var watch = Stopwatch.StartNew();
            do
            {
                if (condition()) return true;
                Thread.Sleep(125);
            } while (watch.ElapsedMilliseconds < ms);
            return false;
        }
    }
}
