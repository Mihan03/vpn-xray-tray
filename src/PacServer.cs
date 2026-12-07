using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace BssTray
{
    // Встроенный локальный HTTP-сервер на 127.0.0.1 со случайным портом и секретным путём, отдающий актуальный proxy.pac без прав администратора.
    internal sealed class PacServer : IDisposable
    {
        private readonly object sync = new object();
        private TcpListener listener;
        private Thread acceptThread;
        private volatile bool stopping;
        private byte[] payload = new byte[0];
        private int port;
        private string secretPath = "";
        private string revision = "r1";

        internal int Port { get { lock (sync) { return port; } } }
        internal bool Running { get { lock (sync) { return listener != null && !stopping; } } }

        internal string Url
        {
            get
            {
                lock (sync)
                {
                    if (port <= 0 || string.IsNullOrEmpty(secretPath)) return "";
                    return "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + secretPath + "?v=" + revision;
                }
            }
        }

        internal string StartOrUpdate(int preferredPort, string pacBody, string rev = null)
        {
            byte[] next = AtomicFile.Utf8.GetBytes(pacBody ?? "function FindProxyForURL(u,h){return \"DIRECT\";}\n");
            lock (sync)
            {
                payload = next;
                revision = string.IsNullOrEmpty(rev) ? Guid.NewGuid().ToString("N").Substring(0, 8) : rev;
                if (listener == null || stopping)
                {
                    stopping = false;
                    secretPath = "/pac-" + RandomHex(12) + ".pac";
                    StartListenerLocked(preferredPort);
                }
                return "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + secretPath + "?v=" + revision;
            }
        }

        private static string RandomHex(int byteCount)
        {
            var bytes = new byte[byteCount];
            using (var rng = new RNGCryptoServiceProvider())
                rng.GetBytes(bytes);
            var sb = new StringBuilder(byteCount * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private void StartListenerLocked(int preferredPort)
        {
            TcpListener created = null;
            if (preferredPort >= 1024 && preferredPort <= 65535)
            {
                try
                {
                    created = new TcpListener(IPAddress.Loopback, preferredPort);
                    created.Start();
                }
                catch (SocketException)
                {
                    created = null;
                }
            }
            if (created == null)
            {
                created = new TcpListener(IPAddress.Loopback, 0);
                created.Start();
            }
            listener = created;
            port = ((IPEndPoint)created.LocalEndpoint).Port;
            acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "PacServer" };
            acceptThread.Start(created);
        }

        private void AcceptLoop(object state)
        {
            var srv = (TcpListener)state;
            while (!stopping)
            {
                TcpClient client = null;
                try { client = srv.AcceptTcpClient(); }
                catch (SocketException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; }
                if (client == null) continue;
                ThreadPool.QueueUserWorkItem(ServeClient, client);
            }
        }

        private void ServeClient(object state)
        {
            using (var client = (TcpClient)state)
            {
                try
                {
                    client.ReceiveTimeout = 2000;
                    client.SendTimeout = 3000;
                    using (var stream = client.GetStream())
                    {
                        var buf = new byte[1024];
                        int n = stream.Read(buf, 0, buf.Length);
                        if (n <= 0) return;

                        string reqLine = Encoding.ASCII.GetString(buf, 0, n);
                        int eol = reqLine.IndexOf('\n');
                        if (eol >= 0) reqLine = reqLine.Substring(0, eol).Trim();
                        string reqPath = "";
                        string[] parts = reqLine.Split(' ');
                        if (parts.Length >= 2)
                        {
                            reqPath = parts[1];
                            int q = reqPath.IndexOf('?');
                            if (q >= 0) reqPath = reqPath.Substring(0, q);
                        }

                        byte[] body;
                        string rev, expectedPath;
                        lock (sync) { body = payload; rev = revision; expectedPath = secretPath; }

                        if (!string.Equals(reqPath, expectedPath, StringComparison.Ordinal))
                        {
                            byte[] notFound = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                            stream.Write(notFound, 0, notFound.Length);
                            stream.Flush();
                            return;
                        }

                        string header = "HTTP/1.1 200 OK\r\n" +
                            "Content-Type: application/x-ns-proxy-autoconfig; charset=utf-8\r\n" +
                            "Cache-Control: no-store, no-cache, must-revalidate, max-age=0\r\n" +
                            "Pragma: no-cache\r\n" +
                            "Expires: Thu, 01 Jan 1970 00:00:00 GMT\r\n" +
                            "ETag: \"" + rev + "\"\r\n" +
                            "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                            "Connection: close\r\n\r\n";
                        byte[] headBytes = Encoding.ASCII.GetBytes(header);
                        stream.Write(headBytes, 0, headBytes.Length);
                        stream.Write(body, 0, body.Length);
                        stream.Flush();
                    }
                }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }
        }

        internal void Stop()
        {
            TcpListener toStop;
            lock (sync)
            {
                stopping = true;
                toStop = listener;
                listener = null;
                port = 0;
                secretPath = "";
            }
            if (toStop != null)
            {
                try { toStop.Stop(); } catch (SocketException) { }
            }
        }

        public void Dispose() { Stop(); }
    }

    public sealed class SavedProxyConfig
    {
        public uint Flags { get; set; }
        public string ProxyServer { get; set; }
        public string ProxyBypass { get; set; }
        public string AutoConfigUrl { get; set; }
    }

    // Управление системным PAC Windows через официальный WinINet API (INTERNET_OPTION_PER_CONNECTION_OPTION) без прав администратора,
    // с сохранением и восстановлением прежних настроек прокси Windows (LAN и корпоративных VPN).
    internal static class WindowsPac
    {
        private const string RegPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        private const string ValueName = "AutoConfigURL";
        private const int InternetOptionPerConnectionOption = 75;
        private const int InternetOptionSettingsChanged = 39;
        private const int InternetOptionRefresh = 37;
        private const uint PerConnFlags = 1;
        private const uint PerConnProxyServer = 2;
        private const uint PerConnProxyBypass = 3;
        private const uint PerConnAutoConfigUrl = 4;
        private const uint ProxyTypeDirect = 0x00000001;
        private const uint ProxyTypeAutoProxyUrl = 0x00000004;

        internal static string DefaultBackupPath
        {
            get { return Path.Combine(SettingsStore.DefaultRoot, "windows-proxy-backup.json"); }
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct OptionValue
        {
            [FieldOffset(0)] internal uint DwValue;
            [FieldOffset(0)] internal IntPtr PszValue;
            [FieldOffset(0)] internal long FtValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PerConnOption
        {
            internal uint Option;
            internal OptionValue Value;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PerConnOptionList
        {
            internal uint Size;
            internal IntPtr Connection;
            internal uint OptionCount;
            internal uint OptionError;
            internal IntPtr Options;
        }

        [DllImport("wininet.dll", EntryPoint = "InternetSetOptionW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

        [DllImport("wininet.dll", EntryPoint = "InternetQueryOptionW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool InternetQueryOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, ref int lpdwBufferLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        private static SavedProxyConfig QueryWinInet(string connectionName)
        {
            int optSize = Marshal.SizeOf(typeof(PerConnOption));
            const int optCount = 4;
            IntPtr optionsPtr = Marshal.AllocHGlobal(optSize * optCount);
            IntPtr connPtr = IntPtr.Zero;
            IntPtr listPtr = IntPtr.Zero;
            try
            {
                uint[] ids = { PerConnFlags, PerConnProxyServer, PerConnProxyBypass, PerConnAutoConfigUrl };
                for (int i = 0; i < optCount; i++)
                {
                    var opt = new PerConnOption { Option = ids[i] };
                    Marshal.StructureToPtr(opt, IntPtr.Add(optionsPtr, i * optSize), false);
                }
                if (!string.IsNullOrEmpty(connectionName))
                    connPtr = Marshal.StringToHGlobalUni(connectionName);

                int listSize = Marshal.SizeOf(typeof(PerConnOptionList));
                var list = new PerConnOptionList
                {
                    Size = (uint)listSize,
                    Connection = connPtr,
                    OptionCount = optCount,
                    OptionError = 0,
                    Options = optionsPtr
                };
                listPtr = Marshal.AllocHGlobal(listSize);
                Marshal.StructureToPtr(list, listPtr, false);

                if (!InternetQueryOption(IntPtr.Zero, InternetOptionPerConnectionOption, listPtr, ref listSize))
                    return null;

                var o0 = (PerConnOption)Marshal.PtrToStructure(optionsPtr, typeof(PerConnOption));
                var o1 = (PerConnOption)Marshal.PtrToStructure(IntPtr.Add(optionsPtr, optSize), typeof(PerConnOption));
                var o2 = (PerConnOption)Marshal.PtrToStructure(IntPtr.Add(optionsPtr, optSize * 2), typeof(PerConnOption));
                var o3 = (PerConnOption)Marshal.PtrToStructure(IntPtr.Add(optionsPtr, optSize * 3), typeof(PerConnOption));
                try
                {
                    return new SavedProxyConfig
                    {
                        Flags = o0.Value.DwValue == 0 ? ProxyTypeDirect : o0.Value.DwValue,
                        ProxyServer = o1.Value.PszValue == IntPtr.Zero ? "" : (Marshal.PtrToStringUni(o1.Value.PszValue) ?? ""),
                        ProxyBypass = o2.Value.PszValue == IntPtr.Zero ? "" : (Marshal.PtrToStringUni(o2.Value.PszValue) ?? ""),
                        AutoConfigUrl = o3.Value.PszValue == IntPtr.Zero ? "" : (Marshal.PtrToStringUni(o3.Value.PszValue) ?? "")
                    };
                }
                finally
                {
                    if (o1.Value.PszValue != IntPtr.Zero) GlobalFree(o1.Value.PszValue);
                    if (o2.Value.PszValue != IntPtr.Zero) GlobalFree(o2.Value.PszValue);
                    if (o3.Value.PszValue != IntPtr.Zero) GlobalFree(o3.Value.PszValue);
                }
            }
            catch (DllNotFoundException) { return null; }
            catch (EntryPointNotFoundException) { return null; }
            finally
            {
                if (listPtr != IntPtr.Zero) Marshal.FreeHGlobal(listPtr);
                if (connPtr != IntPtr.Zero) Marshal.FreeHGlobal(connPtr);
                Marshal.FreeHGlobal(optionsPtr);
            }
        }

        private static bool ApplyWinInet(string connectionName, uint flags, string pacUrl)
        {
            int optSize = Marshal.SizeOf(typeof(PerConnOption));
            int optCount = pacUrl != null ? 2 : 1;
            IntPtr optionsPtr = Marshal.AllocHGlobal(optSize * optCount);
            IntPtr urlPtr = IntPtr.Zero;
            IntPtr connPtr = IntPtr.Zero;
            IntPtr listPtr = IntPtr.Zero;
            try
            {
                var opt1 = new PerConnOption { Option = PerConnFlags, Value = new OptionValue { DwValue = flags } };
                Marshal.StructureToPtr(opt1, optionsPtr, false);
                if (pacUrl != null)
                {
                    urlPtr = Marshal.StringToHGlobalUni(pacUrl);
                    var opt2 = new PerConnOption { Option = PerConnAutoConfigUrl, Value = new OptionValue { PszValue = urlPtr } };
                    Marshal.StructureToPtr(opt2, IntPtr.Add(optionsPtr, optSize), false);
                }
                if (!string.IsNullOrEmpty(connectionName))
                    connPtr = Marshal.StringToHGlobalUni(connectionName);

                int listSize = Marshal.SizeOf(typeof(PerConnOptionList));
                var list = new PerConnOptionList
                {
                    Size = (uint)listSize,
                    Connection = connPtr,
                    OptionCount = (uint)optCount,
                    OptionError = 0,
                    Options = optionsPtr
                };
                listPtr = Marshal.AllocHGlobal(listSize);
                Marshal.StructureToPtr(list, listPtr, false);
                return InternetSetOption(IntPtr.Zero, InternetOptionPerConnectionOption, listPtr, listSize);
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            finally
            {
                if (listPtr != IntPtr.Zero) Marshal.FreeHGlobal(listPtr);
                if (connPtr != IntPtr.Zero) Marshal.FreeHGlobal(connPtr);
                if (urlPtr != IntPtr.Zero) Marshal.FreeHGlobal(urlPtr);
                Marshal.FreeHGlobal(optionsPtr);
            }
        }

        private static bool ApplyWinInetFull(string connectionName, SavedProxyConfig cfg)
        {
            if (cfg == null) return ApplyWinInet(connectionName, ProxyTypeDirect, "");
            int optSize = Marshal.SizeOf(typeof(PerConnOption));
            const int optCount = 4;
            IntPtr optionsPtr = Marshal.AllocHGlobal(optSize * optCount);
            IntPtr srvPtr = IntPtr.Zero, bypPtr = IntPtr.Zero, urlPtr = IntPtr.Zero;
            IntPtr connPtr = IntPtr.Zero, listPtr = IntPtr.Zero;
            try
            {
                uint flags = cfg.Flags == 0 ? ProxyTypeDirect : cfg.Flags;
                srvPtr = Marshal.StringToHGlobalUni(cfg.ProxyServer ?? "");
                bypPtr = Marshal.StringToHGlobalUni(cfg.ProxyBypass ?? "");
                urlPtr = Marshal.StringToHGlobalUni(cfg.AutoConfigUrl ?? "");

                Marshal.StructureToPtr(new PerConnOption { Option = PerConnFlags, Value = new OptionValue { DwValue = flags } }, optionsPtr, false);
                Marshal.StructureToPtr(new PerConnOption { Option = PerConnProxyServer, Value = new OptionValue { PszValue = srvPtr } }, IntPtr.Add(optionsPtr, optSize), false);
                Marshal.StructureToPtr(new PerConnOption { Option = PerConnProxyBypass, Value = new OptionValue { PszValue = bypPtr } }, IntPtr.Add(optionsPtr, optSize * 2), false);
                Marshal.StructureToPtr(new PerConnOption { Option = PerConnAutoConfigUrl, Value = new OptionValue { PszValue = urlPtr } }, IntPtr.Add(optionsPtr, optSize * 3), false);

                if (!string.IsNullOrEmpty(connectionName))
                    connPtr = Marshal.StringToHGlobalUni(connectionName);

                int listSize = Marshal.SizeOf(typeof(PerConnOptionList));
                var list = new PerConnOptionList
                {
                    Size = (uint)listSize,
                    Connection = connPtr,
                    OptionCount = optCount,
                    OptionError = 0,
                    Options = optionsPtr
                };
                listPtr = Marshal.AllocHGlobal(listSize);
                Marshal.StructureToPtr(list, listPtr, false);
                return InternetSetOption(IntPtr.Zero, InternetOptionPerConnectionOption, listPtr, listSize);
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            finally
            {
                if (listPtr != IntPtr.Zero) Marshal.FreeHGlobal(listPtr);
                if (connPtr != IntPtr.Zero) Marshal.FreeHGlobal(connPtr);
                if (urlPtr != IntPtr.Zero) Marshal.FreeHGlobal(urlPtr);
                if (bypPtr != IntPtr.Zero) Marshal.FreeHGlobal(bypPtr);
                if (srvPtr != IntPtr.Zero) Marshal.FreeHGlobal(srvPtr);
                Marshal.FreeHGlobal(optionsPtr);
            }
        }

        private static void NotifyWindows()
        {
            try
            {
                InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
                InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        internal static bool IsOwnPacUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            return url.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) &&
                (url.IndexOf("/pac-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 url.IndexOf("/proxy.pac", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static Dictionary<string, SavedProxyConfig> LoadBackup(string backupPath)
        {
            var map = new Dictionary<string, SavedProxyConfig>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(backupPath) || !File.Exists(backupPath)) return map;
            try
            {
                var loaded = Json.Read<Dictionary<string, SavedProxyConfig>>(AtomicFile.Read(backupPath));
                if (loaded != null)
                {
                    foreach (var kv in loaded)
                        map[kv.Key] = kv.Value;
                }
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is UnauthorizedAccessException)) throw;
            }
            return map;
        }

        private static void SaveBackup(string backupPath, Dictionary<string, SavedProxyConfig> map)
        {
            if (string.IsNullOrEmpty(backupPath)) return;
            try
            {
                if (map == null || map.Count == 0)
                {
                    if (File.Exists(backupPath)) File.Delete(backupPath);
                    return;
                }
                AtomicFile.Write(backupPath, Json.Write(map));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void BackupIfNeeded(Dictionary<string, SavedProxyConfig> backup, string connectionName, ref bool dirty)
        {
            string key = connectionName ?? "";
            if (backup.ContainsKey(key)) return;
            var current = QueryWinInet(connectionName);
            if (current == null || IsOwnPacUrl(current.AutoConfigUrl)) return;
            backup[key] = current;
            dirty = true;
        }

        internal static void Enable(string url, string backupPath = null)
        {
            if (string.IsNullOrEmpty(url)) return;
            string bPath = backupPath ?? DefaultBackupPath;
            var backup = LoadBackup(bPath);
            bool backupDirty = false;

            // Если этот же URL уже установлен в Windows — не переписываем реестр и не шлём лишнее событие.
            bool lanNeedsUpdate = !IsUrlActive(url);
            if (lanNeedsUpdate)
            {
                BackupIfNeeded(backup, null, ref backupDirty);
                bool ok = ApplyWinInet(null, ProxyTypeDirect | ProxyTypeAutoProxyUrl, url);
                if (!ok)
                    throw new AppNotice("Windows не разрешила включить системный PAC-прокси.");
            }

            // Если есть активные VPN-подключения Windows — сохраняем их исходный прокси и применяем наш PAC.
            bool anyVpnUpdated = false;
            try
            {
                foreach (var entry in WindowsVpn.List())
                {
                    if (!entry.Connected || string.IsNullOrEmpty(entry.Name)) continue;
                    var cur = QueryWinInet(entry.Name);
                    if (cur != null && string.Equals(cur.AutoConfigUrl, url, StringComparison.OrdinalIgnoreCase)) continue;
                    BackupIfNeeded(backup, entry.Name, ref backupDirty);
                    if (ApplyWinInet(entry.Name, ProxyTypeDirect | ProxyTypeAutoProxyUrl, url))
                        anyVpnUpdated = true;
                }
            }
            catch (IOException) { }
            catch (AppNotice) { }

            if (backupDirty) SaveBackup(bPath, backup);
            if (lanNeedsUpdate || anyVpnUpdated) NotifyWindows();
        }

        private static bool IsUrlActive(string expected)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RegPath, false))
                {
                    if (key == null) return false;
                    string current = key.GetValue(ValueName) as string;
                    return string.Equals(current, expected, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (UnauthorizedAccessException) { return false; }
            catch (System.Security.SecurityException) { return false; }
            catch (IOException) { return false; }
        }

        // Снимает только наш локальный AutoConfigURL и восстанавливает прежние настройки прокси Windows из бэкапа.
        internal static void DisableOwn(string backupPath = null)
        {
            try
            {
                string bPath = backupPath ?? DefaultBackupPath;
                var backup = LoadBackup(bPath);
                bool changed = false;

                if (IsOwnActive())
                {
                    SavedProxyConfig lanPrev;
                    if (backup.TryGetValue("", out lanPrev) && lanPrev != null)
                        ApplyWinInetFull(null, lanPrev);
                    else
                    {
                        ApplyWinInet(null, ProxyTypeDirect, "");
                        using (var key = Registry.CurrentUser.OpenSubKey(RegPath, true))
                            if (key != null) key.DeleteValue(ValueName, false);
                    }
                    changed = true;
                }

                // Восстанавливаем все VPN-профили, которые затрагивали (и все активные, где стоит наш PAC).
                var vpnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string k in backup.Keys)
                    if (!string.IsNullOrEmpty(k)) vpnNames.Add(k);
                try
                {
                    foreach (var entry in WindowsVpn.List())
                        if (!string.IsNullOrEmpty(entry.Name)) vpnNames.Add(entry.Name);
                }
                catch (IOException) { }
                catch (AppNotice) { }

                foreach (string name in vpnNames)
                {
                    var cur = QueryWinInet(name);
                    if (cur != null && !IsOwnPacUrl(cur.AutoConfigUrl)) continue;
                    SavedProxyConfig prev;
                    if (backup.TryGetValue(name, out prev) && prev != null)
                        ApplyWinInetFull(name, prev);
                    else
                        ApplyWinInet(name, ProxyTypeDirect, "");
                    changed = true;
                }

                if (File.Exists(bPath))
                {
                    try { File.Delete(bPath); } catch (IOException) { }
                }
                if (changed) NotifyWindows();
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            catch (IOException) { }
        }

        internal static bool IsOwnActive()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RegPath, false))
                {
                    if (key == null) return false;
                    return IsOwnPacUrl(key.GetValue(ValueName) as string);
                }
            }
            catch (UnauthorizedAccessException) { return false; }
            catch (System.Security.SecurityException) { return false; }
            catch (IOException) { return false; }
        }
    }
}
