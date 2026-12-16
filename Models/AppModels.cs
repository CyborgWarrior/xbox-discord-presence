using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

namespace XboxDiscordPresence.Models
{
    public class AppSettings
    {
        private readonly object _syncRoot = new();

        public string Gamertag { get; set; } = "";
        public string Xuid { get; set; } = "";
        public string SelectedDevice { get; set; } = "Auto";
        public string ImageSourceMode { get; set; } = "Auto"; // Auto, XboxOfficial, LocalXboxCache, GamesListJson, SteamGridDB
        public int PollIntervalSeconds { get; set; } = 10;
        public string AutoTriggerGameFilter { get; set; } = "All"; // "All" or a specific TitleId
        public bool AdaptiveIdlePolling { get; set; } = true;
        public bool IgnoreMediaApps { get; set; } = false;
        public bool MinimizeToTray { get; set; } = true;
        public bool StartWithWindows { get; set; } = false;
        public bool EnableLocalPcDetection { get; set; } = true;
        public bool QuietMode { get; set; } = true;

        // Customizable Discord RPC Buttons (up to 2)
        // Modes: None, XboxStore, PublisherWebsite, XboxProfile, TrueAchievements, XboxClips, Custom
        public string Button1Mode { get; set; } = "XboxStore";
        public string Button1CustomLabel { get; set; } = "";
        public string Button1CustomUrl { get; set; } = "";
        public string Button2Mode { get; set; } = "None";
        public string Button2CustomLabel { get; set; } = "";
        public string Button2CustomUrl { get; set; } = "";

        // Live Xbox Stats Display Preferences (Third Line vs Hover Tooltip + Individual Stat Toggles)
        public string StatsDisplayPlacement { get; set; } = "HoverTooltip"; // ThirdLine, HoverTooltip, Both, None
        public bool StatShowPrimaryHeroStat { get; set; } = true;           // e.g. Story 47.5%
        public bool StatShowHoursPlayed { get; set; } = true;               // e.g. 60.2h played
        public bool StatShowAchievements { get; set; } = true;              // e.g. 100/1000G (7🏆)
        public bool StatShowDeviceName { get; set; } = false;               // e.g. Xbox Series X|S
        public bool StatShowExtraHeroStats { get; set; } = false;           // e.g. Discovered / Challenges %
        public bool StatShowLatestAchievement { get; set; } = false;        // e.g. Latest: ...

        public string DiscordClientId { get; set; } = "790361734622871592";
        public string SteamGridDbApiKey { get; set; } = "";

        // Direct Xbox Live OAuth / XSTS Tokens (encrypted on disk via Windows DPAPI)
        // Note: MSA OAuthAccessToken is intentionally NOT persisted — only OAuthRefreshToken & XstsToken are needed.
        public string OAuthRefreshToken { get; set; } = "";
        public string XstsToken { get; set; } = "";
        public string UserHash { get; set; } = "";
        public DateTime XstsExpiresAtUtc { get; set; } = DateTime.MinValue;

        // Persisted active session start timestamp so closing/reopening this app does not reset elapsed time
        public string LastSessionTitleId { get; set; } = "";
        public string LastSessionGameName { get; set; } = "";
        public DateTime LastSessionStartUtc { get; set; } = DateTime.MinValue;

        // Raw DPAPI blobs preserved in memory if CryptUnprotectData failed on Load() so routine UI
        // preference saves cannot silently wipe encrypted credentials on disk until explicitly replaced/cleared.
        [JsonIgnore]
        internal string PreservedUnreadableRefreshTokenBlob { get; set; } = "";
        [JsonIgnore]
        internal string PreservedUnreadableXstsTokenBlob { get; set; } = "";
        [JsonIgnore]
        internal string PreservedUnreadableSgdbApiKeyBlob { get; set; } = "";

        [JsonIgnore]
        public bool HasPreservedUnreadableCredentials => ReadLocked(s =>
            !string.IsNullOrEmpty(s.PreservedUnreadableRefreshTokenBlob) ||
            !string.IsNullOrEmpty(s.PreservedUnreadableXstsTokenBlob) ||
            !string.IsNullOrEmpty(s.PreservedUnreadableSgdbApiKeyBlob));

