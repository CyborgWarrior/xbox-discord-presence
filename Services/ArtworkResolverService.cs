using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XboxDiscordPresence.Models;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Resolves game icons, hero backgrounds, activity types (Playing/Watching/Using), and store links from:
    /// 1. Public Microsoft Store DisplayCatalog API
    /// 2. Local Windows Xbox App SQLite Cache (AsyncCache.db)
    /// 3. Community Games List.json
    /// 4. SteamGridDB API (with Ignore List.json cleanup)
    /// Enforces bounded TTL caching so transient failures never become permanent negative/partial cache entries.
    /// </summary>
    public sealed class ArtworkResolverService : IDisposable
    {
        private const int MaxArtworkCacheEntries = 128;
        internal static readonly TimeSpan ArtworkSuccessTtl = TimeSpan.FromHours(6);
        internal static readonly TimeSpan TransientFallbackTtl = TimeSpan.FromSeconds(60);
        internal static readonly TimeSpan RemoteListTtl = TimeSpan.FromHours(6);
        internal static readonly TimeSpan RemoteListFailureCooldown = TimeSpan.FromMinutes(3);

        // Verified immutable commit SHA for community Games List.json & Ignore List.json (never track mutable 'main').
        // Bump deliberately when adopting vetted community list updates at release time.
        internal const string CommunityListsPinnedCommitSha = "fc8029164c6e2504e999d7dafb2128f5b4e29f49";
        internal static readonly string GamesListJsonUrl =
            $"https://raw.githubusercontent.com/MrCoolAndroid/Xbox-Rich-Presence-Discord/{CommunityListsPinnedCommitSha}/Games%20List.json";
        internal static readonly string IgnoreListJsonUrl =
            $"https://raw.githubusercontent.com/MrCoolAndroid/Xbox-Rich-Presence-Discord/{CommunityListsPinnedCommitSha}/Ignore%20List.json";

        private sealed record CachedArtworkEntry(ResolvedGameArtwork Artwork, DateTime CachedAtUtc, bool IsTransientDegraded);

        private static readonly string[] VideoApps =
        {
            "Netflix", "YouTube", "Twitch", "Disney+", "Prime Video", "Amazon Prime",
            "Crunchyroll", "Hulu", "Max", "Apple TV", "Plex", "Paramount+", "Peacock",
            "Movies & TV", "Blu-ray Player", "Media Player", "VLC"
        };

        private static readonly string[] UtilityApps =
        {
            "Microsoft Edge", "Spotify", "Settings", "Microsoft Store",
            "Xbox Accessories", "Dolby Access"
        };

        private readonly LocalXboxAppReader _localReader;
        private readonly HttpClient _http;
        private readonly TimeProvider _timeProvider;
        private readonly ConcurrentDictionary<string, CachedArtworkEntry> _artworkCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _gamesListLock = new(1, 1);
        private readonly SemaphoreSlim _ignoreListLock = new(1, 1);
        private readonly object _disposeLock = new();

        private Dictionary<string, ResolvedGameArtwork>? _parsedGamesList;
        private DateTime _gamesListLoadedUtc = DateTime.MinValue;
        private DateTime _gamesListLastFailedUtc = DateTime.MinValue;
        private Dictionary<string, List<string>>? _parsedIgnoreList;
        private DateTime _ignoreListLoadedUtc = DateTime.MinValue;
        private DateTime _ignoreListLastFailedUtc = DateTime.MinValue;
        private int _activeListLockUsers;
        private volatile bool _disposed;
        private bool _primitivesDisposed;

        public ArtworkResolverService(LocalXboxAppReader localReader, HttpClient? httpClient = null, TimeProvider? timeProvider = null)
        {
            _localReader = localReader;
            _http = httpClient ?? SharedHttp.Client;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

        public static bool IsMediaOrUtilityApp(string titleName) => DetermineDefaultActivityType(titleName) != 1;

        public static int DetermineDefaultActivityType(string titleName)
        {
            if (string.IsNullOrWhiteSpace(titleName))
                return 1;

            if (MatchesKeywordList(titleName, VideoApps))
                return 2; // Watching

            if (MatchesKeywordList(titleName, UtilityApps))
                return 3; // Using

            return 1; // Playing
        }

        private static bool MatchesKeywordList(string titleName, string[] keywords)
        {
            foreach (string keyword in keywords)
            {
                if (string.Equals(titleName, keyword, StringComparison.OrdinalIgnoreCase) ||
                    (keyword.Length > 3 && ContainsWholeWord(titleName, keyword)))
                {
                    return true;
                }
            }
            return false;
        }

        // A plain substring test classed games such as "Complex" as the video app "Plex"
        private static bool ContainsWholeWord(string text, string word)
        {
            for (int i = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
                 i >= 0;
                 i = text.IndexOf(word, i + 1, StringComparison.OrdinalIgnoreCase))
            {
                int end = i + word.Length;
                if ((i == 0 || !char.IsLetterOrDigit(text[i - 1])) &&
                    (end == text.Length || !char.IsLetterOrDigit(text[end])))
                {
                    return true;
                }
            }
            return false;
        }

        internal static string ComputeApiKeyFingerprint(string? apiKey)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                return "none";

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(apiKey.Trim()));
            return Convert.ToHexString(hash.AsSpan(0, 8));
        }

        public async Task<ResolvedGameArtwork> ResolveArtworkAsync(
            string titleId,
            string titleName,
            AppSettings settings,
            CancellationToken cancellationToken = default)
        {
            var (mode, sgdbApiKey) = settings.ReadLocked(s => (s.ImageSourceMode ?? "Auto", s.SteamGridDbApiKey ?? ""));
            string cleanName = LocalXboxAppReader.CleanTitleName(titleName);
            string sgdbFingerprint = (mode == "SteamGridDB" || mode == "Auto")
                ? ComputeApiKeyFingerprint(sgdbApiKey)
                : "na";
            string cacheKey = $"{mode}|{sgdbFingerprint}|{titleId}|{cleanName}";

            if (_artworkCache.TryGetValue(cacheKey, out var cached))
            {
                TimeSpan ttl = cached.IsTransientDegraded ? TransientFallbackTtl : ArtworkSuccessTtl;
                if ((UtcNow - cached.CachedAtUtc) < ttl)
                    return cached.Artwork;
            }

            var result = new ResolvedGameArtwork
            {
                TitleName = titleName,
                IconUrl = "xbox_one",
                ActivityType = DetermineDefaultActivityType(titleName),
                SourceName = "Default Xbox Icon"
            };

            if (string.Equals(titleName, "Home", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(titleName, "Xbox 360 Dashboard", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(titleName, "Xbox Dashboard", StringComparison.OrdinalIgnoreCase))
            {
                StoreCacheEntry(cacheKey, result, isTransientDegraded: false);
                return result;
            }

            bool hadTransientNetworkError = false;
            bool servedStaleRemoteList = false;

            // 1. Official Microsoft Store DisplayCatalog API (by TitleID)
            if ((mode == "Auto" || mode == "XboxOfficial") && !string.IsNullOrWhiteSpace(titleId))
            {
                var (storeArt, failed) = await TryGetFromMicrosoftStoreCatalogAsync(titleId, cancellationToken).ConfigureAwait(false);
                if (failed) hadTransientNetworkError = true;
                if (storeArt != null)
                {
                    MergeArtwork(result, storeArt, "Microsoft Store Official API");
                }
            }

            bool HasCompleteArtwork() =>
                result.IconUrl != "xbox_one" &&
                !string.IsNullOrWhiteSpace(result.IconUrl) &&
                !string.IsNullOrWhiteSpace(result.BackgroundUrl);

            // 2. Local Windows Xbox App Cache (AsyncCache.db — instant, 0 network)
            if (mode == "LocalXboxCache" || (mode == "Auto" && !HasCompleteArtwork()))
            {
                // SQLite read: keep it off the caller's (UI) thread
                var localArt = await Task.Run(() => TryGetFromLocalXboxCache(titleId, titleName), cancellationToken).ConfigureAwait(false);
                if (localArt != null)
                {
                    MergeArtwork(result, localArt, "Local Windows Xbox App Cache");
                }
            }

            // 3. Community Games List.json (only fetched if still missing artwork or explicitly selected)
            if (mode == "GamesListJson" || (mode == "Auto" && !HasCompleteArtwork()))
            {
                var (communityArt, failed) = await TryGetFromGamesListJsonAsync(cleanName, cancellationToken).ConfigureAwait(false);
                if (failed) hadTransientNetworkError = true;
                if (communityArt != null)
                {
                    if (failed) servedStaleRemoteList = true;
                    MergeArtwork(result, communityArt, "Games List.json (Community)");
                }
            }

            // 4. SteamGridDB API (only fetched if API key is provided and still missing artwork or explicitly selected)
            if (!string.IsNullOrWhiteSpace(sgdbApiKey) &&
                (mode == "SteamGridDB" || (mode == "Auto" && !HasCompleteArtwork())))
            {
                var (sgdbArt, failed) = await TryGetFromSteamGridDbAsync(cleanName, sgdbApiKey, cancellationToken).ConfigureAwait(false);
                if (failed) hadTransientNetworkError = true;
                if (sgdbArt != null)
                {
                    MergeArtwork(result, sgdbArt, "SteamGridDB");
                }
            }

            // Ensure Discord Rich Presence 256-byte limit on LargeImageKey
            if (string.IsNullOrWhiteSpace(result.IconUrl) || Encoding.UTF8.GetByteCount(result.IconUrl) >= 256)
            {
                result.IconUrl = "xbox_one";
            }

            // Mark degraded whenever ANY transient network error prevented fresh resolution
            // (including Store outage falling back to partial local icon or stale Games List fallback!)
            bool missingStoreLinksWhenExpected = (mode == "Auto" || mode == "XboxOfficial") &&
                                                 !string.IsNullOrWhiteSpace(titleId) &&
                                                 string.IsNullOrWhiteSpace(result.StoreUrl);
            bool isTransientDegraded = hadTransientNetworkError &&
                                       (result.IconUrl == "xbox_one" || !HasCompleteArtwork() || missingStoreLinksWhenExpected || servedStaleRemoteList);

            StoreCacheEntry(cacheKey, result, isTransientDegraded);
            return result;
        }

        public void ClearCache()
        {
            _artworkCache.Clear();
            _parsedGamesList = null;
            _gamesListLoadedUtc = DateTime.MinValue;
            _gamesListLastFailedUtc = DateTime.MinValue;
            _parsedIgnoreList = null;
            _ignoreListLoadedUtc = DateTime.MinValue;
            _ignoreListLastFailedUtc = DateTime.MinValue;
        }

        private void StoreCacheEntry(string cacheKey, ResolvedGameArtwork artwork, bool isTransientDegraded)
        {
            if (_artworkCache.Count >= MaxArtworkCacheEntries)
            {
                var oldest = _artworkCache.OrderBy(kv => kv.Value.CachedAtUtc).FirstOrDefault();
                if (!string.IsNullOrEmpty(oldest.Key))
                    _artworkCache.TryRemove(oldest.Key, out _);
            }

            _artworkCache[cacheKey] = new CachedArtworkEntry(artwork, UtcNow, isTransientDegraded);
        }

        private static void MergeArtwork(ResolvedGameArtwork target, ResolvedGameArtwork candidate, string sourceLabel)
        {
            if ((string.IsNullOrWhiteSpace(target.TitleName) || target.TitleName.StartsWith("Xbox Title ", StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrWhiteSpace(candidate.TitleName))
            {
                target.TitleName = candidate.TitleName;
            }

            bool updatedIcon = false;
            if ((target.IconUrl == "xbox_one" || string.IsNullOrWhiteSpace(target.IconUrl)) &&
                !string.IsNullOrWhiteSpace(candidate.IconUrl) &&
                candidate.IconUrl != "xbox_one" &&
                Encoding.UTF8.GetByteCount(candidate.IconUrl) < 256)
            {
                target.IconUrl = candidate.IconUrl;
                updatedIcon = true;
            }

            if (string.IsNullOrWhiteSpace(target.BackgroundUrl) && !string.IsNullOrWhiteSpace(candidate.BackgroundUrl))
                target.BackgroundUrl = candidate.BackgroundUrl;

            if (string.IsNullOrWhiteSpace(target.WebsiteUrl) && !string.IsNullOrWhiteSpace(candidate.WebsiteUrl))
                target.WebsiteUrl = candidate.WebsiteUrl;

            if (string.IsNullOrWhiteSpace(target.StoreUrl) && !string.IsNullOrWhiteSpace(candidate.StoreUrl))
                target.StoreUrl = candidate.StoreUrl;

            if (string.IsNullOrWhiteSpace(target.PublisherUrl) && !string.IsNullOrWhiteSpace(candidate.PublisherUrl))
                target.PublisherUrl = candidate.PublisherUrl;

            if (candidate.ActivityType != 1 && target.ActivityType == 1)
                target.ActivityType = candidate.ActivityType;

            if (updatedIcon)
                target.SourceName = sourceLabel;
        }

        private ResolvedGameArtwork? TryGetFromLocalXboxCache(string titleId, string titleName)
        {
            var summary = _localReader.ReadLocalXboxCache();
            CachedTitleRecord? rec = null;

            if (!string.IsNullOrWhiteSpace(titleId) && summary.TitlesById.TryGetValue(titleId, out var byId))
            {
                rec = byId;
            }
            else if (!string.IsNullOrWhiteSpace(titleName))
            {
                string clean = LocalXboxAppReader.CleanTitleName(titleName);
                if (!summary.TitlesByName.TryGetValue(clean, out rec))
                {
                    summary.TitlesByName.TryGetValue(titleName, out rec);
                }
            }

            if (rec == null || string.IsNullOrWhiteSpace(rec.DisplayImageUrl))
                return null;

            string iconUrl = NormalizeHttpsUrl(rec.DisplayImageUrl);
            if (string.IsNullOrEmpty(iconUrl) || Encoding.UTF8.GetByteCount(iconUrl) >= 256)
                return null;

            return new ResolvedGameArtwork
            {
                TitleName = rec.Name,
                IconUrl = iconUrl,
                BackgroundUrl = iconUrl,
                ActivityType = DetermineDefaultActivityType(rec.Name),
                SourceName = "Local Windows Xbox App Cache"
            };
        }

        /// <summary>
        /// Queries Microsoft's public DisplayCatalog API directly by XboxTitleId for official cover art, hero banners, and store links.
        /// Intentionally uses market=US&languages=en-US so resolved ProductTitle values match Discord's English detectable catalog.
        /// </summary>
        private async Task<(ResolvedGameArtwork? Artwork, bool TransientError)> TryGetFromMicrosoftStoreCatalogAsync(
            string titleId,
            CancellationToken cancellationToken)
        {
            try
            {
                string url = $"https://displaycatalog.mp.microsoft.com/v7.0/products/lookup?top=25&alternateId=XboxTitleId&Value={Uri.EscapeDataString(titleId)}&market=US&languages=en-US&fieldsTemplate=details";

                string json = await SharedHttp.GetStringWithLimitAsync(
                    _http,
                    url,
                    SharedHttp.MaxJsonBytes,
                    SharedHttp.ApiTimeout,
                    cancellationToken).ConfigureAwait(false);

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (!root.TryGetProperty("Products", out var products) || products.GetArrayLength() == 0)
                    return (null, false);

                var product = products[0];
                string productId = product.TryGetProperty("ProductId", out var pidProp) ? (pidProp.GetString() ?? "") : "";
                string productFamily = product.TryGetProperty("ProductFamily", out var pfProp) ? (pfProp.GetString() ?? "Games") : "Games";

                int activityType = productFamily.Equals("Apps", StringComparison.OrdinalIgnoreCase) ? 3 : 1;
                string? boxArt = null;
                string? fallbackSquare = null;
                string? heroArt = null;
                string? website = null;
                string? productTitle = null;

                if (product.TryGetProperty("LocalizedProperties", out var locProps) && locProps.GetArrayLength() > 0)
                {
                    foreach (var loc in locProps.EnumerateArray())
                    {
                        if (loc.TryGetProperty("ProductTitle", out var pt) && !string.IsNullOrWhiteSpace(pt.GetString()))
                            productTitle = pt.GetString();

                        if (loc.TryGetProperty("PublisherWebsiteUri", out var pw) && !string.IsNullOrWhiteSpace(pw.GetString()))
                        {
                            string normSite = NormalizeHttpsUrl(pw.GetString()!);
                            if (!string.IsNullOrWhiteSpace(normSite))
                                website = normSite;
                        }

                        if (loc.TryGetProperty("Images", out var images) && images.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var img in images.EnumerateArray())
                            {
                                string purpose = img.TryGetProperty("ImagePurpose", out var ip) ? (ip.GetString() ?? "") : "";
                                string uri = img.TryGetProperty("Uri", out var u) ? NormalizeHttpsUrl(u.GetString() ?? "") : "";
                                int w = img.TryGetProperty("Width", out var wp) && wp.ValueKind == JsonValueKind.Number && wp.TryGetInt32(out int wi) ? wi : 0;
                                int h = img.TryGetProperty("Height", out var hp) && hp.ValueKind == JsonValueKind.Number && hp.TryGetInt32(out int hi) ? hi : 0;

                                if (string.IsNullOrWhiteSpace(uri))
                                    continue;

                                if (purpose == "BoxArt" && Encoding.UTF8.GetByteCount(uri) < 256)
                                    boxArt = uri;
                                else if (purpose == "SuperHeroArt" || purpose == "TitledHeroArt")
                                    heroArt ??= uri;
                                else if ((purpose == "AppIconSquareArt" || purpose == "Icon" || purpose == "Tile") &&
                                         w >= 300 && h >= 300 && Encoding.UTF8.GetByteCount(uri) < 256)
                                    fallbackSquare ??= uri;
                            }
                        }
                    }
                }

                string storeUrl = !string.IsNullOrWhiteSpace(productId)
                    ? $"https://www.xbox.com/games/store/-/{productId}"
                    : "";
                string publisherUrl = website ?? "";
                string defaultWebsite = !string.IsNullOrWhiteSpace(storeUrl) ? storeUrl : publisherUrl;

                string chosenIcon = boxArt ?? fallbackSquare ?? "xbox_one";
                return (new ResolvedGameArtwork
                {
                    TitleName = productTitle ?? "",
                    IconUrl = chosenIcon,
                    BackgroundUrl = heroArt ?? chosenIcon,
                    WebsiteUrl = defaultWebsite,
                    StoreUrl = storeUrl,
                    PublisherUrl = publisherUrl,
                    ActivityType = activityType,
                    SourceName = "Microsoft Store Official API"
                }, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ArtworkResolver] Store Catalog lookup error: {ex.Message}");
                return (null, true);
            }
        }

        private async Task<(ResolvedGameArtwork? Artwork, bool TransientError)> TryGetFromGamesListJsonAsync(
            string cleanTitleName,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(cleanTitleName) || _disposed)
                return (null, false);

            try
            {
                var currentList = _parsedGamesList;
                DateTime now = UtcNow;
                bool isExpired = currentList == null || (now - _gamesListLoadedUtc) >= RemoteListTtl;
                bool inFailureCooldown = _gamesListLastFailedUtc > DateTime.MinValue &&
                                         (now - _gamesListLastFailedUtc) < RemoteListFailureCooldown;

                if (isExpired && inFailureCooldown)
                {
                    if (currentList != null && currentList.TryGetValue(cleanTitleName, out var cooledStale))
                        return (cooledStale, true);
                    return (null, true);
                }

                if (isExpired)
                {
                    if (!TryEnterListLockOperation())
                    {
                        if (currentList != null && currentList.TryGetValue(cleanTitleName, out var disposedStale))
                            return (disposedStale, true);
                        return (null, true);
                    }

                    bool lockAcquired = false;
                    try
                    {
                        await _gamesListLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                        lockAcquired = true;

                        if (_disposed)
                            return (null, true);

                        currentList = _parsedGamesList;
                        now = UtcNow;
                        bool stillExpired = currentList == null || (now - _gamesListLoadedUtc) >= RemoteListTtl;
                        bool stillInCooldown = _gamesListLastFailedUtc > DateTime.MinValue &&
                                               (now - _gamesListLastFailedUtc) < RemoteListFailureCooldown;

                        if (stillExpired && stillInCooldown)
                        {
                            if (currentList != null && currentList.TryGetValue(cleanTitleName, out var lockedStale))
                                return (lockedStale, true);
                            return (null, true);
                        }

                        if (stillExpired)
                        {
                            string json = await SharedHttp.GetStringWithLimitAsync(
                                _http,
                                GamesListJsonUrl,
                                SharedHttp.MaxJsonBytes,
                                SharedHttp.ApiTimeout,
                                cancellationToken).ConfigureAwait(false);

                            using var doc = JsonDocument.Parse(json);
                            var dict = new Dictionary<string, ResolvedGameArtwork>(StringComparer.OrdinalIgnoreCase);

                            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                                doc.RootElement.TryGetProperty("GamesList", out var gamesListArr) &&
                                gamesListArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var group in gamesListArr.EnumerateArray())
                                {
                                    if (group.ValueKind != JsonValueKind.Object ||
                                        !group.TryGetProperty("Games", out var gamesArr) ||
                                        gamesArr.ValueKind != JsonValueKind.Array)
                                    {
                                        continue;
                                    }

                                    foreach (var game in gamesArr.EnumerateArray())
                                    {
                                        if (game.ValueKind != JsonValueKind.Object)
                                            continue;

                                        string tName = game.TryGetProperty("titlename", out var tn) && tn.ValueKind == JsonValueKind.String
                                            ? (tn.GetString() ?? "")
                                            : "";
                                        string cleaned = LocalXboxAppReader.CleanTitleName(tName);
                                        if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Length > 200)
                                            continue;

                                        string rawIcon = game.TryGetProperty("titleicon", out var ti) && ti.ValueKind == JsonValueKind.String
                                            ? (ti.GetString() ?? "")
                                            : "";
                                        string rawBg = game.TryGetProperty("titlebackground", out var tb) && tb.ValueKind == JsonValueKind.String
                                            ? (tb.GetString() ?? "")
                                            : "";
                                        string icon = ValidateRemoteOrAssetIcon(rawIcon);
                                        string bg = NormalizeHttpsUrl(rawBg);

                                        int type = 1;
                                        if (game.TryGetProperty("type", out var tp))
                                        {
                                            int parsed = 1;
                                            if (tp.ValueKind == JsonValueKind.Number && tp.TryGetInt32(out int parsedNum))
                                                parsed = parsedNum;
                                            else if (tp.ValueKind == JsonValueKind.String && int.TryParse(tp.GetString(), out int parsedStr))
                                                parsed = parsedStr;

                                            // Strictly constrain activity type to 1 (Playing), 2 (Watching), or 3 (Using)
                                            type = parsed is >= 1 and <= 3 ? parsed : 1;
                                        }

                                        dict[cleaned] = new ResolvedGameArtwork
                                        {
                                            TitleName = tName,
                                            IconUrl = !string.IsNullOrWhiteSpace(icon) && Encoding.UTF8.GetByteCount(icon) < 256 ? icon : "xbox_one",
                                            BackgroundUrl = bg,
                                            ActivityType = type,
                                            SourceName = "Games List.json"
                                        };
                                    }
                                }
                            }
                            _parsedGamesList = dict;
                            _gamesListLoadedUtc = UtcNow;
                            _gamesListLastFailedUtc = DateTime.MinValue;
                            currentList = dict;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        _gamesListLastFailedUtc = UtcNow;
                        throw;
                    }
                    finally
                    {
                        if (lockAcquired)
                            SafeRelease(_gamesListLock);
                        ExitListLockOperation();
                    }
                }

                return (currentList!.TryGetValue(cleanTitleName, out var found) ? found : null, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ArtworkResolver] Games List.json lookup error: {ex.Message}");
                // Fall back to previously loaded list if available rather than throwing away known entries
                if (_parsedGamesList != null && _parsedGamesList.TryGetValue(cleanTitleName, out var staleFound))
                    return (staleFound, true);
                return (null, true);
            }
        }

        private static string ValidateRemoteOrAssetIcon(string rawIcon)
        {
            if (string.IsNullOrWhiteSpace(rawIcon))
                return "xbox_one";

            string trimmed = rawIcon.Trim();
            // Discord asset keys are simple alphanumeric/underscore tokens without URI delimiters
            if (!trimmed.Contains(':') && !trimmed.Contains('/') && !trimmed.Contains('.'))
                return trimmed;

            string norm = NormalizeHttpsUrl(trimmed);
            return string.IsNullOrWhiteSpace(norm) ? "xbox_one" : norm;
        }

        private async Task<(ResolvedGameArtwork? Artwork, bool TransientError)> TryGetFromSteamGridDbAsync(
            string cleanTitleName,
            string apiKey,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(cleanTitleName) || string.IsNullOrWhiteSpace(apiKey))
                return (null, false);

            try
            {
                var (searchName, ignoreListTransientErr) = await ApplyIgnoreListAsync(cleanTitleName, cancellationToken).ConfigureAwait(false);
                string searchUrl = $"https://www.steamgriddb.com/api/v2/search/autocomplete/{Uri.EscapeDataString(searchName)}";

                using var timeoutCts = SharedHttp.CreateLinkedTimeout(SharedHttp.ApiTimeout, cancellationToken);
                using var searchReq = CreateBearerRequest(searchUrl, apiKey);
                using var searchResp = await _http.SendAsync(searchReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                if (!searchResp.IsSuccessStatusCode)
                    return (null, ignoreListTransientErr || (int)searchResp.StatusCode >= 500 || (int)searchResp.StatusCode == 429);

                string searchBody = await SharedHttp.ReadStringWithLimitAsync(searchResp.Content, SharedHttp.MaxJsonBytes, timeoutCts.Token).ConfigureAwait(false);
                using var searchDoc = JsonDocument.Parse(searchBody);
                if (!searchDoc.RootElement.TryGetProperty("data", out var dataArr) || dataArr.GetArrayLength() == 0)
                    return (null, ignoreListTransientErr);

                var firstGame = dataArr[0];
                if (!firstGame.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.Number || !idProp.TryGetInt32(out int gameId))
                    return (null, ignoreListTransientErr);

                string gameName = firstGame.TryGetProperty("name", out var gn) ? (gn.GetString() ?? cleanTitleName) : cleanTitleName;

                var iconTask = FetchSteamGridFirstUrlAsync($"https://www.steamgriddb.com/api/v2/grids/game/{gameId}?dimensions=1024x1024,512x512", apiKey, maxBytes: 255, cancellationToken);
                var heroTask = FetchSteamGridFirstUrlAsync($"https://www.steamgriddb.com/api/v2/heroes/game/{gameId}", apiKey, maxBytes: 2048, cancellationToken);
                await Task.WhenAll(iconTask, heroTask).ConfigureAwait(false);

                var (iconUrl, iconTransientErr) = iconTask.Result;
                var (heroUrl, heroTransientErr) = heroTask.Result;
                bool hadTransientErr = ignoreListTransientErr || iconTransientErr || heroTransientErr;

                if (string.IsNullOrWhiteSpace(iconUrl) && string.IsNullOrWhiteSpace(heroUrl))
                    return (null, hadTransientErr);

                return (new ResolvedGameArtwork
                {
                    TitleName = gameName,
                    IconUrl = iconUrl ?? "xbox_one",
                    BackgroundUrl = heroUrl ?? iconUrl ?? "",
                    ActivityType = 1,
                    SourceName = "SteamGridDB"
                }, hadTransientErr);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ArtworkResolver] SteamGridDB lookup error: {ex.Message}");
                return (null, true);
            }
        }

        private static HttpRequestMessage CreateBearerRequest(string url, string apiKey)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            return req;
        }

        private async Task<(string? Url, bool TransientError)> FetchSteamGridFirstUrlAsync(string url, string apiKey, int maxBytes, CancellationToken cancellationToken)
        {
            try
            {
                using var timeoutCts = SharedHttp.CreateLinkedTimeout(SharedHttp.ApiTimeout, cancellationToken);
                using var req = CreateBearerRequest(url, apiKey);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return (null, (int)resp.StatusCode >= 500 || (int)resp.StatusCode == 429);

                string body = await SharedHttp.ReadStringWithLimitAsync(resp.Content, SharedHttp.MaxJsonBytes, timeoutCts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    return (null, false);

                foreach (var item in data.EnumerateArray())
                {
                    string raw = item.TryGetProperty("url", out var urlProp) ? (urlProp.GetString() ?? "") : "";
                    string candidate = NormalizeHttpsUrl(raw);
                    if (!string.IsNullOrWhiteSpace(candidate) && Encoding.UTF8.GetByteCount(candidate) <= maxBytes)
                        return (candidate, false);
                }

                return (null, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ArtworkResolver] SteamGridDB asset fetch warning: {ex.Message}");
                return (null, true);
            }
        }

        private async Task<(string CleanedTitle, bool TransientError)> ApplyIgnoreListAsync(string cleanTitleName, CancellationToken cancellationToken)
        {
            if (_disposed)
                return (cleanTitleName, true);

            try
            {
                var currentMap = _parsedIgnoreList;
                DateTime now = UtcNow;
                bool isExpired = currentMap == null || (now - _ignoreListLoadedUtc) >= RemoteListTtl;
                bool inFailureCooldown = _ignoreListLastFailedUtc > DateTime.MinValue &&
                                         (now - _ignoreListLastFailedUtc) < RemoteListFailureCooldown;

                if (isExpired && inFailureCooldown)
                {
                    return (ApplyIgnoreStrip(cleanTitleName, currentMap), true);
                }

                if (isExpired)
                {
                    if (!TryEnterListLockOperation())
                        return (ApplyIgnoreStrip(cleanTitleName, currentMap), true);

                    bool lockAcquired = false;
                    try
                    {
                        await _ignoreListLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                        lockAcquired = true;

                        if (_disposed)
                            return (cleanTitleName, true);

                        currentMap = _parsedIgnoreList;
                        now = UtcNow;
                        bool stillExpired = currentMap == null || (now - _ignoreListLoadedUtc) >= RemoteListTtl;
                        bool stillInCooldown = _ignoreListLastFailedUtc > DateTime.MinValue &&
                                               (now - _ignoreListLastFailedUtc) < RemoteListFailureCooldown;

                        if (stillExpired && stillInCooldown)
                        {
                            return (ApplyIgnoreStrip(cleanTitleName, currentMap), true);
                        }

                        if (stillExpired)
                        {
                            string json = await SharedHttp.GetStringWithLimitAsync(
                                _http,
                                IgnoreListJsonUrl,
                                SharedHttp.MaxJsonBytes,
                                SharedHttp.ApiTimeout,
                                cancellationToken).ConfigureAwait(false);

                            using var doc = JsonDocument.Parse(json);
                            var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                                doc.RootElement.TryGetProperty("IgnoreList", out var arr) &&
                                arr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in arr.EnumerateArray())
                                {
                                    if (item.ValueKind != JsonValueKind.Object)
                                        continue;

                                    string tName = item.TryGetProperty("titlename", out var tn) && tn.ValueKind == JsonValueKind.String
                                        ? (tn.GetString() ?? "")
                                        : "";
                                    if (!string.IsNullOrWhiteSpace(tName) &&
                                        item.TryGetProperty("ignore", out var igArr) &&
                                        igArr.ValueKind == JsonValueKind.Array)
                                    {
                                        var list = new List<string>();
                                        foreach (var ig in igArr.EnumerateArray())
                                        {
                                            if (ig.ValueKind == JsonValueKind.String)
                                            {
                                                string s = ig.GetString() ?? "";
                                                if (!string.IsNullOrEmpty(s))
                                                    list.Add(s);
                                            }
                                        }
                                        map[tName] = list;
                                    }
                                }
                            }
                            _parsedIgnoreList = map;
                            _ignoreListLoadedUtc = UtcNow;
                            _ignoreListLastFailedUtc = DateTime.MinValue;
                            currentMap = map;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        _ignoreListLastFailedUtc = UtcNow;
                        throw;
                    }
                    finally
                    {
                        if (lockAcquired)
                            SafeRelease(_ignoreListLock);
                        ExitListLockOperation();
                    }
                }

                return (ApplyIgnoreStrip(cleanTitleName, currentMap), false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ArtworkResolver] Ignore List warning: {ex.Message}");
                // Fall back to stale cached ignore list if available, but signal transient failure so
                // SteamGridDB misses caused by missing/stale strip rules are NOT cached for 6 hours.
                return (ApplyIgnoreStrip(cleanTitleName, _parsedIgnoreList), true);
            }
        }

        private static string ApplyIgnoreStrip(string cleanTitleName, Dictionary<string, List<string>>? map)
        {
            if (map != null && map.TryGetValue(cleanTitleName, out var toStrip))
            {
                string modified = cleanTitleName;
                foreach (string s in toStrip)
                    modified = modified.Replace(s, "").Trim();
                return modified;
            }
            return cleanTitleName;
        }

        private bool TryEnterListLockOperation()
        {
            lock (_disposeLock)
            {
                if (_disposed)
                    return false;
                _activeListLockUsers++;
                return true;
            }
        }

        private void ExitListLockOperation()
        {
            bool disposeNow = false;
            lock (_disposeLock)
            {
                _activeListLockUsers--;
                if (_disposed && _activeListLockUsers == 0 && !_primitivesDisposed)
                {
                    _primitivesDisposed = true;
                    disposeNow = true;
                }
            }

            if (disposeNow)
                DisposePrimitives();
        }

        /// <summary>
        /// Normalizes HTTP/HTTPS or protocol-relative URLs to HTTPS, rejecting non-HTTP schemes
        /// (such as javascript:, file:, data:, mailto:, or local paths).
        /// </summary>
        public static string NormalizeHttpsUrl(string? url) =>
            SharedHttp.TryNormalizeWebUrl(url, upgradeHttpToHttps: true, out string normalized) ? normalized : "";

        private static void SafeRelease(SemaphoreSlim semaphore)
        {
            try { semaphore.Release(); } catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            bool disposeNow = false;
            lock (_disposeLock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                if (_activeListLockUsers == 0 && !_primitivesDisposed)
                {
                    _primitivesDisposed = true;
                    disposeNow = true;
                }
            }

            if (disposeNow)
                DisposePrimitives();
        }

        private void DisposePrimitives()
        {
            try { _gamesListLock.Dispose(); } catch (ObjectDisposedException) { }
            try { _ignoreListLock.Dispose(); } catch (ObjectDisposedException) { }
        }
    }
}
