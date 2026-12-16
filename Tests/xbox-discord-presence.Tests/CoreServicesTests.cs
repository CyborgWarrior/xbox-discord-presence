using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using XboxDiscordPresence.Models;
using XboxDiscordPresence.Services;
using Xunit;

namespace XboxDiscordPresence.Tests
{
    public sealed class CoreServicesTests
    {
        [Fact]
        public void PresenceSelector_IgnoresDashboardAndMediaAppsWhenConfigured()
        {
            var presence = new XboxUserPresenceResult
            {
                State = "Online",
                Devices =
                {
                    new XboxDevicePresence
                    {
                        DeviceType = "Scarlett",
                        Titles =
                        {
                            new XboxTitlePresence { TitleId = "1", Name = "Home", State = "Active", Placement = "Full" },
                            new XboxTitlePresence { TitleId = "2", Name = "YouTube", State = "Active", Placement = "Full" }
                        }
                    }
                }
            };

            var (devIgnored, titleIgnored, mediaApp) = PresenceSelector.SelectBestDeviceAndTitle(presence, "Auto", ignoreMediaApps: true);
            Assert.Null(devIgnored);
            Assert.Null(titleIgnored);
            Assert.Equal("YouTube", mediaApp);

            var (devAllowed, titleAllowed, _) = PresenceSelector.SelectBestDeviceAndTitle(presence, "Auto", ignoreMediaApps: false);
            Assert.NotNull(devAllowed);
            Assert.Equal("YouTube", titleAllowed!.Name);
        }

        [Fact]
        public void PresenceSelector_SkipsPcOnlinePlaceholderSoConsoleGameWins()
        {
            var presence = new XboxUserPresenceResult
            {
                State = "Online",
                Devices =
                {
                    new XboxDevicePresence
                    {
                        DeviceType = "WindowsOneCore",
                        Titles = { new XboxTitlePresence { TitleId = "1", Name = "Online", State = "Active", Placement = "Full" } }
                    },
                    new XboxDevicePresence
                    {
                        DeviceType = "Scarlett",
                        Titles = { new XboxTitlePresence { TitleId = "2", Name = "Grand Theft Auto VI", State = "Active", Placement = "Full" } }
                    }
                }
            };

            var (device, title, _) = PresenceSelector.SelectBestDeviceAndTitle(presence, "Auto", ignoreMediaApps: false);
            Assert.Equal("Scarlett", device!.DeviceType);
            Assert.Equal("Grand Theft Auto VI", title!.Name);
        }

        [Theory]
        [InlineData("Plex", 2)]
        [InlineData("Plex for Windows", 2)]
        [InlineData("YouTube TV", 2)]
        [InlineData("Spotify Music", 3)]
        [InlineData("Complex", 1)]
        [InlineData("Perplexity", 1)]
        public void ArtworkResolver_MatchesMediaKeywordsAsWholeWords(string titleName, int expectedActivityType)
        {
            Assert.Equal(expectedActivityType, ArtworkResolverService.DetermineDefaultActivityType(titleName));
        }

        [Fact]
        public void PresenceSelector_AdaptivePollDelayBackoffsCorrectly()
        {
            Assert.Equal(5, PresenceSelector.ComputeAdaptivePollDelaySeconds(5, adaptiveIdlePolling: true, hasActiveBroadcast: true, isOnlineOnDashboard: false, isPausedByFilter: false));
            Assert.Equal(15, PresenceSelector.ComputeAdaptivePollDelaySeconds(5, adaptiveIdlePolling: true, hasActiveBroadcast: false, isOnlineOnDashboard: true, isPausedByFilter: false));
            Assert.Equal(30, PresenceSelector.ComputeAdaptivePollDelaySeconds(5, adaptiveIdlePolling: true, hasActiveBroadcast: false, isOnlineOnDashboard: false, isPausedByFilter: false));
            Assert.Equal(5, PresenceSelector.ComputeAdaptivePollDelaySeconds(5, adaptiveIdlePolling: false, hasActiveBroadcast: false, isOnlineOnDashboard: false, isPausedByFilter: false));
        }