        public void ClearPreservedUnreadableCredentials()
        {
            WithLock(s =>
            {
                s.PreservedUnreadableRefreshTokenBlob = "";
                s.PreservedUnreadableXstsTokenBlob = "";
                s.PreservedUnreadableSgdbApiKeyBlob = "";
            });
        }

        public void WithLock(Action<AppSettings> mutation)
        {
            lock (_syncRoot)
            {
                mutation(this);
            }
        }

        public T ReadLocked<T>(Func<AppSettings, T> reader)
        {
            lock (_syncRoot)
            {
                return reader(this);
            }
        }

        public AppSettings Clone()
        {
            lock (_syncRoot)
            {
                return new AppSettings
                {
                    Gamertag = Gamertag,
                    Xuid = Xuid,
                    SelectedDevice = SelectedDevice,
                    ImageSourceMode = ImageSourceMode,
                    PollIntervalSeconds = PollIntervalSeconds,
                    AutoTriggerGameFilter = AutoTriggerGameFilter,
                    AdaptiveIdlePolling = AdaptiveIdlePolling,
                    IgnoreMediaApps = IgnoreMediaApps,
                    MinimizeToTray = MinimizeToTray,
                    StartWithWindows = StartWithWindows,
                    EnableLocalPcDetection = EnableLocalPcDetection,
                    QuietMode = QuietMode,
                    Button1Mode = Button1Mode,
                    Button1CustomLabel = Button1CustomLabel,
                    Button1CustomUrl = Button1CustomUrl,
                    Button2Mode = Button2Mode,
                    Button2CustomLabel = Button2CustomLabel,
                    Button2CustomUrl = Button2CustomUrl,
                    StatsDisplayPlacement = StatsDisplayPlacement,
                    StatShowPrimaryHeroStat = StatShowPrimaryHeroStat,
                    StatShowHoursPlayed = StatShowHoursPlayed,
                    StatShowAchievements = StatShowAchievements,
                    StatShowDeviceName = StatShowDeviceName,
                    StatShowExtraHeroStats = StatShowExtraHeroStats,
                    StatShowLatestAchievement = StatShowLatestAchievement,
                    DiscordClientId = DiscordClientId,
                    SteamGridDbApiKey = SteamGridDbApiKey,
                    OAuthRefreshToken = OAuthRefreshToken,
                    XstsToken = XstsToken,
                    UserHash = UserHash,
                    XstsExpiresAtUtc = XstsExpiresAtUtc,
                    LastSessionTitleId = LastSessionTitleId,
                    LastSessionGameName = LastSessionGameName,
                    LastSessionStartUtc = LastSessionStartUtc,
                    PreservedUnreadableRefreshTokenBlob = PreservedUnreadableRefreshTokenBlob,
                    PreservedUnreadableXstsTokenBlob = PreservedUnreadableXstsTokenBlob,
                    PreservedUnreadableSgdbApiKeyBlob = PreservedUnreadableSgdbApiKeyBlob
                };
            }
        }
    }

    public enum AuthCheckStatus
    {
        Authenticated,
        NotSignedIn,
        InvalidGrant,
        TransientFailure
    }

    public sealed class AuthCheckResult
    {
        public AuthCheckStatus Status { get; init; }
        public string? ErrorSummary { get; init; }
        public TimeSpan? RetryAfter { get; init; }

        public bool IsAuthenticated => Status == AuthCheckStatus.Authenticated;

        public static AuthCheckResult Ok() => new() { Status = AuthCheckStatus.Authenticated };

        public static AuthCheckResult SignedOut() => new() { Status = AuthCheckStatus.NotSignedIn };

        public static AuthCheckResult Rejected(string summary) =>
            new() { Status = AuthCheckStatus.InvalidGrant, ErrorSummary = summary };

        public static AuthCheckResult Transient(string summary, TimeSpan? retryAfter = null) =>
            new() { Status = AuthCheckStatus.TransientFailure, ErrorSummary = summary, RetryAfter = retryAfter };
    }

    public enum PresenceFetchStatus
    {
        Success,
        Unauthorized,
        RateLimited,
        TransientError
    }

