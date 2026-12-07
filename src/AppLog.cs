using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace BssTray
{
    // Журнал в корне SettingsStore (по умолчанию %LOCALAPPDATA%\BssV2rayTray\log.txt).
    // Одна строка на событие, при 1 МБ текущий файл становится log.old.txt. Ошибки записи наружу не выходят.
    internal sealed class AppLog
    {
        internal const long DefaultLimit = 1024 * 1024;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private readonly object gate = new object();
        internal readonly string FilePath;
        internal readonly string OldFilePath;
        internal long Limit = DefaultLimit;

        internal AppLog(string root)
        {
            FilePath = Path.Combine(root, "log.txt");
            OldFilePath = Path.Combine(root, "log.old.txt");
        }

        internal void Write(string text)
        {
            try
            {
                string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                string body = (text ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n    ");
                byte[] data = Utf8.GetBytes(stamp + "  " + body + "\r\n");
                lock (gate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                    Rotate(data.Length);
                    using (var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                        stream.Write(data, 0, data.Length);
                }
            }
            catch (Exception)
            {
                // Журнал не должен ломать окно: ошибка записи (занятый файл, нет прав, нет места) просто теряет строку.
            }
        }

        // Полные сведения об исключении: только в журнал, в интерфейс они не попадают.
        internal void Error(string context, Exception ex)
        {
            Write("ОШИБКА " + context + ": " + (ex == null ? "" : ex.ToString()));
        }

        private void Rotate(int incoming)
        {
            var info = new FileInfo(FilePath);
            if (!info.Exists || info.Length + incoming <= Limit) return;
            if (File.Exists(OldFilePath)) File.Delete(OldFilePath);
            File.Move(FilePath, OldFilePath);
        }
    }
}
