using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using XboxDiscordPresence.Models;
using XboxDiscordPresence.Services;
using Xunit;

namespace XboxDiscordPresence.Tests
{
    public sealed class PresencePollCoordinatorTests
    {
        [Fact]
        public async Task TransientAuthOutageAndHttp503Or429_ContinuesLocalPcDetectionAndPreservesBackoffWhenIdle()
        {
            var coordinator = new PresencePollCoordinator();
            var settings = new AppSettings
            {
                PollIntervalSeconds = 10,
                EnableLocalPcDetection = true,
                Xuid = "2535400000000001",
                Gamertag = "Spartan"
            };
            var localGame = new XboxTitlePresence
            {
                TitleId = "2043073184",
                Name = "Halo Infinite",
                State = "Active",
                Placement = "Full",
                RichPresence = "On Windows"
            };

            // 1. Auth TransientFailure with RetryAfter=25s -> local PC game STILL detected & broadcast while preserving 25s cloud backoff
            var rAuth = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: false,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Transient("OAuth 503", TimeSpan.FromSeconds(25))),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => throw new InvalidOperationException("Should not call GetPresence on auth transient failure"),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(localGame),
                CancellationToken.None);

            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, rAuth.Outcome);
            Assert.True(rAuth.ActiveIsLocalPc);
            Assert.True(rAuth.IsTransientCloudOutage);
            Assert.Null(rAuth.UpdateAuthBannerTo); // Does NOT flip banner to Sign In Required
            Assert.Equal("Halo Infinite", rAuth.ActiveTitle!.Name);
            Assert.Equal(25, rAuth.NextPollDelaySeconds);

            // 2. Presence HTTP 429 with RetryAfter=35s -> local PC game continues broadcasting & respects 35s Retry-After
            var r429 = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: true,
                priorActiveWasLocalPc: true,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Fail(PresenceFetchStatus.RateLimited, 429, TimeSpan.FromSeconds(35), "Rate limited")),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(localGame),
                CancellationToken.None);

            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, r429.Outcome);
            Assert.True(r429.ActiveIsLocalPc);
            Assert.Equal(35, r429.NextPollDelaySeconds);

            // 3. Presence HTTP 503 (3rd consecutive transient error, no Retry-After) -> progressive backoff advances to 60s
            var r503 = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: true,
                priorActiveWasLocalPc: true,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Fail(PresenceFetchStatus.TransientError, 503, summary: "Service Unavailable")),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(localGame),
                CancellationToken.None);

            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, r503.Outcome);
            Assert.True(r503.ActiveIsLocalPc);
            Assert.Equal(60, r503.NextPollDelaySeconds);
        }

        [Fact]
        public async Task NetworkExceptionDuringCloudPoll_FallsBackToLocalPcDetectionClearsWhenLocalGameExitsAndForcesResendOnRecovery()
        {
            var coordinator = new PresencePollCoordinator();
            var settings = new AppSettings
            {
                PollIntervalSeconds = 10,
                EnableLocalPcDetection = true,
                Xuid = "2535400000000001",
                Gamertag = "Spartan"
            };
            var localGame = new XboxTitlePresence { TitleId = "777", Name = "Starfield", RichPresence = "On Windows" };

            // 1. Network offline (SocketException inside HttpRequestException) while local PC game is running
            var rOfflineGame = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: false,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => throw new HttpRequestException("No internet", new SocketException()),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(localGame),
                CancellationToken.None);

            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, rOfflineGame.Outcome);
            Assert.True(rOfflineGame.ActiveIsLocalPc);
            Assert.True(rOfflineGame.IsNetworkOffline);
            Assert.Equal("Starfield", rOfflineGame.ActiveTitle!.Name);

            // 2. User closes local PC game while internet is STILL offline -> stale local PC presence MUST be cleared
            var rOfflineClosed = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: true,
                priorActiveWasLocalPc: true,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => throw new HttpRequestException("Still offline"),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(null),
                CancellationToken.None);

            Assert.Equal(PollOutcomeKind.TransientOutageIdle, rOfflineClosed.Outcome);
            Assert.True(rOfflineClosed.IsNetworkOffline);
            Assert.True(rOfflineClosed.ShouldClearPresence);

            // 3. Network recovers and cloud presence returns console game -> RecoveredFromOffline triggers forced resend
            var cloudPresence = new XboxUserPresenceResult
            {
                State = "Online",
                Devices =
                {
                    new XboxDevicePresence
                    {
                        DeviceType = "Scarlett",
                        Titles = { new XboxTitlePresence { TitleId = "1", Name = "Forza Horizon 5", State = "Active", Placement = "Full" } }
                    }
                }
            };

            var rRecovered = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: false,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Ok(cloudPresence)),
                detectLocalPcGameAsync: _ => throw new InvalidOperationException("Local scan should be skipped when cloud game is active"),
                CancellationToken.None);

            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, rRecovered.Outcome);
            Assert.False(rRecovered.ActiveIsLocalPc);
            Assert.True(rRecovered.RecoveredFromOffline);
            Assert.True(rRecovered.ForceDiscordResend);
            Assert.Equal(0, coordinator.ConsecutiveTransientErrors);
            Assert.Equal(10, rRecovered.NextPollDelaySeconds);
        }

        [Fact]
        public async Task ActiveCloudGame_ProtectedDuringBriefOutage_NotWipedDuringProlongedOutage_AndSwitchesIfLocalGameStarts()
        {
            var coordinator = new PresencePollCoordinator();
            var settings = new AppSettings
            {
                PollIntervalSeconds = 10,
                EnableLocalPcDetection = true,
                Xuid = "2535400000000001",
                Gamertag = "Spartan"
            };
            int localScanCalls = 0;
            XboxTitlePresence? runningLocalGame = null;

            Task<PollCycleResult> RunOutagePoll() => coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: true,
                priorActiveWasLocalPc: false, // Active Xbox Series X|S console game prior to outage
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Fail(PresenceFetchStatus.TransientError, 503, summary: "HTTP 503")),
                detectLocalPcGameAsync: _ =>
                {
                    localScanCalls++;
                    return Task.FromResult(runningLocalGame);
                },
                CancellationToken.None);

            // Polls 1 & 2 (brief hiccup < 3 errors): protects active console game WITHOUT scanning local PC or clearing presence
            var r1 = await RunOutagePoll();
            var r2 = await RunOutagePoll();
            Assert.Equal(PollOutcomeKind.PreservedActiveCloudDuringOutage, r1.Outcome);
            Assert.Equal(PollOutcomeKind.PreservedActiveCloudDuringOutage, r2.Outcome);
            Assert.False(r1.ShouldClearPresence);
            Assert.False(r2.ShouldClearPresence);
            Assert.Equal(0, localScanCalls);

            // Poll 3 (prolonged outage >= 3 errors, no local game): scans local PC, finds nothing, STILL preserves console presence
            var r3 = await RunOutagePoll();
            Assert.Equal(PollOutcomeKind.PreservedActiveCloudDuringOutage, r3.Outcome);
            Assert.False(r3.ShouldClearPresence);
            Assert.Equal(1, localScanCalls);
            Assert.Equal(3, r3.ConsecutiveTransientErrors);

            // Poll 4 (prolonged outage, user launches a local PC game): switches cleanly to the verified local PC game
            runningLocalGame = new XboxTitlePresence { TitleId = "999", Name = "Age of Empires IV", RichPresence = "On Windows" };
            var r4 = await RunOutagePoll();
            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, r4.Outcome);
            Assert.True(r4.ActiveIsLocalPc);
            Assert.Equal("Age of Empires IV", r4.ActiveTitle!.Name);
            Assert.Equal(2, localScanCalls);
        }

        [Fact]
        public async Task CloudAuthExpiredOr401_ContinuesLocalPcDetectionAndReportsExpiredWhenNoLocalGameRunning()
        {
            var coordinator = new PresencePollCoordinator();
            var settings = new AppSettings
            {
                PollIntervalSeconds = 5,
                AdaptiveIdlePolling = true,
                EnableLocalPcDetection = true,
                Xuid = "2535400000000001",
                Gamertag = "Spartan"
            };
            var localGame = new XboxTitlePresence { TitleId = "555", Name = "Minecraft", RichPresence = "On Windows" };

            // 1. InvalidGrant with local PC game running -> updates auth banner to false AND broadcasts local PC game
            var r1 = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: false,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Rejected("invalid_grant")),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => throw new InvalidOperationException("Should not call GetPresence on InvalidGrant"),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(localGame),
                CancellationToken.None);

            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, r1.Outcome);
            Assert.True(r1.ActiveIsLocalPc);
            Assert.True(r1.AuthExpired);
            Assert.Equal(false, r1.UpdateAuthBannerTo);

            // 2. 401 Unauthorized with NO local PC game -> ClearedIdle with AuthExpired=true and 30s adaptive idle backoff
            var r2 = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: false,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Fail(PresenceFetchStatus.Unauthorized, 401)),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(null),
                CancellationToken.None);

            Assert.Equal(PollOutcomeKind.ClearedIdle, r2.Outcome);
            Assert.True(r2.AuthExpired);
            Assert.Equal(false, r2.UpdateAuthBannerTo);
            Assert.Equal(30, r2.NextPollDelaySeconds);
        }

        [Fact]
        public async Task SinglePollXboxOfflineBlip_HoldsActiveCloudGameForOnePollAndClearsOnConfirmedSecondIdle()
        {
            var coordinator = new PresencePollCoordinator();
            var settings = new AppSettings
            {
                PollIntervalSeconds = 5,
                AdaptiveIdlePolling = true,
                EnableLocalPcDetection = false,
                Xuid = "2535400000000001",
                Gamertag = "Spartan"
            };

            var activePresence = new XboxUserPresenceResult
            {
                State = "Online",
                Devices =
                {
                    new XboxDevicePresence
                    {
                        DeviceType = "Scarlett",
                        Titles = { new XboxTitlePresence { TitleId = "2035456122", Name = "Grand Theft Auto VI", State = "Active", Placement = "Full", RichPresence = "Story Mission" } }
                    }
                }
            };
            var offlinePresence = new XboxUserPresenceResult { State = "Offline" };

            // 1. Single-poll Xbox Live Offline blip while a console game was active -> hold presence & re-poll in 5s (not 30s!)
            var blip = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: true,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Ok(offlinePresence)),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(null),
                CancellationToken.None);

            Assert.Equal(PollOutcomeKind.PendingIdleConfirmation, blip.Outcome);
            Assert.False(blip.ShouldClearPresence);
            Assert.Equal(5, blip.NextPollDelaySeconds);

            // 2. Xbox Live returns the game on the very next poll -> resumes cleanly and resets idle confirmation counter
            var resumed = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: true,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Ok(activePresence)),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(null),
                CancellationToken.None);

            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, resumed.Outcome);

            // 3. Real game exit: 2 consecutive Offline polls -> first holds for 5s, second clears cleanly with 30s idle backoff
            var firstExit = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: true,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Ok(offlinePresence)),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(null),
                CancellationToken.None);
            Assert.Equal(PollOutcomeKind.PendingIdleConfirmation, firstExit.Outcome);
            Assert.False(firstExit.ShouldClearPresence);

            var confirmedExit = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: true,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Ok(offlinePresence)),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(null),
                CancellationToken.None);
            Assert.Equal(PollOutcomeKind.ClearedIdle, confirmedExit.Outcome);
            Assert.True(confirmedExit.ShouldClearPresence);
            Assert.Equal(30, confirmedExit.NextPollDelaySeconds);

            // 4. Manual Refresh (forceDiscordResend: true) clears immediately without waiting for a 2nd poll
            var manualOffline = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: true,
                hasPriorActiveGame: true,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Ok(offlinePresence)),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(null),
                CancellationToken.None);
            Assert.Equal(PollOutcomeKind.ClearedIdle, manualOffline.Outcome);
            Assert.True(manualOffline.ShouldClearPresence);
        }

        [Fact]
        public async Task RateLimitAndOutageBackoff_Progresses15To120sHonorsRetryAfterUpTo300sAndResetsOnRecovery()
        {
            var coordinator = new PresencePollCoordinator();
            var settings = new AppSettings
            {
                PollIntervalSeconds = 10,
                EnableLocalPcDetection = false,
                Xuid = "2535400000000001",
                Gamertag = "Spartan"
            };

            Task<PollCycleResult> RunRateLimitPoll(TimeSpan? retryAfter = null) => coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: false,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Fail(PresenceFetchStatus.RateLimited, 429, retryAfter, "Rate limited")),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(null),
                CancellationToken.None);

            // Without Retry-After: progressive 15s -> 30s -> 60s -> 120s -> 120s
            Assert.Equal(15, (await RunRateLimitPoll()).NextPollDelaySeconds);
            Assert.Equal(30, (await RunRateLimitPoll()).NextPollDelaySeconds);
            Assert.Equal(60, (await RunRateLimitPoll()).NextPollDelaySeconds);
            Assert.Equal(120, (await RunRateLimitPoll()).NextPollDelaySeconds);
            Assert.Equal(120, (await RunRateLimitPoll()).NextPollDelaySeconds);

            // With Retry-After: honored up to 300s ceiling
            Assert.Equal(180, (await RunRateLimitPoll(TimeSpan.FromSeconds(180))).NextPollDelaySeconds);
            Assert.Equal(300, (await RunRateLimitPoll(TimeSpan.FromSeconds(900))).NextPollDelaySeconds);

            // Recovery resets consecutive counter so a later outage starts back at 15s
            var okPresence = new XboxUserPresenceResult { State = "Offline" };
            var recovered = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: false,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Ok(okPresence)),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(null),
                CancellationToken.None);
            Assert.Equal(PollOutcomeKind.ClearedIdle, recovered.Outcome);
            Assert.Equal(0, coordinator.ConsecutiveTransientErrors);
            Assert.Equal(15, (await RunRateLimitPoll()).NextPollDelaySeconds);
        }
    }
}
