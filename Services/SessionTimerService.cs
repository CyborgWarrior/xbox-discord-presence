using System;
using XboxDiscordPresence.Models;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Resolves and persists true game session start timestamps (Windows Process.StartTime,
    /// Xbox Live TitleHub lastTimePlayed with 16-hour Quick Resume guard, or persisted local session).
    /// </summary>
    public static class SessionTimerService
    {
        public static readonly TimeSpan MaxLocalProcessAge = TimeSpan.FromHours(24);
        public static readonly TimeSpan MaxConsoleQuickResumeAge = TimeSpan.FromHours(16);

        public static (DateTime StartUtc, bool NeedsPersistence) ResolveSessionStart(
            XboxTitlePresence title,
            XboxGameLiveStats? liveStats,
            AppSettings settings,
            DateTime? utcNowOverride = null)
        {
            DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;
            var (savedTitleId, savedGameName, savedStartUtc) = settings.ReadLocked(s =>
                (s.LastSessionTitleId, s.LastSessionGameName, s.LastSessionStartUtc));

            DateTime? chosenStart = null;

            // 1. Local PC game process launch time (exact timestamp from Windows)
            if (title.SessionStartUtc.HasValue &&
                title.SessionStartUtc.Value <= nowUtc &&
                (nowUtc - title.SessionStartUtc.Value) <= MaxLocalProcessAge)
            {
                chosenStart = DateTime.SpecifyKind(title.SessionStartUtc.Value.ToUniversalTime(), DateTimeKind.Utc);
            }
            // 2. Xbox Live TitleHub titleHistory.lastTimePlayed (guarded against multi-day Quick Resume)
            else if (liveStats?.LastTimePlayedUtc != null &&
                     liveStats.LastTimePlayedUtc.Value <= nowUtc &&
                     (nowUtc - liveStats.LastTimePlayedUtc.Value) <= MaxConsoleQuickResumeAge)
            {
                chosenStart = DateTime.SpecifyKind(liveStats.LastTimePlayedUtc.Value.ToUniversalTime(), DateTimeKind.Utc);
            }
            // 3. Saved session start in xbox_rpc_settings.json so closing/reopening this app never resets the timer
            else if (savedStartUtc > DateTime.MinValue &&
                     (nowUtc - savedStartUtc) <= MaxConsoleQuickResumeAge &&
                     ((!string.IsNullOrWhiteSpace(title.TitleId) && string.Equals(savedTitleId, title.TitleId, StringComparison.OrdinalIgnoreCase)) ||
                      string.Equals(savedGameName, title.Name, StringComparison.OrdinalIgnoreCase)))
            {
                chosenStart = DateTime.SpecifyKind(savedStartUtc.ToUniversalTime(), DateTimeKind.Utc);
            }

            DateTime finalStart = chosenStart ?? nowUtc;

            bool needsSave =
                !string.Equals(savedTitleId, title.TitleId ?? "", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(savedGameName, title.Name ?? "", StringComparison.OrdinalIgnoreCase) ||
                Math.Abs((savedStartUtc - finalStart).TotalSeconds) > 5;

            return (finalStart, needsSave);
        }

        public static DateTime ResolveAndPersist(
            XboxTitlePresence title,
            XboxGameLiveStats? liveStats,
            AppSettings settings,
            SettingsService settingsService,
            bool persistSession = true)
        {
            var (finalStart, needsSave) = ResolveSessionStart(title, liveStats, settings);

            if (persistSession && needsSave)
            {
                settings.WithLock(s =>
                {
                    s.LastSessionTitleId = title.TitleId ?? "";
                    s.LastSessionGameName = title.Name ?? "";
                    s.LastSessionStartUtc = finalStart;
                });
                settingsService.EnqueueSave(settings);
            }

            return finalStart;
        }

        public static void ClearPersistedIfNeeded(AppSettings settings, SettingsService settingsService)
        {
            bool changed = false;
            settings.WithLock(s =>
            {
                if (!string.IsNullOrEmpty(s.LastSessionTitleId) ||
                    !string.IsNullOrEmpty(s.LastSessionGameName) ||
                    s.LastSessionStartUtc != DateTime.MinValue)
                {
                    s.LastSessionTitleId = "";
                    s.LastSessionGameName = "";
                    s.LastSessionStartUtc = DateTime.MinValue;
                    changed = true;
                }
            });

            if (changed)
            {
                settingsService.EnqueueSave(settings);
            }
        }
    }
}