    public sealed class PresenceFetchResult
    {
        public PresenceFetchStatus Status { get; init; }
        public XboxUserPresenceResult? Presence { get; init; }
        public int? HttpStatusCode { get; init; }
        public TimeSpan? RetryAfter { get; init; }
        public string? ErrorSummary { get; init; }

        public static PresenceFetchResult Ok(XboxUserPresenceResult presence) =>
            new() { Status = PresenceFetchStatus.Success, Presence = presence, HttpStatusCode = 200 };

        public static PresenceFetchResult Fail(PresenceFetchStatus status, int? statusCode = null, TimeSpan? retryAfter = null, string? summary = null) =>
            new() { Status = status, HttpStatusCode = statusCode, RetryAfter = retryAfter, ErrorSummary = summary };
    }

    public class LocalXboxCacheSummary
    {
        public bool FoundDatabase { get; set; }
        public string DetectedGamertag { get; set; } = "";
        public string DetectedXuid { get; set; } = "";
        public Dictionary<string, CachedTitleRecord> TitlesById { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, CachedTitleRecord> TitlesByName { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public class CachedTitleRecord
    {
        public string TitleId { get; set; } = "";
        public string Name { get; set; } = "";
        public string DisplayImageUrl { get; set; } = "";
    }

    public class XboxProfileInfo
    {
        public string Xuid { get; set; } = "";
        public string Gamertag { get; set; } = "";
        public string GamerpicUrl { get; set; } = "";
        public string Gamerscore { get; set; } = "0";
        public string PrimaryColor { get; set; } = "#107C10";
    }

    public class XboxUserPresenceResult
    {
        public string Xuid { get; set; } = "";
        public string State { get; set; } = "Offline"; // Online, Offline, Away
        public List<XboxDevicePresence> Devices { get; set; } = new();
    }

    public class XboxDevicePresence
    {
        public string DeviceType { get; set; } = ""; // Scarlett, XboxOne, Xbox360, WindowsOneCore, Web, iOS, Android
        public string FriendlyName => FormatDeviceName(DeviceType);
        public string DiscordSmallImageKey => GetDiscordDeviceKey(DeviceType);
        public string DiscordSmallImageUrl => GetDiscordDeviceIconUrl(DeviceType);
        public List<XboxTitlePresence> Titles { get; set; } = new();

        public static string FormatDeviceName(string type) => type switch
        {
            "Scarlett" => "Xbox Series X|S",
            "XboxOne" => "Xbox One",
            "Xbox360" => "Xbox 360",
            "WindowsOneCore" or "PC" => "Windows",
            "Web" => "Cloud Gaming",
            "iOS" => "iOS",
            "Android" => "Android",
            _ => string.IsNullOrWhiteSpace(type) ? "Xbox Series X|S" : type
        };

        public static string GetDiscordDeviceKey(string type) => type switch
        {
            "Scarlett" => "xbox_series",
            "XboxOne" => "xbox_one",
            "Xbox360" => "xbox_360",
            "WindowsOneCore" or "PC" => "windows_10",
            "Web" => "cloud_gaming",
            "iOS" => "ios",
            "Android" => "android",
            _ => "xbox_series"
        };

        public static string GetDiscordDeviceIconUrl(string type) => type switch
        {
            "Scarlett" => "https://cdn.discordapp.com/app-assets/790361734622871592/1147226421681475777.png",
            "XboxOne" => "https://cdn.discordapp.com/app-assets/790361734622871592/793190619409022986.png",
            "Xbox360" => "https://cdn.discordapp.com/app-assets/790361734622871592/836603425420083250.png",
            "WindowsOneCore" or "PC" => "https://cdn.discordapp.com/app-assets/790361734622871592/806232936508555266.png",
            "Web" => "https://cdn.discordapp.com/app-assets/790361734622871592/1495874369010798683.png",
            "iOS" => "https://cdn.discordapp.com/app-assets/790361734622871592/834442494212571177.png",
            "Android" => "https://cdn.discordapp.com/app-assets/790361734622871592/800090623658819604.png",
            _ => "https://cdn.discordapp.com/app-assets/790361734622871592/1147226421681475777.png"
        };
    }

    public class XboxTitlePresence
    {
        public string TitleId { get; set; } = "";
        public string Name { get; set; } = "";
        public string State { get; set; } = "Active"; // Active, Inactive
        public string Placement { get; set; } = "Full"; // Full, Background, Fill
        public string RichPresence { get; set; } = "";
        public DateTime? SessionStartUtc { get; set; }
    }

    public class ResolvedGameArtwork
    {
        public string TitleName { get; set; } = "";
        public string IconUrl { get; set; } = "xbox_one";
        public string BackgroundUrl { get; set; } = "";
        public string WebsiteUrl { get; set; } = "";
        public string StoreUrl { get; set; } = "";
        public string PublisherUrl { get; set; } = "";
        public int ActivityType { get; set; } = 1; // 1 = Playing, 2 = Watching, 3 = Using
        public string SourceName { get; set; } = "Default";
    }

    public class XboxHeroStat
    {
        public string DisplayName { get; set; } = "";
        public string RawValue { get; set; } = "";
        public string DisplayFormat { get; set; } = ""; // Percentage, Integer, Double, etc.

        public string FormatCompact()
        {
            if (string.IsNullOrWhiteSpace(RawValue))
                return "";

            string label = ShortenLabel(DisplayName);
            if (string.Equals(DisplayFormat, "Percentage", StringComparison.OrdinalIgnoreCase) &&
                double.TryParse(RawValue, NumberStyles.Any, CultureInfo.InvariantCulture, out double pct))
            {
                return $"{label} {pct:0.#}%";
            }

            if (double.TryParse(RawValue, NumberStyles.Any, CultureInfo.InvariantCulture, out double num))
            {
                string numStr = Math.Abs(num - Math.Round(num)) < 0.01 ? $"{num:N0}" : $"{num:0.#}";
                return $"{label}: {numStr}";
            }

            return $"{label}: {RawValue}";
        }

        private static string ShortenLabel(string displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName))
                return "Progress";
            if (displayName.Equals("Story Completed", StringComparison.OrdinalIgnoreCase))
                return "Story";
            if (displayName.Equals("Challenges Completed", StringComparison.OrdinalIgnoreCase))
                return "Challenges";
            if (displayName.Contains("Discovered", StringComparison.OrdinalIgnoreCase) && displayName.Length > 20)
                return "Discovered";
            return displayName;
        }
    }

