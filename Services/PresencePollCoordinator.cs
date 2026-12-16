using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using XboxDiscordPresence.Models;

namespace XboxDiscordPresence.Services
{
    public enum PollOutcomeKind
    {
        StaleOrCanceled,
        ActiveGameBroadcast,
        PausedByGameFilter,
        PendingIdleConfirmation,
        PreservedActiveCloudDuringOutage,
        TransientOutageIdle,
        ClearedIdle,
        HeldAfterManualClear
    }

    public sealed class PollCycleResult
    {
        public PollOutcomeKind Outcome { get; init; }
        public int NextPollDelaySeconds { get; init; }
        public XboxTitlePresence? ActiveTitle { get; init; }
        public XboxDevicePresence? ActiveDevice { get; init; }
        public bool ActiveIsLocalPc { get; init; }
        public bool ForceDiscordResend { get; init; }
        public bool? UpdateAuthBannerTo { get; init; }
        public bool IsAuthed { get; init; }
        public bool AuthExpired { get; init; }
        public bool IsOnlineOnDashboard { get; init; }
        public bool IsNetworkOffline { get; init; }
        public bool IsTransientCloudOutage { get; init; }
        public bool ShouldClearPresence { get; init; }
        public bool RecoveredFromOffline { get; init; }
        public int ConsecutiveTransientErrors { get; init; }
        public string? SkippedMediaAppName { get; init; }
        public string? OutageMessage { get; init; }
        public string? AuthStatusMessage { get; init; }
        public List<XboxDevicePresence>? DiscoveredDevices { get; init; }
        public string CloudDiagnosticSummary { get; init; } = "";
        public long CloudElapsedMs { get; init; }
        public long LocalScanElapsedMs { get; init; }
        public string? LocalDetectedTitle { get; init; }
    }

    /// <summary>
    /// Stateful control-flow coordinator for a single MainWindow poll cycle.
    /// Encapsulates cloud auth/presence querying, transient outage &amp; network-exception backoff,
    /// active-cloud protection vs. local PC game detection fallback, game-filter evaluation,
    /// and adaptive poll interval selection so MainWindow's exact polling flow is unit-testable.
    /// </summary>
    public sealed class PresencePollCoordinator
    {
        public const int MaxConsecutiveTransientErrorsBeforeIdle = 3;
        public const int ConsecutiveCloudIdlePollsBeforeClear = 2;
        public const int MaxRetryAfterHonorSeconds = 300;
        internal static readonly int[] ProgressiveOutageBackoffSeconds = { 15, 30, 60, 120 };

        private int _consecutiveTransientErrors;
        private int _consecutiveCloudIdlePolls;
        private bool _wasNetworkOffline;
        private string? _lastBroadcastKey;
        private string? _clearedKey; // game the user cleared; stays hidden until it changes or stops
        private int _idlePollsSinceCleared;

        public int ConsecutiveTransientErrors => _consecutiveTransientErrors;
        public bool WasNetworkOffline => _wasNetworkOffline;

        public void ResetTransientState()
        {
            _consecutiveTransientErrors = 0;
            _consecutiveCloudIdlePolls = 0;
            _wasNetworkOffline = false;
            LiftManualClear();
            _lastBroadcastKey = null;
        }

        /// <summary>Keeps the game last broadcast off Discord until a different game starts or it stops.</summary>
        public void HoldCurrentTitle()
        {
            _clearedKey = _lastBroadcastKey;
            _idlePollsSinceCleared = 0;
        }

        public void LiftManualClear()
        {
            _clearedKey = null;
            _idlePollsSinceCleared = 0;
        }

        public static bool IsTransientNetworkException(Exception ex)
        {
            for (Exception? cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is HttpRequestException ||
                    cur is SocketException ||
                    cur is TimeoutException ||
                    cur is TaskCanceledException ||
                    cur is OperationCanceledException)
                {
                    return true;
                }
            }
            return false;
        }

