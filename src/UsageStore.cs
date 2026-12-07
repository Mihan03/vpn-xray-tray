using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace BssTray
{
    internal sealed class UsageEntry
    {
        public long Seconds { get; set; }
        public double Score { get; set; }
        public string LastUtc { get; set; }
    }

    // Учёт времени стабильной работы профилей v2rayN в отдельном файле usage.json (не трогает settings.json).
    // Для фильтра «Частые» и сортировки «По времени»: с защитой от сна ПК (потолок 90 с/тик) и полураспадом 14 дней.
    internal sealed class UsageStore
    {
        internal const long MinFrequentSeconds = 60;
        internal const double MaxTickSeconds = 90.0;
        internal const double HalfLifeDays = 14.0;
        private static readonly TimeSpan SaveInterval = TimeSpan.FromMinutes(3);

        private readonly string file;
        private readonly Dictionary<string, UsageEntry> items = new Dictionary<string, UsageEntry>(StringComparer.Ordinal);
        private string lastProfileId;
        private DateTime lastTickUtc;
        private DateTime lastSavedUtc;
        private bool dirty;

        internal UsageStore(string root, bool load = true)
        {
            file = Path.Combine(root, "usage.json");
            if (load) Load();
        }

        private void Load()
        {
            if (!File.Exists(file)) return;
            try
            {
                var loaded = Json.Read<Dictionary<string, UsageEntry>>(AtomicFile.Read(file));
                if (loaded == null) return;
                foreach (var kv in loaded)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null || kv.Value.Seconds <= 0) continue;
                    items[kv.Key] = kv.Value;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }

        internal void ResetSession()
        {
            lastProfileId = null;
            lastTickUtc = default(DateTime);
        }

        internal void RecordTick(string profileId, DateTime utcNow)
        {
            if (string.IsNullOrEmpty(profileId))
            {
                ResetSession();
                return;
            }
            if (lastProfileId == profileId && lastTickUtc != default(DateTime))
            {
                double elapsed = (utcNow - lastTickUtc).TotalSeconds;
                if (elapsed > 0)
                    AddDuration(profileId, Math.Min(MaxTickSeconds, elapsed), utcNow);
            }
            lastProfileId = profileId;
            lastTickUtc = utcNow;
        }

        internal void AddDuration(string profileId, double seconds, DateTime utcNow)
        {
            if (string.IsNullOrEmpty(profileId) || seconds <= 0) return;
            UsageEntry entry;
            if (!items.TryGetValue(profileId, out entry))
                items[profileId] = entry = new UsageEntry();
            entry.Score = EffectiveScore(entry, utcNow) + seconds;
            entry.Seconds += (long)Math.Round(seconds);
            entry.LastUtc = utcNow.ToString("o", CultureInfo.InvariantCulture);
            dirty = true;
        }

        internal void Get(string profileId, DateTime utcNow, out long seconds, out double score)
        {
            UsageEntry entry;
            if (string.IsNullOrEmpty(profileId) || !items.TryGetValue(profileId, out entry))
            {
                seconds = 0;
                score = 0;
                return;
            }
            seconds = entry.Seconds;
            score = EffectiveScore(entry, utcNow);
        }

        internal static double EffectiveScore(UsageEntry entry, DateTime utcNow)
        {
            if (entry == null || entry.Score <= 0) return 0;
            DateTime last;
            if (string.IsNullOrEmpty(entry.LastUtc) ||
                !DateTime.TryParse(entry.LastUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out last))
                return entry.Score;
            double days = Math.Max(0, (utcNow - last.ToUniversalTime()).TotalDays);
            if (days <= 0) return entry.Score;
            return entry.Score * Math.Pow(0.5, days / HalfLifeDays);
        }

        internal void Flush(bool force, DateTime? nowUtc = null)
        {
            if (!dirty) return;
            DateTime now = nowUtc ?? DateTime.UtcNow;
            if (!force && lastSavedUtc != default(DateTime) && now - lastSavedUtc < SaveInterval) return;
            try
            {
                AtomicFile.Write(file, Json.Write(items));
                dirty = false;
                lastSavedUtc = now;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static string FormatDuration(long seconds)
        {
            if (seconds < MinFrequentSeconds) return "";
            long minutes = seconds / 60;
            if (minutes < 60) return minutes + " м";
            long hours = minutes / 60;
            return hours + " ч";
        }
    }
}
