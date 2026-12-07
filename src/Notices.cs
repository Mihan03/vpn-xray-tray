using System;
using System.Collections.Generic;

namespace BssTray
{
    // Сообщение под карточками. Успех гаснет сам через 15 секунд, ошибка остаётся до следующего действия или перехода.
    internal sealed class NoticeSlot
    {
        internal static readonly TimeSpan SuccessLifetime = TimeSpan.FromSeconds(15);
        private string text;
        private bool error;
        private DateTime at;

        internal bool IsError { get { return error; } }
        internal string Text { get { return TextAt(DateTime.UtcNow); } }

        internal void Set(string value, bool isError) { Set(value, isError, DateTime.UtcNow); }

        internal void Set(string value, bool isError, DateTime now)
        {
            text = string.IsNullOrWhiteSpace(value) ? null : value;
            error = isError;
            at = now;
        }

        internal string TextAt(DateTime now)
        {
            return text != null && !(Expired(now)) ? text : null;
        }

        internal bool Expired(DateTime now)
        {
            return text != null && !error && now - at >= SuccessLifetime;
        }

        internal void Clear() { text = null; error = false; }

        // true, если сообщение только что погасло по времени и окно нужно перерисовать.
        internal bool Sweep(DateTime now)
        {
            if (!Expired(now)) return false;
            Clear();
            return true;
        }
    }

    internal enum Alert { RayFailing, VpnDropped, RayStopped }

    // Что известно после очередной проверки.
    internal struct CycleInfo
    {
        internal bool RayRunning;
        internal bool RayUnknown;
        internal bool RayFailing;
        internal string VpnKey;
        internal bool VpnKnown;
        internal bool VpnConnected;
        internal bool VpnConnecting;
        // Проверка запущена вручную (⟳, F5, меню): в счёт «3 неудачных проверок подряд» она не входит.
        internal bool Manual;
    }

    // Когда показывать всплывающие уведомления. Каждое — не чаще одного раза за эпизод;
    // эпизод заканчивается, когда условие исчезло.
    internal sealed class AlertTracker
    {
        internal const int FailLimit = 3;
        private int failStreak;
        private bool failFired;
        private string trackedVpn;
        private bool vpnWasConnected, vpnDropped, vpnDropFired, vpnByUser;
        private bool rayWasRunning, rayStopped, rayStopFired, rayByUser;

        internal int FailStreak { get { return failStreak; } }

        internal void Reset()
        {
            failStreak = 0;
            failFired = false;
            trackedVpn = null;
            vpnWasConnected = vpnDropped = vpnDropFired = vpnByUser = false;
            rayWasRunning = rayStopped = rayStopFired = rayByUser = false;
        }

        // Пользователь сам отключил VPN или выключил v2rayN из окна: это не сбой.
        internal void UserDisconnectedVpn() { vpnByUser = true; }
        internal void UserStoppedRay() { rayByUser = true; }

        private static bool Edge(ref bool fired, bool condition)
        {
            bool rise = condition && !fired;
            fired = condition;
            return rise;
        }

        internal List<Alert> Update(CycleInfo cycle)
        {
            var result = new List<Alert>();

            // Считаются только плановые проверки раз в 30 с. Ручная при сбое счёт не двигает, а исправный ответ его сбрасывает.
            if (!(cycle.RayRunning && cycle.RayFailing)) failStreak = 0;
            else if (!cycle.Manual) failStreak++;
            if (Edge(ref failFired, failStreak >= FailLimit)) result.Add(Alert.RayFailing);

            if (cycle.VpnKey != trackedVpn)
            {
                trackedVpn = cycle.VpnKey;
                vpnWasConnected = vpnDropped = vpnByUser = false;
            }
            if (cycle.VpnKnown)
            {
                if (cycle.VpnConnected)
                {
                    vpnWasConnected = true;
                    vpnDropped = false;
                    vpnByUser = false;
                }
                else if (!cycle.VpnConnecting && vpnWasConnected)
                {
                    vpnWasConnected = false;
                    vpnDropped = !vpnByUser;
                    vpnByUser = false;
                }
            }
            if (Edge(ref vpnDropFired, vpnDropped)) result.Add(Alert.VpnDropped);

            if (cycle.RayRunning)
            {
                rayWasRunning = true;
                rayStopped = false;
                rayByUser = false;
            }
            else if (!cycle.RayUnknown && rayWasRunning)
            {
                rayWasRunning = false;
                rayStopped = !rayByUser;
                rayByUser = false;
            }
            if (Edge(ref rayStopFired, rayStopped)) result.Add(Alert.RayStopped);
            return result;
        }
    }
}