    public class XboxGameLiveStats
    {
        public int MinutesPlayed { get; set; }
        public int CurrentAchievements { get; set; }
        public int CurrentGamerscore { get; set; }
        public int TotalGamerscore { get; set; }
        public string LatestAchievementName { get; set; } = "";
        public string LatestAchievementGamerscore { get; set; } = "";
        public DateTime? LastTimePlayedUtc { get; set; }
        public List<XboxHeroStat> HeroStats { get; set; } = new();
        public DateTime FetchedAtUtc { get; set; } = DateTime.UtcNow;
        public bool FetchedTitleHub { get; set; }
        public bool FetchedUserStats { get; set; }
        public bool FetchedLatestAchievement { get; set; }

        public XboxGameLiveStats DeepCopy() => new()
        {
            MinutesPlayed = MinutesPlayed,
            CurrentAchievements = CurrentAchievements,
            CurrentGamerscore = CurrentGamerscore,
            TotalGamerscore = TotalGamerscore,
            LatestAchievementName = LatestAchievementName,
            LatestAchievementGamerscore = LatestAchievementGamerscore,
            LastTimePlayedUtc = LastTimePlayedUtc,
            HeroStats = HeroStats.Select(h => new XboxHeroStat
            {
                DisplayName = h.DisplayName,
                RawValue = h.RawValue,
                DisplayFormat = h.DisplayFormat
            }).ToList(),
            FetchedAtUtc = FetchedAtUtc,
            FetchedTitleHub = FetchedTitleHub,
            FetchedUserStats = FetchedUserStats,
            FetchedLatestAchievement = FetchedLatestAchievement
        };

        public string FormatHoursPlayed()
        {
            if (MinutesPlayed <= 0)
                return "";
            if (MinutesPlayed < 60)
                return $"{MinutesPlayed}m played";
            double hours = MinutesPlayed / 60.0;
            return hours >= 100 ? $"{hours:0}h played" : $"{hours:0.#}h played";
        }
    }
}