        [Fact]
        public void SessionTimerService_Applies16HourQuickResumeGuard()
        {
            DateTime now = new(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
            var title = new XboxTitlePresence { TitleId = "2035456122", Name = "Grand Theft Auto VI" };
            var settings = new AppSettings();

            // Recent launch (2 hours ago) -> honored
            var freshStats = new XboxGameLiveStats { LastTimePlayedUtc = now.AddHours(-2) };
            var (start1, _) = SessionTimerService.ResolveSessionStart(title, freshStats, settings, now);
            Assert.Equal(now.AddHours(-2), start1);

            // Stale Quick Resume (20 hours ago > 16h guard) -> falls back to now
            var staleStats = new XboxGameLiveStats { LastTimePlayedUtc = now.AddHours(-20) };
            var (start2, _) = SessionTimerService.ResolveSessionStart(title, staleStats, settings, now);
            Assert.Equal(now, start2);
        }

        [Fact]
        public void LocalXboxAppReader_RejectsNonGameWindowsAppsAndAcceptsGdkGames()
        {
            // Everyday UWP apps in WindowsApps MUST be rejected when no MicrosoftGame.config exists
            Assert.False(LocalXboxAppReader.IsVerifiedXboxGameExecutablePath(
                @"C:\Program Files\WindowsApps\Microsoft.WindowsCalculator_11.2405.2.0_x64__8wekyb3d8bbwe\CalculatorApp.exe",
                fileExists: _ => false));

            Assert.False(LocalXboxAppReader.IsVerifiedXboxGameExecutablePath(
                @"C:\Program Files\WindowsApps\Microsoft.WindowsNotepad_11.2405.13.0_x64__8wekyb3d8bbwe\Notepad\Notepad.exe",
                fileExists: _ => false));

            // Xbox App itself MUST be rejected even if a config existed
            Assert.False(LocalXboxAppReader.IsVerifiedXboxGameExecutablePath(
                @"C:\Program Files\WindowsApps\Microsoft.GamingApp_2408.1001.1.0_x64__8wekyb3d8bbwe\XboxPcApp.exe",
                fileExists: _ => true));

            // Real GDK game under WindowsApps WITH MicrosoftGame.config -> accepted
            Assert.True(LocalXboxAppReader.IsVerifiedXboxGameExecutablePath(
                @"C:\Program Files\WindowsApps\Rockstar.GTAVI_1.0.0.0_x64__abc\Content\GTAVI.exe",
                fileExists: p => p.EndsWith(@"Content\MicrosoftGame.config", StringComparison.OrdinalIgnoreCase)));

            // Standard XboxGames folder -> accepted
            Assert.True(LocalXboxAppReader.IsVerifiedXboxGameExecutablePath(
                @"C:\XboxGames\Forza Horizon 5\Content\ForzaHorizon5.exe",
                fileExists: _ => false));
        }

        [Fact]
        public void ArtworkResolver_NormalizeHttpsUrl_RejectsNonHttpSchemes()
        {
            Assert.Equal("https://store-images.s-microsoft.com/img.png", ArtworkResolverService.NormalizeHttpsUrl("//store-images.s-microsoft.com/img.png"));
            Assert.Equal("https://example.com/art.jpg", ArtworkResolverService.NormalizeHttpsUrl("http://example.com/art.jpg"));
            Assert.Equal("", ArtworkResolverService.NormalizeHttpsUrl("javascript:alert(1)"));
            Assert.Equal("", ArtworkResolverService.NormalizeHttpsUrl("file:///C:/Windows/System32/cmd.exe"));
            Assert.Equal("", ArtworkResolverService.NormalizeHttpsUrl("ms-msdt:/id"));
            Assert.Equal("", ArtworkResolverService.NormalizeHttpsUrl("mailto:user@example.com"));
            Assert.Equal("", ArtworkResolverService.NormalizeHttpsUrl("https://user:pass@example.com/secret.png"));
            Assert.Equal("", ArtworkResolverService.NormalizeHttpsUrl(@"\\attacker\share\evil.exe"));
            Assert.Equal("", ArtworkResolverService.NormalizeHttpsUrl("https://example.com/bad\nheader"));
        }

        [Fact]
        public void XboxLoginWindow_TryParseAuthCode_HandlesUrlsFragmentsAndRawCodes()
        {
            Assert.Equal("M.C512_BAY.2.U.abc123456",
                XboxLoginWindow.TryParseAuthCode("https://login.live.com/oauth20_desktop.srf?code=M.C512_BAY.2.U.abc123456&lc=1033", allowRawCode: false));

            Assert.Equal("M.C512_BAY.2.U.abc123456",
                XboxLoginWindow.TryParseAuthCode("M.C512_BAY.2.U.abc123456", allowRawCode: true));

            // Navigation events must NOT accept raw non-URL strings, fragments, wrong hosts, wrong paths, or HTTP downgrades
            Assert.Null(XboxLoginWindow.TryParseAuthCode("M.C512_BAY.2.U.abc123456", allowRawCode: false));
            Assert.Null(XboxLoginWindow.TryParseAuthCode("?code=M.C512_BAY.2.U.abc123456", allowRawCode: false));
            Assert.Null(XboxLoginWindow.TryParseAuthCode("https://login.live.com/oauth20_authorize.srf?client_id=123", allowRawCode: false));
            Assert.Null(XboxLoginWindow.TryParseAuthCode("https://idp.company.com/sso/callback?code=INTERMEDIATE_SSO", allowRawCode: false));
            Assert.Null(XboxLoginWindow.TryParseAuthCode("https://login.live.com/ppsecure/post.srf?code=WRONG_PATH", allowRawCode: false));
            Assert.Null(XboxLoginWindow.TryParseAuthCode("http://login.live.com/oauth20_desktop.srf?code=HTTP_DOWNGRADE", allowRawCode: false));
            Assert.Null(XboxLoginWindow.TryParseAuthCode("https://evil-login.live.com/oauth20_desktop.srf?code=SPOOFED_HOST", allowRawCode: false));
            Assert.Null(XboxLoginWindow.TryParseAuthCode("https://idp.company.com/callback?code=MANUAL_BAD_HOST", allowRawCode: true));
            Assert.Null(XboxLoginWindow.TryParseAuthCode("short", allowRawCode: true));

            // Manual query fragment paste remains supported when allowRawCode is true
            Assert.Equal("M.C512_BAY.2.U.abc123456",
                XboxLoginWindow.TryParseAuthCode("?code=M.C512_BAY.2.U.abc123456", allowRawCode: true));
        }

        [Fact]
        public void BoundedLruCache_EvictsLeastRecentlyUsedItem()
        {
            var cache = new BoundedLruCache<string, int>(capacity: 2);
            cache.Set("a", 1);
            cache.Set("b", 2);
            // Access "a" so "b" becomes least-recently used
            Assert.True(cache.TryGetValue("a", out int valA));
            Assert.Equal(1, valA);

            cache.Set("c", 3);
            Assert.Equal(2, cache.Count);
            Assert.True(cache.TryGetValue("a", out _));
            Assert.True(cache.TryGetValue("c", out _));
            Assert.False(cache.TryGetValue("b", out _));
        }

        [Fact]
        public void SingleInstanceService_SignalsPrimaryAndDisposesCleanly()
        {
            string suffix = Guid.NewGuid().ToString("N");
            using var activated = new ManualResetEventSlim(false);

            using (var primary = new SingleInstanceService(suffix))
            {
                Assert.True(primary.TryAcquirePrimaryInstance(() => activated.Set()));

                using var secondary = new SingleInstanceService(suffix);
                Assert.False(secondary.TryAcquirePrimaryInstance(() => { }));

                Assert.True(activated.Wait(TimeSpan.FromSeconds(2)));
            }
        }

        [Fact]
        public void OpenUrlSafe_RejectsNonHttpSchemes()
        {
            Assert.False(MainWindow.OpenUrlSafe("file:///C:/Windows/notepad.exe"));
            Assert.False(MainWindow.OpenUrlSafe("javascript:alert(1)"));
            Assert.False(MainWindow.OpenUrlSafe("cmd.exe"));
            Assert.False(MainWindow.OpenUrlSafe(""));
        }

        [Fact]
        public async Task SharedHttp_ReadBytesWithLimit_ThrowsWhenPayloadExceedsCap()
        {
            using var content = new ByteArrayContent(new byte[2048]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => SharedHttp.ReadBytesWithLimitAsync(content, maxBytes: 1024));
        }

        [Fact]
        public void PresenceSelector_ResumesMonitoringAfterSignInWhenExpected()
        {
            // Signed out while monitoring (even if QuietMode is off) -> must resume automatically on sign-in
            Assert.True(PresenceSelector.ShouldStartMonitoringAfterSignIn(
                isCurrentlyMonitoring: false, wasMonitoringBeforeSignOut: true, quietModeEnabled: false));

            // Fresh sign-in with auto-watch (QuietMode) enabled -> starts monitoring automatically
            Assert.True(PresenceSelector.ShouldStartMonitoringAfterSignIn(
                isCurrentlyMonitoring: false, wasMonitoringBeforeSignOut: false, quietModeEnabled: true));

            // Already monitoring (e.g. Reconnect Account while active) -> should poll instead of starting duplicate loop
            Assert.False(PresenceSelector.ShouldStartMonitoringAfterSignIn(
                isCurrentlyMonitoring: true, wasMonitoringBeforeSignOut: true, quietModeEnabled: true));

            // User had explicitly stopped watcher and QuietMode is off -> respects manual stop
            Assert.False(PresenceSelector.ShouldStartMonitoringAfterSignIn(
                isCurrentlyMonitoring: false, wasMonitoringBeforeSignOut: false, quietModeEnabled: false));
        }

        [Fact]
        public void LocalXboxAppReader_TryMatchLocalWindowCandidate_BlocksNonGameAppsWithMisleadingTitles()
        {
            var summary = new LocalXboxCacheSummary { FoundDatabase = true };
            var haloRec = new CachedTitleRecord { TitleId = "2043073184", Name = "Halo Infinite" };
            var storeRec = new CachedTitleRecord { TitleId = "9999", Name = "Microsoft Store" };
            summary.TitlesByName["Halo Infinite"] = haloRec;
            summary.TitlesByName["Microsoft Store"] = storeRec;

            // Misleading window titles on Notepad, browsers, VLC, and Microsoft Store MUST be rejected
            Assert.Null(LocalXboxAppReader.TryMatchLocalWindowCandidate(
                "Halo Infinite", @"C:\Windows\System32\notepad.exe", DateTime.UtcNow, summary, _ => false));
            Assert.Null(LocalXboxAppReader.TryMatchLocalWindowCandidate(
                "Halo Infinite", @"C:\Program Files\WindowsApps\Microsoft.WindowsNotepad_11.2405_x64__8wekyb3d8bbwe\Notepad\Notepad.exe", DateTime.UtcNow, summary, _ => false));
            Assert.Null(LocalXboxAppReader.TryMatchLocalWindowCandidate(
                "Halo Infinite", @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", DateTime.UtcNow, summary, _ => false));
            Assert.Null(LocalXboxAppReader.TryMatchLocalWindowCandidate(
                "Halo Infinite", @"C:\Program Files\VideoLAN\VLC\vlc.exe", DateTime.UtcNow, summary, _ => false));
            Assert.Null(LocalXboxAppReader.TryMatchLocalWindowCandidate(
                "Microsoft Store", @"C:\Program Files\WindowsApps\Microsoft.WindowsStore_22408_x64__8wekyb3d8bbwe\WinStore.App.exe", DateTime.UtcNow, summary, _ => false));

            // Legitimate GDK game under WindowsApps WITH MicrosoftGame.config -> matched with TitleId
            var gdkMatch = LocalXboxAppReader.TryMatchLocalWindowCandidate(
                "Halo Infinite",
                @"C:\Program Files\WindowsApps\Microsoft.HaloInfinite_1.0_x64__8wekyb3d8bbwe\Content\HaloInfinite.exe",
                DateTime.UtcNow,
                summary,
                fileExists: p => p.EndsWith(@"Content\MicrosoftGame.config", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(gdkMatch);
            Assert.Equal("2043073184", gdkMatch!.TitleId);

            // Legitimate XboxGames folder executable -> matched with TitleId
            var xboxGamesMatch = LocalXboxAppReader.TryMatchLocalWindowCandidate(
                "Halo Infinite",
                @"C:\XboxGames\Halo Infinite\Content\HaloInfinite.exe",
                DateTime.UtcNow,
                summary,
                _ => false);
            Assert.NotNull(xboxGamesMatch);
            Assert.Equal("2043073184", xboxGamesMatch!.TitleId);

            // Legitimate custom-installed Win32 PC game matching cached title -> matched
            var customGameMatch = LocalXboxAppReader.TryMatchLocalWindowCandidate(
                "Halo Infinite",
                @"D:\Games\Halo Infinite\HaloInfinite.exe",
                DateTime.UtcNow,
                summary,
                _ => false);
            Assert.NotNull(customGameMatch);
            Assert.Equal("2043073184", customGameMatch!.TitleId);
        }

        [Fact]
        public async Task SafeRedirectHandler_BlocksUnsafeRedirectsAndAllowsValidCdnRedirects()
        {
            static Task<IPAddress[]> FakeDns(string host, CancellationToken _)
            {
                if (host.Equals("private-alias.example.com", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") });
                return Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") });
            }

            // 1. HTTPS -> HTTP downgrade MUST be blocked
            using (var inner = new StubHttpMessageHandler((_, _) =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("http://cdn.example.com/art.png");
                return r;
            }))
            using (var http = new HttpClient(new SafeRedirectHandler(inner, 5, FakeDns)))
            {
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    SharedHttp.GetBytesWithLimitAsync(http, "https://cdn.example.com/art.png", 1024, TimeSpan.FromSeconds(5)));
            }

            // 2. Allowed host -> disallowed host (per-request validator) MUST be blocked
            using (var inner = new StubHttpMessageHandler((_, _) =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://evil.example.com/color.json");
                return r;
            }))
            using (var http = new HttpClient(new SafeRedirectHandler(inner, 5, FakeDns)))
            {
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    SharedHttp.GetStringWithLimitAsync(
                        http,
                        "https://dlassets-ssl.xboxlive.com/color.json",
                        1024,
                        TimeSpan.FromSeconds(5),
                        redirectTargetValidator: uri => XboxLiveDirectClient.IsAllowedXboxAssetUrl(uri.AbsoluteUri)));
            }

            // 3. Redirects to localhost, 127.0.0.1, RFC1918, and DNS-resolved private IPs MUST be blocked
            foreach (string privateTarget in new[]
            {
                "https://localhost/secret",
                "https://127.0.0.1/secret",
                "https://192.168.1.1/router",
                "https://169.254.169.254/latest/meta-data",
                "https://private-alias.example.com/internal"
            })
            {
                using var inner = new StubHttpMessageHandler((_, _) =>
                {
                    var r = new HttpResponseMessage(HttpStatusCode.Found);
                    r.Headers.Location = new Uri(privateTarget);
                    return r;
                });
                using var http = new HttpClient(new SafeRedirectHandler(inner, 5, FakeDns));
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    SharedHttp.GetBytesWithLimitAsync(http, "https://cdn.example.com/start.png", 1024, TimeSpan.FromSeconds(5)));
            }

            // 4. Redirect loops MUST be blocked cleanly at hop limit
            using (var inner = new StubHttpMessageHandler((_, _) =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://cdn.example.com/loop.png");
                return r;
            }))
            using (var http = new HttpClient(new SafeRedirectHandler(inner, maxRedirects: 3, FakeDns)))
            {
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    SharedHttp.GetBytesWithLimitAsync(http, "https://cdn.example.com/loop.png", 1024, TimeSpan.FromSeconds(5)));
                Assert.Equal(4, inner.CallCount); // Initial + 3 hops, blocked on 4th redirect
            }

            // 5. Legitimate HTTPS CDN redirect succeeds and strips Authorization across origins
            bool sawAuthOnCdn = false;
            using (var inner = new StubHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri!.Host == "store-images.s-microsoft.com")
                {
                    var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                    r.Headers.Location = new Uri("https://cdn2.steamgriddb.com/final.png");
                    return r;
                }
                sawAuthOnCdn = req.Headers.Authorization != null;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 })
                };
            }))
            using (var http = new HttpClient(new SafeRedirectHandler(inner, 5, FakeDns)))
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://store-images.s-microsoft.com/box.jpg");
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "secret-token");
                using var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.False(sawAuthOnCdn);
            }
        }

        [Fact]
        public void PresenceSelector_AllowsLocalPcDetectionWhenCloudAuthExpiredOrUnavailable()
        {
            // When cloud Xbox auth expired (InvalidGrant / 401) or signed out, local PC detection MUST still run
            Assert.True(PresenceSelector.ShouldAttemptLocalPcDetection(
                hasCloudGame: false, enableLocalPcDetection: true, isTransientCloudOutage: false));

            // When cloud game is already active, skip local PC scan
            Assert.False(PresenceSelector.ShouldAttemptLocalPcDetection(
                hasCloudGame: true, enableLocalPcDetection: true, isTransientCloudOutage: false));

            // When user disabled local PC detection, respect toggle
            Assert.False(PresenceSelector.ShouldAttemptLocalPcDetection(
                hasCloudGame: false, enableLocalPcDetection: false, isTransientCloudOutage: false));

            // Adaptive idle polling still backs off cleanly to 30s when idle/expired
            Assert.Equal(30, PresenceSelector.ComputeAdaptivePollDelaySeconds(
                configuredIntervalSeconds: 5, adaptiveIdlePolling: true, hasActiveBroadcast: false, isOnlineOnDashboard: false, isPausedByFilter: false));
        }

        [Fact]
        public async Task SafeRedirectHandler_BlocksDirectInitialRequestsToPrivateLoopbackAndPrivateDns_AllowsPublicHttps()
        {
            static Task<IPAddress[]> FakeDns(string host, CancellationToken _)
            {
                if (host.Equals("private-alias.example.com", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") });
                return Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") });
            }

            // Direct initial (hop == 0) requests to loopback, RFC1918, link-local metadata, private suffixes & private DNS MUST be blocked BEFORE hitting inner handler
            foreach (string directUnsafeUrl in new[]
            {
                "https://127.0.0.1/secret.png",
                "https://192.168.1.1/router.png",
                "https://169.254.169.254/latest/meta-data",
                "https://localhost/secret.png",
                "https://localhost./secret.png",
                "https://printer.local/icon.png",
                "https://metadata.internal/token",
                "https://[::1]/loopback.png",
                "https://private-alias.example.com/internal.png"
            })
            {
                using var inner = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK));
                using var http = new HttpClient(new SafeRedirectHandler(inner, 5, FakeDns));
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    SharedHttp.GetBytesWithLimitAsync(http, directUnsafeUrl, 1024, TimeSpan.FromSeconds(5)));
                Assert.Equal(0, inner.CallCount);
            }

            // Per-request allowlist validator also blocks disallowed hosts on hop == 0
            using (var inner = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)))
            using (var http = new HttpClient(new SafeRedirectHandler(inner, 5, FakeDns)))
            {
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    SharedHttp.GetStringWithLimitAsync(
                        http,
                        "https://evil.example.com/color.json",
                        1024,
                        TimeSpan.FromSeconds(5),
                        redirectTargetValidator: uri => XboxLiveDirectClient.IsAllowedXboxAssetUrl(uri.AbsoluteUri)));
                Assert.Equal(0, inner.CallCount);
            }

            // Legitimate public HTTPS CDN destinations remain allowed on hop == 0
            using (var inner = new StubHttpMessageHandler((_, _) =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) }))
            using (var http = new HttpClient(new SafeRedirectHandler(inner, 5, FakeDns)))
            {
                byte[] bytes = await SharedHttp.GetBytesWithLimitAsync(http, "https://cdn2.steamgriddb.com/grid/halo.png", 1024, TimeSpan.FromSeconds(5));
                Assert.Equal(3, bytes.Length);
                Assert.Equal(1, inner.CallCount);
            }
        }
    }
}
