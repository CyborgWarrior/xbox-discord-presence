using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using XboxDiscordPresence.Models;
using XboxDiscordPresence.Services;
using Xunit;

namespace XboxDiscordPresence.Tests
{
    public sealed class ManualClearTests
    {
        private readonly PresencePollCoordinator _coordinator = new();
        private readonly AppSettings _settings = new()
        {
            PollIntervalSeconds = 10,
            EnableLocalPcDetection = false,
            Xuid = "2535400000000001",
            Gamertag = "Spartan"
        };

        private async Task<PollOutcomeKind> PollAsync(string? titleId)
        {
            var presence = new XboxUserPresenceResult { State = titleId == null ? "Offline" : "Online" };
            if (titleId != null)
            {
                presence.Devices.Add(new XboxDevicePresence
                {
                    DeviceType = "Scarlett",
                    Titles = new List<XboxTitlePresence>
                    {
                        new() { TitleId = titleId, Name = "Game " + titleId, State = "Active", Placement = "Full" }
                    }
                });
            }

            var result = await _coordinator.ExecutePollAsync(
                _settings,
                forceDiscordResend: false,
                hasPriorActiveGame: false,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Ok(presence)),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(null),
                CancellationToken.None);
            return result.Outcome;
        }

        private async Task PlayThenClearAsync()
        {
            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, await PollAsync("1"));
            _coordinator.HoldCurrentTitle();
        }

        [Fact]
        public async Task ClearedGameStaysHiddenIncludingAfterOneIdleBlip()
        {
            await PlayThenClearAsync();

            Assert.Equal(PollOutcomeKind.HeldAfterManualClear, await PollAsync("1"));
            Assert.Equal(PollOutcomeKind.ClearedIdle, await PollAsync(null));
            Assert.Equal(PollOutcomeKind.HeldAfterManualClear, await PollAsync("1"));
        }

        [Fact]
        public async Task ClearEndsWhenADifferentGameStarts()
        {
            await PlayThenClearAsync();

            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, await PollAsync("2"));
            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, await PollAsync("1"));
        }

        [Fact]
        public async Task ClearEndsWhenTheGameStops()
        {
            await PlayThenClearAsync();

            await PollAsync(null);
            await PollAsync(null);
            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, await PollAsync("1"));
        }

        [Fact]
        public async Task ClearEndsOnRefreshOrRestart()
        {
            await PlayThenClearAsync();
            _coordinator.LiftManualClear();
            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, await PollAsync("1"));

            _coordinator.HoldCurrentTitle();
            _coordinator.ResetTransientState();
            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, await PollAsync("1"));
        }
    }
}
