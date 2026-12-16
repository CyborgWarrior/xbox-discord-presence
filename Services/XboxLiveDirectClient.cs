using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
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
    internal sealed class XboxAuthHttpException : InvalidOperationException
    {
        public HttpStatusCode StatusCode { get; }
        public bool IsPermanentRejection { get; }
        public TimeSpan? RetryAfter { get; }

        public XboxAuthHttpException(string message, HttpStatusCode statusCode, bool isPermanentRejection, TimeSpan? retryAfter = null)
            : base(message)
        {
            StatusCode = statusCode;
            IsPermanentRejection = isPermanentRejection;
            RetryAfter = retryAfter;
        }
    }

    /// <summary>
    /// Direct client for Microsoft's official Xbox Live Services (userpresence.xboxlive.com, profile.xboxlive.com,
    /// titlehub.xboxlive.com, userstats.xboxlive.com, achievements.xboxlive.com).
    /// Authenticates directly with official Xbox Live OAuth/XSTS tokens with automatic refresh,
    /// transient-vs-permanent auth error discrimination, single-flight stats caching, and 401 retry.
    /// </summary>
    public sealed class XboxLiveDirectClient : IDisposable
    {
        public const string OfficialXboxClientId = "00000000402b5328";
        public const string OfficialRedirectUri = "https://login.live.com/oauth20_desktop.srf";
        public const string OfficialScope = "service::user.auth.xboxlive.com::MBI_SSL";

        private const int MaxStatsCacheEntries = 32;
        private const int StatsLockStripeCount = 16;
        private static readonly TimeSpan StatsCacheTtl = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan StatsCachePruneAge = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan TransientRefreshCooldown = TimeSpan.FromSeconds(20);

        private readonly HttpClient _http;
        private readonly TimeProvider _timeProvider;
        private readonly ConcurrentDictionary<string, XboxGameLiveStats> _statsCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim[] _statsLockStripes = Enumerable.Range(0, StatsLockStripeCount).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        private readonly SemaphoreSlim _authLock = new(1, 1);
        private readonly object _authStateLock = new();
        private readonly object _commitLock = new();
        private readonly object _disposeLock = new();

        private long _authEpoch;
        private int _activeLockUsers;
        private DateTime _lastTransientRefreshFailureUtc = DateTime.MinValue;
        private string? _lastTransientRefreshError;
        private bool _refreshTokenPermanentlyRejected;
        private string? _permanentRejectionError;
        private string? _rejectedRefreshTokenFingerprint;
        private volatile bool _disposed;
        private bool _primitivesDisposed;

        private readonly record struct XstsTokenBundle(
            string XstsToken,
            string UserHash,
            DateTime ExpiresAtUtc,
            string Xuid,
            string Gamertag);

        public XboxLiveDirectClient(HttpClient? httpClient = null, TimeProvider? timeProvider = null)
        {
            _http = httpClient ?? SharedHttp.Client;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

        public long CurrentAuthEpoch => Interlocked.Read(ref _authEpoch);

        public void ClearStatsCache() => _statsCache.Clear();

        public void ResetAuthErrorState()
        {
            lock (_authStateLock)
            {
                _lastTransientRefreshFailureUtc = DateTime.MinValue;
                _lastTransientRefreshError = null;
                _refreshTokenPermanentlyRejected = false;
                _permanentRejectionError = null;
                _rejectedRefreshTokenFingerprint = null;
            }
        }

        /// <summary>
        /// Atomically invalidates all in-flight OAuth/XSTS operations (advancing the auth epoch)
        /// and optionally clears credentials from settings and disk so no background refresh can
        /// resurrect tokens after Sign Out.
        /// </summary>
        public void InvalidateAuthentication(AppSettings? settings = null, SettingsService? settingsService = null)
        {
            lock (_commitLock)
            {
                Interlocked.Increment(ref _authEpoch);
                ResetAuthErrorState();
                ClearStatsCache();

                if (settings != null)
                {
                    settings.WithLock(s =>
                    {
                        s.OAuthRefreshToken = "";
                        s.XstsToken = "";
                        s.UserHash = "";
                        s.XstsExpiresAtUtc = DateTime.MinValue;
                        s.Gamertag = "";
                        s.Xuid = "";
                        s.LastSessionTitleId = "";
                        s.LastSessionGameName = "";
                        s.LastSessionStartUtc = DateTime.MinValue;
                        s.PreservedUnreadableRefreshTokenBlob = "";
                        s.PreservedUnreadableXstsTokenBlob = "";
                    });

                    settingsService?.Save(settings);
                }
            }
        }

        private static string ComputeTokenFingerprint(string? token)
        {
            if (string.IsNullOrEmpty(token))
                return "";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            return Convert.ToHexString(hash);
        }

        public static string GetAuthorizationUrl(bool forceAccountSelection = false, OAuthSignInRequest? request = null)
        {
            string url = $"https://login.live.com/oauth20_authorize.srf" +
                         $"?client_id={OfficialXboxClientId}" +
                         $"&response_type=code" +
                         $"&approval_prompt=auto" +
                         $"&scope={Uri.EscapeDataString(OfficialScope)}" +
                         $"&redirect_uri={Uri.EscapeDataString(OfficialRedirectUri)}";

            if (forceAccountSelection)
                url += "&prompt=select_account";

            if (request != null)
                url += $"&state={request.State}&code_challenge={request.CodeChallenge}&code_challenge_method=S256";

            return url;
        }

        public static bool HasValidXstsToken(AppSettings settings) =>
            HasValidXstsToken(settings, DateTime.UtcNow);

        public static bool HasValidXstsToken(AppSettings settings, DateTime utcNow)
        {
            return settings.ReadLocked(s =>
                !string.IsNullOrWhiteSpace(s.XstsToken) &&
                !string.IsNullOrWhiteSpace(s.UserHash) &&
                s.XstsExpiresAtUtc > utcNow.AddMinutes(5));
        }

        private bool TryGetCachedAuthFailure(string refreshToken, bool forceRefresh, out AuthCheckResult? cachedResult)
        {
            cachedResult = null;
            if (forceRefresh)
                return false;

            string tokenFp = ComputeTokenFingerprint(refreshToken);
            lock (_authStateLock)
            {
                if (_refreshTokenPermanentlyRejected &&
                    (string.IsNullOrEmpty(_rejectedRefreshTokenFingerprint) ||
                     string.Equals(_rejectedRefreshTokenFingerprint, tokenFp, StringComparison.Ordinal)))
                {
                    cachedResult = AuthCheckResult.Rejected(_permanentRejectionError ?? "Xbox Live refresh token expired. Please sign in again.");
                    return true;
                }

                if ((UtcNow - _lastTransientRefreshFailureUtc) < TransientRefreshCooldown)
                {
                    cachedResult = AuthCheckResult.Transient(_lastTransientRefreshError ?? "Temporary Xbox Live authentication issue.");
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Ensures a valid XSTS token is available, distinguishing between signed-out state,
        /// permanently rejected OAuth refresh tokens (invalid_grant), and temporary Microsoft/network outages
        /// so temporary outages never unnecessarily sign the user out.
        /// </summary>
        public async Task<AuthCheckResult> EnsureAuthenticatedDetailedAsync(
            AppSettings settings,
            SettingsService settingsService,
            bool forceRefresh = false,
            CancellationToken cancellationToken = default)
        {
            if (_disposed)
                return AuthCheckResult.Transient("Client shutting down.");

            long startEpoch = Interlocked.Read(ref _authEpoch);
            var (hasValid, refreshToken) = settings.ReadLocked(s =>
                (!string.IsNullOrWhiteSpace(s.XstsToken) && !string.IsNullOrWhiteSpace(s.UserHash) && s.XstsExpiresAtUtc > UtcNow.AddMinutes(5),
                 s.OAuthRefreshToken));

            if (!forceRefresh && hasValid)
                return AuthCheckResult.Ok();

            if (string.IsNullOrWhiteSpace(refreshToken))
                return AuthCheckResult.SignedOut();

            if (TryGetCachedAuthFailure(refreshToken, forceRefresh, out var fastFail) && fastFail != null)
                return fastFail;

            if (!TryEnterLockOperation())
                return AuthCheckResult.Transient("Client shutting down.");

            bool lockAcquired = false;
            try
            {
                await _authLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockAcquired = true;

                if (_disposed)
                    return AuthCheckResult.Transient("Client shutting down.");

                if (Interlocked.Read(ref _authEpoch) != startEpoch)
                {
                    // Sign-out or a newer interactive sign-in happened while we waited for _authLock
                    if (HasValidXstsToken(settings, UtcNow))
                        return AuthCheckResult.Ok();
                    string currentRt = settings.ReadLocked(s => s.OAuthRefreshToken);
                    return string.IsNullOrWhiteSpace(currentRt)
                        ? AuthCheckResult.SignedOut()
                        : AuthCheckResult.Transient("Authentication state updated; retrying.");
                }

                refreshToken = settings.ReadLocked(s => s.OAuthRefreshToken);
                if (!forceRefresh && HasValidXstsToken(settings, UtcNow))
                    return AuthCheckResult.Ok();

                if (string.IsNullOrWhiteSpace(refreshToken))
                    return AuthCheckResult.SignedOut();

                if (TryGetCachedAuthFailure(refreshToken, forceRefresh, out var lockedFail) && lockedFail != null)
                    return lockedFail;

                bool committed = await RefreshTokensLockedAsync(settings, settingsService, startEpoch, cancellationToken).ConfigureAwait(false);
                if (!committed)
                {
                    if (HasValidXstsToken(settings, UtcNow))
                        return AuthCheckResult.Ok();
                    string currentRt = settings.ReadLocked(s => s.OAuthRefreshToken);
                    return string.IsNullOrWhiteSpace(currentRt)
                        ? AuthCheckResult.SignedOut()
                        : AuthCheckResult.Transient("Authentication superseded by a newer sign-in.");
                }

                return HasValidXstsToken(settings, UtcNow)
                    ? AuthCheckResult.Ok()
                    : AuthCheckResult.Transient("Xbox Live returned an empty or expired XSTS token.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ObjectDisposedException)
            {
                return AuthCheckResult.Transient("Client shutting down.");
            }
            catch (XboxAuthHttpException authEx) when (authEx.IsPermanentRejection)
            {
                if (Interlocked.Read(ref _authEpoch) == startEpoch)
                {
                    string tokenFp = ComputeTokenFingerprint(refreshToken);
                    lock (_authStateLock)
                    {
                        _refreshTokenPermanentlyRejected = true;
                        _permanentRejectionError = authEx.Message;
                        _rejectedRefreshTokenFingerprint = tokenFp;
                    }
                }
                Debug.WriteLine($"[XboxLiveDirectClient] Permanent auth rejection: {authEx.Message}");
                return AuthCheckResult.Rejected(authEx.Message);
            }
            catch (XboxAuthHttpException authEx)
            {
                if (Interlocked.Read(ref _authEpoch) == startEpoch)
                {
                    lock (_authStateLock)
                    {
                        _lastTransientRefreshFailureUtc = UtcNow;
                        _lastTransientRefreshError = authEx.Message;
                    }
                }
                Debug.WriteLine($"[XboxLiveDirectClient] Transient auth error: {authEx.Message}");
                return AuthCheckResult.Transient(authEx.Message, authEx.RetryAfter);
            }
            catch (Exception ex)
            {
                string summary = $"Temporary Xbox Live authentication error ({ex.Message}).";
                if (Interlocked.Read(ref _authEpoch) == startEpoch)
                {
                    lock (_authStateLock)
                    {
                        _lastTransientRefreshFailureUtc = UtcNow;
                        _lastTransientRefreshError = summary;
                    }
                }
                Debug.WriteLine($"[XboxLiveDirectClient] Token refresh failed transiently: {ex.Message}");
                return AuthCheckResult.Transient(summary);
            }
            finally
            {
                if (lockAcquired)
                    SafeRelease(_authLock);
                ExitLockOperation();
            }
        }

        public async Task<bool> EnsureAuthenticatedAsync(
            AppSettings settings,
            SettingsService settingsService,
            bool forceRefresh = false,
            CancellationToken cancellationToken = default)
        {
            var result = await EnsureAuthenticatedDetailedAsync(settings, settingsService, forceRefresh, cancellationToken).ConfigureAwait(false);
            return result.IsAuthenticated;
        }

        public async Task ExchangeAuthCodeAsync(
            string code,
            AppSettings settings,
            SettingsService settingsService,
            string? codeVerifier = null,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(!TryEnterLockOperation(), this);

            bool lockAcquired = false;
            try
            {
                // Immediately supersede any in-flight background token refresh for a previous session/account
                long expectedEpoch = Interlocked.Increment(ref _authEpoch);

                await _authLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockAcquired = true;
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (Interlocked.Read(ref _authEpoch) != expectedEpoch)
                    throw new OperationCanceledException("Interactive sign-in was superseded by sign-out or a newer sign-in.");

                var form = new Dictionary<string, string>
                {
                    ["client_id"] = OfficialXboxClientId,
                    ["code"] = code,
                    ["grant_type"] = "authorization_code",
                    ["redirect_uri"] = OfficialRedirectUri,
                    ["scope"] = OfficialScope
                };
                if (!string.IsNullOrEmpty(codeVerifier))
                    form["code_verifier"] = codeVerifier;

                bool committed = await RequestOAuthTokenLockedAsync(
                    form,
                    "OAuth token exchange",
                    settings,
                    settingsService,
                    expectedEpoch,
                    isInteractiveSignIn: true,
                    cancellationToken).ConfigureAwait(false);

                if (!committed)
                    throw new OperationCanceledException("Interactive sign-in was canceled by sign-out.");
            }
            finally
            {
                if (lockAcquired)
                    SafeRelease(_authLock);
                ExitLockOperation();
            }
        }

        public async Task RefreshTokensAsync(
            AppSettings settings,
            SettingsService settingsService,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(!TryEnterLockOperation(), this);

            bool lockAcquired = false;
            try
            {
                long expectedEpoch = Interlocked.Read(ref _authEpoch);
                await _authLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockAcquired = true;
                ObjectDisposedException.ThrowIf(_disposed, this);

                await RefreshTokensLockedAsync(settings, settingsService, expectedEpoch, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (lockAcquired)
                    SafeRelease(_authLock);
                ExitLockOperation();
            }
        }

        private Task<bool> RefreshTokensLockedAsync(
            AppSettings settings,
            SettingsService settingsService,
            long expectedEpoch,
            CancellationToken cancellationToken)
        {
            string refreshToken = settings.ReadLocked(s => s.OAuthRefreshToken);
            if (string.IsNullOrWhiteSpace(refreshToken) || Interlocked.Read(ref _authEpoch) != expectedEpoch)
                return Task.FromResult(false);

            var form = new Dictionary<string, string>
            {
                ["client_id"] = OfficialXboxClientId,
                ["refresh_token"] = refreshToken,
                ["grant_type"] = "refresh_token",
                ["scope"] = OfficialScope
            };

            return RequestOAuthTokenLockedAsync(
                form,
                "OAuth refresh",
                settings,
                settingsService,
                expectedEpoch,
                isInteractiveSignIn: false,
                cancellationToken);
        }

        private async Task<bool> RequestOAuthTokenLockedAsync(
            Dictionary<string, string> form,
            string operationName,
            AppSettings settings,
            SettingsService settingsService,
            long expectedEpoch,
            bool isInteractiveSignIn,
            CancellationToken cancellationToken)
        {
            using var timeoutCts = SharedHttp.CreateLinkedTimeout(SharedHttp.ApiTimeout, cancellationToken);
            using var content = new FormUrlEncodedContent(form);
            using var response = await _http.PostAsync("https://login.live.com/oauth20_token.srf", content, timeoutCts.Token).ConfigureAwait(false);
            string body = await SharedHttp.ReadStringWithLimitAsync(response.Content, SharedHttp.MaxJsonBytes, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                bool isPermanent = IsPermanentOAuthRejection(response.StatusCode, body);
                TimeSpan? retryAfter = ReadRetryAfter(response);
                throw new XboxAuthHttpException(
                    FormatSafeAuthError(operationName, response.StatusCode, body),
                    response.StatusCode,
                    isPermanent,
                    retryAfter);
            }

            using var doc = JsonDocument.Parse(body);
            string accessToken = doc.RootElement.TryGetProperty("access_token", out var at) ? (at.GetString() ?? "") : "";
            string refreshToken = doc.RootElement.TryGetProperty("refresh_token", out var rt) ? (rt.GetString() ?? "") : "";

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw new XboxAuthHttpException(
                    $"{operationName} returned an empty access token.",
                    HttpStatusCode.BadGateway,
                    isPermanentRejection: false);
            }

            // Persist a newly rotated OAuth refresh token IMMEDIATELY after OAuth succeeds,
            // so a transient failure during the subsequent XBL/XSTS exchange can never lose it.
            // On interactive sign-in, ALWAYS wipe previous account credentials (including OAuthRefreshToken
            // even if the OAuth response omitted refresh_token) so Account A's credentials can never remain
            // associated with Account B.
            if (isInteractiveSignIn || !string.IsNullOrWhiteSpace(refreshToken))
            {
                lock (_commitLock)
                {
                    if (Interlocked.Read(ref _authEpoch) != expectedEpoch)
                        return false;

                    bool refreshChanged = false;
                    settings.WithLock(s =>
                    {
                        if (isInteractiveSignIn)
                        {
                            // Clear previous account's tokens, unreadable blobs & identity before XSTS resolves the new account
                            s.OAuthRefreshToken = refreshToken;
                            s.XstsToken = "";
                            s.UserHash = "";
                            s.XstsExpiresAtUtc = DateTime.MinValue;
                            s.Xuid = "";
                            s.Gamertag = "";
                            s.LastSessionTitleId = "";
                            s.LastSessionGameName = "";
                            s.LastSessionStartUtc = DateTime.MinValue;
                            s.PreservedUnreadableRefreshTokenBlob = "";
                            s.PreservedUnreadableXstsTokenBlob = "";
                            refreshChanged = true;
                        }
                        else if (!string.Equals(s.OAuthRefreshToken, refreshToken, StringComparison.Ordinal))
                        {
                            s.OAuthRefreshToken = refreshToken;
                            s.PreservedUnreadableRefreshTokenBlob = "";
                            refreshChanged = true;
                        }
                    });

                    if (isInteractiveSignIn)
                    {
                        ClearStatsCache();
                    }

                    ResetAuthErrorState();
                    if (refreshChanged)
                    {
                        settingsService.Save(settings);
                    }
                }
            }
            else if (Interlocked.Read(ref _authEpoch) != expectedEpoch)
            {
                return false;
            }

            XstsTokenBundle xsts = await AuthenticateWithXboxLiveAsync(accessToken, cancellationToken).ConfigureAwait(false);

            lock (_commitLock)
            {
                if (Interlocked.Read(ref _authEpoch) != expectedEpoch)
                    return false;

                bool accountSwitched = false;
                settings.WithLock(s =>
                {
                    string prevXuid = s.Xuid;
                    s.XstsToken = xsts.XstsToken;
                    s.UserHash = xsts.UserHash;
                    s.XstsExpiresAtUtc = xsts.ExpiresAtUtc;

                    // Always update XUID and Gamertag from authoritative XSTS DisplayClaims when present
                    if (!string.IsNullOrWhiteSpace(xsts.Xuid))
                    {
                        if (!string.IsNullOrWhiteSpace(prevXuid) &&
                            !string.Equals(prevXuid, xsts.Xuid, StringComparison.OrdinalIgnoreCase))
                        {
                            accountSwitched = true;
                        }
                        s.Xuid = xsts.Xuid;
                    }
                    else if (isInteractiveSignIn)
                    {
                        s.Xuid = "";
                    }

                    if (!string.IsNullOrWhiteSpace(xsts.Gamertag))
                    {
                        s.Gamertag = xsts.Gamertag;
                    }
                    else if (isInteractiveSignIn)
                    {
                        s.Gamertag = "";
                    }

                    if (accountSwitched)
                    {
                        s.LastSessionTitleId = "";
                        s.LastSessionGameName = "";
                        s.LastSessionStartUtc = DateTime.MinValue;
                    }
                });

                if (accountSwitched || isInteractiveSignIn)
                {
                    ClearStatsCache();
                }

                ResetAuthErrorState();
                settingsService.Save(settings);
                return true;
            }
        }

        private async Task<XstsTokenBundle> AuthenticateWithXboxLiveAsync(
            string msaAccessToken,
            CancellationToken cancellationToken)
        {
            // Step 1: Exchange MSA Access Token for Xbox User Token (MSA token is kept local and never persisted)
            var userAuthPayload = new
            {
                Properties = new
                {
                    AuthMethod = "RPS",
                    SiteName = "user.auth.xboxlive.com",
                    RpsTicket = $"d={msaAccessToken}"
                },
                RelyingParty = "http://auth.xboxlive.com",
                TokenType = "JWT"
            };

            string userBody;
            using (var timeoutCts = SharedHttp.CreateLinkedTimeout(SharedHttp.ApiTimeout, cancellationToken))
            using (var userReq = new HttpRequestMessage(HttpMethod.Post, "https://user.auth.xboxlive.com/user/authenticate")
            {
                Content = new StringContent(JsonSerializer.Serialize(userAuthPayload), Encoding.UTF8, "application/json")
            })
            {
                userReq.Headers.Add("x-xbl-contract-version", "1");
                using var userResp = await _http.SendAsync(userReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                userBody = await SharedHttp.ReadStringWithLimitAsync(userResp.Content, SharedHttp.MaxJsonBytes, timeoutCts.Token).ConfigureAwait(false);
                if (!userResp.IsSuccessStatusCode)
                {
                    // Downstream XBL user auth 401/403 must NOT permanently condemn a valid OAuth refresh token
                    throw new XboxAuthHttpException(
                        FormatSafeAuthError("Xbox User Auth", userResp.StatusCode, userBody),
                        userResp.StatusCode,
                        isPermanentRejection: false,
                        ReadRetryAfter(userResp));
                }
            }

            using var userDoc = JsonDocument.Parse(userBody);
            string userToken = userDoc.RootElement.GetProperty("Token").GetString() ?? "";

            // Step 2: Exchange Xbox User Token for XSTS Token
            var xstsPayload = new
            {
                Properties = new
                {
                    SandboxId = "RETAIL",
                    UserTokens = new[] { userToken }
                },
                RelyingParty = "http://xboxlive.com",
                TokenType = "JWT"
            };

            string xstsBody;
            using (var timeoutCts = SharedHttp.CreateLinkedTimeout(SharedHttp.ApiTimeout, cancellationToken))
            using (var xstsReq = new HttpRequestMessage(HttpMethod.Post, "https://xsts.auth.xboxlive.com/xsts/authorize")
            {
                Content = new StringContent(JsonSerializer.Serialize(xstsPayload), Encoding.UTF8, "application/json")
            })
            {
                xstsReq.Headers.Add("x-xbl-contract-version", "1");
                using var xstsResp = await _http.SendAsync(xstsReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                xstsBody = await SharedHttp.ReadStringWithLimitAsync(xstsResp.Content, SharedHttp.MaxJsonBytes, timeoutCts.Token).ConfigureAwait(false);
                if (!xstsResp.IsSuccessStatusCode)
                {
                    // Downstream XSTS 401/403 must NOT permanently condemn a valid OAuth refresh token
                    throw new XboxAuthHttpException(
                        FormatSafeAuthError("XSTS Auth", xstsResp.StatusCode, xstsBody),
                        xstsResp.StatusCode,
                        isPermanentRejection: false,
                        ReadRetryAfter(xstsResp));
                }
            }

            using var xstsDoc = JsonDocument.Parse(xstsBody);
            string xstsToken = xstsDoc.RootElement.GetProperty("Token").GetString() ?? "";
            DateTime notAfter = xstsDoc.RootElement.TryGetProperty("NotAfter", out var na) && DateTime.TryParse(na.GetString(), out var parsedNa)
                ? parsedNa.ToUniversalTime()
                : UtcNow.AddHours(12);

            var xui = xstsDoc.RootElement.GetProperty("DisplayClaims").GetProperty("xui")[0];
            string uhs = xui.GetProperty("uhs").GetString() ?? "";
            string xid = xui.TryGetProperty("xid", out var xidProp) ? (xidProp.GetString() ?? "") : "";
            string gtg = xui.TryGetProperty("gtg", out var gtgProp) ? (gtgProp.GetString() ?? "") : "";

            return new XstsTokenBundle(xstsToken, uhs, notAfter, xid, gtg);
        }

        private static bool IsPermanentOAuthRejection(HttpStatusCode statusCode, string? responseBody)
        {
            if ((statusCode != HttpStatusCode.BadRequest && statusCode != HttpStatusCode.Unauthorized) ||
                string.IsNullOrWhiteSpace(responseBody))
            {
                return false;
            }

            try
            {
                using var doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("error", out var errProp))
                {
                    string err = TryReadString(errProp);
                    return string.Equals(err, "invalid_grant", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(err, "unauthorized_client", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(err, "access_denied", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                // Treat unparseable 400/401 body conservatively as transient rather than forcing sign-out
            }

            return false;
        }

        private static TimeSpan? ReadRetryAfter(HttpResponseMessage resp)
        {
            TimeSpan? retryAfter = resp.Headers.RetryAfter?.Delta;
            if (retryAfter == null && resp.Headers.RetryAfter?.Date is DateTimeOffset retryDate)
            {
                var delta = retryDate - DateTimeOffset.UtcNow;
                if (delta > TimeSpan.Zero)
                    retryAfter = delta;
            }
            return retryAfter;
        }

        /// <summary>
        /// Extracts only non-sensitive error codes/messages from OAuth/XSTS error payloads so
        /// raw response bodies or token fragments can never leak into UI logs or crash logs.
        /// </summary>
        internal static string FormatSafeAuthError(string operationName, HttpStatusCode statusCode, string? responseBody)
        {
            string detail = "";
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                try
                {
                    using var doc = JsonDocument.Parse(responseBody);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        string? error = root.TryGetProperty("error", out var ep) ? TryReadString(ep) : null;
                        string? desc = root.TryGetProperty("error_description", out var dp) ? TryReadString(dp) : null;
                        string? xerr = root.TryGetProperty("XErr", out var xp) ? TryReadString(xp) : null;
                        string? msg = root.TryGetProperty("Message", out var mp) ? TryReadString(mp) : null;

                        var parts = new List<string>(2);
                        if (!string.IsNullOrWhiteSpace(error)) parts.Add(error);
                        if (!string.IsNullOrWhiteSpace(xerr)) parts.Add($"XErr={xerr}");
                        if (!string.IsNullOrWhiteSpace(desc)) parts.Add(TruncateErrorText(desc, 160));
                        else if (!string.IsNullOrWhiteSpace(msg)) parts.Add(TruncateErrorText(msg, 160));

                        detail = string.Join(" - ", parts);
                    }
                }
                catch
                {
                    // Non-JSON error body; intentionally omitted to avoid leaking unexpected content
                }
            }

            return string.IsNullOrWhiteSpace(detail)
                ? $"{operationName} failed (HTTP {(int)statusCode})."
                : $"{operationName} failed (HTTP {(int)statusCode}): {detail}";
        }

        private static string TruncateErrorText(string text, int maxLen) =>
            text.Length <= maxLen ? text : string.Concat(text.AsSpan(0, maxLen - 3), "...");

        private static HttpRequestMessage CreateXboxRequest(HttpMethod method, string url, string authHeader, string contractVersion, HttpContent? content = null)
        {
            var req = new HttpRequestMessage(method, url) { Content = content };
            req.Headers.Add("Authorization", authHeader);
            req.Headers.Add("x-xbl-contract-version", contractVersion);
            // Intentionally request en-US so Xbox game names match Discord's English /applications/detectable catalog
            req.Headers.Add("Accept-Language", "en-US");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return req;
        }

        private static string BuildAuthHeader(AppSettings settings) =>
            settings.ReadLocked(s => $"XBL3.0 x={s.UserHash};{s.XstsToken}");

        internal static bool IsAllowedXboxAssetUrl(string? url)
        {
            if (!SharedHttp.IsHttpOrHttpsUri(url, out var uri) || uri == null)
                return false;

            if (uri.Scheme != Uri.UriSchemeHttps)
                return false;

            string host = uri.Host;
            return host.EndsWith(".xboxlive.com", StringComparison.OrdinalIgnoreCase) ||
                   host.Equals("xboxlive.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".s-microsoft.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Looks up the authenticated owner's own Xbox profile directly via users/me/profile/settings,
        /// preventing account-switch lookups from ever resolving a stale Gamertag's public profile.
        /// </summary>
        public Task<XboxProfileInfo?> GetCurrentUserProfileAsync(
            AppSettings settings,
            SettingsService? settingsService = null,
            CancellationToken cancellationToken = default)
        {
            return GetProfileByTargetAsync("me", settings, settingsService, cancellationToken);
        }

        /// <summary>
        /// Looks up Xbox profile details (XUID, Gamertag, Gamerpic, Gamerscore, and Xbox primary accent color)
        /// directly from profile.xboxlive.com, with automatic single retry on 401 Unauthorized.
        /// </summary>
        public Task<XboxProfileInfo?> GetProfileAsync(
            string gamertagOrXuid,
            bool isXuid,
            AppSettings settings,
            SettingsService? settingsService = null,
            CancellationToken cancellationToken = default)
        {
            string target = isXuid
                ? $"xuid({Uri.EscapeDataString(gamertagOrXuid.Trim())})"
                : $"gt({Uri.EscapeDataString(gamertagOrXuid.Trim())})";

            return GetProfileByTargetAsync(target, settings, settingsService, cancellationToken);
        }

        private async Task<XboxProfileInfo?> GetProfileByTargetAsync(
            string target,
            AppSettings settings,
            SettingsService? settingsService,
            CancellationToken cancellationToken)
        {
            string url = $"https://profile.xboxlive.com/users/{target}/profile/settings?settings=GameDisplayPicRaw,Gamertag,Gamerscore,PreferredColor";
            long epoch = Interlocked.Read(ref _authEpoch);

            string? body = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var timeoutCts = SharedHttp.CreateLinkedTimeout(SharedHttp.ApiTimeout, cancellationToken);
                using var req = CreateXboxRequest(HttpMethod.Get, url, BuildAuthHeader(settings), "2");
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && settingsService != null)
                {
                    if (Interlocked.Read(ref _authEpoch) != epoch)
                        return null;

                    settings.WithLock(s => s.XstsExpiresAtUtc = DateTime.MinValue);
                    var auth = await EnsureAuthenticatedDetailedAsync(settings, settingsService, forceRefresh: true, cancellationToken).ConfigureAwait(false);
                    if (auth.IsAuthenticated)
                        continue;
                    return null;
                }

                if (!resp.IsSuccessStatusCode)
                    return null;

                body = await SharedHttp.ReadStringWithLimitAsync(resp.Content, SharedHttp.MaxJsonBytes, timeoutCts.Token).ConfigureAwait(false);
                break;
            }

            if (string.IsNullOrWhiteSpace(body))
                return null;

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("profileUsers", out var users) || users.GetArrayLength() == 0)
                return null;

            var user = users[0];
            var profile = new XboxProfileInfo
            {
                Xuid = user.TryGetProperty("id", out var idProp) ? TryReadString(idProp) : ""
            };

            string? preferredColorUrl = null;
            if (user.TryGetProperty("settings", out var settingsArr))
            {
                foreach (var item in settingsArr.EnumerateArray())
                {
                    string id = item.TryGetProperty("id", out var sid) ? TryReadString(sid) : "";
                    string val = item.TryGetProperty("value", out var sval) ? TryReadString(sval) : "";

                    switch (id)
                    {
                        case "Gamertag":
                            profile.Gamertag = val;
                            break;
                        case "GameDisplayPicRaw":
                            profile.GamerpicUrl = ArtworkResolverService.NormalizeHttpsUrl(val);
                            break;
                        case "Gamerscore":
                            profile.Gamerscore = val;
                            break;
                        case "PreferredColor":
                            preferredColorUrl = val;
                            break;
                    }
                }
            }

            if (IsAllowedXboxAssetUrl(preferredColorUrl))
            {
                try
                {
                    string colorJson = await SharedHttp.GetStringWithLimitAsync(
                        _http,
                        preferredColorUrl!,
                        SharedHttp.MaxColorAssetBytes,
                        SharedHttp.ApiTimeout,
                        redirectTargetValidator: uri => IsAllowedXboxAssetUrl(uri.AbsoluteUri),
                        cancellationToken).ConfigureAwait(false);

                    using var colorDoc = JsonDocument.Parse(colorJson);
                    if (colorDoc.RootElement.TryGetProperty("primaryColor", out var pc))
                    {
                        string rawColor = (pc.GetString() ?? "107C10").TrimStart('#');
                        if (rawColor.Length is 6 or 8 && rawColor.All(Uri.IsHexDigit))
                            profile.PrimaryColor = "#" + rawColor;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[XboxLiveDirectClient] PreferredColor fetch warning: {ex.Message}");
                }
            }

            return profile;
        }

        /// <summary>
        /// Queries real-time user presence directly from userpresence.xboxlive.com with structured
        /// HTTP status handling and automatic single retry on 401 Unauthorized.
        /// Distinguishes transient refresh failures from permanent OAuth rejections.
        /// </summary>
        public async Task<PresenceFetchResult> GetPresenceAsync(
            string xuid,
            AppSettings settings,
            SettingsService? settingsService = null,
            CancellationToken cancellationToken = default)
        {
            string url = $"https://userpresence.xboxlive.com/users/xuid({Uri.EscapeDataString(xuid)})?level=all";
            long epoch = Interlocked.Read(ref _authEpoch);

            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var timeoutCts = SharedHttp.CreateLinkedTimeout(SharedHttp.ApiTimeout, cancellationToken);
                using var req = CreateXboxRequest(HttpMethod.Get, url, BuildAuthHeader(settings), "3");
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    if (attempt == 0 && settingsService != null && Interlocked.Read(ref _authEpoch) == epoch)
                    {
                        settings.WithLock(s => s.XstsExpiresAtUtc = DateTime.MinValue);
                        var authResult = await EnsureAuthenticatedDetailedAsync(settings, settingsService, forceRefresh: true, cancellationToken).ConfigureAwait(false);
                        if (authResult.IsAuthenticated)
                            continue;

                        if (authResult.Status == AuthCheckStatus.TransientFailure)
                        {
                            return PresenceFetchResult.Fail(
                                PresenceFetchStatus.TransientError,
                                (int)resp.StatusCode,
                                authResult.RetryAfter,
                                authResult.ErrorSummary ?? "Temporary Xbox Live token refresh failure.");
                        }
                    }

                    return PresenceFetchResult.Fail(
                        PresenceFetchStatus.Unauthorized,
                        (int)resp.StatusCode,
                        summary: "Xbox Live session expired (401 Unauthorized).");
                }

                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return PresenceFetchResult.Fail(
                        PresenceFetchStatus.RateLimited,
                        (int)resp.StatusCode,
                        ReadRetryAfter(resp),
                        "Xbox Live rate limit (429 Too Many Requests).");
                }

                if (!resp.IsSuccessStatusCode)
                {
                    return PresenceFetchResult.Fail(
                        PresenceFetchStatus.TransientError,
                        (int)resp.StatusCode,
                        summary: $"Xbox Live presence endpoint returned HTTP {(int)resp.StatusCode}.");
                }

                string json = await SharedHttp.ReadStringWithLimitAsync(resp.Content, SharedHttp.MaxJsonBytes, timeoutCts.Token).ConfigureAwait(false);
                return PresenceFetchResult.Ok(ParsePresenceJson(json));
            }

            return PresenceFetchResult.Fail(PresenceFetchStatus.Unauthorized, 401, summary: "Xbox Live authorization retry exhausted.");
        }

        /// <summary>
        /// Fetches live game stats (MinutesPlayed, HeroStats like Story Completed %, Gamerscore/Achievements,
        /// and most recently unlocked achievement) directly from Xbox Live with a bounded 2-minute cache.
        /// Serializes per-key fetches/top-ups so concurrent callers cannot corrupt cache state or lose partial updates.
        /// </summary>
        public async Task<XboxGameLiveStats?> GetGameLiveStatsAsync(
            string xuid,
            string titleId,
            AppSettings settings,
            bool forceRefresh = false,
            CancellationToken cancellationToken = default)
        {
            if (_disposed || string.IsNullOrWhiteSpace(xuid) || string.IsNullOrWhiteSpace(titleId) || !HasValidXstsToken(settings, UtcNow))
                return null;

            string cacheKey = $"{xuid}|{titleId}";
            var (needUserStats, needLatestAch) = settings.ReadLocked(s => (
                s.StatShowHoursPlayed || s.StatShowPrimaryHeroStat || s.StatShowExtraHeroStats,
                s.StatShowLatestAchievement));

            // Fast lock-free cache hit when all required endpoints are fresh
            if (!forceRefresh && TryGetCompleteCachedStats(cacheKey, needUserStats, needLatestAch, out var fastCached))
                return fastCached;

            if (!TryEnterLockOperation())
                return null;

            SemaphoreSlim stripeLock = GetStatsStripeLock(cacheKey);
            bool lockAcquired = false;
            try
            {
                await stripeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockAcquired = true;

                if (_disposed)
                    return null;

                if (!forceRefresh && TryGetCompleteCachedStats(cacheKey, needUserStats, needLatestAch, out var lockedCached))
                    return lockedCached;

                string authHeader = BuildAuthHeader(settings);
                DateTime now = UtcNow;

                if (!forceRefresh && _statsCache.TryGetValue(cacheKey, out var cached) &&
                    (now - cached.FetchedAtUtc) < StatsCacheTtl)
                {
                    bool missingTitleHub = !cached.FetchedTitleHub;
                    bool missingStats = needUserStats && !cached.FetchedUserStats;
                    bool missingLatest = needLatestAch && !cached.FetchedLatestAchievement;

                    var updated = cached.DeepCopy();
                    Task<bool> titleHubTask = missingTitleHub
                        ? FetchTitleHubAchievementSummaryAsync(xuid, titleId, authHeader, updated, cancellationToken)
                        : Task.FromResult(false);
                    Task<bool> userStatsTask = missingStats
                        ? FetchUserStatsBatchAsync(xuid, titleId, authHeader, updated, cancellationToken)
                        : Task.FromResult(false);
                    Task<bool> latestAchTask = missingLatest
                        ? FetchLatestAchievementAsync(xuid, titleId, authHeader, updated, cancellationToken)
                        : Task.FromResult(false);

                    await Task.WhenAll(titleHubTask, userStatsTask, latestAchTask).ConfigureAwait(false);

                    if (missingTitleHub && titleHubTask.Result)
                        updated.FetchedTitleHub = true;
                    if (missingStats && userStatsTask.Result)
                        updated.FetchedUserStats = true;
                    if (missingLatest && latestAchTask.Result)
                        updated.FetchedLatestAchievement = true;

                    _statsCache[cacheKey] = updated;
                    return updated;
                }

                var liveStats = new XboxGameLiveStats
                {
                    FetchedAtUtc = now
                };

                Task<bool> freshTitleHub = FetchTitleHubAchievementSummaryAsync(xuid, titleId, authHeader, liveStats, cancellationToken);
                Task<bool> freshStats = needUserStats
                    ? FetchUserStatsBatchAsync(xuid, titleId, authHeader, liveStats, cancellationToken)
                    : Task.FromResult(false);
                Task<bool> freshAch = needLatestAch
                    ? FetchLatestAchievementAsync(xuid, titleId, authHeader, liveStats, cancellationToken)
                    : Task.FromResult(false);

                await Task.WhenAll(freshTitleHub, freshStats, freshAch).ConfigureAwait(false);

                liveStats.FetchedTitleHub = freshTitleHub.Result;
                liveStats.FetchedUserStats = needUserStats && freshStats.Result;
                liveStats.FetchedLatestAchievement = needLatestAch && freshAch.Result;

                // Only cache if at least one endpoint succeeded so total transient outages retry on next poll
                if (liveStats.FetchedTitleHub || liveStats.FetchedUserStats || liveStats.FetchedLatestAchievement)
                {
                    PruneStatsCacheIfNeeded();
                    _statsCache[cacheKey] = liveStats;
                }

                return liveStats;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
            finally
            {
                if (lockAcquired)
                    SafeRelease(stripeLock);
                ExitLockOperation();
            }
        }

        private SemaphoreSlim GetStatsStripeLock(string cacheKey)
        {
            int idx = (StringComparer.OrdinalIgnoreCase.GetHashCode(cacheKey) & int.MaxValue) % _statsLockStripes.Length;
            return _statsLockStripes[idx];
        }

        private bool TryEnterLockOperation()
        {
            lock (_disposeLock)
            {
                if (_disposed)
                    return false;
                _activeLockUsers++;
                return true;
            }
        }

        private void ExitLockOperation()
        {
            bool disposeNow = false;
            lock (_disposeLock)
            {
                _activeLockUsers--;
                if (_disposed && _activeLockUsers == 0 && !_primitivesDisposed)
                {
                    _primitivesDisposed = true;
                    disposeNow = true;
                }
            }

            if (disposeNow)
                DisposePrimitives();
        }

        private bool TryGetCompleteCachedStats(string cacheKey, bool needUserStats, bool needLatestAch, out XboxGameLiveStats? cached)
        {
            if (_statsCache.TryGetValue(cacheKey, out var entry) &&
                (UtcNow - entry.FetchedAtUtc) < StatsCacheTtl &&
                entry.FetchedTitleHub &&
                (!needUserStats || entry.FetchedUserStats) &&
                (!needLatestAch || entry.FetchedLatestAchievement))
            {
                cached = entry;
                return true;
            }

            cached = null;
            return false;
        }

        private void PruneStatsCacheIfNeeded()
        {
            if (_statsCache.Count < MaxStatsCacheEntries)
                return;

            DateTime cutoff = UtcNow - StatsCachePruneAge;
            foreach (var kv in _statsCache)
            {
                if (kv.Value.FetchedAtUtc < cutoff)
                    _statsCache.TryRemove(kv.Key, out _);
            }

            if (_statsCache.Count >= MaxStatsCacheEntries)
            {
                var oldest = _statsCache.OrderBy(kv => kv.Value.FetchedAtUtc).FirstOrDefault();
                if (!string.IsNullOrEmpty(oldest.Key))
                    _statsCache.TryRemove(oldest.Key, out _);
            }
        }

        private async Task<bool> FetchTitleHubAchievementSummaryAsync(
            string xuid,
            string titleId,
            string authHeader,
            XboxGameLiveStats stats,
            CancellationToken cancellationToken)
        {
            try
            {
                using var timeoutCts = SharedHttp.CreateLinkedTimeout(SharedHttp.ApiTimeout, cancellationToken);
                string url = $"https://titlehub.xboxlive.com/users/xuid({Uri.EscapeDataString(xuid)})/titles/titleid({Uri.EscapeDataString(titleId)})/decoration/achievement,titleHistory";
                using var req = CreateXboxRequest(HttpMethod.Get, url, authHeader, "2");
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return false;

                string body = await SharedHttp.ReadStringWithLimitAsync(resp.Content, SharedHttp.MaxJsonBytes, timeoutCts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("titles", out var titles) && titles.GetArrayLength() > 0)
                {
                    var titleEl = titles[0];
                    if (titleEl.TryGetProperty("achievement", out var ach) && ach.ValueKind == JsonValueKind.Object)
                    {
                        if (ach.TryGetProperty("currentAchievements", out var ca) && TryReadInt(ca, out int caVal))
                            stats.CurrentAchievements = caVal;
                        if (ach.TryGetProperty("currentGamerscore", out var cg) && TryReadInt(cg, out int cgVal))
                            stats.CurrentGamerscore = cgVal;
                        if (ach.TryGetProperty("totalGamerscore", out var tg) && TryReadInt(tg, out int tgVal))
                            stats.TotalGamerscore = tgVal;
                    }

                    if (titleEl.TryGetProperty("titleHistory", out var hist) && hist.ValueKind == JsonValueKind.Object &&
                        hist.TryGetProperty("lastTimePlayed", out var ltp) &&
                        DateTime.TryParse(ltp.GetString(), null, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedStart))
                    {
                        stats.LastTimePlayedUtc = DateTime.SpecifyKind(parsedStart, DateTimeKind.Utc);
                    }
                }
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[XboxLiveDirectClient] TitleHub stats warning: {ex.Message}");
                return false;
            }
        }

        private async Task<bool> FetchUserStatsBatchAsync(
            string xuid,
            string titleId,
            string authHeader,
            XboxGameLiveStats stats,
            CancellationToken cancellationToken)
        {
            try
            {
                var payload = new
                {
                    arrangebyfield = "xuid",
                    xuids = new[] { xuid },
                    groups = new[]
                    {
                        new { name = "Hero", titleId }
                    },
                    stats = new[]
                    {
                        new { name = "MinutesPlayed", titleId }
                    }
                };

                using var timeoutCts = SharedHttp.CreateLinkedTimeout(SharedHttp.ApiTimeout, cancellationToken);
                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var req = CreateXboxRequest(HttpMethod.Post, "https://userstats.xboxlive.com/batch", authHeader, "2", content);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return false;

                string body = await SharedHttp.ReadStringWithLimitAsync(resp.Content, SharedHttp.MaxJsonBytes, timeoutCts.Token).ConfigureAwait(false);
                ParseUserStatsBatchJson(body, stats);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[XboxLiveDirectClient] UserStats batch warning: {ex.Message}");
                return false;
            }
        }

        public static void ParseUserStatsBatchJson(string json, XboxGameLiveStats stats)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("statlistscollection", out var collections) && collections.ValueKind == JsonValueKind.Array)
            {
                foreach (var col in collections.EnumerateArray())
                {
                    if (col.TryGetProperty("stats", out var statArr) && statArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var st in statArr.EnumerateArray())
                        {
                            string sName = st.TryGetProperty("name", out var np) ? TryReadString(np) : "";
                            if (string.Equals(sName, "MinutesPlayed", StringComparison.OrdinalIgnoreCase) &&
                                st.TryGetProperty("value", out var vp) &&
                                TryReadInt(vp, out int mins))
                            {
                                stats.MinutesPlayed = mins;
                            }
                        }
                    }
                }
            }

            if (root.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
            {
                var heroList = new List<(int Ordinal, XboxHeroStat Stat)>();
                foreach (var grp in groups.EnumerateArray())
                {
                    if (!grp.TryGetProperty("statlistscollection", out var gCols) || gCols.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var col in gCols.EnumerateArray())
                    {
                        if (!col.TryGetProperty("stats", out var stArr) || stArr.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (var st in stArr.EnumerateArray())
                        {
                            string rawVal = st.TryGetProperty("value", out var vp) ? TryReadString(vp) : "";
                            if (string.IsNullOrWhiteSpace(rawVal))
                                continue;

                            string displayName = st.TryGetProperty("name", out var np) ? TryReadString(np) : "";
                            string displayFormat = "";
                            int ordinal = 99;

                            if (st.TryGetProperty("groupproperties", out var gp) && gp.ValueKind == JsonValueKind.Object)
                            {
                                if (gp.TryGetProperty("DisplayName", out var dn))
                                {
                                    string dnStr = TryReadString(dn);
                                    if (!string.IsNullOrWhiteSpace(dnStr))
                                        displayName = dnStr;
                                }
                                if (gp.TryGetProperty("DisplayFormat", out var df))
                                {
                                    string dfStr = TryReadString(df);
                                    if (!string.IsNullOrWhiteSpace(dfStr))
                                        displayFormat = dfStr;
                                }
                                if (gp.TryGetProperty("Ordinal", out var ord) && TryReadInt(ord, out int ordVal))
                                {
                                    ordinal = ordVal;
                                }
                            }
                            else if (st.TryGetProperty("properties", out var pr) && pr.ValueKind == JsonValueKind.Object)
                            {
                                if (pr.TryGetProperty("DisplayName", out var dn))
                                {
                                    string dnStr = TryReadString(dn);
                                    if (!string.IsNullOrWhiteSpace(dnStr))
                                        displayName = dnStr;
                                }
                            }

                            heroList.Add((ordinal, new XboxHeroStat
                            {
                                DisplayName = displayName,
                                RawValue = rawVal,
                                DisplayFormat = displayFormat
                            }));
                        }
                    }
                }

                stats.HeroStats = heroList.OrderBy(x => x.Ordinal).Select(x => x.Stat).ToList();
            }
        }

        private static string TryReadString(JsonElement el) => el.ValueKind switch
        {
            JsonValueKind.String => el.GetString() ?? "",
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => ""
        };

        private static bool TryReadInt(JsonElement el, out int value)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
                return true;
            if (el.ValueKind == JsonValueKind.String &&
                int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                return true;
            value = 0;
            return false;
        }

        private async Task<bool> FetchLatestAchievementAsync(
            string xuid,
            string titleId,
            string authHeader,
            XboxGameLiveStats stats,
            CancellationToken cancellationToken)
        {
            try
            {
                using var timeoutCts = SharedHttp.CreateLinkedTimeout(SharedHttp.ApiTimeout, cancellationToken);
                string url = $"https://achievements.xboxlive.com/users/xuid({Uri.EscapeDataString(xuid)})/achievements?titleId={Uri.EscapeDataString(titleId)}&orderBy=unlocked&maxItems=60";
                using var req = CreateXboxRequest(HttpMethod.Get, url, authHeader, "2");
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return false;

                string body = await SharedHttp.ReadStringWithLimitAsync(resp.Content, SharedHttp.MaxJsonBytes, timeoutCts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("achievements", out var achArr) || achArr.ValueKind != JsonValueKind.Array)
                    return true;

                DateTime newestTime = DateTime.MinValue;
                string newestName = "";
                string newestGs = "";

                foreach (var a in achArr.EnumerateArray())
                {
                    string pState = a.TryGetProperty("progressState", out var ps) ? TryReadString(ps) : "";
                    if (!string.Equals(pState, "Achieved", StringComparison.OrdinalIgnoreCase))
                        continue;

                    DateTime unlockedAt = DateTime.MinValue;
                    if (a.TryGetProperty("progression", out var prog) && prog.ValueKind == JsonValueKind.Object &&
                        prog.TryGetProperty("timeUnlocked", out var tu) && DateTime.TryParse(tu.GetString(), out var dt))
                    {
                        unlockedAt = dt.ToUniversalTime();
                    }

                    if (unlockedAt >= newestTime)
                    {
                        newestTime = unlockedAt;
                        newestName = a.TryGetProperty("name", out var nm) ? TryReadString(nm) : "";
                        if (a.TryGetProperty("rewards", out var rw) && rw.ValueKind == JsonValueKind.Array && rw.GetArrayLength() > 0)
                        {
                            newestGs = rw[0].TryGetProperty("value", out var gv) ? TryReadString(gv) : "";
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(newestName))
                {
                    stats.LatestAchievementName = newestName;
                    stats.LatestAchievementGamerscore = newestGs;
                }
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[XboxLiveDirectClient] Latest achievement warning: {ex.Message}");
                return false;
            }
        }

        public static XboxUserPresenceResult ParsePresenceJson(string json)
        {
            var result = new XboxUserPresenceResult();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("content", out var contentElement))
                root = contentElement;

            result.Xuid = root.TryGetProperty("xuid", out var xProp) ? TryReadString(xProp) : "";
            result.State = root.TryGetProperty("state", out var sProp) ? TryReadString(sProp) : "Offline";
            if (string.IsNullOrWhiteSpace(result.State))
                result.State = "Offline";

            if (root.TryGetProperty("devices", out var devicesArr) && devicesArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var dev in devicesArr.EnumerateArray())
                {
                    var devicePresence = new XboxDevicePresence
                    {
                        DeviceType = dev.TryGetProperty("type", out var dt) ? TryReadString(dt) : "XboxOne"
                    };
                    if (string.IsNullOrWhiteSpace(devicePresence.DeviceType))
                        devicePresence.DeviceType = "XboxOne";

                    if (dev.TryGetProperty("titles", out var titlesArr) && titlesArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var t in titlesArr.EnumerateArray())
                        {
                            var titlePresence = new XboxTitlePresence
                            {
                                TitleId = t.TryGetProperty("id", out var tid) ? TryReadString(tid) : "",
                                Name = t.TryGetProperty("name", out var tname) ? TryReadString(tname) : "",
                                State = t.TryGetProperty("state", out var tstate) ? TryReadString(tstate) : "Active",
                                Placement = t.TryGetProperty("placement", out var tplace) ? TryReadString(tplace) : "Full"
                            };

                            if (t.TryGetProperty("activity", out var act) && act.ValueKind == JsonValueKind.Object &&
                                act.TryGetProperty("richPresence", out var rp))
                            {
                                titlePresence.RichPresence = TryReadString(rp);
                            }

                            devicePresence.Titles.Add(titlePresence);
                        }
                    }

                    result.Devices.Add(devicePresence);
                }
            }

            return result;
        }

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
                if (_activeLockUsers == 0 && !_primitivesDisposed)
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
            try { _authLock.Dispose(); } catch (ObjectDisposedException) { }
            foreach (SemaphoreSlim stripe in _statsLockStripes)
            {
                try { stripe.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
    }
}
