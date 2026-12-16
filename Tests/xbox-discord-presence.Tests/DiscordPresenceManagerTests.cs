using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using XboxDiscordPresence.Models;
using XboxDiscordPresence.Services;
using Xunit;

namespace XboxDiscordPresence.Tests
{
    public sealed class DiscordPresenceManagerTests : IDisposable
    {
        private readonly string _tempDir;

        public DiscordPresenceManagerTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "DiscordMgrTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [Fact]
        public void TruncateUtf8Bytes_EnforcesExactUtf8ByteCeilingWithEmojisAndBullets()
        {
            // 32 UTF-16 chars, 35 UTF-8 bytes due to leading 4-byte emoji
            string emojiLabel = "🎮 Watch Live on Twitch Stream!!";
            Assert.True(Encoding.UTF8.GetByteCount(emojiLabel) > 32);

            string safeLabel = DiscordPresenceManager.TruncateUtf8Bytes(emojiLabel, 32, appendEllipsis: false);
            Assert.True(Encoding.UTF8.GetByteCount(safeLabel) <= 32);
            Assert.StartsWith("🎮", safeLabel, StringComparison.Ordinal);

            // 128-byte Discord Details/State limit with repeated 4-byte trophy emojis & 3-byte bullets
            string heavyStats = string.Join(" • ", new[]
            {
                "Story 99.5%", "145h played", "1000/1000G (50🏆)",
                "Latest: Master of Vice City and Every Single Secret Achievement 🏆🏆🏆🏆🏆"
            });
            string safeDetails = DiscordPresenceManager.TruncateDiscordString(heavyStats, 128);
            Assert.True(Encoding.UTF8.GetByteCount(safeDetails) <= 128);
            Assert.EndsWith("...", safeDetails, StringComparison.Ordinal);
        }

        [Fact]
        public void ResolveConfiguredButtons_EnforcesUtf8LabelLimitSchemeValidationAndDeduplication()
        {
            var artwork = new ResolvedGameArtwork
            {
                StoreUrl = "https://www.xbox.com/games/store/-/9NBLGGH12345",
                PublisherUrl = "https://rockstargames.com"
            };

            // Custom button with multi-byte emoji label exceeding 32 UTF-8 bytes + dangerous scheme in button 2
            var settings = new AppSettings
            {
                Gamertag = "Player One",
                Button1Mode = "Custom",
                Button1CustomLabel = "🎮 Watch Live on Twitch Gaming!!",
                Button1CustomUrl = "twitch.tv/playerone",
                Button2Mode = "Custom",
                Button2CustomLabel = "Evil",
                Button2CustomUrl = "javascript:alert(1)"
            };

            var buttons = DiscordPresenceManager.ResolveConfiguredButtons(artwork, settings);
            Assert.Single(buttons);
            Assert.True(Encoding.UTF8.GetByteCount(buttons[0].Label) <= 32);
            Assert.Equal("https://twitch.tv/playerone", buttons[0].Url);

            // Duplicate modes deduplicate cleanly
            settings.Button1Mode = "XboxStore";
            settings.Button2Mode = "XboxStore";
            var deduped = DiscordPresenceManager.ResolveConfiguredButtons(artwork, settings);
            Assert.Single(deduped);
        }

        [Fact]
        public void BuildStatsSummary_FormatsSelectedStatsOnly()
        {
            var stats = new XboxGameLiveStats
            {
                MinutesPlayed = 3612,
                CurrentGamerscore = 250,
                TotalGamerscore = 1000,
                CurrentAchievements = 12,
                LatestAchievementName = "First Heist",
                LatestAchievementGamerscore = "25",
                HeroStats =
                {
                    new XboxHeroStat { DisplayName = "Story Completed", RawValue = "47.5", DisplayFormat = "Percentage" },
                    new XboxHeroStat { DisplayName = "Challenges Completed", RawValue = "8", DisplayFormat = "Integer" }
                }
            };
            var device = new XboxDevicePresence { DeviceType = "Scarlett" };
            var settings = new AppSettings
            {
                StatShowPrimaryHeroStat = true,
                StatShowHoursPlayed = true,
                StatShowAchievements = true,
                StatShowDeviceName = true,
                StatShowExtraHeroStats = true,
                StatShowLatestAchievement = true
            };

            string summary = DiscordPresenceManager.BuildStatsSummary(stats, device, settings);
            Assert.Contains("Xbox Series X|S", summary);
            Assert.Contains("Story 47.5%", summary);
            Assert.Contains("60.2h played", summary);
            Assert.Contains("250/1000G (12🏆)", summary);
            Assert.Contains("Challenges: 8", summary);
            Assert.Contains("Latest: First Heist (25G)", summary);
        }

        [Fact]
        public async Task ResolveGameDiscordAppIdAsync_PersistsDiskCacheAndDoesNotPersistTransientErrors()
        {
            string diskCache = Path.Combine(_tempDir, "discord_cache.json");

            // 1. Transient 503 error returns fallback and does NOT write to disk cache
            using (var errHandler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))
            using (var errHttp = new HttpClient(errHandler))
            using (var mgr = new DiscordPresenceManager(errHttp, diskCache))
            {
                var res = await mgr.ResolveGameDiscordAppIdAsync("Grand Theft Auto VI");
                Assert.False(res.IsCustomGameApp);
                Assert.False(File.Exists(diskCache));
            }

            // 2. Successful streaming match writes lightweight disk cache
            string catalogJson = @"[
                { ""id"": ""111111"", ""name"": ""Other Game"", ""aliases"": [] },
                { ""id"": ""987654321"", ""name"": ""Grand Theft Auto VI"", ""aliases"": [""GTA VI""] }
            ]";
            using (var okHandler = new StubHttpMessageHandler((_, _) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogJson, Encoding.UTF8, "application/json") }))
            using (var okHttp = new HttpClient(okHandler))
            using (var mgr = new DiscordPresenceManager(okHttp, diskCache))
            {
                var res = await mgr.ResolveGameDiscordAppIdAsync("Grand Theft Auto VI");
                Assert.True(res.IsCustomGameApp);
                Assert.Equal("987654321", res.ClientId);
                Assert.Equal(1, okHandler.CallCount);
                Assert.True(File.Exists(diskCache));
            }

            // 3. New manager instance loads from disk cache with ZERO HTTP calls!
            using (var zeroCallHandler = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("Should not hit network!")))
            using (var zeroHttp = new HttpClient(zeroCallHandler))
            using (var mgr2 = new DiscordPresenceManager(zeroHttp, diskCache))
            {
                var res = await mgr2.ResolveGameDiscordAppIdAsync("Grand Theft Auto VI");
                Assert.True(res.IsCustomGameApp);
                Assert.Equal("987654321", res.ClientId);
                Assert.Equal(0, zeroCallHandler.CallCount);
            }
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
