using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XboxDiscordPresence.Models;
using XboxDiscordPresence.Services;
using Xunit;

namespace XboxDiscordPresence.Tests
{
    internal sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> _responder;
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public StubHttpMessageHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder)
        {
            _responder = (req, n, _) => Task.FromResult(responder(req, n));
        }

        public StubHttpMessageHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> asyncResponder)
        {
            _responder = asyncResponder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int call = Interlocked.Increment(ref _callCount);
            return _responder(request, call, cancellationToken);
        }
    }

    public sealed class XboxLiveDirectClientTests : IDisposable
    {
        private readonly string _tempDir;

        public XboxLiveDirectClientTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "XboxLiveTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [Fact]
        public void ParsePresenceJson_ParsesDirectAndWrappedPayloads()
        {
            string json = @"{
                ""content"": {
                    ""xuid"": ""2535400000000001"",
                    ""state"": ""Online"",
                    ""devices"": [{
                        ""type"": ""Scarlett"",
                        ""titles"": [{
                            ""id"": ""2035456122"",
                            ""name"": ""Grand Theft Auto VI"",
                            ""placement"": ""Full"",
                            ""state"": ""Active"",
                            ""activity"": { ""richPresence"": ""Story Mode - Vice Beach"" }
                        }]
                    }]
                }
            }";

            var result = XboxLiveDirectClient.ParsePresenceJson(json);
            Assert.Equal("Online", result.State);
            Assert.Single(result.Devices);
            Assert.Equal("Xbox Series X|S", result.Devices[0].FriendlyName);
            Assert.Equal("Story Mode - Vice Beach", result.Devices[0].Titles[0].RichPresence);
        }

        [Fact]
        public void ParseUserStatsBatchJson_HandlesStringAndNumericOrdinals()
        {
            string json = @"{
                ""groups"": [{
                    ""name"": ""Hero"",
                    ""statlistscollection"": [{
                        ""stats"": [
                            {
                                ""name"": ""Stat2"",
                                ""value"": ""12"",
                                ""groupproperties"": { ""Ordinal"": 2, ""DisplayName"": ""Challenges Completed"", ""DisplayFormat"": ""Integer"" }
                            },
                            {
                                ""name"": ""Stat1"",
                                ""value"": ""47.5"",
                                ""groupproperties"": { ""Ordinal"": ""1"", ""DisplayName"": ""Story Completed"", ""DisplayFormat"": ""Percentage"" }
                            }
                        ]
                    }]
                }],
                ""statlistscollection"": [{
                    ""stats"": [{ ""name"": ""MinutesPlayed"", ""value"": ""3612"" }]
                }]
            }";

            var stats = new XboxGameLiveStats();
            XboxLiveDirectClient.ParseUserStatsBatchJson(json, stats);

            Assert.Equal(3612, stats.MinutesPlayed);
            Assert.Equal("60.2h played", stats.FormatHoursPlayed());
            Assert.Equal(2, stats.HeroStats.Count);
            Assert.Equal("Story 47.5%", stats.HeroStats[0].FormatCompact());
            Assert.Equal("Challenges: 12", stats.HeroStats[1].FormatCompact());
        }

        [Fact]
        public async Task GetPresenceAsync_RetriesOnceAfter401ByRefreshingTokens()
        {
            int presenceCalls = 0;
            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("userpresence.xboxlive.com"))
                {
                    presenceCalls++;
                    if (presenceCalls == 1)
                        return new HttpResponseMessage(HttpStatusCode.Unauthorized);

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""xuid"":""123"",""state"":""Online"",""devices"":[]}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("oauth20_token.srf"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""access_token"":""new-msa"",""refresh_token"":""new-refresh""}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("user.auth.xboxlive.com"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""Token"":""new-user-token""}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("xsts.auth.xboxlive.com"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""Token"":""new-xsts"",""NotAfter"":""2099-01-01T00:00:00Z"",""DisplayClaims"":{""xui"":[{""uhs"":""uhs123""}]}}", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            using var client = new XboxLiveDirectClient(http);
            var settingsSvc = new SettingsService(Path.Combine(_tempDir, "s.json"));
            var settings = new AppSettings
            {
                OAuthRefreshToken = "existing-refresh",
                XstsToken = "revoked-xsts",
                UserHash = "uhs123",
                XstsExpiresAtUtc = DateTime.UtcNow.AddHours(10)
            };

            var res = await client.GetPresenceAsync("123", settings, settingsSvc);

            Assert.Equal(PresenceFetchStatus.Success, res.Status);
            Assert.Equal(2, presenceCalls);
            Assert.Equal("new-xsts", settings.XstsToken);
            Assert.Equal("new-refresh", settings.OAuthRefreshToken);
        }

        [Fact]
        public async Task GetPresenceAsync_Distinguishes429And503FromOffline()
        {
            using var handler = new StubHttpMessageHandler((_, call) =>
            {
                if (call == 1)
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(25));
                    return resp;
                }
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            });

            using var http = new HttpClient(handler);
            using var client = new XboxLiveDirectClient(http);
            var settings = new AppSettings { XstsToken = "tok", UserHash = "uhs", XstsExpiresAtUtc = DateTime.UtcNow.AddHours(1) };

            var r1 = await client.GetPresenceAsync("123", settings);
            Assert.Equal(PresenceFetchStatus.RateLimited, r1.Status);
            Assert.Equal(TimeSpan.FromSeconds(25), r1.RetryAfter);

            var r2 = await client.GetPresenceAsync("123", settings);
            Assert.Equal(PresenceFetchStatus.TransientError, r2.Status);
            Assert.Equal(503, r2.HttpStatusCode);
        }

        [Fact]
        public async Task GetGameLiveStatsAsync_RetriesUserStatsWhenInitialCallFailed()
        {
            int userStatsCalls = 0;
            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("titlehub.xboxlive.com"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""titles"":[{""achievement"":{""currentAchievements"":5,""currentGamerscore"":100,""totalGamerscore"":1000}}]}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("userstats.xboxlive.com"))
                {
                    userStatsCalls++;
                    if (userStatsCalls == 1)
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError);

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""statlistscollection"":[{""stats"":[{""name"":""MinutesPlayed"",""value"":""120""}]}]}", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            });

            using var http = new HttpClient(handler);
            using var client = new XboxLiveDirectClient(http);
            var settings = new AppSettings
            {
                XstsToken = "tok",
                UserHash = "uhs",
                XstsExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                StatShowHoursPlayed = true
            };

            var first = await client.GetGameLiveStatsAsync("123", "999", settings);
            Assert.NotNull(first);
            Assert.False(first!.FetchedUserStats);
            Assert.Equal(0, first.MinutesPlayed);

            // Second call tops up UserStats because FetchedUserStats was NOT poisoned on HTTP 500
            var second = await client.GetGameLiveStatsAsync("123", "999", settings);
            Assert.NotNull(second);
            Assert.True(second!.FetchedUserStats);
            Assert.Equal(120, second.MinutesPlayed);
            Assert.Equal(2, userStatsCalls);
        }

        [Fact]
        public void FormatSafeAuthError_NeverLeaksRawTokenFields()
        {
            string rawBody = @"{""error"":""invalid_grant"",""error_description"":""Token expired"",""access_token"":""SECRET_TOKEN_XYZ""}";
            string formatted = XboxLiveDirectClient.FormatSafeAuthError("OAuth refresh", HttpStatusCode.BadRequest, rawBody);

            Assert.Contains("invalid_grant", formatted);
            Assert.Contains("HTTP 400", formatted);
            Assert.DoesNotContain("SECRET_TOKEN_XYZ", formatted);
        }

        [Fact]
        public void IsAllowedXboxAssetUrl_EnforcesHttpsAndAllowedHosts()
        {
            Assert.True(XboxLiveDirectClient.IsAllowedXboxAssetUrl("https://dlassets-ssl.xboxlive.com/public/content/ppl/colors/00001.json"));
            Assert.False(XboxLiveDirectClient.IsAllowedXboxAssetUrl("http://dlassets-ssl.xboxlive.com/color.json"));
            Assert.False(XboxLiveDirectClient.IsAllowedXboxAssetUrl("https://evil.example.com/color.json"));
            Assert.False(XboxLiveDirectClient.IsAllowedXboxAssetUrl("https://user:pass@dlassets-ssl.xboxlive.com/color.json"));
            Assert.False(XboxLiveDirectClient.IsAllowedXboxAssetUrl("file:///C:/Windows/win.ini"));
        }

        [Fact]
        public async Task EnsureAuthenticatedDetailedAsync_DistinguishesTransientOutageFromInvalidGrantAndRecovers()
        {
            var clock = new TestTimeProvider();
            int mode = 0; // 0 = 503 outage, 1 = 400 invalid_grant, 2 = 200 recovered

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("oauth20_token.srf"))
                {
                    if (mode == 0)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    if (mode == 1)
                        return new HttpResponseMessage(HttpStatusCode.BadRequest)
                        {
                            Content = new StringContent(@"{""error"":""invalid_grant"",""error_description"":""Refresh token revoked""}", Encoding.UTF8, "application/json")
                        };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""access_token"":""msa-ok"",""refresh_token"":""rt-new""}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("user.auth.xboxlive.com"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(@"{""Token"":""u-tok""}", Encoding.UTF8, "application/json") };
                if (url.Contains("xsts.auth.xboxlive.com"))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""Token"":""xsts-ok"",""NotAfter"":""2099-01-01T00:00:00Z"",""DisplayClaims"":{""xui"":[{""uhs"":""u1""}]}}", Encoding.UTF8, "application/json")
                    };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            using var client = new XboxLiveDirectClient(http, clock);
            var settingsSvc = new SettingsService(Path.Combine(_tempDir, "auth.json"));
            var settings = new AppSettings { OAuthRefreshToken = "rt-1", XstsExpiresAtUtc = DateTime.MinValue };

            // 1. Temporary 503 during refresh -> TransientFailure (NEVER signs user out!)
            var r1 = await client.EnsureAuthenticatedDetailedAsync(settings, settingsSvc);
            Assert.Equal(AuthCheckStatus.TransientFailure, r1.Status);

            // 2. After 25s cooldown + 400 invalid_grant -> Permanent rejection stops hammering endpoint
            clock.Advance(TimeSpan.FromSeconds(25));
            mode = 1;
            var r2 = await client.EnsureAuthenticatedDetailedAsync(settings, settingsSvc);
            Assert.Equal(AuthCheckStatus.InvalidGrant, r2.Status);
            int callsAtRejection = handler.CallCount;

            // Calling again without ResetAuthErrorState() does not hammer OAuth server
            var r3 = await client.EnsureAuthenticatedDetailedAsync(settings, settingsSvc);
            Assert.Equal(AuthCheckStatus.InvalidGrant, r3.Status);
            Assert.Equal(callsAtRejection, handler.CallCount);

            // 3. After user signs in again (ResetAuthErrorState / ExchangeAuthCodeAsync) -> recovers cleanly
            mode = 2;
            client.ResetAuthErrorState();
            var r4 = await client.EnsureAuthenticatedDetailedAsync(settings, settingsSvc);
            Assert.Equal(AuthCheckStatus.Authenticated, r4.Status);
            Assert.Equal("xsts-ok", settings.XstsToken);
        }

        [Fact]
        public async Task GetPresenceAsync_401WithTransientRefreshOutageReturnsTransientErrorInsteadOfSigningOut()
        {
            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri!.AbsoluteUri.Contains("userpresence.xboxlive.com"))
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);

                // OAuth token endpoint is temporarily down (503)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            });

            using var http = new HttpClient(handler);
            using var client = new XboxLiveDirectClient(http);
            var settingsSvc = new SettingsService(Path.Combine(_tempDir, "auth401.json"));
            var settings = new AppSettings
            {
                OAuthRefreshToken = "valid-rt",
                XstsToken = "old-xsts",
                UserHash = "uhs",
                XstsExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            };

            var res = await client.GetPresenceAsync("123", settings, settingsSvc);
            Assert.Equal(PresenceFetchStatus.TransientError, res.Status);
        }

        [Fact]
        public async Task GetGameLiveStatsAsync_RetriesFailedTitleHubAndSerializesConcurrentCallers()
        {
            int titleHubCalls = 0;
            int userStatsCalls = 0;
            int inFlightTitleHub = 0;
            int maxConcurrentTitleHub = 0;
            var secondCallEnteredTitleHub = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSecondTitleHub = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var handler = new StubHttpMessageHandler(async (req, _, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("titlehub.xboxlive.com"))
                {
                    int n = Interlocked.Increment(ref titleHubCalls);
                    if (n == 1)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

                    int active = Interlocked.Increment(ref inFlightTitleHub);
                    try
                    {
                        if (active > maxConcurrentTitleHub)
                            maxConcurrentTitleHub = active;

                        if (n == 2)
                        {
                            secondCallEnteredTitleHub.TrySetResult();
                            await releaseSecondTitleHub.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        }

                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(@"{""titles"":[{""achievement"":{""currentAchievements"":10,""currentGamerscore"":250,""totalGamerscore"":1000}}]}", Encoding.UTF8, "application/json")
                        };
                    }
                    finally
                    {
                        Interlocked.Decrement(ref inFlightTitleHub);
                    }
                }
                if (url.Contains("userstats.xboxlive.com"))
                {
                    Interlocked.Increment(ref userStatsCalls);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""statlistscollection"":[{""stats"":[{""name"":""MinutesPlayed"",""value"":""180""}]}]}", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            });

            using var http = new HttpClient(handler);
            using var client = new XboxLiveDirectClient(http);
            var settings = new AppSettings
            {
                XstsToken = "tok",
                UserHash = "uhs",
                XstsExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                StatShowHoursPlayed = true
            };

            // 1. First call: TitleHub 503 fails while UserStats succeeds -> FetchedTitleHub remains false
            var first = await client.GetGameLiveStatsAsync("123", "555", settings);
            Assert.NotNull(first);
            Assert.False(first!.FetchedTitleHub);
            Assert.True(first.FetchedUserStats);
            Assert.Equal(180, first.MinutesPlayed);
            Assert.Equal(1, userStatsCalls);

            // 2. Launch 3 OVERLAPPING concurrent callers for the same stats key!
            // Caller A enters TitleHub and pauses on the barrier; Callers B and C arrive concurrently
            // and MUST wait on the striped semaphore and reuse Caller A's populated cache entry.
            Task<XboxGameLiveStats?> concurrentA = client.GetGameLiveStatsAsync("123", "555", settings);
            await secondCallEnteredTitleHub.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Task<XboxGameLiveStats?> concurrentB = client.GetGameLiveStatsAsync("123", "555", settings);
            Task<XboxGameLiveStats?> concurrentC = client.GetGameLiveStatsAsync("123", "555", settings);

            // Give B and C a brief moment to enqueue behind the stripe lock, then release A
            await Task.Delay(25);
            releaseSecondTitleHub.SetResult();

            var results = await Task.WhenAll(concurrentA, concurrentB, concurrentC).WaitAsync(TimeSpan.FromSeconds(3));
            foreach (var r in results)
            {
                Assert.NotNull(r);
                Assert.True(r!.FetchedTitleHub);
                Assert.Equal(250, r.CurrentGamerscore);
                Assert.Equal(180, r.MinutesPlayed);
            }

            // Strictly serialized: max 1 in-flight TitleHub request, exactly 2 total TitleHub calls (1 initial 503 + 1 shared top-up)
            Assert.Equal(1, maxConcurrentTitleHub);
            Assert.Equal(2, titleHubCalls);
            Assert.Equal(1, userStatsCalls);
        }

        [Fact]
        public async Task DisposeWhileStatsFetchInFlight_DefersSemaphoreDisposalWithoutThrowing()
        {
            var statsEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStats = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var handler = new StubHttpMessageHandler(async (req, _, _) =>
            {
                if (req.RequestUri!.AbsoluteUri.Contains("titlehub.xboxlive.com"))
                {
                    statsEntered.TrySetResult();
                    await releaseStats.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""titles"":[{""achievement"":{""currentAchievements"":1,""currentGamerscore"":10,""totalGamerscore"":100}}]}", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            });

            using var http = new HttpClient(handler);
            var client = new XboxLiveDirectClient(http);
            var settings = new AppSettings
            {
                XstsToken = "tok",
                UserHash = "uhs",
                XstsExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                StatShowHoursPlayed = false
            };

            Task<XboxGameLiveStats?> inFlight = client.GetGameLiveStatsAsync("123", "777", settings);
            await statsEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Dispose client while stats fetch holds its stripe semaphore
            client.Dispose();
            releaseStats.SetResult();

            // Must unwind cleanly with ZERO ObjectDisposedException
            var res = await inFlight.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(res);
            Assert.Null(await client.GetGameLiveStatsAsync("123", "777", settings));
        }

        [Fact]
        public async Task ExchangeAuthCodeAsync_AccountSwitchReplacesStaleXuidGamertagAndUsesMeProfile()
        {
            var requestedUrls = new List<string>();
            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                requestedUrls.Add(url);

                if (url.Contains("oauth20_token.srf"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""access_token"":""msa-b"",""refresh_token"":""rt-account-b""}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("user.auth.xboxlive.com"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""Token"":""user-b""}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("xsts.auth.xboxlive.com"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""Token"":""xsts-b"",""NotAfter"":""2099-01-01T00:00:00Z"",""DisplayClaims"":{""xui"":[{""uhs"":""uhs-b"",""xid"":""2535499999999999"",""gtg"":""AccountBTag""}]}}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("profile.xboxlive.com/users/me/profile/settings"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""profileUsers"":[{""id"":""2535499999999999"",""settings"":[{""id"":""Gamertag"",""value"":""AccountBTag""},{""id"":""Gamerscore"",""value"":""42000""}]}]}", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            using var client = new XboxLiveDirectClient(http);
            string settingsPath = Path.Combine(_tempDir, "account_switch.json");
            var settingsSvc = new SettingsService(settingsPath);
            var settings = new AppSettings
            {
                Gamertag = "OldAccountA",
                Xuid = "2535411111111111",
                OAuthRefreshToken = "rt-account-a",
                XstsToken = "xsts-a",
                UserHash = "uhs-a",
                XstsExpiresAtUtc = DateTime.UtcNow.AddHours(6),
                LastSessionTitleId = "12345",
                LastSessionGameName = "Old Game",
                LastSessionStartUtc = DateTime.UtcNow.AddMinutes(-20)
            };

            await client.ExchangeAuthCodeAsync("auth-code-account-b", settings, settingsSvc);

            Assert.Equal("2535499999999999", settings.Xuid);
            Assert.Equal("AccountBTag", settings.Gamertag);
            Assert.Equal("xsts-b", settings.XstsToken);
            Assert.Equal("uhs-b", settings.UserHash);
            Assert.Equal("rt-account-b", settings.OAuthRefreshToken);
            Assert.Equal("", settings.LastSessionTitleId);
            Assert.Equal(DateTime.MinValue, settings.LastSessionStartUtc);

            // Persisted settings on disk also reflect Account B
            var reloaded = settingsSvc.Load();
            Assert.Equal("2535499999999999", reloaded.Xuid);
            Assert.Equal("AccountBTag", reloaded.Gamertag);

            // Profile self-lookup uses /users/me/ rather than old Gamertag
            var profile = await client.GetCurrentUserProfileAsync(settings, settingsSvc);
            Assert.NotNull(profile);
            Assert.Equal("AccountBTag", profile!.Gamertag);
            Assert.Contains(requestedUrls, u => u.Contains("/users/me/profile/settings", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(requestedUrls, u => u.Contains("OldAccountA", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task RefreshTokens_PersistsRotatedRefreshTokenImmediatelyWhenXstsFailsAndDoesNotLockOutOnXsts403()
        {
            var clock = new TestTimeProvider();
            int xstsAttempt = 0;

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("oauth20_token.srf"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""access_token"":""msa-1"",""refresh_token"":""rt-rotated-v2""}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("user.auth.xboxlive.com"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""Token"":""u-tok""}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("xsts.auth.xboxlive.com"))
                {
                    xstsAttempt++;
                    if (xstsAttempt == 1)
                    {
                        return new HttpResponseMessage(HttpStatusCode.Forbidden)
                        {
                            Content = new StringContent(@"{""XErr"":2148916233,""Message"":""Temporary XSTS issue""}", Encoding.UTF8, "application/json")
                        };
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""Token"":""xsts-recovered"",""NotAfter"":""2099-01-01T00:00:00Z"",""DisplayClaims"":{""xui"":[{""uhs"":""u-ok"",""xid"":""2535400000000001"",""gtg"":""Spartan""}]}}", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            using var client = new XboxLiveDirectClient(http, clock);
            string settingsPath = Path.Combine(_tempDir, "rotated_rt.json");
            var settingsSvc = new SettingsService(settingsPath);
            var settings = new AppSettings
            {
                OAuthRefreshToken = "rt-old-v1",
                XstsExpiresAtUtc = DateTime.MinValue
            };

            // 1. OAuth succeeds with rotated refresh token, then XSTS returns 403 -> TransientFailure (NOT permanent lockout!)
            var first = await client.EnsureAuthenticatedDetailedAsync(settings, settingsSvc);
            Assert.Equal(AuthCheckStatus.TransientFailure, first.Status);

            // Rotated refresh token MUST already be persisted on disk despite XSTS failure
            var reloadedAfterFailure = settingsSvc.Load();
            Assert.Equal("rt-rotated-v2", reloadedAfterFailure.OAuthRefreshToken);

            // 2. After transient cooldown, retry recovers automatically without requiring manual re-login
            clock.Advance(TimeSpan.FromSeconds(25));
            var second = await client.EnsureAuthenticatedDetailedAsync(settings, settingsSvc);
            Assert.Equal(AuthCheckStatus.Authenticated, second.Status);
            Assert.Equal("xsts-recovered", settings.XstsToken);
        }

        [Fact]
        public async Task SignOutDuringInFlightRefresh_NeverResurrectsCredentialsInMemoryOrOnDisk()
        {
            var xstsInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseXsts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var handler = new StubHttpMessageHandler(async (req, _, ct) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("oauth20_token.srf"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""access_token"":""msa-stale"",""refresh_token"":""rt-stale-1""}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("user.auth.xboxlive.com"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""Token"":""u-stale""}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("xsts.auth.xboxlive.com"))
                {
                    xstsInFlight.TrySetResult();
                    await releaseXsts.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""Token"":""xsts-zombie"",""NotAfter"":""2099-01-01T00:00:00Z"",""DisplayClaims"":{""xui"":[{""uhs"":""uhs-zombie"",""xid"":""2535499900000001"",""gtg"":""ZombieTag""}]}}", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            using var client = new XboxLiveDirectClient(http);
            string settingsPath = Path.Combine(_tempDir, "signout_race.json");
            var settingsSvc = new SettingsService(settingsPath);
            var settings = new AppSettings
            {
                OAuthRefreshToken = "rt-stale-1",
                XstsExpiresAtUtc = DateTime.MinValue,
                Gamertag = "OldUser",
                Xuid = "2535400000000001"
            };
            settingsSvc.Save(settings);

            // Start background token refresh and pause it mid-flight at XSTS
            Task<AuthCheckResult> refreshTask = client.EnsureAuthenticatedDetailedAsync(settings, settingsSvc);
            await xstsInFlight.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // User clicks Sign Out while refresh is mid-flight
            client.InvalidateAuthentication(settings, settingsSvc);

            // Now let the in-flight XSTS response complete (WITHOUT cancelling its HTTP token, testing the post-HTTP commit window!)
            releaseXsts.SetResult();
            var result = await refreshTask.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(AuthCheckStatus.NotSignedIn, result.Status);
            Assert.Equal("", settings.OAuthRefreshToken);
            Assert.Equal("", settings.XstsToken);
            Assert.Equal("", settings.UserHash);
            Assert.Equal("", settings.Xuid);
            Assert.Equal("", settings.Gamertag);

            // Disk file MUST remain signed out (zero credential resurrection)
            var onDisk = settingsSvc.Load();
            Assert.Equal("", onDisk.OAuthRefreshToken);
            Assert.Equal("", onDisk.XstsToken);
            Assert.Equal("", onDisk.Xuid);
        }

        [Fact]
        public async Task SimultaneousReconnectAndAutoRefresh_OldRefreshNeverOverwritesNewAccount()
        {
            var oldRefreshPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOldRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var handler = new StubHttpMessageHandler(async (req, _, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("oauth20_token.srf"))
                {
                    string formBody = await req.Content!.ReadAsStringAsync();
                    if (formBody.Contains("grant_type=refresh_token"))
                    {
                        oldRefreshPaused.TrySetResult();
                        await releaseOldRefresh.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(@"{""access_token"":""msa-old-a"",""refresh_token"":""rt-old-a""}", Encoding.UTF8, "application/json")
                        };
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""access_token"":""msa-new-b"",""refresh_token"":""rt-new-b""}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("user.auth.xboxlive.com"))
                {
                    string body = await req.Content!.ReadAsStringAsync();
                    string tok = body.Contains("msa-new-b") ? "user-new-b" : "user-old-a";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($@"{{""Token"":""{tok}""}}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("xsts.auth.xboxlive.com"))
                {
                    string body = await req.Content!.ReadAsStringAsync();
                    if (body.Contains("user-new-b"))
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(@"{""Token"":""xsts-new-b"",""NotAfter"":""2099-01-01T00:00:00Z"",""DisplayClaims"":{""xui"":[{""uhs"":""uhs-b"",""xid"":""2535400000000002"",""gtg"":""NewUserB""}]}}", Encoding.UTF8, "application/json")
                        };
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""Token"":""xsts-old-a"",""NotAfter"":""2099-01-01T00:00:00Z"",""DisplayClaims"":{""xui"":[{""uhs"":""uhs-a"",""xid"":""2535400000000001"",""gtg"":""OldUserA""}]}}", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            using var client = new XboxLiveDirectClient(http);
            string settingsPath = Path.Combine(_tempDir, "concurrent_auth.json");
            var settingsSvc = new SettingsService(settingsPath);
            var settings = new AppSettings
            {
                OAuthRefreshToken = "rt-old-a",
                XstsExpiresAtUtc = DateTime.MinValue,
                Gamertag = "OldUserA",
                Xuid = "2535400000000001"
            };

            // 1. Background auto-refresh starts for Account A and pauses mid-OAuth
            Task<AuthCheckResult> bgRefreshTask = client.EnsureAuthenticatedDetailedAsync(settings, settingsSvc);
            await oldRefreshPaused.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // 2. Simultaneously, user clicks Reconnect Account and signs into Account B
            Task reconnectTask = client.ExchangeAuthCodeAsync("code-for-account-b", settings, settingsSvc);

            // 3. Release Account A's slow refresh; it must discard its stale result and let Account B commit cleanly
            releaseOldRefresh.SetResult();
            await Task.WhenAll(bgRefreshTask, reconnectTask).WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal("rt-new-b", settings.OAuthRefreshToken);
            Assert.Equal("xsts-new-b", settings.XstsToken);
            Assert.Equal("uhs-b", settings.UserHash);
            Assert.Equal("2535400000000002", settings.Xuid);
            Assert.Equal("NewUserB", settings.Gamertag);

            var reloaded = settingsSvc.Load();
            Assert.Equal("rt-new-b", reloaded.OAuthRefreshToken);
            Assert.Equal("NewUserB", reloaded.Gamertag);
        }

        [Fact]
        public async Task ExchangeAuthCodeAsync_WhenOAuthOmitsRefreshToken_ClearsPreviousAccountRefreshTokenAndNeverMixesAccounts()
        {
            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                string url = req.RequestUri!.AbsoluteUri;
                if (url.Contains("oauth20_token.srf"))
                {
                    // Interactive OAuth response intentionally omits refresh_token
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""access_token"":""msa-account-b-only""}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("user.auth.xboxlive.com"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""Token"":""user-b""}", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("xsts.auth.xboxlive.com"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{""Token"":""xsts-b"",""NotAfter"":""2099-01-01T00:00:00Z"",""DisplayClaims"":{""xui"":[{""uhs"":""uhs-b"",""xid"":""2535499999999999"",""gtg"":""AccountB""}]}}", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            using var client = new XboxLiveDirectClient(http);
            string settingsPath = Path.Combine(_tempDir, "omit_rt_switch.json");
            var settingsSvc = new SettingsService(settingsPath);
            var settings = new AppSettings
            {
                Gamertag = "AccountA",
                Xuid = "2535411111111111",
                OAuthRefreshToken = "rt-account-a-MUST-BE-CLEARED",
                XstsToken = "xsts-a",
                UserHash = "uhs-a",
                XstsExpiresAtUtc = DateTime.UtcNow.AddHours(6),
                PreservedUnreadableRefreshTokenBlob = "dpapi2:stale-blob-a"
            };
            settingsSvc.Save(settings);

            await client.ExchangeAuthCodeAsync("auth-code-b-without-rt", settings, settingsSvc);

            // Account B committed cleanly; Account A's refresh token & preserved blob MUST be wiped in memory & on disk
            Assert.Equal("2535499999999999", settings.Xuid);
            Assert.Equal("AccountB", settings.Gamertag);
            Assert.Equal("xsts-b", settings.XstsToken);
            Assert.Equal("", settings.OAuthRefreshToken);
            Assert.False(settings.HasPreservedUnreadableCredentials);

            var reloaded = settingsSvc.Load();
            Assert.Equal("2535499999999999", reloaded.Xuid);
            Assert.Equal("AccountB", reloaded.Gamertag);
            Assert.Equal("", reloaded.OAuthRefreshToken);

            // Once Account B's XSTS expires, client returns NotSignedIn instead of refreshing back into Account A
            settings.WithLock(s => s.XstsExpiresAtUtc = DateTime.MinValue);
            var check = await client.EnsureAuthenticatedDetailedAsync(settings, settingsSvc);
            Assert.Equal(AuthCheckStatus.NotSignedIn, check.Status);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
