using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DiscordRPC;
using XboxDiscordPresence.Models;
using XboxDiscordPresence.Services;
using Xunit;

namespace XboxDiscordPresence.Tests
{
    internal sealed class FakeDiscordRpcClientAdapter : IDiscordRpcClientAdapter
    {
        public string ClientId { get; }
        public bool IsDisposed { get; private set; }
        public int InitializeCount { get; private set; }
        public int ClearCount { get; private set; }
        public bool ThrowOnceOnSetPresence { get; set; }
        public bool SuppressPresenceAck { get; set; }
        public List<RichPresence> SentPresences { get; } = new();

        public event Action<IDiscordRpcClientAdapter, string>? Ready;
        public event Action<IDiscordRpcClientAdapter>? ConnectionFailed;
        public event Action<IDiscordRpcClientAdapter, int, string>? Closed;
        public event Action<IDiscordRpcClientAdapter>? PresenceUpdated;
        public event Action<IDiscordRpcClientAdapter, int, string>? ErrorOccurred;

        public FakeDiscordRpcClientAdapter(string clientId)
        {
            ClientId = clientId;
        }

        public void Initialize() => InitializeCount++;

        public void SetPresence(RichPresence presence)
        {
            if (ThrowOnceOnSetPresence)
            {
                ThrowOnceOnSetPresence = false;
                throw new InvalidOperationException("Simulated primary SetPresence failure");
            }
            SentPresences.Add(presence);
            if (!SuppressPresenceAck)
            {
                PresenceUpdated?.Invoke(this);
            }
        }

        public void ClearPresence() => ClearCount++;

        public void SimulateReady(string username = "test_user") => Ready?.Invoke(this, username);

        public void SimulateClosed(int code = 1000, string reason = "") => Closed?.Invoke(this, code, reason);

        public void SimulateConnectionFailed() => ConnectionFailed?.Invoke(this);

        public void SimulatePresenceAck() => PresenceUpdated?.Invoke(this);

        public void SimulateError(int code, string message) => ErrorOccurred?.Invoke(this, code, message);

        public void Dispose() => IsDisposed = true;
    }

    public sealed class DiscordReconnectAndCacheTests : IDisposable
    {
        private readonly string _tempDir;

        public DiscordReconnectAndCacheTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "DiscordReconnectTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [Fact]
        public async Task DiscordReconnect_RestoresExactPresenceAndSessionTimerWhenDiscordReopens()
        {
            var clock = new TestTimeProvider();
            var createdClients = new List<FakeDiscordRpcClientAdapter>();
            string catalogJson = @"[{ ""id"": ""555555"", ""name"": ""Halo Infinite"", ""aliases"": [] }]";

            using var handler = new StubHttpMessageHandler((_, _) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogJson, Encoding.UTF8, "application/json") });
            using var http = new HttpClient(handler);
            using var mgr = new DiscordPresenceManager(http, Path.Combine(_tempDir, "cache.json"), clock, id =>
            {
                var fake = new FakeDiscordRpcClientAdapter(id);
                createdClients.Add(fake);
                return fake;
            });

            var title = new XboxTitlePresence { TitleId = "1", Name = "Halo Infinite", RichPresence = "Big Team Battle" };
            var device = new XboxDevicePresence { DeviceType = "Scarlett" };
            var artwork = new ResolvedGameArtwork { TitleName = "Halo Infinite", IconUrl = "https://cdn.example.com/halo.png" };
            var settings = new AppSettings();
            DateTime sessionStart = clock.GetUtcNow().UtcDateTime.AddMinutes(-30);

