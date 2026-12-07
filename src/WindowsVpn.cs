using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace BssTray
{
    internal sealed class VpnEntry
    {
        internal string Name;
        internal string Book;
        internal bool AllUsers;
        internal IntPtr Connection;
        internal bool Connected;
        internal bool Connecting;
        internal long DurationMs;
        internal bool StatusKnown = true;
        internal string Key { get { return (AllUsers ? "global:" : "user:") + Name; } }
        public override string ToString() { return Name + (AllUsers ? " (для всех)" : ""); }
    }

    internal static class WindowsVpn
    {
        private const uint BufferTooSmall = 603;
        private const uint InvalidHandle = 6;
        private const uint Connected = 0x2000;
        private const uint Disconnected = 0x2001;
        private const string Phonebook = @"Microsoft\Network\Connections\Pbk\rasphone.pbk";

        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
        private struct RasConnection
        {
            internal uint Size;
            internal IntPtr Handle;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] internal string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)] internal string DeviceType;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 129)] internal string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Book;
            internal uint SubEntry;
            internal Guid EntryId;
            internal uint Flags;
            internal long Luid;
            internal Guid CorrelationId;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct DialDialog
        {
            internal uint Size;
            internal IntPtr Parent;
            internal uint Flags;
            internal int X;
            internal int Y;
            internal uint SubEntry;
            internal uint Error;
            internal UIntPtr Reserved;
            internal UIntPtr Reserved2;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
        private struct Credentials
        {
            internal uint Size;
            internal uint Mask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] internal string User;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] internal string Password;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)] internal string Domain;
        }

        [DllImport("rasapi32.dll", ExactSpelling = true)]
        private static extern uint RasEnumConnectionsW(IntPtr buffer, ref uint bytes, out uint count);

        [DllImport("rasapi32.dll", ExactSpelling = true)]
        private static extern uint RasGetConnectStatusW(IntPtr connection, IntPtr status);

        [DllImport("rasapi32.dll", ExactSpelling = true)]
        private static extern uint RasGetConnectionStatistics(IntPtr connection, IntPtr stats);

        [DllImport("rasapi32.dll", ExactSpelling = true)]
        private static extern uint RasHangUpW(IntPtr connection);

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint RasDeleteEntryW(string book, string name);

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint RasSetCredentialsW(string book, string name, ref Credentials credentials, bool clear);

        [DllImport("rasdlg.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool RasDialDlgW(string book, string name, string number, ref DialDialog dialog);

        internal static List<VpnEntry> ReadBook(string file, bool all)
        {
            var entries = new List<VpnEntry>();
            if (!File.Exists(file))
                return entries;
            string name = null;
            foreach (string row in AtomicFile.Read(file).Split('\n'))
            {
                string line = row.Trim();
                if (line.Length > 2 && line[0] == '[' && line[line.Length - 1] == ']')
                    name = line.Substring(1, line.Length - 2);
                else if (name != null && line.Equals("Type=2", StringComparison.OrdinalIgnoreCase))
                {
                    entries.Add(new VpnEntry { Name = name, Book = file, AllUsers = all });
                    name = null;
                }
            }
            return entries;
        }

        internal static List<VpnEntry> List()
        {
            var entries = ReadBook(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Phonebook), false);
            entries.AddRange(ReadBook(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Phonebook), true));
            List<RasConnection> connections;
            try { connections = Active(); }
            catch (AppNotice)
            {
                foreach (var entry in entries) entry.StatusKnown = false;
                return entries;
            }
            foreach (var entry in entries)
            {
                var connection = connections.FirstOrDefault(c => c.Handle != IntPtr.Zero
                    && string.Equals(c.Name, entry.Name, StringComparison.OrdinalIgnoreCase)
                    && (((c.Flags & 1) != 0) == entry.AllUsers || string.Equals(c.Book, entry.Book, StringComparison.OrdinalIgnoreCase)));
                if (connection.Handle == IntPtr.Zero) continue;
                entry.Connection = connection.Handle;
                uint state;
                uint result = Status(connection.Handle, out state);
                entry.StatusKnown = result == 0 || result == InvalidHandle;
                entry.Connected = result == 0 && state == Connected;
                entry.Connecting = result == 0 && state != Connected && state != Disconnected;
                if (entry.Connected)
                    entry.DurationMs = Duration(connection.Handle);
            }
            return entries;
        }

        internal static VpnEntry Selected(List<VpnEntry> entries, string key, bool preferConnected = true)
        {
            var byKey = string.IsNullOrEmpty(key) ? null :
                entries.FirstOrDefault(item => item.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (byKey != null && (byKey.Connected || byKey.Connecting))
                return byKey;
            if (preferConnected)
            {
                var active = entries.FirstOrDefault(item => item.Connected) ??
                             entries.FirstOrDefault(item => item.Connecting);
                if (active != null) return active;
            }
            return byKey ??
                   entries.FirstOrDefault(item => item.Connected) ??
                   entries.FirstOrDefault(item => item.Connecting) ??
                   entries.FirstOrDefault();
        }

        private static List<RasConnection> Active()
        {
            uint bytes = (uint)Marshal.SizeOf(typeof(RasConnection));
            for (int attempt = 0; attempt < 4; attempt++)
            {
                IntPtr buffer = Marshal.AllocHGlobal((int)bytes);
                try
                {
                    int size = Marshal.SizeOf(typeof(RasConnection));
                    Marshal.WriteInt32(buffer, size);
                    uint count;
                    uint code = RasEnumConnectionsW(buffer, ref bytes, out count);
                    if (code == BufferTooSmall)
                        continue;
                    if (code != 0)
                        throw new AppNotice(Messages.RasError(code, "получить состояние VPN"));
                    var entries = new List<RasConnection>();
                    for (int i = 0; i < count; i++)
                        entries.Add((RasConnection)Marshal.PtrToStructure(IntPtr.Add(buffer, i * size), typeof(RasConnection)));
                    return entries;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            throw new AppNotice("Список активных VPN меняется. Повторите проверку.");
        }

        private static uint Status(IntPtr connection, out uint state)
        {
            const int statusSize = 608;
            var buffer = Marshal.AllocHGlobal(statusSize);
            try
            {
                Marshal.WriteInt32(buffer, statusSize);
                uint code = RasGetConnectStatusW(connection, buffer);
                if (code == 632)
                {
                    Marshal.WriteInt32(buffer, 564);
                    code = RasGetConnectStatusW(connection, buffer);
                }
                state = code == 0 ? unchecked((uint)Marshal.ReadInt32(buffer, 4)) : 0;
                return code;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        private static long Duration(IntPtr connection)
        {
            const int statsSize = 60;
            var buffer = Marshal.AllocHGlobal(statsSize);
            try
            {
                Marshal.WriteInt32(buffer, statsSize);
                return RasGetConnectionStatistics(connection, buffer) == 0 ?
                    unchecked((uint)Marshal.ReadInt32(buffer, statsSize - 4)) : 0;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        // RASDIALPARAMS (Windows SDK, ras.h, внутри pshpack4.h) для Unicode на x64: 4 + 1045 символов * 2 + SubEntry + ULONG_PTR при Pack = 4.
        // Размер 2108; Windows принимает его и 2112, а с 2128 (Pack = 8) возвращает 632.
        internal const int DialParamsSize = 2108;

        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
        internal struct DialParams
        {
            internal uint Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] internal string EntryName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 129)] internal string PhoneNumber;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 129)] internal string CallbackNumber;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] internal string UserName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] internal string Password;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)] internal string Domain;
            internal uint SubEntry;
            internal UIntPtr CallbackId;
        }

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint RasGetEntryDialParamsW(string book, ref DialParams parameters, out bool passwordSaved);

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint RasDialW(IntPtr extensions, string book, ref DialParams parameters, uint notifierType, IntPtr notifier, out IntPtr connection);

        // Только чтение: сохранены ли у записи пароль и имя пользователя. Сам пароль наружу не отдаётся.
        internal static uint SavedCredentials(string book, string name, out bool passwordSaved, out bool userPresent)
        {
            var parameters = new DialParams { Size = DialParamsSize, EntryName = name };
            uint code = RasGetEntryDialParamsW(book, ref parameters, out passwordSaved);
            userPresent = code == 0 && !string.IsNullOrEmpty(parameters.UserName);
            parameters.Password = null;
            return code;
        }

        // Ошибки, при которых Windows просит ввести данные заново: 691 — отказ в проверке подлинности, 649 — нет разрешения на вход,
        // 647 — учётная запись отключена, 648 — пароль истёк, 734 — PPP-соединение завершено сервером (обычно после отказа в логине).
        // Остальные (800, 809, 868, 718 и т. д.) от ввода пароля не зависят: форму не открываем.
        internal static bool CredentialsNeeded(uint code)
        {
            return code == 691 || code == 649 || code == 647 || code == 648 || code == 734;
        }

        // Почему тихое подключение невозможно (null — можно): нет сохранённых данных или RasGetEntryDialParams сам не сработал.
        internal static string SilentBlocker(uint readCode, bool passwordSaved, bool userPresent)
        {
            if (readCode != 0) return "RasGetEntryDialParams вернул " + readCode;
            if (!passwordSaved) return "пароль не сохранён";
            if (!userPresent) return "имя пользователя не сохранено";
            return null;
        }

        internal static void Connect(VpnEntry entry, Action<string> trace = null)
        {
            if (trace == null) trace = delegate { };
            bool saved, user;
            uint read = SavedCredentials(entry.Book, entry.Name, out saved, out user);
            string blocker = SilentBlocker(read, saved, user);
            if (blocker != null)
            {
                trace("Подключение «" + entry.Name + "»: форма Windows (" + blocker + ")");
                ConnectWithForm(entry);
                return;
            }
            uint code = DialSilently(entry);
            if (code == 0)
            {
                trace("Подключение «" + entry.Name + "»: тихо, с сохранёнными данными, результат 0");
                return;
            }
            if (CredentialsNeeded(code))
            {
                trace("Подключение «" + entry.Name + "»: тихое не удалось, код " + code + ", открываем форму Windows");
                ConnectWithForm(entry);
                return;
            }
            trace("Подключение «" + entry.Name + "»: тихое не удалось, код " + code + ", форма не нужна");
            throw new AppNotice(Messages.RasError(code, "подключить VPN"));
        }

        // Синхронный RasDial без уведомлений: вызывается из фонового потока RunAction.
        private static uint DialSilently(VpnEntry entry)
        {
            var parameters = new DialParams { Size = DialParamsSize, EntryName = entry.Name };
            bool saved;
            uint code = RasGetEntryDialParamsW(entry.Book, ref parameters, out saved);
            if (code != 0 || !saved)
                return code != 0 ? code : 691;
            IntPtr connection = IntPtr.Zero;
            try
            {
                code = RasDialW(IntPtr.Zero, entry.Book, ref parameters, 0, IntPtr.Zero, out connection);
            }
            finally { parameters.Password = null; }
            if (code != 0 && connection != IntPtr.Zero)
            {
                // Документация: после неудачи частичное соединение закрывают RasHangUp и ждут, пока дескриптор освободится.
                RasHangUpW(connection);
                var watch = Stopwatch.StartNew();
                while (watch.ElapsedMilliseconds < 5000)
                {
                    uint state;
                    if (Status(connection, out state) == InvalidHandle) break;
                    Thread.Sleep(50);
                }
            }
            return code;
        }

        private static void ConnectWithForm(VpnEntry entry)
        {
            var dialog = new DialDialog { Size = (uint)Marshal.SizeOf(typeof(DialDialog)) };
            if (!RasDialDlgW(entry.Book, entry.Name, null, ref dialog) && dialog.Error != 0)
                throw new AppNotice(Messages.RasError(dialog.Error, "подключить VPN"));
        }

        internal static void Disconnect(VpnEntry entry)
        {
            var latest = List().FirstOrDefault(item => item.Key.Equals(entry.Key, StringComparison.OrdinalIgnoreCase));
            if (latest == null || !latest.StatusKnown)
                throw new AppNotice("Состояние VPN неизвестно. Обновите список подключений.");
            if (!latest.Connected && !latest.Connecting)
                return;
            uint code = RasHangUpW(latest.Connection);
            if (code != 0 && code != InvalidHandle)
                throw new AppNotice(Messages.RasError(code, "отключить VPN"));
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 5000)
            {
                uint state;
                uint status = Status(latest.Connection, out state);
                if (status == InvalidHandle || status == 0 && state == Disconnected)
                    return;
                Thread.Sleep(125);
            }
            throw new AppNotice("Windows ещё завершает отключение VPN.");
        }

        // Отключает все другие активные VPN-профили перед подключением выбранного, чтобы избежать конфликта маршрутов и DNS.
        internal static List<string> DisconnectOthers(VpnEntry target, Action<string> trace = null)
        {
            if (trace == null) trace = delegate { };
            var stopped = new List<string>();
            foreach (var item in List())
            {
                if (target != null && item.Key.Equals(target.Key, StringComparison.OrdinalIgnoreCase)) continue;
                if (!item.Connected && !item.Connecting) continue;
                trace("Отключение активного VPN «" + item.Name + "» перед подключением «" + (target == null ? "" : target.Name) + "»");
                Disconnect(item);
                stopped.Add(item.Name);
            }
            if (stopped.Count > 0) Thread.Sleep(250);
            return stopped;
        }

        internal static void Delete(VpnEntry entry)
        {
            var latest = List().FirstOrDefault(item => item.Key.Equals(entry.Key, StringComparison.OrdinalIgnoreCase));
            if (latest == null)
                return;
            if (!latest.StatusKnown)
                throw new AppNotice("Windows не сообщил состояние подключения. Проверьте права доступа.");
            if (latest.Connected || latest.Connecting)
                throw new AppNotice("Отключите VPN перед удалением.");
            uint result = RasDeleteEntryW(latest.Book, latest.Name);
            if (result != 0)
                throw new AppNotice(Messages.RasError(result, "удалить VPN-профиль"));
            if (List().Any(item => item.Key.Equals(entry.Key, StringComparison.OrdinalIgnoreCase)))
                throw new AppNotice("Windows всё ещё показывает удалённый профиль. Обновите список.");
        }

        internal static readonly string[] Tunnels = { "Automatic", "Ikev2", "Sstp", "L2tp", "Pptp" };
        private static readonly string[] AuthIds = { "MSChapv2", "Eap", "MachineCertificate" };

        internal static string AuthTitle(string auth)
        {
            return auth == "MSChapv2" ? "Имя пользователя и пароль" : auth == "Eap" ? "EAP" : "Сертификат компьютера";
        }

        // MSChapv2 не работает с IKEv2, сертификат компьютера бывает только у IKEv2, EAP подходит всем.
        internal static string[] AuthMethods(string tunnel)
        {
            return AuthIds.Where(auth => auth == "Eap" || (auth == "MachineCertificate") == (tunnel == "Ikev2")).ToArray();
        }

        internal static void CheckAuth(string tunnel, string auth)
        {
            if (!Tunnels.Contains(tunnel) || !AuthIds.Contains(auth))
                throw new AppNotice("Проверьте тип VPN и способ входа.");
            if (auth == "MSChapv2" && tunnel == "Ikev2")
                throw new AppNotice("Для IKEv2 вход по имени и паролю не подходит. Выберите EAP или сертификат компьютера.");
            if (auth == "MachineCertificate" && tunnel != "Ikev2")
                throw new AppNotice("Сертификат компьютера подходит только для IKEv2. Выберите другой способ входа.");
        }

        internal static VpnEntry Create(string name, string server, string tunnel, string auth, string user)
        {
            name = name.Trim();
            server = server.Trim();
            user = user.Trim();
            if (name.Length == 0 || name.Length > 256 || name.IndexOfAny(new[] {'[', ']', '\r', '\n', '\0'}) >= 0)
                throw new AppNotice("Введите допустимое имя подключения.");
            if (server.Length == 0 || Uri.CheckHostName(server) == UriHostNameType.Unknown)
                throw new AppNotice("Введите имя сервера или его IP-адрес.");
            CheckAuth(tunnel, auth);
            if (List().Any(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new AppNotice("VPN-профиль с таким именем уже существует.");
            if (user.Length > 256 || user.IndexOf('\0') >= 0)
                throw new AppNotice("Проверьте имя пользователя.");

            // Параметры передаются через переменные окружения (без строковой интерполяции — защита от любых спецсимволов и Unicode-кавычек).
            const string script = "$ErrorActionPreference='Stop';" +
                "try { Add-VpnConnection -Name $env:VPN_NAME -ServerAddress $env:VPN_SERVER" +
                " -TunnelType $env:VPN_TUNNEL -AuthenticationMethod $env:VPN_AUTH" +
                " -EncryptionLevel Required -RememberCredential | Out-Null; exit 0 } " +
                "catch { [Console]::Write($_.FullyQualifiedErrorId); exit 1 }";
            var env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "VPN_NAME", name },
                { "VPN_SERVER", server },
                { "VPN_TUNNEL", tunnel },
                { "VPN_AUTH", auth }
            };
            var result = Commands.RunWithEnv(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), 15000, env,
                "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
            if (result.ExitCode != 0)
            {
                string code = System.Text.RegularExpressions.Regex.Match(result.Output, @"(?:0x[0-9A-Fa-f]+|[0-9]{3,})").Value;
                throw new AppNotice("Windows не создала VPN-профиль. Проверьте параметры и права доступа." +
                    (code.Length > 0 ? " [код " + code + "]" : ""));
            }
            var entry = List().FirstOrDefault(item => !item.AllUsers && item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
                throw new AppNotice("Windows ещё не показывает созданный профиль. Обновите список подключений.");
            if (user.Length > 0 && auth == "MSChapv2")
            {
                const uint userName = 1;
                const uint domainName = 4;
                var credentials = new Credentials { Size = (uint)Marshal.SizeOf(typeof(Credentials)), Mask = userName, User = user };
                int delimiter = user.IndexOf('\\');
                if (delimiter > 0 && delimiter <= 15 && delimiter + 1 < user.Length)
                {
                    credentials.Mask |= domainName;
                    credentials.Domain = user.Substring(0, delimiter);
                    credentials.User = user.Substring(delimiter + 1);
                }
                uint error = RasSetCredentialsW(entry.Book, entry.Name, ref credentials, false);
                if (error != 0)
                    throw new AppNotice("VPN-профиль создан, но имя пользователя сохранить не удалось: Windows запросит его при подключении. [код " + error + "]");
            }
            return entry;
        }

        // Универсальная проверка прохождения трафика через подключённый Windows VPN (без привязки к конкретному сайту).
        // Если customHost не задан — автоматически пингует внутренний шлюз или DNS активного VPN-интерфейса.
        internal static Probe CheckTunnel(VpnEntry entry, string customHost, out string targetLabel)
        {
            targetLabel = "";
            string host = (customHost ?? "").Trim();
            if (host.Length > 0)
            {
                Uri uri;
                if (host.IndexOf("://", StringComparison.Ordinal) >= 0 && Uri.TryCreate(host, UriKind.Absolute, out uri) && !string.IsNullOrEmpty(uri.Host))
                {
                    targetLabel = uri.Host;
                    var http = Network.Check(host, 0);
                    if (http.Passed) return http;
                    host = uri.Host;
                }
                else
                    targetLabel = host;

                long ms = PingHost(host, 2000);
                if (ms > 0) return new Probe { Status = 200, Ms = ms };
                long tcp = TcpPing(host, 443, 1800);
                if (tcp <= 0) tcp = TcpPing(host, 80, 1500);
                if (tcp > 0) return new Probe { Status = 200, Ms = tcp };
                return new Probe();
            }

            try
            {
                var all = NetworkInterface.GetAllNetworkInterfaces();
                NetworkInterface chosen = null;
                if (entry != null && !string.IsNullOrEmpty(entry.Name))
                    chosen = all.FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up &&
                        n.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase));
                if (chosen == null)
                    chosen = all.FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up &&
                        (n.NetworkInterfaceType == NetworkInterfaceType.Ppp || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel));
                if (chosen == null)
                {
                    targetLabel = "туннель VPN";
                    return new Probe();
                }

                var props = chosen.GetIPProperties();
                var gateways = props.GatewayAddresses.Select(g => g.Address)
                    .Where(a => a != null && a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(a)).ToList();
                var dnsList = props.DnsAddresses
                    .Where(a => a != null && a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(a)).ToList();

                foreach (var gw in gateways)
                {
                    long ms = PingHost(gw.ToString(), 1500);
                    if (ms > 0) { targetLabel = "шлюз VPN"; return new Probe { Status = 200, Ms = ms }; }
                }
                foreach (var dns in dnsList)
                {
                    long ms = PingHost(dns.ToString(), 1500);
                    if (ms > 0) { targetLabel = "DNS VPN"; return new Probe { Status = 200, Ms = ms }; }
                }
                foreach (var dns in dnsList)
                {
                    long ms = TcpPing(dns.ToString(), 53, 1500);
                    if (ms > 0) { targetLabel = "DNS VPN"; return new Probe { Status = 200, Ms = ms }; }
                }
                targetLabel = gateways.Count > 0 ? "шлюз VPN" : dnsList.Count > 0 ? "DNS VPN" : "туннель VPN";
                return new Probe();
            }
            catch (NetworkInformationException) { targetLabel = "туннель VPN"; return new Probe(); }
            catch (InvalidOperationException) { targetLabel = "туннель VPN"; return new Probe(); }
        }

        private static long PingHost(string host, int timeoutMs)
        {
            try
            {
                using (var ping = new Ping())
                {
                    var reply = ping.Send(host, timeoutMs);
                    if (reply != null && reply.Status == IPStatus.Success)
                        return Math.Max(1, reply.RoundtripTime);
                }
            }
            catch (PingException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return 0;
        }

        private static long TcpPing(string host, int port, int timeoutMs)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    var watch = Stopwatch.StartNew();
                    var ar = client.BeginConnect(host, port, null, null);
                    bool ok = ar.AsyncWaitHandle.WaitOne(timeoutMs, false) && client.Connected;
                    watch.Stop();
                    if (ok)
                    {
                        try { client.EndConnect(ar); } catch (SocketException) { }
                        return Math.Max(1, watch.ElapsedMilliseconds);
                    }
                }
            }
            catch (SocketException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return 0;
        }
    }
}