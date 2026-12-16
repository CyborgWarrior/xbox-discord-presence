using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using DiscordRPC;
using DiscordRPC.Message;
using XboxDiscordPresence.Models;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Minimal seam over DiscordRpcClient enabling deterministic unit tests for IPC disconnects,
    /// reconnects, stale callbacks from disposed clients, and game-switching lifecycle.
    /// </summary>
    internal interface IDiscordRpcClientAdapter : IDisposable
    {
        bool IsDisposed { get; }
        event Action<IDiscordRpcClientAdapter, string>? Ready;
        event Action<IDiscordRpcClientAdapter>? ConnectionFailed;
        event Action<IDiscordRpcClientAdapter, int, string>? Closed;
        event Action<IDiscordRpcClientAdapter>? PresenceUpdated;
        event Action<IDiscordRpcClientAdapter, int, string>? ErrorOccurred;
        void Initialize();
        void SetPresence(RichPresence presence);
        void ClearPresence();
    }

    internal sealed class DiscordRpcClientAdapter : IDiscordRpcClientAdapter
    {
        private readonly DiscordRpcClient _inner;

        public bool IsDisposed => _inner.IsDisposed;

        public event Action<IDiscordRpcClientAdapter, string>? Ready;
        public event Action<IDiscordRpcClientAdapter>? ConnectionFailed;
        public event Action<IDiscordRpcClientAdapter, int, string>? Closed;
        public event Action<IDiscordRpcClientAdapter>? PresenceUpdated;
        public event Action<IDiscordRpcClientAdapter, int, string>? ErrorOccurred;

        public DiscordRpcClientAdapter(string clientId)
        {
            _inner = new DiscordRpcClient(clientId)
            {
                // Allow explicit re-pushes on Discord reconnect, Ctrl+R reload keepalives, and manual Refresh
                SkipIdenticalPresence = false
            };
            _inner.OnReady += HandleReady;
            _inner.OnConnectionFailed += HandleConnectionFailed;
            _inner.OnClose += HandleClosed;
            _inner.OnPresenceUpdate += HandlePresenceUpdate;
            _inner.OnError += HandleError;
        }

        private void HandleReady(object sender, ReadyMessage args) =>
            Ready?.Invoke(this, args.User?.Username ?? "Connected");

        private void HandleConnectionFailed(object sender, ConnectionFailedMessage args) =>
            ConnectionFailed?.Invoke(this);

        private void HandleClosed(object sender, CloseMessage args) =>
            Closed?.Invoke(this, args.Code, args.Reason ?? "");

        private void HandlePresenceUpdate(object sender, PresenceMessage args) =>
            PresenceUpdated?.Invoke(this);

        private void HandleError(object sender, ErrorMessage args) =>
            ErrorOccurred?.Invoke(this, (int)args.Code, args.Message ?? "");

        public void Initialize() => _inner.Initialize();

        public void SetPresence(RichPresence presence) => _inner.SetPresence(presence);

        public void ClearPresence() => _inner.ClearPresence();

        public void Dispose()
        {
            _inner.OnReady -= HandleReady;
            _inner.OnConnectionFailed -= HandleConnectionFailed;
            _inner.OnClose -= HandleClosed;
            _inner.OnPresenceUpdate -= HandlePresenceUpdate;
            _inner.OnError -= HandleError;
            _inner.Dispose();
        }
    }

    public sealed class DiscordPresenceManager : IDisposable
    {
        public const string DefaultXboxClientId = "790361734622871592";
        public const string ExternalXboxBadgeIconUrl = "https://img.icons8.com/color/512/xbox.png";

        private const int MaxResolvedAppCacheEntries = 256;
        internal static readonly TimeSpan DiskHitCacheTtl = TimeSpan.FromDays(14);
        internal static readonly TimeSpan ConfirmedMissTtl = TimeSpan.FromMinutes(30);
        internal static readonly TimeSpan TransientErrorCooldown = TimeSpan.FromSeconds(60);
        internal static readonly TimeSpan KeepaliveWindow = TimeSpan.FromSeconds(15);
        internal static readonly TimeSpan[] DisconnectedRecycleBackoff =
        {
            TimeSpan.FromSeconds(45),
            TimeSpan.FromSeconds(120),
            TimeSpan.FromSeconds(300)
        };
        internal static readonly TimeSpan[] ZombiePipeRecycleBackoff =
        {
            TimeSpan.FromSeconds(25),
            TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(180)
        };

        private readonly HttpClient _http;
        private readonly string _diskCachePath;
        private readonly TimeProvider _timeProvider;
        private readonly Func<string, IDiscordRpcClientAdapter> _clientFactory;
        private readonly DiagnosticLogger? _logger;
        private readonly object _stateLock = new();
        private readonly object _diskCacheLock = new();
        private readonly object _catalogDisposeLock = new();

        private IDiscordRpcClientAdapter? _client;
        private string _currentClientId = "";
        private string _lastGameTitle = "";
        private string _lastSentSignature = "";
        private DateTime _lastSentUtc = DateTime.MinValue;
        private DateTime _disconnectedSinceUtc = DateTime.MinValue;
        private bool _hasEverConnectedOnCurrentApp;
        private int _disconnectedRecycleAttempts;
        private DateTime _firstUnackedSendUtc = DateTime.MinValue;
        private int _unackedSendCount;
        private int _zombieRecycleAttempts;
        private bool _logNextPresenceAck;
        private string _lastEmittedStatus = "";
        private bool _hasActivePresence;
        private RichPresence? _lastActivePresence;
        private Timestamps? _currentTimestamp;
        private bool _isConnected;
        private string _connectedDiscordUser = "";
        private int _activeCatalogLockUsers;
        private volatile bool _disposed;
        private bool _catalogLockDisposed;

        // Lightweight bounded cache + 14-day disk persistence (avoids re-downloading 12.7 MB catalog across restarts)
        private readonly SemaphoreSlim _catalogLock = new(1, 1);
        private readonly ConcurrentDictionary<string, ResolvedAppCacheEntry> _resolvedAppCache
            = new(StringComparer.OrdinalIgnoreCase);

        private sealed class ResolvedAppCacheEntry
        {
            public string ClientId { get; set; } = DefaultXboxClientId;
            public string MatchedName { get; set; } = "";
            public bool IsCustomGameApp { get; set; }
            public DateTime CachedAtUtc { get; set; } = DateTime.UtcNow;

            [JsonIgnore]
            public bool IsTransientError { get; set; }
        }

        private sealed class DetectableAppEntry
        {
            [JsonPropertyName("id")]
            public string? Id { get; set; }

            [JsonPropertyName("name")]
            public string? Name { get; set; }

            [JsonPropertyName("aliases")]
            public List<string>? Aliases { get; set; }
        }

        public bool IsConnected
        {
            get { lock (_stateLock) return _isConnected; }
        }

        public string ConnectedDiscordUser
        {
            get { lock (_stateLock) return _connectedDiscordUser; }
        }

        public event Action<string>? OnStatusChanged;

        public DiscordPresenceManager(
            HttpClient? httpClient = null,
            string? customDiskCachePath = null,
            TimeProvider? timeProvider = null,
            DiagnosticLogger? logger = null)
            : this(httpClient, customDiskCachePath, timeProvider, static id => new DiscordRpcClientAdapter(id), logger)
        {
        }

        internal DiscordPresenceManager(
            HttpClient? httpClient,
            string? customDiskCachePath,
            TimeProvider? timeProvider,
            Func<string, IDiscordRpcClientAdapter> clientFactory,
            DiagnosticLogger? logger = null)
        {
            _http = httpClient ?? SharedHttp.Client;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _clientFactory = clientFactory;
            _logger = logger;
            _diskCachePath = !string.IsNullOrWhiteSpace(customDiskCachePath)
                ? customDiskCachePath
                : Path.Combine(SettingsService.GetAppDataDirectory(), "discord_app_cache.json");

            LoadDiskCache();
        }

        private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

        private void EmitStatusIfChanged(string status)
        {
            lock (_stateLock)
            {
                if (_disposed || string.Equals(_lastEmittedStatus, status, StringComparison.Ordinal))
                    return;
                _lastEmittedStatus = status;
            }

            OnStatusChanged?.Invoke(status);
        }

        public void EnsureInitialized(string clientId)
        {
            if (string.IsNullOrWhiteSpace(clientId))
                clientId = DefaultXboxClientId;

            IDiscordRpcClientAdapter? oldClient = null;
            IDiscordRpcClientAdapter newClient;
            bool isRecyclingSameApp = false;
            string recycleReason = "";
            string prevClientId;
            int recycleAttemptNumber = 0;
            int recycleMaxAttempts = DisconnectedRecycleBackoff.Length;

            lock (_stateLock)
            {
                if (_disposed)
                    return;

                bool sameClientActive = _client != null && !_client.IsDisposed && _currentClientId == clientId;
                if (sameClientActive)
                {
                    DateTime now = UtcNow;

                    // 1. Disconnected client recycle (bounded backoff: 45s -> 120s -> 300s; never churn if never connected)
                    bool canAttemptDisconnectedRecycle = !_isConnected &&
                                                         _hasEverConnectedOnCurrentApp &&
                                                         _disconnectedSinceUtc > DateTime.MinValue &&
                                                         _disconnectedRecycleAttempts < DisconnectedRecycleBackoff.Length;

                    bool needsDisconnectedRecycle = canAttemptDisconnectedRecycle &&
                        (now - _disconnectedSinceUtc) >= DisconnectedRecycleBackoff[_disconnectedRecycleAttempts];

                    // 2. Zombie / half-open pipe recycle: Discord never fired OnClose, yet >=2 consecutive SetPresence
                    //    sends received ZERO OnPresenceUpdate ACKs past the backoff window (25s -> 60s -> 180s).
                    bool canAttemptZombieRecycle = _isConnected &&
                                                   _hasActivePresence &&
                                                   _unackedSendCount >= 2 &&
                                                   _firstUnackedSendUtc > DateTime.MinValue &&
                                                   _zombieRecycleAttempts < ZombiePipeRecycleBackoff.Length;

                    bool needsZombieRecycle = canAttemptZombieRecycle &&
                        (now - _firstUnackedSendUtc) >= ZombiePipeRecycleBackoff[_zombieRecycleAttempts];

                    if (!needsDisconnectedRecycle && !needsZombieRecycle)
                        return;

                    isRecyclingSameApp = true;
                    if (needsZombieRecycle)
                    {
                        _zombieRecycleAttempts++;
                        recycleAttemptNumber = _zombieRecycleAttempts;
                        recycleMaxAttempts = ZombiePipeRecycleBackoff.Length;
                        recycleReason = $"unacked zombie pipe ({_unackedSendCount} unacked sends over {(int)(now - _firstUnackedSendUtc).TotalSeconds}s)";
                    }
                    else
                    {
                        _disconnectedRecycleAttempts++;
                        recycleAttemptNumber = _disconnectedRecycleAttempts;
                        recycleMaxAttempts = DisconnectedRecycleBackoff.Length;
                        recycleReason = "stalled disconnected pipe";
                    }
                }

                prevClientId = _currentClientId;
                oldClient = DetachClientUnderLock(preserveActivePresence: isRecyclingSameApp);
                _currentClientId = clientId;

                if (isRecyclingSameApp)
                {
                    // Keep _hasEverConnectedOnCurrentApp = true and restart backoff timer from this recycle
                    _disconnectedSinceUtc = UtcNow;
                }
                else
                {
                    // Brand-new App ID: wait passively via DiscordRpcClient's internal pipe loop until Discord opens
                    _hasEverConnectedOnCurrentApp = false;
                    _disconnectedRecycleAttempts = 0;
                    _zombieRecycleAttempts = 0;
                    _disconnectedSinceUtc = DateTime.MinValue;
                }

                newClient = CreateAndAttachClientUnderLock(clientId);
            }

            if (isRecyclingSameApp)
            {
                _logger?.Warn("Discord", $"Recycling Discord IPC client due to {recycleReason} (appId={clientId}, attempt={recycleAttemptNumber}/{recycleMaxAttempts}).");
            }
            else
            {
                _logger?.Info("Discord", $"Initializing Discord RPC client (appId={clientId}, prevAppId={(string.IsNullOrEmpty(prevClientId) ? "none" : prevClientId)}).");
            }

            // Dispose previous client OUTSIDE _stateLock to prevent any callback-thread deadlock
            SafeDisposeOldClient(oldClient, clearPresenceBeforeDispose: !isRecyclingSameApp);

            newClient.Initialize();
            // Suppress redundant "Connecting..." status flicker during background recycles while waiting on Discord
            if (!isRecyclingSameApp)
            {
                EmitStatusIfChanged($"Connecting to Discord RPC (App ID: {clientId})...");
            }
        }

        /// <summary>
        /// Explicitly tears down and re-handshakes the active Discord IPC pipe while preserving
        /// active presence (used by manual Refresh so users can immediately recover any wedged Discord RPC state).
        /// </summary>
        public void ForceReconnect()
        {
            IDiscordRpcClientAdapter? oldClient;
            IDiscordRpcClientAdapter newClient;
            string clientId;

            lock (_stateLock)
            {
                if (_disposed || _client == null || string.IsNullOrWhiteSpace(_currentClientId))
                    return;

                clientId = _currentClientId;
                oldClient = DetachClientUnderLock(preserveActivePresence: true);
                _disconnectedRecycleAttempts = 0;
                _zombieRecycleAttempts = 0;
                _disconnectedSinceUtc = DateTime.MinValue;
                newClient = CreateAndAttachClientUnderLock(clientId);
            }

            _logger?.Info("Discord", $"Manually reconnecting Discord IPC client (appId={clientId}).");
            SafeDisposeOldClient(oldClient, clearPresenceBeforeDispose: false);
            newClient.Initialize();
            EmitStatusIfChanged($"Connecting to Discord RPC (App ID: {clientId})...");
        }

        private IDiscordRpcClientAdapter CreateAndAttachClientUnderLock(string clientId)
        {
            var newClient = _clientFactory(clientId);
            newClient.Ready += OnReady;
            newClient.ConnectionFailed += OnConnectionFailed;
            newClient.Closed += OnClosed;
            newClient.PresenceUpdated += OnPresenceUpdated;
            newClient.ErrorOccurred += OnErrorOccurred;
            _client = newClient;
            return newClient;
        }

        private void OnReady(IDiscordRpcClientAdapter sender, string username)
        {
            IDiscordRpcClientAdapter? activeClient = null;
            RichPresence? presenceToResend = null;
            string readyClientId;

            lock (_stateLock)
            {
                if (_disposed || !ReferenceEquals(sender, _client))
                    return;

                _isConnected = true;
                _hasEverConnectedOnCurrentApp = true;
                _disconnectedRecycleAttempts = 0;
                _disconnectedSinceUtc = DateTime.MinValue;
                _connectedDiscordUser = string.IsNullOrWhiteSpace(username) ? "Connected" : username;
                readyClientId = _currentClientId;

                if (_hasActivePresence && _lastActivePresence != null)
                {
                    activeClient = _client;
                    presenceToResend = _lastActivePresence;
                    // Arm unacked tracking BEFORE SetPresence so synchronous or async OnPresenceUpdate ACKs clear it cleanly
                    _unackedSendCount++;
                    if (_firstUnackedSendUtc == DateTime.MinValue)
                        _firstUnackedSendUtc = UtcNow;
                    _logNextPresenceAck = true;
                }
            }

            bool rePushed = false;
            if (activeClient != null && presenceToResend != null)
            {
                try
                {
                    activeClient.SetPresence(presenceToResend);
                    rePushed = true;
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(activeClient, _client) && !_disposed)
                            _lastSentUtc = UtcNow;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[DiscordPresenceManager] OnReady re-push warning: {ex.Message}");
                    _logger?.Warn("Discord", $"OnReady re-push warning: {ex.Message}");
                }
            }

            _logger?.Info("Discord", $"Discord RPC Ready (user={username}, appId={readyClientId}, rePushed={rePushed}).");
            EmitStatusIfChanged($"Connected to Discord ({username})");
        }

        private void OnConnectionFailed(IDiscordRpcClientAdapter sender)
        {
            string failedClientId;
            bool hadConnected;
            lock (_stateLock)
            {
                if (_disposed || !ReferenceEquals(sender, _client))
                    return;

                _isConnected = false;
                // Only arm stalled-pipe recycle timer if this app had previously connected to Discord
                if (_hasEverConnectedOnCurrentApp && _disconnectedSinceUtc == DateTime.MinValue)
                    _disconnectedSinceUtc = UtcNow;
                _lastSentUtc = DateTime.MinValue;
                _firstUnackedSendUtc = DateTime.MinValue;
                _unackedSendCount = 0;
                failedClientId = _currentClientId;
                hadConnected = _hasEverConnectedOnCurrentApp;
            }

            _logger?.Warn("Discord", $"Discord RPC ConnectionFailed (appId={failedClientId}, hadConnected={hadConnected}).");
            EmitStatusIfChanged("Waiting for Discord desktop client...");
        }

        private void OnClosed(IDiscordRpcClientAdapter sender, int code, string reason)
        {
            string closedClientId;
            bool hadConnected;
            lock (_stateLock)
            {
                if (_disposed || !ReferenceEquals(sender, _client))
                    return;

                _isConnected = false;
                if (_hasEverConnectedOnCurrentApp && _disconnectedSinceUtc == DateTime.MinValue)
                    _disconnectedSinceUtc = UtcNow;
                _lastSentUtc = DateTime.MinValue;
                _firstUnackedSendUtc = DateTime.MinValue;
                _unackedSendCount = 0;
                closedClientId = _currentClientId;
                hadConnected = _hasEverConnectedOnCurrentApp;
            }

            string reasonSuffix = string.IsNullOrWhiteSpace(reason) ? "" : $", reason='{reason}'";
            _logger?.Warn("Discord", $"Discord RPC Closed (appId={closedClientId}, code={code}{reasonSuffix}, hadConnected={hadConnected}).");
            EmitStatusIfChanged("Waiting for Discord desktop client...");
        }

        private void OnPresenceUpdated(IDiscordRpcClientAdapter sender)
        {
            bool shouldLogAck;
            string ackClientId;
            lock (_stateLock)
            {
                if (_disposed || !ReferenceEquals(sender, _client))
                    return;

                _firstUnackedSendUtc = DateTime.MinValue;
                _unackedSendCount = 0;
                _zombieRecycleAttempts = 0;
                shouldLogAck = _logNextPresenceAck;
                _logNextPresenceAck = false;
                ackClientId = _currentClientId;
            }

            if (shouldLogAck)
            {
                _logger?.Info("Discord", $"Discord ACKed presence update (appId={ackClientId}).");
            }
        }

        private void OnErrorOccurred(IDiscordRpcClientAdapter sender, int code, string message)
        {
            string errClientId;
            lock (_stateLock)
            {
                if (_disposed || !ReferenceEquals(sender, _client))
                    return;
                errClientId = _currentClientId;
            }

            Debug.WriteLine($"[DiscordPresenceManager] Discord RPC Error ({code}): {message}");
            _logger?.Warn("Discord", $"Discord RPC Error (appId={errClientId}, code={code}, message='{message}').");
        }

        /// <summary>
        /// Resolves the game's real Discord Application ID from Discord's public /api/v9/applications/detectable catalog
        /// so Discord displays "Playing [Game Name]" as the main activity title instead of "Playing Xbox".
        /// </summary>
        public async Task<(string ClientId, string MatchedName, bool IsCustomGameApp)> ResolveGameDiscordAppIdAsync(
            string titleName,
            string fallbackClientId = DefaultXboxClientId,
            CancellationToken cancellationToken = default)
        {
            string safeFallbackId = string.IsNullOrWhiteSpace(fallbackClientId) ? DefaultXboxClientId : fallbackClientId;
            string cleanTitle = LocalXboxAppReader.CleanTitleName(titleName);
            if (string.IsNullOrWhiteSpace(cleanTitle) ||
                string.Equals(cleanTitle, "Home", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cleanTitle, "Xbox 360 Dashboard", StringComparison.OrdinalIgnoreCase))
            {
                return (safeFallbackId, "Xbox", false);
            }

            if (TryGetValidCacheEntry(cleanTitle, out var cached))
            {
                return cached.IsCustomGameApp
                    ? (cached.ClientId, cached.MatchedName, true)
                    : (safeFallbackId, cached.MatchedName, false);
            }

            try
            {
                var (found, transientError) = await FindGameInDiscordCatalogStreamingAsync(cleanTitle, cancellationToken).ConfigureAwait(false);
                if (found.HasValue)
                {
                    var entry = new ResolvedAppCacheEntry
                    {
                        ClientId = found.Value.Id,
                        MatchedName = found.Value.Name,
                        IsCustomGameApp = true,
                        CachedAtUtc = UtcNow,
                        IsTransientError = false
                    };
                    StoreResolvedEntry(cleanTitle, entry, persistToDisk: true);
                    return (entry.ClientId, entry.MatchedName, true);
                }

                // Only cache confirmed catalog misses for 30 min; transient network errors only cool down for 60s
                var missEntry = new ResolvedAppCacheEntry
                {
                    ClientId = safeFallbackId,
                    MatchedName = cleanTitle,
                    IsCustomGameApp = false,
                    CachedAtUtc = UtcNow,
                    IsTransientError = transientError
                };
                StoreResolvedEntry(cleanTitle, missEntry, persistToDisk: false);
                return (safeFallbackId, cleanTitle, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiscordPresenceManager] Detectable lookup warning: {ex.Message}");
                var errEntry = new ResolvedAppCacheEntry
                {
                    ClientId = safeFallbackId,
                    MatchedName = cleanTitle,
                    IsCustomGameApp = false,
                    CachedAtUtc = UtcNow,
                    IsTransientError = true
                };
                StoreResolvedEntry(cleanTitle, errEntry, persistToDisk: false);
                return (safeFallbackId, cleanTitle, false);
            }
        }

        private bool TryGetValidCacheEntry(string cleanTitle, out ResolvedAppCacheEntry entry)
        {
            if (_resolvedAppCache.TryGetValue(cleanTitle, out entry!))
            {
                TimeSpan age = UtcNow - entry.CachedAtUtc;
                TimeSpan ttl = entry.IsTransientError
                    ? TransientErrorCooldown
                    : (entry.IsCustomGameApp ? DiskHitCacheTtl : ConfirmedMissTtl);

                if (age < ttl)
                    return true;
            }

            entry = null!;
            return false;
        }

        private void StoreResolvedEntry(string cleanTitle, ResolvedAppCacheEntry entry, bool persistToDisk)
        {
            if (_resolvedAppCache.Count >= MaxResolvedAppCacheEntries)
            {
                var oldest = _resolvedAppCache.OrderBy(kv => kv.Value.CachedAtUtc).FirstOrDefault();
                if (!string.IsNullOrEmpty(oldest.Key))
                    _resolvedAppCache.TryRemove(oldest.Key, out _);
            }

            _resolvedAppCache[cleanTitle] = entry;
            if (persistToDisk)
                SaveDiskCache();
        }

        /// <summary>
        /// Streams Discord's detectable catalog one entry at a time (zero DOM allocation, zero 30k-entry in-memory dictionary)
        /// and stops immediately upon an exact match — keeping RAM footprint near zero.
        /// </summary>
        private async Task<((string Id, string Name)? Match, bool TransientError)> FindGameInDiscordCatalogStreamingAsync(
            string cleanTargetTitle,
            CancellationToken cancellationToken)
        {
            if (!TryEnterCatalogLockOperation())
                return (null, true);

            bool lockAcquired = false;
            try
            {
                await _catalogLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockAcquired = true;

                if (_disposed)
                    return (null, true);

                // Double-check BOTH valid hits and recent misses/cooldowns so concurrent callers don't re-stream 12.7 MB
                if (TryGetValidCacheEntry(cleanTargetTitle, out var alreadyResolved))
                {
                    if (alreadyResolved.IsCustomGameApp)
                        return ((alreadyResolved.ClientId, alreadyResolved.MatchedName), false);
                    return (null, alreadyResolved.IsTransientError);
                }

                using var timeoutCts = SharedHttp.CreateLinkedTimeout(SharedHttp.CatalogStreamTimeout, cancellationToken);
                using var response = await _http.GetAsync(
                    "https://discord.com/api/v9/applications/detectable",
                    HttpCompletionOption.ResponseHeadersRead,
                    timeoutCts.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                    return (null, true);

                await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                (string Id, string Name)? aliasMatch = null;

                await foreach (var entry in JsonSerializer.DeserializeAsyncEnumerable<DetectableAppEntry>(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false))
                {
                    if (entry == null || string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.Name))
                        continue;

                    if (string.Equals(entry.Name, cleanTargetTitle, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(LocalXboxAppReader.CleanTitleName(entry.Name), cleanTargetTitle, StringComparison.OrdinalIgnoreCase))
                    {
                        return ((entry.Id, entry.Name), false);
                    }

                    if (aliasMatch == null && entry.Aliases != null)
                    {
                        foreach (var al in entry.Aliases)
                        {
                            if (!string.IsNullOrWhiteSpace(al) &&
                                string.Equals(LocalXboxAppReader.CleanTitleName(al), cleanTargetTitle, StringComparison.OrdinalIgnoreCase))
                            {
                                aliasMatch = (entry.Id, entry.Name);
                                break;
                            }
                        }
                    }
                }

                return (aliasMatch, false);
            }
            catch (ObjectDisposedException)
            {
                return (null, true);
            }
            finally
            {
                if (lockAcquired)
                {
                    try { _catalogLock.Release(); } catch (ObjectDisposedException) { }
                }
                ExitCatalogLockOperation();
            }
        }

        private bool TryEnterCatalogLockOperation()
        {
            lock (_catalogDisposeLock)
            {
                if (_disposed)
                    return false;
                _activeCatalogLockUsers++;
                return true;
            }
        }

        private void ExitCatalogLockOperation()
        {
            bool disposeNow = false;
            lock (_catalogDisposeLock)
            {
                _activeCatalogLockUsers--;
                if (_disposed && _activeCatalogLockUsers == 0 && !_catalogLockDisposed)
                {
                    _catalogLockDisposed = true;
                    disposeNow = true;
                }
            }

            if (disposeNow)
            {
                try { _catalogLock.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        private void LoadDiskCache()
        {
            try
            {
                if (!File.Exists(_diskCachePath))
                    return;

                string json = File.ReadAllText(_diskCachePath);
                var data = JsonSerializer.Deserialize<Dictionary<string, ResolvedAppCacheEntry>>(json);
                if (data == null)
                    return;

                DateTime now = UtcNow;
                foreach (var kv in data)
                {
                    if (kv.Value != null &&
                        kv.Value.IsCustomGameApp &&
                        !string.IsNullOrWhiteSpace(kv.Value.ClientId) &&
                        (now - kv.Value.CachedAtUtc) < DiskHitCacheTtl)
                    {
                        _resolvedAppCache[kv.Key] = kv.Value;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiscordPresenceManager] Disk cache load warning: {ex.Message}");
            }
        }

        private void SaveDiskCache()
        {
            lock (_diskCacheLock)
            {
                try
                {
                    string? dir = Path.GetDirectoryName(_diskCachePath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    var toSave = _resolvedAppCache
                        .Where(kv => kv.Value.IsCustomGameApp && !kv.Value.IsTransientError)
                        .Take(MaxResolvedAppCacheEntries)
                        .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

                    string tmp = _diskCachePath + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(toSave));
                    File.Move(tmp, _diskCachePath, overwrite: true);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[DiscordPresenceManager] Disk cache save warning: {ex.Message}");
                }
            }
        }

        public void ClearResolvedAppCache(bool deleteDiskCache = false)
        {
            _resolvedAppCache.Clear();
            if (deleteDiskCache)
            {
                lock (_diskCacheLock)
                {
                    try
                    {
                        if (File.Exists(_diskCachePath))
                            File.Delete(_diskCachePath);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[DiscordPresenceManager] Disk cache delete warning: {ex.Message}");
                    }
                }
            }
        }

        public async Task<(string ActivityHeadline, string Details, string State, string HoverTooltip, string MatchedAppId)> UpdatePresenceAsync(
            XboxTitlePresence title,
            XboxDevicePresence device,
            ResolvedGameArtwork artwork,
            AppSettings settings,
            XboxGameLiveStats? liveStats = null,
            DateTime? sessionStartUtc = null,
            bool forceResend = false,
            CancellationToken cancellationToken = default)
        {
            // Capture a single thread-safe settings snapshot so all multi-property reads across
            // ConfigureAwait(false) ThreadPool continuations represent one consistent configuration state.
            AppSettings settingsSnapshot = settings.Clone();

            var (clientId, matchedAppName, isCustomGameApp) = await ResolveGameDiscordAppIdAsync(title.Name, settingsSnapshot.DiscordClientId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            EnsureInitialized(clientId);

            DateTime now = UtcNow;
            Timestamps timestampToUse;
            lock (_stateLock)
            {
                if (sessionStartUtc.HasValue && sessionStartUtc.Value > DateTime.MinValue)
                {
                    DateTime utcStart = DateTime.SpecifyKind(sessionStartUtc.Value.ToUniversalTime(), DateTimeKind.Utc);
                    if (utcStart > now)
                        utcStart = now;

                    _lastGameTitle = title.Name;
                    _currentTimestamp = new Timestamps(utcStart);
                }
                else if (!string.Equals(_lastGameTitle, title.Name, StringComparison.OrdinalIgnoreCase) || _currentTimestamp == null)
                {
                    _lastGameTitle = title.Name;
                    _currentTimestamp = new Timestamps(now);
                }
                timestampToUse = _currentTimestamp;
            }

            string cleanTitleName = LocalXboxAppReader.CleanTitleName(title.Name);
            string deviceLine = $"Playing on {device.FriendlyName}";
            string statsSummary = BuildStatsSummary(liveStats, device, settingsSnapshot);
            string placement = settingsSnapshot.StatsDisplayPlacement ?? "ThirdLine";

            bool showStatsOnThirdLine = (placement == "ThirdLine" || placement == "Both") && !string.IsNullOrWhiteSpace(statsSummary);
            bool showStatsInTooltip = (placement == "HoverTooltip" || placement == "Both") && !string.IsNullOrWhiteSpace(statsSummary);

            string? details;
            string? state;
            StatusDisplayType statusDisplayType;
            bool hasRichPresence = !string.IsNullOrWhiteSpace(title.RichPresence) &&
                                   !string.Equals(title.RichPresence, $"On {device.FriendlyName}", StringComparison.OrdinalIgnoreCase) &&
                                   !string.Equals(title.RichPresence, deviceLine, StringComparison.OrdinalIgnoreCase);

            if (isCustomGameApp)
            {
                statusDisplayType = StatusDisplayType.Name;

                if (hasRichPresence)
                {
                    details = TruncateDiscordString(title.RichPresence, 128);
                    state = showStatsOnThirdLine ? TruncateDiscordString(statsSummary, 128) : null;
                }
                else
                {
                    details = showStatsOnThirdLine ? TruncateDiscordString(statsSummary, 128) : null;
                    state = null;
                }
            }
            else
            {
                statusDisplayType = StatusDisplayType.Details;
                details = TruncateDiscordString(cleanTitleName, 128);

                if (hasRichPresence && showStatsOnThirdLine)
                    state = TruncateDiscordString($"{title.RichPresence} • {statsSummary}", 128);
                else if (hasRichPresence)
                    state = TruncateDiscordString(title.RichPresence, 128);
                else if (showStatsOnThirdLine)
                    state = TruncateDiscordString(statsSummary, 128);
                else
                    state = null;
            }

            string largeImageText = showStatsInTooltip
                ? TruncateDiscordString(statsSummary, 128)
                : TruncateDiscordString(title.Name, 128);

            string smallImageText = TruncateDiscordString(deviceLine, 128);

            ActivityType discordActivityType = artwork.ActivityType switch
            {
                2 => ActivityType.Watching,
                _ => ActivityType.Playing
            };

            string largeImageKey = string.IsNullOrWhiteSpace(artwork.IconUrl) || Encoding.UTF8.GetByteCount(artwork.IconUrl) >= 256
                ? (isCustomGameApp ? ExternalXboxBadgeIconUrl : "xbox_one")
                : artwork.IconUrl;

            string smallImageKey = isCustomGameApp ? device.DiscordSmallImageUrl : device.DiscordSmallImageKey;

            var resolvedButtons = ResolveConfiguredButtons(artwork, settingsSnapshot);
            string buttonsSig = string.Join(";", resolvedButtons.Select(b => $"{b.Label}={b.Url}"));
            ulong startSec = (timestampToUse.StartUnixMilliseconds ?? 0UL) / 1000UL;
            string signature = $"{clientId}|{(int)discordActivityType}|{(int)statusDisplayType}|{details ?? ""}|{state ?? ""}|{startSec}|{largeImageKey}|{largeImageText}|{smallImageKey}|{smallImageText}|{buttonsSig}";

            IDiscordRpcClientAdapter? activeClient;
            bool isConnectedNow;
            string pushReason;
            lock (_stateLock)
            {
                if (_disposed)
                    return (isCustomGameApp ? matchedAppName : cleanTitleName, details ?? "", state ?? "", largeImageText, clientId);

                // When connected: re-push periodically (~15s keepalive) so Discord Ctrl+R reloads recover automatically.
                // When disconnected: skip redundant SetPresence allocations/calls when the latest desired presence is unchanged
                // (OnReady automatically pushes _lastActivePresence the instant Discord connects).
                bool sameSignature = string.Equals(_lastSentSignature, signature, StringComparison.Ordinal);
                bool withinKeepaliveWindow = (UtcNow - _lastSentUtc) < KeepaliveWindow;

                if (!forceResend && sameSignature &&
                    ((_isConnected && withinKeepaliveWindow) || (!_isConnected && _hasActivePresence)))
                {
                    string cachedHeadline = isCustomGameApp ? matchedAppName : cleanTitleName;
                    return (cachedHeadline, details ?? "", state ?? "", largeImageText, clientId);
                }

                pushReason = forceResend ? "force" : (sameSignature ? "keepalive" : "changed");
                activeClient = _client;
                isConnectedNow = _isConnected;
            }

            try
            {
                Button[]? buttons = resolvedButtons.Count > 0
                    ? resolvedButtons.Select(b => new Button { Label = b.Label, Url = b.Url }).ToArray()
                    : null;

                var presence = new RichPresence
                {
                    Type = discordActivityType,
                    StatusDisplay = statusDisplayType,
                    Details = details,
                    State = state,
                    Timestamps = timestampToUse,
                    Assets = new Assets
                    {
                        LargeImageKey = largeImageKey,
                        LargeImageText = largeImageText,
                        SmallImageKey = smallImageKey,
                        SmallImageText = smallImageText
                    },
                    Buttons = buttons
                };

                // Record desired presence & arm unacked-send tracking BEFORE SetPresence so
                // concurrent or synchronous OnReady / OnPresenceUpdate callbacks always see consistent state.
                lock (_stateLock)
                {
                    if (!ReferenceEquals(activeClient, _client) || _disposed)
                        return (isCustomGameApp ? matchedAppName : cleanTitleName, details ?? "", state ?? "", largeImageText, clientId);

                    _lastActivePresence = presence;
                    _lastSentSignature = signature;
                    _hasActivePresence = true;
                    isConnectedNow = _isConnected;
                    if (isConnectedNow)
                    {
                        _unackedSendCount++;
                        if (_firstUnackedSendUtc == DateTime.MinValue)
                            _firstUnackedSendUtc = UtcNow;
                        if (pushReason != "keepalive")
                            _logNextPresenceAck = true;
                    }
                }

                if (isConnectedNow)
                {
                    activeClient?.SetPresence(presence);

                    lock (_stateLock)
                    {
                        if (ReferenceEquals(activeClient, _client) && !_disposed)
                            _lastSentUtc = UtcNow;
                    }

                    if (pushReason != "keepalive")
                    {
                        _logger?.Info("Discord", $"SetPresence ({pushReason}, appId={clientId}, customApp={isCustomGameApp}, details='{details ?? ""}', state='{state ?? ""}').");
                    }
                }
                else if (pushReason != "keepalive")
                {
                    _logger?.Info("Discord", $"Queued presence while disconnected ({pushReason}, appId={clientId}, details='{details ?? ""}').");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiscordPresenceManager] Fallback presence due to: {ex.Message}");
                _logger?.Warn("Discord", $"Primary SetPresence failed ({ex.Message}); attempting minimal fallback.");
                try
                {
                    var fallbackPresence = new RichPresence
                    {
                        Type = discordActivityType,
                        StatusDisplay = statusDisplayType,
                        Details = details,
                        State = state,
                        Timestamps = timestampToUse
                    };

                    lock (_stateLock)
                    {
                        if (!ReferenceEquals(activeClient, _client) || _disposed)
                            return (isCustomGameApp ? matchedAppName : cleanTitleName, details ?? "", state ?? "", largeImageText, clientId);

                        _lastActivePresence = fallbackPresence;
                        _lastSentSignature = signature;
                        _hasActivePresence = true;
                        isConnectedNow = _isConnected;
                    }

                    if (isConnectedNow)
                    {
                        activeClient?.SetPresence(fallbackPresence);

                        lock (_stateLock)
                        {
                            if (ReferenceEquals(activeClient, _client) && !_disposed)
                                _lastSentUtc = UtcNow;
                        }
                    }
                }
                catch (Exception fallbackEx)
                {
                    Debug.WriteLine($"[DiscordPresenceManager] Secondary presence fallback failed: {fallbackEx.Message}");
                    _logger?.Error("Discord", "Secondary presence fallback failed", fallbackEx);
                }
            }

            string headline = isCustomGameApp ? matchedAppName : cleanTitleName;
            return (headline, details ?? "", state ?? "", largeImageText, clientId);
        }

        public static List<(string Label, string Url)> ResolveConfiguredButtons(ResolvedGameArtwork artwork, AppSettings settings)
        {
            var cfg = settings.ReadLocked(s => (
                Gamertag: (s.Gamertag ?? "").Trim(),
                s.Button1Mode,
                s.Button1CustomLabel,
                s.Button1CustomUrl,
                s.Button2Mode,
                s.Button2CustomLabel,
                s.Button2CustomUrl));

            var results = new List<(string Label, string Url)>(2);
            TryAddConfiguredButton(results, cfg.Button1Mode, cfg.Button1CustomLabel, cfg.Button1CustomUrl, artwork, cfg.Gamertag);
            TryAddConfiguredButton(results, cfg.Button2Mode, cfg.Button2CustomLabel, cfg.Button2CustomUrl, artwork, cfg.Gamertag);
            return results;
        }

        private static void TryAddConfiguredButton(
            List<(string Label, string Url)> target,
            string? mode,
            string? customLabel,
            string? customUrl,
            ResolvedGameArtwork artwork,
            string gamertag)
        {
            if (target.Count >= 2 || string.IsNullOrWhiteSpace(mode) ||
                string.Equals(mode, "None", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string label = "";
            string url = "";

            switch (mode)
            {
                case "XboxStore":
                    label = "View on Xbox Store";
                    url = !string.IsNullOrWhiteSpace(artwork.StoreUrl) ? artwork.StoreUrl : artwork.WebsiteUrl;
                    break;

                case "PublisherWebsite":
                    label = "Game/app info";
                    url = !string.IsNullOrWhiteSpace(artwork.PublisherUrl) ? artwork.PublisherUrl : artwork.WebsiteUrl;
                    break;

                case "XboxProfile":
                    if (!string.IsNullOrWhiteSpace(gamertag))
                    {
                        label = "Xbox Profile";
                        url = $"https://www.xbox.com/play/user/{Uri.EscapeDataString(gamertag)}";
                    }
                    break;

                case "TrueAchievements":
                    if (!string.IsNullOrWhiteSpace(gamertag))
                    {
                        string taSlug = string.Join("+", gamertag.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
                        label = "TrueAchievements";
                        url = $"https://www.trueachievements.com/gamer/{taSlug}";
                    }
                    break;

                case "XboxClips":
                    if (!string.IsNullOrWhiteSpace(gamertag))
                    {
                        string dvrSlug = string.Join("-", gamertag.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
                        label = "Xbox Clips";
                        url = $"https://gamerdvr.com/gamer/{dvrSlug}";
                    }
                    break;

                case "Custom":
                    label = (customLabel ?? "").Trim();
                    if (SharedHttp.TryNormalizeWebUrl(customUrl, upgradeHttpToHttps: false, out string normalizedCustom))
                        url = normalizedCustom;
                    break;
            }

            if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(url))
                return;

            // Enforce Discord RPC strict UTF-8 byte limits (Button.Label <= 32 UTF-8 bytes, Button.Url <= 512 UTF-8 bytes)
            label = TruncateUtf8Bytes(label, 32, appendEllipsis: false).Trim();
            if (string.IsNullOrWhiteSpace(label))
                return;

            if (Encoding.UTF8.GetByteCount(url) > 512 ||
                !SharedHttp.IsHttpOrHttpsUri(url, out var parsedUri) ||
                parsedUri == null)
            {
                return;
            }

            string normalizedUrl = parsedUri.AbsoluteUri;
            if (Encoding.UTF8.GetByteCount(normalizedUrl) > 512)
                return;

            if (target.Any(b => string.Equals(b.Url, normalizedUrl, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(b.Label, label, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            target.Add((label, normalizedUrl));
        }

        public static string BuildStatsSummary(XboxGameLiveStats? stats, XboxDevicePresence device, AppSettings settings)
        {
            var flags = settings.ReadLocked(s => (
                s.StatShowDeviceName,
                s.StatShowPrimaryHeroStat,
                s.StatShowHoursPlayed,
                s.StatShowAchievements,
                s.StatShowExtraHeroStats,
                s.StatShowLatestAchievement));

            var parts = new List<string>();

            if (flags.StatShowDeviceName)
            {
                parts.Add(device.FriendlyName);
            }

            if (stats != null)
            {
                if (flags.StatShowPrimaryHeroStat && stats.HeroStats.Count > 0)
                {
                    string primary = stats.HeroStats[0].FormatCompact();
                    if (!string.IsNullOrWhiteSpace(primary))
                        parts.Add(primary);
                }

                if (flags.StatShowHoursPlayed)
                {
                    string hrs = stats.FormatHoursPlayed();
                    if (!string.IsNullOrWhiteSpace(hrs))
                        parts.Add(hrs);
                }

                if (flags.StatShowAchievements && (stats.TotalGamerscore > 0 || stats.CurrentAchievements > 0))
                {
                    if (stats.TotalGamerscore > 0)
                        parts.Add($"{stats.CurrentGamerscore}/{stats.TotalGamerscore}G ({stats.CurrentAchievements}🏆)");
                    else
                        parts.Add($"{stats.CurrentAchievements}🏆");
                }

                if (flags.StatShowExtraHeroStats && stats.HeroStats.Count > 1)
                {
                    foreach (var extra in stats.HeroStats.Skip(1).Take(2))
                    {
                        string formatted = extra.FormatCompact();
                        if (!string.IsNullOrWhiteSpace(formatted))
                            parts.Add(formatted);
                    }
                }

                if (flags.StatShowLatestAchievement && !string.IsNullOrWhiteSpace(stats.LatestAchievementName))
                {
                    string achStr = string.IsNullOrWhiteSpace(stats.LatestAchievementGamerscore)
                        ? $"Latest: {stats.LatestAchievementName}"
                        : $"Latest: {stats.LatestAchievementName} ({stats.LatestAchievementGamerscore}G)";
                    parts.Add(achStr);
                }
            }

            return string.Join(" • ", parts);
        }

        public void ClearPresence()
        {
            IDiscordRpcClientAdapter? activeClient;
            string clearedGame;
            lock (_stateLock)
            {
                if (!_hasActivePresence && string.IsNullOrEmpty(_lastSentSignature))
                    return;

                clearedGame = _lastGameTitle;
                _lastGameTitle = "";
                _lastSentSignature = "";
                _lastSentUtc = DateTime.MinValue;
                _firstUnackedSendUtc = DateTime.MinValue;
                _unackedSendCount = 0;
                _logNextPresenceAck = false;
                _lastActivePresence = null;
                _currentTimestamp = null;
                _hasActivePresence = false;
                activeClient = _client;
            }

            _logger?.Info("Discord", $"Cleared Discord presence (prevGame='{clearedGame}').");
            try
            {
                activeClient?.ClearPresence();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiscordPresenceManager] ClearPresence warning: {ex.Message}");
                _logger?.Warn("Discord", $"ClearPresence warning: {ex.Message}");
            }
        }

        /// <summary>
        /// Truncates a string to fit Discord RPC's exact UTF-8 byte ceiling (not UTF-16 char length)
        /// on Rune boundaries so multi-byte characters (emojis, bullets, CJK) never overflow or corrupt surrogates.
        /// </summary>
        public static string TruncateDiscordString(string? input, int maxUtf8Bytes)
        {
            if (string.IsNullOrEmpty(input))
                return "Xbox Live";
            if (Encoding.UTF8.GetByteCount(input) < 2)
                return input + " ";

            return TruncateUtf8Bytes(input, maxUtf8Bytes, appendEllipsis: true);
        }

        public static string TruncateUtf8Bytes(string input, int maxUtf8Bytes, bool appendEllipsis)
        {
            if (string.IsNullOrEmpty(input) || maxUtf8Bytes <= 0)
                return "";

            if (Encoding.UTF8.GetByteCount(input) <= maxUtf8Bytes)
                return input;

            string suffix = appendEllipsis && maxUtf8Bytes >= 3 ? "..." : "";
            int budget = maxUtf8Bytes - Encoding.UTF8.GetByteCount(suffix);
            var sb = new StringBuilder(input.Length);
            int usedBytes = 0;

            foreach (Rune rune in input.EnumerateRunes())
            {
                int runeBytes = rune.Utf8SequenceLength;
                if (usedBytes + runeBytes > budget)
                    break;

                sb.Append(rune.ToString());
                usedBytes += runeBytes;
            }

            if (suffix.Length > 0)
                sb.Append(suffix);

            return sb.ToString();
        }

        private IDiscordRpcClientAdapter? DetachClientUnderLock(bool preserveActivePresence)
        {
            IDiscordRpcClientAdapter? oldClient = _client;
            _client = null;
            _isConnected = false;
            _lastSentUtc = DateTime.MinValue;
            _firstUnackedSendUtc = DateTime.MinValue;
            _unackedSendCount = 0;
            _logNextPresenceAck = false;

            if (!preserveActivePresence)
            {
                _lastSentSignature = "";
                _hasActivePresence = false;
                _lastActivePresence = null;
            }

            if (oldClient != null)
            {
                oldClient.Ready -= OnReady;
                oldClient.ConnectionFailed -= OnConnectionFailed;
                oldClient.Closed -= OnClosed;
                oldClient.PresenceUpdated -= OnPresenceUpdated;
                oldClient.ErrorOccurred -= OnErrorOccurred;
            }

            return oldClient;
        }

        private static void SafeDisposeOldClient(IDiscordRpcClientAdapter? oldClient, bool clearPresenceBeforeDispose)
        {
            if (oldClient == null)
                return;

            if (clearPresenceBeforeDispose)
            {
                try { oldClient.ClearPresence(); } catch (Exception ex) { Debug.WriteLine($"[DiscordPresenceManager] Dispose ClearPresence warning: {ex.Message}"); }
            }
            try { oldClient.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[DiscordPresenceManager] Dispose warning: {ex.Message}"); }
        }

        public void Dispose()
        {
            IDiscordRpcClientAdapter? oldClient;
            bool disposeCatalogLockNow = false;

            lock (_stateLock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                oldClient = DetachClientUnderLock(preserveActivePresence: false);
            }

            lock (_catalogDisposeLock)
            {
                if (_activeCatalogLockUsers == 0 && !_catalogLockDisposed)
                {
                    _catalogLockDisposed = true;
                    disposeCatalogLockNow = true;
                }
            }

            SafeDisposeOldClient(oldClient, clearPresenceBeforeDispose: true);
            if (disposeCatalogLockNow)
            {
                try { _catalogLock.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[DiscordPresenceManager] CatalogLock dispose warning: {ex.Message}"); }
            }
        }
    }
}
