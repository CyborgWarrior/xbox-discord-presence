using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using XboxDiscordPresence.Models;
using XboxDiscordPresence.Services;
using Xunit;

namespace XboxDiscordPresence.Tests
{
    public sealed class SelectionAndSignInTests
    {
        private static XboxDevicePresence Device(string type, string titleName, string placement = "Full") => new()
        {
            DeviceType = type,
            Titles = new List<XboxTitlePresence>
            {
                new() { TitleId = titleName, Name = titleName, State = "Active", Placement = placement }
            }
        };

        private static XboxUserPresenceResult Presence(params XboxDevicePresence[] devices) =>
            new() { State = "Online", Devices = new List<XboxDevicePresence>(devices) };

        [Fact]
        public void ForegroundGameBeatsBackgroundAppOnEarlierDevice()
        {
            var presence = Presence(Device("WindowsOneCore", "Some Tool", "Background"), Device("Scarlett", "Halo"));

            var (device, title, _) = PresenceSelector.SelectBestDeviceAndTitle(presence, "Auto", ignoreMediaApps: false);

            Assert.Equal("Scarlett", device!.DeviceType);
            Assert.Equal("Halo", title!.Name);
        }

        [Fact]
        public void BackgroundTitleIsStillUsedWhenNothingIsInForeground()
        {
            var presence = Presence(Device("Scarlett", "Halo", "Background"));

            var (_, title, _) = PresenceSelector.SelectBestDeviceAndTitle(presence, "Auto", ignoreMediaApps: false);

            Assert.Equal("Halo", title!.Name);
        }

        [Fact]
        public async Task StoreOnlyNonGameLetsLocalPcGameShow()
        {
            var settings = new AppSettings
            {
                PollIntervalSeconds = 10,
                IgnoreMediaApps = true,
                EnableLocalPcDetection = true,
                Xuid = "2535400000000001",
                Gamertag = "Spartan"
            };
            var presence = Presence(Device("Scarlett", "Plain Sounding App"));
            var localGame = new XboxTitlePresence { TitleId = "777", Name = "Starfield" };

            var result = await new PresencePollCoordinator().ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: false,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Ok(presence)),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(localGame),
                CancellationToken.None,
                isNonGameAsync: (title, _) => Task.FromResult(title.Name == "Plain Sounding App"));

            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, result.Outcome);
            Assert.True(result.ActiveIsLocalPc);
            Assert.Equal("Starfield", result.ActiveTitle!.Name);
        }

        [Fact]
        public void SignInRequestUsesPkceS256AndFreshValues()
        {
            // Reference pair from RFC 7636, appendix B
            Assert.Equal(
                "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
                OAuthSignInRequest.ChallengeFor("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));

            var first = OAuthSignInRequest.Create();
            var second = OAuthSignInRequest.Create();
            Assert.NotEqual(first.State, second.State);
            Assert.NotEqual(first.CodeVerifier, second.CodeVerifier);
            Assert.Equal(43, first.CodeVerifier.Length);

            string url = XboxLiveDirectClient.GetAuthorizationUrl(false, first);
            Assert.Contains($"&state={first.State}", url);
            Assert.Contains($"&code_challenge={first.CodeChallenge}&code_challenge_method=S256", url);
            Assert.DoesNotContain(first.CodeVerifier, url);
        }

        [Theory]
        [InlineData("https://login.live.com/oauth20_desktop.srf?code=abc123456789&state=mine", "abc123456789")]
        [InlineData("?code=abc123456789&state=mine", "abc123456789")]
        [InlineData("https://login.live.com/oauth20_desktop.srf?code=abc123456789&state=other", null)]
        [InlineData("https://login.live.com/oauth20_desktop.srf?code=abc123456789", null)]
        [InlineData("?code=abc123456789", null)]
        public void RedirectMustCarryThisSignInsState(string input, string? expected)
        {
            Assert.Equal(expected, XboxLoginWindow.TryParseAuthCode(input, allowRawCode: true, expectedState: "mine"));
        }
    }
}