        public async Task<PollCycleResult> ExecutePollAsync(
            AppSettings settings,
            bool forceDiscordResend,
            bool hasPriorActiveGame,
            bool priorActiveWasLocalPc,
            Func<bool> isStale,
            Func<CancellationToken, Task<AuthCheckResult>> ensureAuthAsync,
            Func<CancellationToken, Task> loadProfileIfMissingXuidAsync,
            Func<string, CancellationToken, Task<PresenceFetchResult>> getPresenceAsync,
            Func<CancellationToken, Task<XboxTitlePresence?>> detectLocalPcGameAsync,
            CancellationToken cancellationToken,
            Action<string>? onStageChanged = null,
            Func<XboxTitlePresence, CancellationToken, Task<bool>>? isNonGameAsync = null)
        {
            if (isStale())
                return StaleResult(10);

            var cfg = settings.ReadLocked(s => (
                BaseInterval: Math.Max(5, s.PollIntervalSeconds),
                s.SelectedDevice,
                s.IgnoreMediaApps,
                s.EnableLocalPcDetection,
                s.AutoTriggerGameFilter,
                s.AdaptiveIdlePolling));

            XboxDevicePresence? activeDevice = null;
            XboxTitlePresence? activeTitle = null;
            bool activeIsLocalPc = false;
            bool isAuthed = false;
            bool authExpired = false;
            bool? updateAuthBannerTo = null;
            bool isOnlineOnDashboard = false;
            bool recoveredFromOffline = false;
            bool hadCloudTransientOutage = false;
            bool isNetworkOfflineOutage = false;
            int cloudRetrySeconds = cfg.BaseInterval;
            string? outageMessage = null;
            string? authStatusMessage = null;
            string? skippedMediaAppName = null;
            List<XboxDevicePresence>? discoveredDevices = null;
            string cloudSummary = "NotQueried";
            long cloudElapsedMs = 0;
            long localScanElapsedMs = 0;
            string? localDetectedTitle = null;

            // 1. Direct Xbox Live Cloud Auth & Presence (Console + PC + Cloud)
            var cloudSw = Stopwatch.StartNew();
            try
            {
                onStageChanged?.Invoke("EnsureAuth");
                var authResult = await ensureAuthAsync(cancellationToken);
                if (isStale())
                    return StaleResult(cfg.BaseInterval);

                if (authResult.Status == AuthCheckStatus.TransientFailure)
                {
                    // Temporary Microsoft/network outage during token refresh — NEVER sign out or wipe active console presence!
                    _consecutiveTransientErrors++;
                    hadCloudTransientOutage = true;
                    cloudRetrySeconds = ComputeOutageRetrySeconds(cfg.BaseInterval, authResult.RetryAfter, _consecutiveTransientErrors);
                    outageMessage = authResult.ErrorSummary ?? "Temporary Xbox Live authentication issue.";
                    cloudSummary = $"AuthTransient({outageMessage})";
                }
                else
                {
                    isAuthed = authResult.IsAuthenticated;
                    if (authResult.Status == AuthCheckStatus.InvalidGrant)
                    {
                        authExpired = true;
                        isAuthed = false;
                        updateAuthBannerTo = false;
                        authStatusMessage = authResult.ErrorSummary ?? "Xbox Live refresh token expired — please sign in again.";
                        cloudSummary = "AuthInvalidGrant";
                    }
                    else
                    {
                        updateAuthBannerTo = isAuthed;
                        if (!isAuthed)
                            cloudSummary = "NotSignedIn";
                    }

                    if (isAuthed)
                    {
                        var (currentXuid, currentGamertag) = settings.ReadLocked(s => (s.Xuid, s.Gamertag));
                        if (string.IsNullOrWhiteSpace(currentXuid) && !string.IsNullOrWhiteSpace(currentGamertag))
                        {
                            onStageChanged?.Invoke("LoadProfile");
                            await loadProfileIfMissingXuidAsync(cancellationToken);
                            if (isStale())
                                return StaleResult(cfg.BaseInterval);
                            currentXuid = settings.ReadLocked(s => s.Xuid);
                        }

                        if (!string.IsNullOrWhiteSpace(currentXuid))
                        {
                            onStageChanged?.Invoke("GetPresence");
                            var fetchResult = await getPresenceAsync(currentXuid, cancellationToken);
                            if (isStale())
                                return StaleResult(cfg.BaseInterval);

                            if (fetchResult.Status == PresenceFetchStatus.Unauthorized)
                            {
                                authExpired = true;
                                isAuthed = false;
                                updateAuthBannerTo = false;
                                authStatusMessage = "Xbox Live token rejected (401) and automatic refresh failed — please sign in again.";
                                cloudSummary = "Http401";
                            }
                            else if (fetchResult.Status is PresenceFetchStatus.RateLimited or PresenceFetchStatus.TransientError)
                            {
                                _consecutiveTransientErrors++;
                                hadCloudTransientOutage = true;
                                cloudRetrySeconds = ComputeOutageRetrySeconds(cfg.BaseInterval, fetchResult.RetryAfter, _consecutiveTransientErrors);
                                outageMessage = fetchResult.ErrorSummary ?? "Temporary Xbox Live service error.";
                                cloudSummary = $"Http{fetchResult.HttpStatusCode}({fetchResult.Status})";
                            }
                            else if (fetchResult.Presence != null)
                            {
                                // Cloud presence succeeded cleanly
                                _consecutiveTransientErrors = 0;
                                if (_wasNetworkOffline)
                                {
                                    _wasNetworkOffline = false;
                                    recoveredFromOffline = true;
                                }

                                var presence = fetchResult.Presence;
                                discoveredDevices = presence.Devices;
                                var (cloudDevice, cloudTitle, ignoredApp) =
                                    PresenceSelector.SelectBestDeviceAndTitle(presence, cfg.SelectedDevice, cfg.IgnoreMediaApps);

                                // Some apps are only known to be non-games after a Store lookup. Drop them here,
                                // so another title or a local PC game can take their place.
                                if (cfg.IgnoreMediaApps && isNonGameAsync != null)
                                {
                                    var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                    string? firstNonGame = null;
                                    while (cloudTitle != null && await isNonGameAsync(cloudTitle, cancellationToken))
                                    {
                                        firstNonGame ??= cloudTitle.Name;
                                        if (!excluded.Add(PresenceSelector.TitleKey(cloudTitle)))
                                            break;
                                        (cloudDevice, cloudTitle, ignoredApp) = PresenceSelector.SelectBestDeviceAndTitle(
                                            presence, cfg.SelectedDevice, cfg.IgnoreMediaApps, excluded);
                                    }
                                    if (cloudTitle == null)
                                        ignoredApp ??= firstNonGame;
                                    if (isStale())
                                        return StaleResult(cfg.BaseInterval);
                                }

                                if (cloudTitle != null && cloudDevice != null)
                                {
                                    activeDevice = cloudDevice;
                                    activeTitle = cloudTitle;
                                    activeIsLocalPc = false;
                                    cloudSummary = $"Ok(state={presence.State}, dev={cloudDevice.DeviceType}, title='{cloudTitle.Name}', rp='{cloudTitle.RichPresence}')";
                                }
                                else if (!string.IsNullOrWhiteSpace(ignoredApp))
                                {
                                    isOnlineOnDashboard = true;
                                    skippedMediaAppName = ignoredApp;
                                    cloudSummary = $"Ok(state={presence.State}, ignoredMedia='{ignoredApp}')";
                                }
                                else if (string.Equals(presence.State, "Online", StringComparison.OrdinalIgnoreCase))
                                {
                                    isOnlineOnDashboard = true;
                                    cloudSummary = $"Ok(state={presence.State}, home/idle)";
                                }
                                else
                                {
                                    cloudSummary = $"Ok(state={presence.State})";
                                }
                            }
                            else
                            {
                                cloudSummary = "EmptyPresence";
                            }
                        }
                        else
                        {
                            cloudSummary = "MissingXuid";
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsTransientNetworkException(ex))
            {
                if (isStale())
                    return StaleResult(cfg.BaseInterval);

                _wasNetworkOffline = true;
                _consecutiveTransientErrors++;
                hadCloudTransientOutage = true;
                isNetworkOfflineOutage = true;
                cloudRetrySeconds = Math.Min(15, Math.Max(5, cfg.BaseInterval));
                outageMessage = "Network unavailable — waiting to reconnect...";
                cloudSummary = $"NetErr({ex.GetType().Name})";
            }
            finally
            {
                cloudSw.Stop();
                cloudElapsedMs = cloudSw.ElapsedMilliseconds;
            }

            // 2. Local PC Xbox / Game Pass Detection
            // Protect an already-active cloud/console game across brief (1-2 poll) transient hiccups so presence
            // never flickers, while ALWAYS allowing local PC detection when:
            //   - no cloud game was previously active (Idle or already tracking local PC), OR
            //   - a cloud outage is prolonged (>= MaxConsecutiveTransientErrorsBeforeIdle), OR
            //   - cloud auth is signed out / expired (InvalidGrant / 401) or cloud reports idle/home.
            bool hasPriorCloudGame = hasPriorActiveGame && !priorActiveWasLocalPc;
            bool protectBriefActiveCloudGame =
                hadCloudTransientOutage &&
                hasPriorCloudGame &&
                _consecutiveTransientErrors < MaxConsecutiveTransientErrorsBeforeIdle;

            if (PresenceSelector.ShouldAttemptLocalPcDetection(
                    hasCloudGame: activeTitle != null,
                    enableLocalPcDetection: cfg.EnableLocalPcDetection,
                    isTransientCloudOutage: protectBriefActiveCloudGame))
            {
                onStageChanged?.Invoke("LocalPcScan");
                var localSw = Stopwatch.StartNew();
                var localGame = await detectLocalPcGameAsync(cancellationToken);
                localSw.Stop();
                localScanElapsedMs = localSw.ElapsedMilliseconds;

                if (isStale())
                    return StaleResult(cfg.BaseInterval);

                if (localGame != null && (!cfg.IgnoreMediaApps || !ArtworkResolverService.IsMediaOrUtilityApp(localGame.Name)))
                {
                    localDetectedTitle = localGame.Name;
                    activeDevice = new XboxDevicePresence
                    {
                        DeviceType = "WindowsOneCore",
                        Titles = new List<XboxTitlePresence> { localGame }
                    };
                    activeTitle = localGame;
                    activeIsLocalPc = true;
                }
            }

            onStageChanged?.Invoke("BuildResult");

            // 3. Apply Game Filter & Return Deterministic Cycle Outcome
            if (activeTitle != null && activeDevice != null)
            {
                _consecutiveCloudIdlePolls = 0;

                if (!PresenceSelector.MatchesAutoTriggerFilter(activeTitle, cfg.AutoTriggerGameFilter))
                {
                    int pausedDelay = PresenceSelector.ComputeAdaptivePollDelaySeconds(
                        cfg.BaseInterval, cfg.AdaptiveIdlePolling, hasActiveBroadcast: false, isOnlineOnDashboard: false, isPausedByFilter: true);
                    if (hadCloudTransientOutage)
                        pausedDelay = Math.Max(pausedDelay, cloudRetrySeconds);

                    // A different game started, even though the filter hides it: the manual clear is over
                    if (!string.Equals(string.IsNullOrWhiteSpace(activeTitle.TitleId) ? activeTitle.Name : activeTitle.TitleId, _clearedKey, StringComparison.OrdinalIgnoreCase))
                        LiftManualClear();

                    return new PollCycleResult
                    {
                        Outcome = PollOutcomeKind.PausedByGameFilter,
                        NextPollDelaySeconds = pausedDelay,
                        ActiveTitle = activeTitle,
                        ActiveDevice = activeDevice,
                        ActiveIsLocalPc = activeIsLocalPc,
                        UpdateAuthBannerTo = updateAuthBannerTo,
                        IsAuthed = isAuthed,
                        AuthExpired = authExpired,
                        IsTransientCloudOutage = hadCloudTransientOutage,
                        IsNetworkOffline = isNetworkOfflineOutage,
                        ShouldClearPresence = true,
                        RecoveredFromOffline = recoveredFromOffline,
                        ConsecutiveTransientErrors = _consecutiveTransientErrors,
                        OutageMessage = outageMessage,
                        AuthStatusMessage = authStatusMessage,
                        DiscoveredDevices = discoveredDevices,
                        CloudDiagnosticSummary = cloudSummary,
                        CloudElapsedMs = cloudElapsedMs,
                        LocalScanElapsedMs = localScanElapsedMs,
                        LocalDetectedTitle = localDetectedTitle
                    };
                }

                string titleKey = string.IsNullOrWhiteSpace(activeTitle.TitleId) ? activeTitle.Name : activeTitle.TitleId;
                if (string.Equals(titleKey, _clearedKey, StringComparison.OrdinalIgnoreCase))
                {
                    _idlePollsSinceCleared = 0;
                    return new PollCycleResult
                    {
                        Outcome = PollOutcomeKind.HeldAfterManualClear,
                        NextPollDelaySeconds = hadCloudTransientOutage ? Math.Max(cfg.BaseInterval, cloudRetrySeconds) : cfg.BaseInterval,
                        UpdateAuthBannerTo = updateAuthBannerTo,
                        IsAuthed = isAuthed,
                        RecoveredFromOffline = recoveredFromOffline,
                        AuthStatusMessage = authStatusMessage,
                        DiscoveredDevices = discoveredDevices,
                        CloudDiagnosticSummary = cloudSummary,
                        CloudElapsedMs = cloudElapsedMs,
                        LocalScanElapsedMs = localScanElapsedMs,
                        LocalDetectedTitle = localDetectedTitle
                    };
                }

                LiftManualClear();
                _lastBroadcastKey = titleKey;

                // Preserve cloud retry backoff during a cloud outage so 429/503 endpoints are not hammered
                // while local PC Rich Presence broadcasts cleanly.
                int broadcastDelay = hadCloudTransientOutage
                    ? Math.Max(cfg.BaseInterval, cloudRetrySeconds)
                    : cfg.BaseInterval;

                return new PollCycleResult
                {
                    Outcome = PollOutcomeKind.ActiveGameBroadcast,
                    NextPollDelaySeconds = broadcastDelay,
                    ActiveTitle = activeTitle,
                    ActiveDevice = activeDevice,
                    ActiveIsLocalPc = activeIsLocalPc,
                    ForceDiscordResend = forceDiscordResend || recoveredFromOffline,
                    UpdateAuthBannerTo = updateAuthBannerTo,
                    IsAuthed = isAuthed,
                    AuthExpired = authExpired,
                    IsTransientCloudOutage = hadCloudTransientOutage,
                    IsNetworkOffline = isNetworkOfflineOutage,
                    RecoveredFromOffline = recoveredFromOffline,
                    ConsecutiveTransientErrors = _consecutiveTransientErrors,
                    OutageMessage = outageMessage,
                    AuthStatusMessage = authStatusMessage,
                    DiscoveredDevices = discoveredDevices,
                    CloudDiagnosticSummary = cloudSummary,
                    CloudElapsedMs = cloudElapsedMs,
                    LocalScanElapsedMs = localScanElapsedMs,
                    LocalDetectedTitle = localDetectedTitle
                };
            }

            if (hadCloudTransientOutage)
            {
                if (hasPriorCloudGame)
                {
                    // Never wipe a valid active console/cloud game presence just because Xbox Live had an outage
                    return new PollCycleResult
                    {
                        Outcome = PollOutcomeKind.PreservedActiveCloudDuringOutage,
                        NextPollDelaySeconds = cloudRetrySeconds,
                        UpdateAuthBannerTo = updateAuthBannerTo,
                        IsAuthed = isAuthed,
                        IsTransientCloudOutage = true,
                        IsNetworkOffline = isNetworkOfflineOutage,
                        ShouldClearPresence = false,
                        ConsecutiveTransientErrors = _consecutiveTransientErrors,
                        OutageMessage = outageMessage,
                        AuthStatusMessage = authStatusMessage,
                        CloudDiagnosticSummary = cloudSummary,
                        CloudElapsedMs = cloudElapsedMs,
                        LocalScanElapsedMs = localScanElapsedMs,
                        LocalDetectedTitle = localDetectedTitle
                    };
                }

                // If the user was previously playing a LOCAL PC game and closed it during the cloud outage,
                // clear stale Discord presence cleanly instead of leaving the closed PC game stuck.
                return new PollCycleResult
                {
                    Outcome = PollOutcomeKind.TransientOutageIdle,
                    NextPollDelaySeconds = cloudRetrySeconds,
                    UpdateAuthBannerTo = updateAuthBannerTo,
                    IsAuthed = isAuthed,
                    IsTransientCloudOutage = true,
                    IsNetworkOffline = isNetworkOfflineOutage,
                    ShouldClearPresence = hasPriorActiveGame && priorActiveWasLocalPc,
                    ConsecutiveTransientErrors = _consecutiveTransientErrors,
                    OutageMessage = outageMessage,
                    AuthStatusMessage = authStatusMessage,
                    CloudDiagnosticSummary = cloudSummary,
                    CloudElapsedMs = cloudElapsedMs,
                    LocalScanElapsedMs = localScanElapsedMs,
                    LocalDetectedTitle = localDetectedTitle
                };
            }

            // Protect an active console/cloud game against single-poll Xbox Live glitches where
            // userpresence.xboxlive.com briefly returns Offline/empty for 1 poll while still in-game.
            // Require 2 consecutive idle/offline cloud polls at fast base interval (~5s) before clearing,
            // except when auth expired, a media app was explicitly ignored, or the user clicked manual Refresh.
            if (hasPriorCloudGame &&
                !authExpired &&
                string.IsNullOrWhiteSpace(skippedMediaAppName) &&
                !forceDiscordResend &&
                ++_consecutiveCloudIdlePolls < ConsecutiveCloudIdlePollsBeforeClear)
            {
                return new PollCycleResult
                {
                    Outcome = PollOutcomeKind.PendingIdleConfirmation,
                    NextPollDelaySeconds = cfg.BaseInterval,
                    UpdateAuthBannerTo = updateAuthBannerTo,
                    IsAuthed = isAuthed,
                    IsOnlineOnDashboard = isOnlineOnDashboard,
                    ShouldClearPresence = false,
                    RecoveredFromOffline = recoveredFromOffline,
                    ConsecutiveTransientErrors = _consecutiveTransientErrors,
                    AuthStatusMessage = authStatusMessage,
                    DiscoveredDevices = discoveredDevices,
                    CloudDiagnosticSummary = cloudSummary,
                    CloudElapsedMs = cloudElapsedMs,
                    LocalScanElapsedMs = localScanElapsedMs,
                    LocalDetectedTitle = localDetectedTitle
                };
            }

            // A single idle blip must not undo a manual clear: require the usual confirmation first
            if (_clearedKey == null || ++_idlePollsSinceCleared >= ConsecutiveCloudIdlePollsBeforeClear)
            {
                LiftManualClear();
                _lastBroadcastKey = null;
            }

            _consecutiveCloudIdlePolls = 0;

            int idleDelay = PresenceSelector.ComputeAdaptivePollDelaySeconds(
                cfg.BaseInterval, cfg.AdaptiveIdlePolling, hasActiveBroadcast: false, isOnlineOnDashboard, isPausedByFilter: false);

            return new PollCycleResult
            {
                Outcome = PollOutcomeKind.ClearedIdle,
                NextPollDelaySeconds = idleDelay,
                UpdateAuthBannerTo = updateAuthBannerTo,
                IsAuthed = isAuthed,
                AuthExpired = authExpired,
                IsOnlineOnDashboard = isOnlineOnDashboard,
                ShouldClearPresence = true,
                RecoveredFromOffline = recoveredFromOffline,
                ConsecutiveTransientErrors = _consecutiveTransientErrors,
                SkippedMediaAppName = skippedMediaAppName,
                AuthStatusMessage = authStatusMessage,
                DiscoveredDevices = discoveredDevices,
                CloudDiagnosticSummary = cloudSummary,
                CloudElapsedMs = cloudElapsedMs,
                LocalScanElapsedMs = localScanElapsedMs,
                LocalDetectedTitle = localDetectedTitle
            };
        }

        private static int ComputeOutageRetrySeconds(int baseInterval, TimeSpan? retryAfter, int consecutiveErrors)
        {
            if (retryAfter.HasValue)
            {
                return (int)Math.Clamp(Math.Ceiling(retryAfter.Value.TotalSeconds), baseInterval, MaxRetryAfterHonorSeconds);
            }

            int stepIndex = Math.Clamp(consecutiveErrors - 1, 0, ProgressiveOutageBackoffSeconds.Length - 1);
            return Math.Max(baseInterval, ProgressiveOutageBackoffSeconds[stepIndex]);
        }

        private static PollCycleResult StaleResult(int delaySeconds) => new()
        {
            Outcome = PollOutcomeKind.StaleOrCanceled,
            NextPollDelaySeconds = delaySeconds
        };
    }
}
