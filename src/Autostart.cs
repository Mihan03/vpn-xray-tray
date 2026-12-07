using Microsoft.Win32;
using System;
using System.IO;

namespace BssTray
{
    internal static class Autostart
    {
        internal const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        internal const string ValueName = "BssV2rayTray";

        internal static string Command(string exe)
        {
            return "\"" + exe + "\" --hidden";
        }

        internal static bool IsEnabled(string keyPath)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(keyPath))
                return key != null && !string.IsNullOrEmpty(key.GetValue(ValueName) as string);
        }

        internal static void Set(string keyPath, string exe, bool enabled)
        {
            if (enabled)
            {
                using (var key = Registry.CurrentUser.CreateSubKey(keyPath))
                {
                    if (key == null) throw new AppNotice("Windows не открыл список автозапуска.");
                    key.SetValue(ValueName, Command(exe), RegistryValueKind.String);
                }
                return;
            }
            using (var key = Registry.CurrentUser.OpenSubKey(keyPath, true))
            {
                if (key != null && key.GetValue(ValueName) != null)
                    key.DeleteValue(ValueName, false);
            }
        }

        // Если приложение перенесли, а автозапуск остался на старый путь, переписывает его на текущий exe.
        internal static bool Refresh(string keyPath, string exe)
        {
            string current;
            using (var key = Registry.CurrentUser.OpenSubKey(keyPath))
                current = key == null ? null : key.GetValue(ValueName) as string;
            if (string.IsNullOrEmpty(current))
                return false;
            if (string.Equals(TargetPath(current), exe, StringComparison.OrdinalIgnoreCase))
                return false;
            Set(keyPath, exe, true);
            return true;
        }

        internal static string TargetPath(string command)
        {
            command = (command ?? "").Trim();
            if (command.Length > 0 && command[0] == '"')
            {
                int end = command.IndexOf('"', 1);
                return end < 0 ? command.Substring(1) : command.Substring(1, end - 1);
            }
            int space = command.IndexOf(' ');
            return space < 0 ? command : command.Substring(0, space);
        }

        internal static bool IsRegistryFailure(Exception ex)
        {
            return ex is AppNotice || ex is IOException || ex is UnauthorizedAccessException ||
                ex is System.Security.SecurityException;
        }
    }
}