            // Initial presence broadcast
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: sessionStart);
            Assert.Single(createdClients);
            var client = createdClients[0];
            client.SimulateReady("player1");
            Assert.True(mgr.IsConnected);
            Assert.Equal("player1", mgr.ConnectedDiscordUser);
            int sentBeforeClose = client.SentPresences.Count;
            ulong? initialStartMs = client.SentPresences[^1].Timestamps?.StartUnixMilliseconds;

            // Discord closes unexpectedly while game continues running
            client.SimulateClosed();
            Assert.False(mgr.IsConnected);

            // Discord reopens -> OnReady fires and immediately re-pushes exact same presence & session start timestamp
            clock.Advance(TimeSpan.FromSeconds(10));
            client.SimulateReady("player1");
            Assert.True(mgr.IsConnected);
            Assert.True(client.SentPresences.Count > sentBeforeClose);
            Assert.Equal("Big Team Battle", client.SentPresences[^1].Details);
            Assert.Equal(initialStartMs, client.SentPresences[^1].Timestamps?.StartUnixMilliseconds);
        }

        [Fact]
        public async Task DiscordReconnect_RecyclesStalledDisconnectedClientAfter45SecondsAndPreservesPresence()
        {
            var clock = new TestTimeProvider();
            var createdClients = new List<FakeDiscordRpcClientAdapter>();
            string catalogJson = @"[{ ""id"": ""555555"", ""name"": ""Halo Infinite"", ""aliases"": [] }]";

            using var handler = new StubHttpMessageHandler((_, _) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogJson, Encoding.UTF8, "application/json") });
            using var http = new HttpClient(handler);
            using var mgr = new DiscordPresenceManager(http, Path.Combine(_tempDir, "cache2.json"), clock, id =>
            {
                var fake = new FakeDiscordRpcClientAdapter(id);
                createdClients.Add(fake);
                return fake;
            });

            var title = new XboxTitlePresence { TitleId = "1", Name = "Halo Infinite", RichPresence = "Campaign" };
            var device = new XboxDevicePresence { DeviceType = "Scarlett" };
            var artwork = new ResolvedGameArtwork { TitleName = "Halo Infinite", IconUrl = "https://cdn.example.com/halo.png" };
            var settings = new AppSettings();
            DateTime sessionStart = clock.GetUtcNow().UtcDateTime.AddMinutes(-15);

            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: sessionStart);
            var firstClient = createdClients[0];
            firstClient.SimulateReady("player1");
            firstClient.SimulateConnectionFailed();
            Assert.False(mgr.IsConnected);

            // 50 seconds later, Discord is still disconnected -> next poll recycles the IPC pipe
            clock.Advance(TimeSpan.FromSeconds(50));
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: sessionStart);

            Assert.Equal(2, createdClients.Count);
            Assert.True(firstClient.IsDisposed);
            // Old client did NOT have ClearPresence called during same-app recycle
            Assert.Equal(0, firstClient.ClearCount);

            // Stale callback from disposed old client MUST be ignored
            firstClient.SimulateReady("stale_user");
            Assert.False(mgr.IsConnected);

            // New client connects and restores exact presence & timestamp
            var secondClient = createdClients[1];
            secondClient.SimulateReady("player1");
            Assert.True(mgr.IsConnected);
            Assert.NotEmpty(secondClient.SentPresences);
            Assert.Equal("Campaign", secondClient.SentPresences[^1].Details);
            Assert.Equal(new Timestamps(sessionStart).StartUnixMilliseconds, secondClient.SentPresences[^1].Timestamps?.StartUnixMilliseconds);
        }

        [Fact]
        public async Task DiscordGameSwitch_ClearsOldAppAndIgnoresStaleCallbacksFromPreviousGameClient()
        {
            var clock = new TestTimeProvider();
            var createdClients = new List<FakeDiscordRpcClientAdapter>();
            string catalogJson = @"[
                { ""id"": ""111111"", ""name"": ""Game One"", ""aliases"": [] },
                { ""id"": ""222222"", ""name"": ""Game Two"", ""aliases"": [] }
            ]";

            using var handler = new StubHttpMessageHandler((_, _) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogJson, Encoding.UTF8, "application/json") });
            using var http = new HttpClient(handler);
            using var mgr = new DiscordPresenceManager(http, Path.Combine(_tempDir, "cache3.json"), clock, id =>
            {
                var fake = new FakeDiscordRpcClientAdapter(id);
                createdClients.Add(fake);
                return fake;
            });

            var device = new XboxDevicePresence { DeviceType = "Scarlett" };
            var settings = new AppSettings();

            await mgr.UpdatePresenceAsync(
                new XboxTitlePresence { TitleId = "1", Name = "Game One", RichPresence = "Mission 1" },
                device,
                new ResolvedGameArtwork { TitleName = "Game One", IconUrl = "https://cdn.example.com/1.png" },
                settings);

            var client1 = createdClients[0];
            client1.SimulateReady("player1");
            Assert.True(mgr.IsConnected);

            // Switch to Game Two -> new App ID, old client cleared & disposed
            await mgr.UpdatePresenceAsync(
                new XboxTitlePresence { TitleId = "2", Name = "Game Two", RichPresence = "Level 2" },
                device,
                new ResolvedGameArtwork { TitleName = "Game Two", IconUrl = "https://cdn.example.com/2.png" },
                settings);

            Assert.Equal(2, createdClients.Count);
            Assert.Equal("222222", createdClients[1].ClientId);
            Assert.True(client1.IsDisposed);
            Assert.Equal(1, client1.ClearCount);

            // Late disconnect event from old client1 must NOT affect client2
            createdClients[1].SimulateReady("player1");
            Assert.True(mgr.IsConnected);
            client1.SimulateClosed();
            Assert.True(mgr.IsConnected);
        }

        [Fact]
        public async Task DiscordKeepalive_DeduplicatesWithin15sAndRepushesAfter15sForCtrlRRecovery()
        {
            var clock = new TestTimeProvider();
            var createdClients = new List<FakeDiscordRpcClientAdapter>();
            string catalogJson = @"[{ ""id"": ""555555"", ""name"": ""Halo Infinite"", ""aliases"": [] }]";

            using var handler = new StubHttpMessageHandler((_, _) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogJson, Encoding.UTF8, "application/json") });
            using var http = new HttpClient(handler);
            using var mgr = new DiscordPresenceManager(http, Path.Combine(_tempDir, "cache4.json"), clock, id =>
            {
                var fake = new FakeDiscordRpcClientAdapter(id);
                createdClients.Add(fake);
                return fake;
            });

            var title = new XboxTitlePresence { TitleId = "1", Name = "Halo Infinite", RichPresence = "Arena" };
            var device = new XboxDevicePresence { DeviceType = "Scarlett" };
            var artwork = new ResolvedGameArtwork { TitleName = "Halo Infinite", IconUrl = "https://cdn.example.com/halo.png" };
            var settings = new AppSettings();
            DateTime start = clock.GetUtcNow().UtcDateTime;

            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: start);
            var client = createdClients[0];
            client.SimulateReady("player1");
            int countAfterReady = client.SentPresences.Count;

            // Within 15s keepalive window -> deduplicated (no extra SetPresence)
            clock.Advance(TimeSpan.FromSeconds(5));
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: start);
            Assert.Equal(countAfterReady, client.SentPresences.Count);

            // After 16s -> keepalive re-pushes so Discord Ctrl+R reloads recover automatically
            clock.Advance(TimeSpan.FromSeconds(11));
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: start);
            Assert.Equal(countAfterReady + 1, client.SentPresences.Count);
        }

        [Fact]
        public async Task DiscordCatalogCache_RecoversAfterTransientErrorCooldownAndExpiresConfirmedMiss()
        {
            var clock = new TestTimeProvider();
            int phase = 0; // 0 = 503 outage, 1 = catalog has Starfield only (Unlisted misses), 2 = catalog adds Unlisted
            string catalogPhase1 = @"[{ ""id"": ""777777"", ""name"": ""Starfield"", ""aliases"": [] }]";
            string catalogPhase2 = @"[
                { ""id"": ""777777"", ""name"": ""Starfield"", ""aliases"": [] },
                { ""id"": ""888888"", ""name"": ""Unlisted Indie Game"", ""aliases"": [] }
            ]";

            using var handler = new StubHttpMessageHandler((_, _) =>
            {
                if (phase == 0)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (phase == 1)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogPhase1, Encoding.UTF8, "application/json") };

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogPhase2, Encoding.UTF8, "application/json") };
            });
            using var http = new HttpClient(handler);
            using var mgr = new DiscordPresenceManager(http, Path.Combine(_tempDir, "cache5.json"), clock);

            // 1. Initial outage -> fallback cached only for 60s cooldown
            var r1 = await mgr.ResolveGameDiscordAppIdAsync("Starfield");
            Assert.False(r1.IsCustomGameApp);
            Assert.Equal(1, handler.CallCount);

            // Within 60s cooldown -> doesn't hammer Discord
            clock.Advance(TimeSpan.FromSeconds(30));
            var r2 = await mgr.ResolveGameDiscordAppIdAsync("Starfield");
            Assert.False(r2.IsCustomGameApp);
            Assert.Equal(1, handler.CallCount);

            // After 61s cooldown + connectivity restored -> retries and caches real Game App ID!
            phase = 1;
            clock.Advance(TimeSpan.FromSeconds(35));
            var r3 = await mgr.ResolveGameDiscordAppIdAsync("Starfield");
            Assert.True(r3.IsCustomGameApp);
            Assert.Equal("777777", r3.ClientId);
            Assert.Equal(2, handler.CallCount);

            // 2. Confirmed catalog miss -> cached for ConfirmedMissTtl (30 min), NOT re-queried at +15 min, expires at +31 min
            var miss1 = await mgr.ResolveGameDiscordAppIdAsync("Unlisted Indie Game");
            Assert.False(miss1.IsCustomGameApp);
            Assert.Equal(3, handler.CallCount);

            clock.Advance(TimeSpan.FromMinutes(15));
            var miss2 = await mgr.ResolveGameDiscordAppIdAsync("Unlisted Indie Game");
            Assert.False(miss2.IsCustomGameApp);
            Assert.Equal(3, handler.CallCount);

            phase = 2;
            clock.Advance(TimeSpan.FromMinutes(16)); // Total 31 min > ConfirmedMissTtl (30 min)
            var hitAfterMissExpiry = await mgr.ResolveGameDiscordAppIdAsync("Unlisted Indie Game");
            Assert.True(hitAfterMissExpiry.IsCustomGameApp);
            Assert.Equal("888888", hitAfterMissExpiry.ClientId);
            Assert.Equal(4, handler.CallCount);
        }

        [Fact]
        public async Task ArtworkResolver_RecoversAfterTransientStoreFailureAndRespectsSuccessTtl()
        {
            var clock = new TestTimeProvider();
            int storeCalls = 0;
            bool storeHealthy = false;
            string storeJson = @"{
                ""Products"": [{
                    ""ProductId"": ""9NBLGGH12345"",
                    ""ProductFamily"": ""Games"",
                    ""LocalizedProperties"": [{
                        ""ProductTitle"": ""Grand Theft Auto VI"",
                        ""PublisherWebsiteUri"": ""https://www.rockstargames.com"",
                        ""Images"": [
                            { ""ImagePurpose"": ""BoxArt"", ""Uri"": ""//store-images.s-microsoft.com/box.jpg"", ""Width"": 1000, ""Height"": 1000 },
                            { ""ImagePurpose"": ""SuperHeroArt"", ""Uri"": ""//store-images.s-microsoft.com/hero.jpg"", ""Width"": 1920, ""Height"": 1080 }
                        ]
                    }]
                }]
            }";

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri!.AbsoluteUri.Contains("displaycatalog.mp.microsoft.com"))
                {
                    storeCalls++;
                    if (!storeHealthy)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(storeJson, Encoding.UTF8, "application/json") };
                }
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            });

            using var http = new HttpClient(handler);
            using var resolver = new ArtworkResolverService(new LocalXboxAppReader(), http, clock);
            var settings = new AppSettings { ImageSourceMode = "XboxOfficial" };

            // 1. Store fails transiently -> returns fallback, cools down 60s
            var r1 = await resolver.ResolveArtworkAsync("2035456122", "Grand Theft Auto VI", settings);
            Assert.Equal("xbox_one", r1.IconUrl);
            Assert.Equal(1, storeCalls);

            // 2. After 61s cooldown + Store recovers -> resolves official BoxArt & StoreUrl!
            storeHealthy = true;
            clock.Advance(TimeSpan.FromSeconds(65));
            var r2 = await resolver.ResolveArtworkAsync("2035456122", "Grand Theft Auto VI", settings);
            Assert.Equal("https://store-images.s-microsoft.com/box.jpg", r2.IconUrl);
            Assert.Equal("https://www.xbox.com/games/store/-/9NBLGGH12345", r2.StoreUrl);
            Assert.Equal(2, storeCalls);

            // 3. Within 6h success TTL -> served from cache without hitting network
            clock.Advance(TimeSpan.FromHours(2));
            _ = await resolver.ResolveArtworkAsync("2035456122", "Grand Theft Auto VI", settings);
            Assert.Equal(2, storeCalls);

            // 4. After 6h TTL -> refreshes fresh artwork cleanly
            clock.Advance(TimeSpan.FromHours(5));
            _ = await resolver.ResolveArtworkAsync("2035456122", "Grand Theft Auto VI", settings);
            Assert.Equal(3, storeCalls);
        }

        [Fact]
        public void UnicodeAndEmojiHandling_PreservesValidRunesAcrossCjkAndSurrogatePairs()
        {
            // CJK characters are 3 UTF-8 bytes each; 50 CJK chars = 150 UTF-8 bytes (> 128 byte limit)
            string cjk = new string('龍', 50);
            string truncCjk = DiscordPresenceManager.TruncateDiscordString(cjk, 128);
            Assert.True(Encoding.UTF8.GetByteCount(truncCjk) <= 128);
            Assert.EndsWith("...", truncCjk, StringComparison.Ordinal);
            // Verify UTF-8 round-trip contains zero replacement characters (no split surrogate pairs)
            Assert.DoesNotContain('\uFFFD', truncCjk);

            // 4-byte emoji repeated 10 times = 40 UTF-8 bytes (> 32 byte button label limit)
            string emojis = "🏆🏆🏆🏆🏆🏆🏆🏆🏆🏆";
            string truncEmojis = DiscordPresenceManager.TruncateUtf8Bytes(emojis, 32, appendEllipsis: false);
            Assert.Equal(32, Encoding.UTF8.GetByteCount(truncEmojis));
            Assert.Equal(8, truncEmojis.EnumerateRunes().Count());

            // Single character padded to minimum 2 UTF-8 bytes required by Discord
            Assert.Equal("X ", DiscordPresenceManager.TruncateDiscordString("X", 128));
        }

        [Fact]
        public async Task DiscordNeverLaunched_DoesNotRecycleAcross50s100s150sAndRestoresLatestPresenceOnLaunch()
        {
            var clock = new TestTimeProvider();
            var createdClients = new List<FakeDiscordRpcClientAdapter>();
            var statusEvents = new List<string>();
            string catalogJson = @"[{ ""id"": ""555555"", ""name"": ""Halo Infinite"", ""aliases"": [] }]";

            using var handler = new StubHttpMessageHandler((_, _) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogJson, Encoding.UTF8, "application/json") });
            using var http = new HttpClient(handler);
            using var mgr = new DiscordPresenceManager(http, Path.Combine(_tempDir, "never_launched.json"), clock, id =>
            {
                var fake = new FakeDiscordRpcClientAdapter(id);
                createdClients.Add(fake);
                return fake;
            });
            mgr.OnStatusChanged += statusEvents.Add;

            var title = new XboxTitlePresence { TitleId = "1", Name = "Halo Infinite", RichPresence = "Main Menu" };
            var device = new XboxDevicePresence { DeviceType = "Scarlett" };
            var artwork = new ResolvedGameArtwork { TitleName = "Halo Infinite", IconUrl = "https://cdn.example.com/halo.png" };
            var settings = new AppSettings();
            DateTime sessionStart = clock.GetUtcNow().UtcDateTime.AddMinutes(-10);

            // Initial poll while Discord is NOT open
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: sessionStart);
            Assert.Single(createdClients);
            createdClients[0].SimulateConnectionFailed();

            // Repeated polls across 50s, 100s, 150s, and 300s while Discord remains closed:
            // client must NEVER be recycled, SetPresence must NOT be spammed, and status must NOT flicker
            foreach (int deltaSeconds in new[] { 50, 50, 50, 150 })
            {
                clock.Advance(TimeSpan.FromSeconds(deltaSeconds));
                createdClients[0].SimulateConnectionFailed();
                await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: sessionStart);
            }

            Assert.Single(createdClients);
            Assert.False(createdClients[0].IsDisposed);
            Assert.Empty(createdClients[0].SentPresences);
            Assert.Equal(2, statusEvents.Count); // Only initial "Connecting..." + single "Waiting..." (no flickering)

            // Game state changes while Discord is still closed -> stored as latest desired presence
            title.RichPresence = "Ranked Slayer - Live Fire";
            clock.Advance(TimeSpan.FromSeconds(10));
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: sessionStart);
            Assert.Single(createdClients);
            Assert.Empty(createdClients[0].SentPresences);

            // User launches Discord -> OnReady fires and immediately pushes the LATEST presence & original session start
            createdClients[0].SimulateReady("player1");
            Assert.True(mgr.IsConnected);
            Assert.Single(createdClients[0].SentPresences);
            Assert.Equal("Ranked Slayer - Live Fire", createdClients[0].SentPresences[0].Details);
            Assert.Equal(new Timestamps(sessionStart).StartUnixMilliseconds, createdClients[0].SentPresences[0].Timestamps?.StartUnixMilliseconds);
        }

        [Fact]
        public async Task DiscordDisconnectedAfterConnect_UsesBoundedExponentialBackoffAndSuppressesStatusFlicker()
        {
            var clock = new TestTimeProvider();
            var createdClients = new List<FakeDiscordRpcClientAdapter>();
            var statusEvents = new List<string>();
            string catalogJson = @"[{ ""id"": ""555555"", ""name"": ""Halo Infinite"", ""aliases"": [] }]";

            using var handler = new StubHttpMessageHandler((_, _) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogJson, Encoding.UTF8, "application/json") });
            using var http = new HttpClient(handler);
            using var mgr = new DiscordPresenceManager(http, Path.Combine(_tempDir, "backoff.json"), clock, id =>
            {
                var fake = new FakeDiscordRpcClientAdapter(id);
                createdClients.Add(fake);
                return fake;
            });
            mgr.OnStatusChanged += statusEvents.Add;

            var title = new XboxTitlePresence { TitleId = "1", Name = "Halo Infinite", RichPresence = "Campaign" };
            var device = new XboxDevicePresence { DeviceType = "Scarlett" };
            var artwork = new ResolvedGameArtwork { TitleName = "Halo Infinite", IconUrl = "https://cdn.example.com/halo.png" };
            var settings = new AppSettings();
            DateTime sessionStart = clock.GetUtcNow().UtcDateTime.AddMinutes(-20);

            // Connect initially, then Discord closes unexpectedly
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: sessionStart);
            createdClients[0].SimulateReady("player1");
            createdClients[0].SimulateClosed();
            int statusCountAfterClose = statusEvents.Count;

            // +50s (>= 45s backoff #1) -> Recycle #1 (2 clients total), NO "Connecting..." flicker
            clock.Advance(TimeSpan.FromSeconds(50));
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: sessionStart);
            Assert.Equal(2, createdClients.Count);
            Assert.True(createdClients[0].IsDisposed);
            Assert.Equal(statusCountAfterClose, statusEvents.Count);

            // +50s more (total 50s since recycle #1 < 120s backoff #2) -> NO recycle yet
            clock.Advance(TimeSpan.FromSeconds(50));
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: sessionStart);
            Assert.Equal(2, createdClients.Count);

            // +75s more (total 125s >= 120s backoff #2) -> Recycle #2 (3 clients total)
            clock.Advance(TimeSpan.FromSeconds(75));
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: sessionStart);
            Assert.Equal(3, createdClients.Count);
            Assert.True(createdClients[1].IsDisposed);

            // +305s (>= 300s backoff #3) -> Recycle #3 (4 clients total — final bounded recycle)
            clock.Advance(TimeSpan.FromSeconds(305));
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: sessionStart);
            Assert.Equal(4, createdClients.Count);
            Assert.True(createdClients[2].IsDisposed);

            // +1000s later -> NO further recycling (bounded at 3 attempts), zero status flicker
            clock.Advance(TimeSpan.FromSeconds(1000));
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: sessionStart);
            Assert.Equal(4, createdClients.Count);
            Assert.Equal(statusCountAfterClose, statusEvents.Count);

            // Stale callbacks from old disposed clients MUST be ignored
            createdClients[0].SimulateReady("stale0");
            createdClients[2].SimulateReady("stale2");
            Assert.False(mgr.IsConnected);

            // Active client connects when Discord reopens -> restores exact presence & timer
            createdClients[3].SimulateReady("player1");
            Assert.True(mgr.IsConnected);
            Assert.Single(createdClients[3].SentPresences);
            Assert.Equal("Campaign", createdClients[3].SentPresences[0].Details);
            Assert.Equal(new Timestamps(sessionStart).StartUnixMilliseconds, createdClients[3].SentPresences[0].Timestamps?.StartUnixMilliseconds);
        }

        [Fact]
        public async Task ArtworkResolver_Applies3MinuteCooldownOnCommunityJsonFailurePreservesStaleAndRetriesAfterCooldown()
        {
            var clock = new TestTimeProvider();
            int gamesListCalls = 0;
            int phase = 0; // 0 = initial success, 1 = 503 outage, 2 = recovered with updated art

            string v1Json = @"{ ""GamesList"": [{ ""Games"": [{ ""titlename"": ""Starfield"", ""titleicon"": ""https://cdn.example.com/v1.png"", ""titlebackground"": ""https://cdn.example.com/v1bg.png"", ""type"": 1 }] }] }";
            string v2Json = @"{ ""GamesList"": [{ ""Games"": [{ ""titlename"": ""Starfield"", ""titleicon"": ""https://cdn.example.com/v2.png"", ""titlebackground"": ""https://cdn.example.com/v2bg.png"", ""type"": 1 }] }] }";

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri!.AbsoluteUri.Contains("Games%20List.json"))
                {
                    gamesListCalls++;
                    if (phase == 0)
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v1Json, Encoding.UTF8, "application/json") };
                    if (phase == 1)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(v2Json, Encoding.UTF8, "application/json") };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            using var resolver = new ArtworkResolverService(new LocalXboxAppReader(), http, clock);
            var settings = new AppSettings { ImageSourceMode = "GamesListJson" };

            // 1. Initial load succeeds
            var r1 = await resolver.ResolveArtworkAsync("", "Starfield", settings);
            Assert.Equal("https://cdn.example.com/v1.png", r1.IconUrl);
            Assert.Equal(1, gamesListCalls);

            // 2. After 6h TTL expires while GitHub Raw is down -> fails once, preserves stale v1 entry, enters 3-min cooldown
            phase = 1;
            clock.Advance(TimeSpan.FromHours(6).Add(TimeSpan.FromMinutes(1)));
            var r2 = await resolver.ResolveArtworkAsync("", "Starfield", settings);
            Assert.Equal("https://cdn.example.com/v1.png", r2.IconUrl);
            Assert.Equal(2, gamesListCalls);

            // 3. Subsequent uncached game lookups during the 3-minute cooldown must NOT stall/hammer GitHub Raw
            clock.Advance(TimeSpan.FromSeconds(70));
            var rOther = await resolver.ResolveArtworkAsync("", "Another Uncached Game", settings);
            Assert.Equal("xbox_one", rOther.IconUrl);
            Assert.Equal(2, gamesListCalls);

            // 4. After 3-minute cooldown expires and GitHub recovers -> fetches fresh v2 artwork automatically
            phase = 2;
            clock.Advance(TimeSpan.FromMinutes(3));
            var r3 = await resolver.ResolveArtworkAsync("", "Starfield", settings);
            Assert.Equal("https://cdn.example.com/v2.png", r3.IconUrl);
            Assert.Equal(3, gamesListCalls);
        }

        [Fact]
        public async Task ArtworkResolver_SteamGridDbApiKeyChangeInvalidatesCachedFallbackWithoutExposingKey()
        {
            var clock = new TestTimeProvider();
            const string secretValidKey = "sgdb-super-secret-valid-key-999";
            int sgdbSearchCalls = 0;

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("Ignore%20List.json"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(@"{""IgnoreList"":[]}", Encoding.UTF8, "application/json") };

                if (url.Contains("steamgriddb.com/api/v2/search/autocomplete"))
                {
                    sgdbSearchCalls++;
                    string? token = req.Headers.Authorization?.Parameter;
                    if (token != secretValidKey)
                        return new HttpResponseMessage(HttpStatusCode.Unauthorized);

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""data"":[{""id"":42,""name"":""Halo Infinite""}]}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("steamgriddb.com/api/v2/grids/game/42"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""data"":[{""url"":""https://cdn2.steamgriddb.com/grid/halo.png""}]}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("steamgriddb.com/api/v2/heroes/game/42"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""data"":[{""url"":""https://cdn2.steamgriddb.com/hero/halo.png""}]}", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            using var resolver = new ArtworkResolverService(new LocalXboxAppReader(), http, clock);

            // Fingerprint must never expose raw API key
            string fp = ArtworkResolverService.ComputeApiKeyFingerprint(secretValidKey);
            Assert.DoesNotContain(secretValidKey, fp, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual("none", fp);

            // 1. Empty key -> default fallback (must NOT poison future valid key)
            var settings = new AppSettings { ImageSourceMode = "SteamGridDB", SteamGridDbApiKey = "" };
            var rEmpty = await resolver.ResolveArtworkAsync("", "Halo Infinite", settings);
            Assert.Equal("xbox_one", rEmpty.IconUrl);

            // 2. Invalid key (401) -> default fallback (must NOT poison future valid key)
            settings.SteamGridDbApiKey = "wrong-typo-key";
            var rBad = await resolver.ResolveArtworkAsync("", "Halo Infinite", settings);
            Assert.Equal("xbox_one", rBad.IconUrl);
            Assert.Equal(1, sgdbSearchCalls);

            // 3. Valid key entered 1 second later -> resolves SteamGridDB immediately without waiting 6h TTL!
            settings.SteamGridDbApiKey = secretValidKey;
            var rGood = await resolver.ResolveArtworkAsync("", "Halo Infinite", settings);
            Assert.Equal("https://cdn2.steamgriddb.com/grid/halo.png", rGood.IconUrl);
            Assert.Equal("https://cdn2.steamgriddb.com/hero/halo.png", rGood.BackgroundUrl);
            Assert.Equal(2, sgdbSearchCalls);
        }

        [Fact]
        public async Task ArtworkResolver_CommunityListsUsePinnedCommitShaAndSanitizeMalformedEntries()
        {
            Assert.DoesNotContain("/main/", ArtworkResolverService.GamesListJsonUrl, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/main/", ArtworkResolverService.IgnoreListJsonUrl, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(40, ArtworkResolverService.CommunityListsPinnedCommitSha.Length);
            Assert.Contains(ArtworkResolverService.CommunityListsPinnedCommitSha, ArtworkResolverService.GamesListJsonUrl, StringComparison.Ordinal);

            string malformedJson = @"{
                ""GamesList"": [
                    ""not-an-object"",
                    {
                        ""Games"": [
                            123,
                            {
                                ""titlename"": ""BadTypeGame"",
                                ""titleicon"": ""javascript:alert(1)"",
                                ""titlebackground"": ""file:///C:/Windows/win.ini"",
                                ""type"": 999
                            }
                        ]
                    }
                ]
            }";

            using var handler = new StubHttpMessageHandler((_, _) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(malformedJson, Encoding.UTF8, "application/json") });
            using var http = new HttpClient(handler);
            using var resolver = new ArtworkResolverService(new LocalXboxAppReader(), http);

            var art = await resolver.ResolveArtworkAsync("", "BadTypeGame", new AppSettings { ImageSourceMode = "GamesListJson" });
            Assert.Equal("xbox_one", art.IconUrl);
            Assert.Equal("", art.BackgroundUrl);
            Assert.Equal(1, art.ActivityType); // Out-of-range type clamped safely to 1 (Playing)
        }

        [Fact]
        public async Task ArtworkResolver_IgnoreListFailurePrevents6HourNegativeCachePreservesStaleAndRecoversAfterCooldown()
        {
            var clock = new TestTimeProvider();
            int ignoreListCalls = 0;
            int sgdbSearchCalls = 0;
            int ignorePhase = 0; // 0 = 503 outage, 1 = healthy Ignore List, 2 = post-6h 503 outage (stale preserved!)

            string ignoreListJson = @"{ ""IgnoreList"": [{ ""titlename"": ""Halo Infinite (Campaign)"", ""ignore"": [""(Campaign)""] }] }";

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("Ignore%20List.json"))
                {
                    ignoreListCalls++;
                    if (ignorePhase is 0 or 2)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ignoreListJson, Encoding.UTF8, "application/json") };
                }
                if (url.Contains("steamgriddb.com/api/v2/search/autocomplete/"))
                {
                    sgdbSearchCalls++;
                    // SteamGridDB only matches the stripped title "Halo Infinite", returning empty data for un-stripped "(Campaign)"
                    if (url.EndsWith("/Halo%20Infinite", StringComparison.OrdinalIgnoreCase))
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(@"{""data"":[{""id"":42,""name"":""Halo Infinite""}]}", Encoding.UTF8, "application/json")
                        };
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(@"{""data"":[]}", Encoding.UTF8, "application/json") };
                }
                if (url.Contains("steamgriddb.com/api/v2/grids/game/42"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(@"{""data"":[{""url"":""https://cdn2.steamgriddb.com/grid/halo.png""}]}", Encoding.UTF8, "application/json") };
                if (url.Contains("steamgriddb.com/api/v2/heroes/game/42"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(@"{""data"":[{""url"":""https://cdn2.steamgriddb.com/hero/halo.png""}]}", Encoding.UTF8, "application/json") };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            using var resolver = new ArtworkResolverService(new LocalXboxAppReader(), http, clock);
            var settings = new AppSettings { ImageSourceMode = "SteamGridDB", SteamGridDbApiKey = "valid-sgdb-key" };

            // 1. Ignore List fails (503) -> un-stripped SteamGridDB query returns empty data -> MUST use 60s transient TTL (NOT 6h!)
            var r1 = await resolver.ResolveArtworkAsync("", "Halo Infinite (Campaign)", settings);
            Assert.Equal("xbox_one", r1.IconUrl);
            Assert.Equal(1, ignoreListCalls);
            Assert.Equal(1, sgdbSearchCalls);

            // 2. At +30s (within 60s transient cache) -> served from cache without hitting Ignore List or SteamGridDB
            clock.Advance(TimeSpan.FromSeconds(30));
            var r2 = await resolver.ResolveArtworkAsync("", "Halo Infinite (Campaign)", settings);
            Assert.Equal("xbox_one", r2.IconUrl);
            Assert.Equal(1, ignoreListCalls);
            Assert.Equal(1, sgdbSearchCalls);

            // 3. At +75s (> 60s transient cache, still inside 3-minute Ignore List cooldown) -> retries SteamGridDB without hammering Ignore List
            clock.Advance(TimeSpan.FromSeconds(45));
            var r3 = await resolver.ResolveArtworkAsync("", "Halo Infinite (Campaign)", settings);
            Assert.Equal("xbox_one", r3.IconUrl);
            Assert.Equal(1, ignoreListCalls); // Cooldown respected!
            Assert.Equal(2, sgdbSearchCalls); // Proves 60s transient TTL expired (was NOT cached for 6 hours!)

            // 4. After 3-minute cooldown expires & Ignore List recovers -> strips "(Campaign)" and resolves SteamGridDB artwork!
            ignorePhase = 1;
            clock.Advance(TimeSpan.FromMinutes(3));
            var r4 = await resolver.ResolveArtworkAsync("", "Halo Infinite (Campaign)", settings);
            Assert.Equal("https://cdn2.steamgriddb.com/grid/halo.png", r4.IconUrl);
            Assert.Equal("https://cdn2.steamgriddb.com/hero/halo.png", r4.BackgroundUrl);
            Assert.Equal(2, ignoreListCalls);
            Assert.Equal(3, sgdbSearchCalls);

            // 5. After 6h TTL expires while Ignore List is down again -> stale Ignore List is preserved & applied during 3-min cooldown!
            ignorePhase = 2;
            clock.Advance(TimeSpan.FromHours(6).Add(TimeSpan.FromMinutes(1)));
            var r5 = await resolver.ResolveArtworkAsync("", "Halo Infinite (Campaign)", settings);
            Assert.Equal("https://cdn2.steamgriddb.com/grid/halo.png", r5.IconUrl);
            Assert.Equal(3, ignoreListCalls);
        }

        [Fact]
        public async Task ConcurrentSettingsMutationsAndReads_ProduceConsistentSnapshotsAcrossServices()
        {
            var settings = new AppSettings
            {
                Gamertag = "AlphaUser",
                Button1Mode = "Custom",
                Button1CustomLabel = "AlphaBtn",
                Button1CustomUrl = "https://alpha.example.com",
                StatsDisplayPlacement = "ThirdLine",
                StatShowHoursPlayed = true,
                StatShowAchievements = false,
                XstsToken = "tok",
                UserHash = "uhs",
                XstsExpiresAtUtc = DateTime.UtcNow.AddHours(2)
            };

            string catalogJson = @"[{ ""id"": ""555555"", ""name"": ""Halo Infinite"", ""aliases"": [] }]";
            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("discord.com"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogJson, Encoding.UTF8, "application/json") };
                if (url.Contains("titlehub.xboxlive.com"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(@"{""titles"":[{""achievement"":{""currentAchievements"":5,""currentGamerscore"":100,""totalGamerscore"":1000}}]}", Encoding.UTF8, "application/json") };
                if (url.Contains("userstats.xboxlive.com"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(@"{""statlistscollection"":[{""stats"":[{""name"":""MinutesPlayed"",""value"":""120""}]}]}", Encoding.UTF8, "application/json") };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            });

            using var http = new HttpClient(handler);
            using var mgr = new DiscordPresenceManager(http, Path.Combine(_tempDir, "concurrent_snap.json"), TimeProvider.System, id => new FakeDiscordRpcClientAdapter(id));
            using var xboxClient = new XboxLiveDirectClient(http);
            var settingsSvc = new SettingsService(Path.Combine(_tempDir, "concurrent_settings.json"));

            var title = new XboxTitlePresence { TitleId = "1", Name = "Halo Infinite", RichPresence = "Arena" };
            var device = new XboxDevicePresence { DeviceType = "Scarlett" };
            var artwork = new ResolvedGameArtwork { TitleName = "Halo Infinite", IconUrl = "https://cdn.example.com/halo.png" };
            var stats = new XboxGameLiveStats { MinutesPlayed = 120, CurrentAchievements = 5, CurrentGamerscore = 100, TotalGamerscore = 1000 };

            using var cts = new CancellationTokenSource();
            Task writer = Task.Run(() =>
            {
                for (int i = 0; i < 400 && !cts.IsCancellationRequested; i++)
                {
                    bool alpha = (i & 1) == 0;
                    settings.WithLock(s =>
                    {
                        s.Gamertag = alpha ? "AlphaUser" : "BetaUser";
                        s.Button1Mode = "Custom";
                        s.Button1CustomLabel = alpha ? "AlphaBtn" : "BetaBtn";
                        s.Button1CustomUrl = alpha ? "https://alpha.example.com" : "https://beta.example.com";
                        s.StatsDisplayPlacement = alpha ? "ThirdLine" : "HoverTooltip";
                        s.StatShowHoursPlayed = alpha;
                        s.StatShowAchievements = !alpha;
                    });
                    if (i % 50 == 0)
                        settingsSvc.EnqueueSave(settings);
                }
            });

            var readerTasks = new List<Task>();
            for (int t = 0; t < 4; t++)
            {
                readerTasks.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < 200; i++)
                    {
                        // Buttons snapshot MUST never mix Alpha label with Beta URL or vice-versa
                        var buttons = DiscordPresenceManager.ResolveConfiguredButtons(artwork, settings);
                        Assert.Single(buttons);
                        if (buttons[0].Label == "AlphaBtn")
                            Assert.Equal("https://alpha.example.com/", buttons[0].Url);
                        else
                        {
                            Assert.Equal("BetaBtn", buttons[0].Label);
                            Assert.Equal("https://beta.example.com/", buttons[0].Url);
                        }

                        // Stats summary MUST observe either pure Alpha (hours only) or pure Beta (achievements only)
                        string summary = DiscordPresenceManager.BuildStatsSummary(stats, device, settings);
                        bool hasHours = summary.Contains("2h played", StringComparison.Ordinal);
                        bool hasAch = summary.Contains("100/1000G", StringComparison.Ordinal);
                        Assert.True(hasHours ^ hasAch, $"Observed torn stats summary: '{summary}'");

                        if (i % 40 == 0)
                        {
                            await mgr.UpdatePresenceAsync(title, device, artwork, settings, stats);
                            _ = await xboxClient.GetGameLiveStatsAsync("123", "1", settings);
                        }
                    }
                }));
            }

            await Task.WhenAll(readerTasks.Append(writer)).WaitAsync(TimeSpan.FromSeconds(10));
            settingsSvc.FlushPendingSaves();
        }

        [Fact]
        public async Task DisposeWhileCatalogOrCommunityListDownloadInFlight_DefersSemaphoreDisposalWithoutThrowing()
        {
            var catalogEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCatalog = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gamesListEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseGamesList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var handler = new StubHttpMessageHandler(async (req, _, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("discord.com"))
                {
                    catalogEntered.TrySetResult();
                    await releaseCatalog.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
                }
                if (url.Contains("Games%20List.json"))
                {
                    gamesListEntered.TrySetResult();
                    await releaseGamesList.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(@"{""GamesList"":[]}", Encoding.UTF8, "application/json") };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var mgr = new DiscordPresenceManager(http, Path.Combine(_tempDir, "defer_dispose.json"));
            var resolver = new ArtworkResolverService(new LocalXboxAppReader(), http);

            Task<(string, string, bool)> catalogTask = mgr.ResolveGameDiscordAppIdAsync("Slow Game");
            Task<ResolvedGameArtwork> gamesListTask = resolver.ResolveArtworkAsync("", "Slow Game", new AppSettings { ImageSourceMode = "GamesListJson" });

            await Task.WhenAll(
                catalogEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)),
                gamesListEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)));

            // Dispose BOTH services while their semaphores are actively held!
            mgr.Dispose();
            resolver.Dispose();

            releaseCatalog.SetResult();
            releaseGamesList.SetResult();

            // Must unwind cleanly with ZERO ObjectDisposedException
            _ = await catalogTask.WaitAsync(TimeSpan.FromSeconds(2));
            _ = await gamesListTask.WaitAsync(TimeSpan.FromSeconds(2));
        }

        [Fact]
        public async Task DiscordFallbackPresence_UpdatesDeduplicationSignatureAndRespectsConnectionState()
        {
            var clock = new TestTimeProvider();
            var createdClients = new List<FakeDiscordRpcClientAdapter>();
            string catalogJson = @"[{ ""id"": ""555555"", ""name"": ""Halo Infinite"", ""aliases"": [] }]";

            using var handler = new StubHttpMessageHandler((_, _) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogJson, Encoding.UTF8, "application/json") });
            using var http = new HttpClient(handler);
            using var mgr = new DiscordPresenceManager(http, Path.Combine(_tempDir, "fallback_dedup.json"), clock, id =>
            {
                var fake = new FakeDiscordRpcClientAdapter(id);
                createdClients.Add(fake);
                return fake;
            });

            var title = new XboxTitlePresence { TitleId = "1", Name = "Halo Infinite", RichPresence = "Campaign" };
            var device = new XboxDevicePresence { DeviceType = "Scarlett" };
            var artwork = new ResolvedGameArtwork { TitleName = "Halo Infinite", IconUrl = "https://cdn.example.com/halo.png" };
            var settings = new AppSettings();
            DateTime start = clock.GetUtcNow().UtcDateTime;

            // Connect client first, then inject a one-time exception on primary SetPresence to trigger fallback path
            mgr.EnsureInitialized("555555");
            var client = createdClients[0];
            client.SimulateReady("player1");
            client.ThrowOnceOnSetPresence = true;

            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: start);
            Assert.Single(client.SentPresences); // Fallback presence sent once

            // Poll again 5s later (within 15s keepalive) -> deduplicated because fallback updated _lastSentSignature
            clock.Advance(TimeSpan.FromSeconds(5));
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: start);
            Assert.Single(client.SentPresences);
        }

        [Fact]
        public async Task DiscordZombiePipe_UnackedSendsTriggerAutoRecycleAndForceReconnectRestoresPresence()
        {
            var clock = new TestTimeProvider();
            var createdClients = new List<FakeDiscordRpcClientAdapter>();
            string catalogJson = @"[{ ""id"": ""555555"", ""name"": ""Grand Theft Auto VI"", ""aliases"": [] }]";
            string logPath = Path.Combine(_tempDir, "zombie_discord.log");

            using var logger = new DiagnosticLogger(logPath, timeProvider: clock);
            using var handler = new StubHttpMessageHandler((_, _) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogJson, Encoding.UTF8, "application/json") });
            using var http = new HttpClient(handler);
            using var mgr = new DiscordPresenceManager(http, Path.Combine(_tempDir, "zombie_cache.json"), clock, id =>
            {
                var fake = new FakeDiscordRpcClientAdapter(id);
                createdClients.Add(fake);
                return fake;
            }, logger);

            var title = new XboxTitlePresence { TitleId = "2035456122", Name = "Grand Theft Auto VI", RichPresence = "Exploring Vice City" };
            var device = new XboxDevicePresence { DeviceType = "Scarlett" };
            var artwork = new ResolvedGameArtwork { TitleName = "Grand Theft Auto VI", IconUrl = "https://cdn.example.com/gta6.png" };
            var settings = new AppSettings();
            DateTime start = clock.GetUtcNow().UtcDateTime.AddMinutes(-10);

            mgr.EnsureInitialized("555555");
            var firstClient = createdClients[0];
            firstClient.SimulateReady("player1");

            // Simulate Discord IPC pipe silently going half-open (no OnClose, no OnPresenceUpdate ACKs)
            firstClient.SuppressPresenceAck = true;

            // Send #1 (t=0s) -> unacked count = 1
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: start);
            Assert.Single(createdClients);
            Assert.Single(firstClient.SentPresences);

            // Send #2 (t=16s, keepalive) -> unacked count = 2, elapsed 16s < 25s -> no premature recycle yet
            clock.Advance(TimeSpan.FromSeconds(16));
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: start);
            Assert.Single(createdClients);
            Assert.Equal(2, firstClient.SentPresences.Count);

            // Poll at t=32s (elapsed 32s >= 25s, >=2 unacked sends) -> automatically recycles zombie pipe
            clock.Advance(TimeSpan.FromSeconds(16));
            await mgr.UpdatePresenceAsync(title, device, artwork, settings, sessionStartUtc: start);
            Assert.Equal(2, createdClients.Count);
            Assert.True(firstClient.IsDisposed);
            Assert.Equal(0, firstClient.ClearCount);

            // Fresh client connects and immediately re-pushes presence and ACKs cleanly
            var secondClient = createdClients[1];
            secondClient.SimulateReady("player1");
            Assert.True(mgr.IsConnected);
            Assert.Single(secondClient.SentPresences);
            Assert.Equal("Exploring Vice City", secondClient.SentPresences[0].Details);

            // Discord RPC Error event logs cleanly without throwing
            secondClient.SimulateError(4000, "Simulated Discord error");

            // Manual ForceReconnect tears down active pipe cleanly without clearing presence and re-pushes on Ready
            mgr.ForceReconnect();
            Assert.Equal(3, createdClients.Count);
            Assert.True(secondClient.IsDisposed);
            Assert.Equal(0, secondClient.ClearCount);

            var thirdClient = createdClients[2];
            thirdClient.SimulateReady("player1");
            Assert.Single(thirdClient.SentPresences);
            Assert.Equal("Exploring Vice City", thirdClient.SentPresences[0].Details);

            logger.Flush();
            string logText = File.ReadAllText(logPath);
            Assert.Contains("unacked zombie pipe", logText);
            Assert.Contains("Simulated Discord error", logText);
            Assert.Contains("Manually reconnecting Discord IPC client", logText);
            Assert.Contains("Discord ACKed presence update", logText);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
