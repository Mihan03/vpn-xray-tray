using System;
using System.IO;

namespace BssTray
{
    // Тексты для пользователя: коды ошибок Windows и SQLite превращаются в понятные фразы с подсказкой.
    // Имена типов исключений в интерфейс не попадают.
    internal static class Messages
    {
        internal const string Busy = "База v2rayN занята, повторите через несколько секунд.";

        // action — что пытались сделать, например «подключить VPN». Нужен только для общего текста.
        internal static string RasError(uint code, string action)
        {
            switch (code)
            {
                case 691:
                    return "Неверный логин или пароль. Проверьте их и подключитесь снова.";
                case 800:
                    return "Не удалось связаться с VPN-сервером. Проверьте интернет и адрес сервера в профиле.";
                case 809:
                    return "VPN-сервер не отвечает: соединение, скорее всего, блокирует брандмауэр, роутер (NAT) или провайдер. " +
                        "Для L2TP/IPsec должны быть открыты UDP-порты 500 и 4500.";
                case 868:
                    return "Не удалось найти VPN-сервер по имени. Проверьте адрес сервера и интернет.";
                case 720:
                    return "Windows не смогла настроить соединение с VPN-сервером. Проверьте тип VPN в профиле. " +
                        "Если ошибка повторяется, перезагрузите компьютер.";
                case 812:
                    return "Сервер не принял способ входа из профиля. Проверьте тип VPN и способ входа в профиле.";
                case 678:
                    return "VPN-сервер не отвечает. Проверьте адрес сервера и интернет.";
                case 718:
                    return "VPN-сервер не ответил вовремя. Повторите попытку чуть позже.";
                case 789:
                    return "Не удалось установить защищённое соединение L2TP/IPsec. Проверьте ключ или сертификат " +
                        "и откройте UDP-порты 500 и 4500.";
            }
            return "Windows не смогла " + action + ". Повторите попытку или проверьте параметры подключения. [код " + code + "]";
        }

        // Код SQLite может быть расширенным: младший байт — основной код.
        internal static string SqliteError(int code)
        {
            int primary = code & 0xFF;
            if (primary == 5 || primary == 6) return Busy;
            return "База v2rayN недоступна или её формат отличается. [SQLite " + code + "]";
        }

        // Для исключений, которые не несут готового текста. AppNotice уже написан для человека.
        internal static string Friendly(Exception ex)
        {
            if (ex is AppNotice) return ex.Message;
            var win32 = ex as System.ComponentModel.Win32Exception;
            if (win32 != null && win32.NativeErrorCode == 50)
                return "Windows не смогла запустить программу: для неё включён запуск от имени администратора. " +
                    "Снимите «Запускать от имени администратора» в свойствах v2rayN.exe.";
            if (win32 != null && win32.NativeErrorCode == 740)
                return "Для этого действия нужны права администратора. Запустите приложение от администратора " +
                    "или снимите «Запускать от имени администратора» в свойствах v2rayN.exe.";
            if (win32 != null && win32.NativeErrorCode == 1223)
                return "Действие отменено в окне Windows (UAC). Повторите и подтвердите запрос.";
            if (ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                win32 != null && win32.NativeErrorCode == 5)
                return "Windows отказал в доступе. Проверьте права на подключение и уровень прав v2rayN.";
            if (ex is IOException) return "Не удалось прочитать или записать файл. Проверьте, доступен ли он.";
            if (ex is TimeoutException) return "Операция не уложилась во время. Повторите попытку.";
            return "Действие не завершилось. Обновите состояние и повторите попытку.";
        }

        internal static string Plural(int number, string one, string few, string many)
        {
            int rest100 = Math.Abs(number) % 100, rest10 = rest100 % 10;
            if (rest100 >= 11 && rest100 <= 14) return many;
            if (rest10 == 1) return one;
            return rest10 >= 2 && rest10 <= 4 ? few : many;
        }
    }
}
