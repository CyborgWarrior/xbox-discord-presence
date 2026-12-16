using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using XboxDiscordPresence.Models;
using XboxDiscordPresence.Services;

namespace XboxDiscordPresence
{
    public partial class MainWindow : Window
    {
        private const int MaxConsecutiveTransientErrorsBeforeIdle = PresencePollCoordinator.MaxConsecutiveTransientErrorsBeforeIdle;

        // Pre-allocated frozen brushes (zero per-poll or per-click GDI/WPF allocations)
        private static readonly SolidColorBrush BrushTabActive = CreateFrozenBrush("#1F2937");
        private static readonly SolidColorBrush BrushTextMuted = CreateFrozenBrush("#9CA3AF");
        private static readonly SolidColorBrush BrushHeaderDefaultBorder = CreateFrozenBrush("#242C38");
        private static readonly SolidColorBrush BrushAuthConnectedBg = CreateFrozenBrush("#14532D");
        private static readonly SolidColorBrush BrushAuthConnectedFg = CreateFrozenBrush("#4ADE80");
        private static readonly SolidColorBrush BrushAuthNeededBg = CreateFrozenBrush("#1E293B");
        private static readonly SolidColorBrush BrushAuthNeededFg = CreateFrozenBrush("#38BDF8");
        private static readonly SolidColorBrush BrushStartGreen = CreateFrozenBrush("#16A34A");
        private static readonly SolidColorBrush BrushStopRed = CreateFrozenBrush("#DC2626");
        private static readonly SolidColorBrush BrushBadgeIdleBg = CreateFrozenBrush("#1E242E");
        private static readonly SolidColorBrush BrushBadgeIdleFg = CreateFrozenBrush("#CBD5E1");
        private static readonly SolidColorBrush BrushBadgeHomeBg = CreateFrozenBrush("#172554");
        private static readonly SolidColorBrush BrushBadgeHomeFg = CreateFrozenBrush("#60A5FA");
        private static readonly SolidColorBrush BrushDiscordConnected = CreateFrozenBrush("#4ADE80");
        private static readonly SolidColorBrush BrushDiscordConnectedBg = CreateFrozenBrush("#1E2246");
        private static readonly SolidColorBrush BrushDiscordConnectedFg = CreateFrozenBrush("#A5B4FC");
        private static readonly SolidColorBrush BrushDiscordWaiting = CreateFrozenBrush("#F59E0B");
        private static readonly SolidColorBrush BrushDiscordWaitingBg = CreateFrozenBrush("#2D2111");
        private static readonly SolidColorBrush BrushDiscordWaitingFg = CreateFrozenBrush("#FCD34D");
        private static readonly SolidColorBrush BrushDiscordConnecting = CreateFrozenBrush("#60A5FA");
        private static readonly SolidColorBrush BrushDiscordConnectingBg = CreateFrozenBrush("#1E293B");
        private static readonly SolidColorBrush BrushDiscordConnectingFg = CreateFrozenBrush("#93C5FD");
        private static readonly SolidColorBrush BrushPreviewIdleBorder = CreateFrozenBrush("#2B2D31");
        private static readonly SolidColorBrush BrushPreviewLiveBorder = CreateFrozenBrush("#22543D");

        private readonly LocalXboxAppReader _localReader = new();
        private readonly SettingsService _settingsService;
        private readonly XboxLiveDirectClient _xboxClient = new();
        private readonly ArtworkResolverService _artworkResolver;
        private readonly DiagnosticLogger _logger;
        private readonly DiscordPresenceManager _discordManager;
        private readonly ImageCacheService _imageCache = new(maxEntries: 24);
        private readonly PresencePollCoordinator _pollCoordinator = new();
        private readonly DispatcherTimer _elapsedUiTimer;
        private readonly MonitoringLoopController _monitoringController;
        private readonly ObservableCollection<string> _logEntries = new();
        private readonly HashSet<string> _knownDeviceTags = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _knownGameFilterIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly bool _startMinimizedToTray;

        private SystemTrayService? _trayService;
        private AppSettings _settings = new();
        private CancellationTokenSource? _uiDebounceCts;
        private bool _isInitializingUi = true;
        private bool _isSgdbKeyVisible;
        private bool _isExplicitExit;
        private bool _isRestoringFromTray;
        private bool _hasShownTrayNotice;
        private bool _forceAccountSelectOnNextLogin;
        private bool _resumeMonitoringAfterSignIn;
        private bool? _lastAuthBannerState;
        private string _lastAuthBannerLabel = "";
        private string _lastOnlineBadgeText = "";
        private BadgeVisualState? _lastOnlineBadgeState;
        private string _lastLogMessage = "";
        private string _previewButton1Url = "";
        private string _previewButton2Url = "";
        private int _pollCount;
        private int _effectivePollDelaySeconds = 10;
        private XboxTitlePresence? _lastActiveTitle;
        private XboxDevicePresence? _lastActiveDevice;
        private bool _lastActiveWasLocalPc;
        private XboxGameLiveStats? _lastLiveStats;
        private DateTime? _activeSessionStartUtc;
        private bool _isClosed;

        private bool IsMonitoring => _monitoringController.IsMonitoring;
        private CancellationToken ShutdownToken => _monitoringController.ShutdownToken;

        private static SolidColorBrush CreateFrozenBrush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        public MainWindow(bool startMinimizedToTray = false, DiagnosticLogger? logger = null, SettingsService? settingsService = null)
        {
            _startMinimizedToTray = startMinimizedToTray;
            _settingsService = settingsService ?? new SettingsService();
            _logger = logger ?? DiagnosticLogger.Shared;
            _discordManager = new DiscordPresenceManager(logger: _logger);
            InitializeComponent();
            ActivityLogList.ItemsSource = _logEntries;
            _artworkResolver = new ArtworkResolverService(_localReader);
            _monitoringController = new MonitoringLoopController(
                pollCallback: (forceResend, generation, ct) =>
                    Dispatcher.InvokeAsync(
                        () => PollAndBroadcastOnceAsync(forceResend, generation, ct),
                        DispatcherPriority.Normal,
                        ct).Task.Unwrap(),
                delayProvider: () => TimeSpan.FromSeconds(Math.Max(5, Volatile.Read(ref _effectivePollDelaySeconds))));

            // Seed known dropdown tags from XAML items for O(1) poll lookups
            foreach (ComboBoxItem item in DeviceCombo.Items)
            {
                if (item.Tag is string tag)
                    _knownDeviceTags.Add(tag);
            }
            foreach (ComboBoxItem item in AutoTriggerCombo.Items)
            {
                if (item.Tag is string tag)
                    _knownGameFilterIds.Add(tag);
            }

            _elapsedUiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _elapsedUiTimer.Tick += (_, _) => UpdateElapsedTimerDisplay();

            _discordManager.OnStatusChanged += OnDiscordStatusChanged;
            _settingsService.SaveErrorOccurred += OnSettingsSaveError;
            _monitoringController.LoopErrorOccurred += OnMonitoringLoopError;

            Loaded += MainWindow_Loaded;
            Closed += MainWindow_Closed;
            SystemEvents.PowerModeChanged += SystemEvents_PowerModeChanged;
        }

        private void OnDiscordStatusChanged(string status)
        {
            if (_isClosed)
                return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed)
                    return;

                bool connected = status.StartsWith("Connected to Discord", StringComparison.OrdinalIgnoreCase);
                bool waiting = status.StartsWith("Waiting", StringComparison.OrdinalIgnoreCase);

                DiscordPillBorder.ToolTip = status;
                if (connected)
                {
                    string user = _discordManager.ConnectedDiscordUser;
                    DiscordStatusText.Text = string.IsNullOrWhiteSpace(user) || string.Equals(user, "Connected", StringComparison.OrdinalIgnoreCase)
                        ? "Discord Connected"
                        : $"Discord: {user}";
                    DiscordPillBorder.Background = BrushDiscordConnectedBg;
                    DiscordStatusText.Foreground = BrushDiscordConnectedFg;
                    DiscordStatusDot.Fill = BrushDiscordConnected;
                }
                else if (waiting)
                {
                    DiscordStatusText.Text = "Discord: Waiting...";
                    DiscordPillBorder.Background = BrushDiscordWaitingBg;
                    DiscordStatusText.Foreground = BrushDiscordWaitingFg;
                    DiscordStatusDot.Fill = BrushDiscordWaiting;
                }
                else
                {
                    DiscordStatusText.Text = "Discord: Connecting...";
                    DiscordPillBorder.Background = BrushDiscordConnectingBg;
                    DiscordStatusText.Foreground = BrushDiscordConnectingFg;
                    DiscordStatusDot.Fill = BrushDiscordConnecting;
                }
            });
        }

        private void OnSettingsSaveError(string errorMessage)
        {
            if (_isClosed)
                return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed)
                    return;

                FooterStatusText.Text = $"Warning: Could not save settings ({errorMessage})";
                Log($"Settings save failed: {errorMessage}", deduplicateConsecutive: true);
            });
        }

        private void OnMonitoringLoopError(Exception ex)
        {
            if (_isClosed)
                return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed)
                    return;

                Log($"Watcher error: {ex.Message}", deduplicateConsecutive: true);
                if (!IsMonitoring)
                {
                    StartStopBtn.Content = "▶  Start";
                    StartStopBtn.Background = BrushStartGreen;
                    SetOnlineBadge("Stopped", BadgeVisualState.Idle);
                    FooterStatusText.Text = $"Watcher stopped unexpectedly: {ex.Message}";
                    _trayService?.UpdateStatus("Stopped", false);
                }
            });
        }

        private void SystemEvents_PowerModeChanged(object? sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                _logger.Info("Power", "System entering sleep/suspend.");
                _logger.Flush(500);
                return;
            }

            if (e.Mode == PowerModes.Resume && IsMonitoring && !_isClosed)
            {
                _logger.Info("Power", "System resumed from sleep — scheduling immediate refresh.");
                _ = Dispatcher.BeginInvoke(() => _ = RunUiActionSafeAsync(async () =>
                {
                    FooterStatusText.Text = "System woke from sleep — reconnecting...";
                    Log("System resumed from sleep — refreshing Xbox Live status...", deduplicateConsecutive: true);
                    await Task.Delay(TimeSpan.FromSeconds(2.5), ShutdownToken);
                    if (IsMonitoring && !_isClosed)
                    {
                        await RequestPollOrQueueAsync(forceDiscordResend: true);
                    }
                }, "SleepWakeRecovery"));
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            WindowThemeHelper.ApplyDarkTitleBar(this, captionColorRef: 0x0014100D, borderColorRef: 0x00382C24);
        }

        protected override void OnStateChanged(EventArgs e)
        {
            base.OnStateChanged(e);
            if (!_isRestoringFromTray &&
                WindowState == WindowState.Minimized &&
                _settings.MinimizeToTray &&
                _trayService?.IsActive == true)
            {
                HideToTray(showFirstTimeTip: false);
            }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_isExplicitExit && _settings.MinimizeToTray && _trayService?.IsActive == true)
            {
                e.Cancel = true;
                HideToTray(showFirstTimeTip: true);
                return;
            }

            // Capture any unsaved edits in currently focused text inputs before closing
            if (!_isInitializingUi)
            {
                SaveUiToSettings(synchronous: true);
            }
            base.OnClosing(e);
        }

        public void RestoreFromTray()
        {
            if (_isClosed)
                return;

            _isRestoringFromTray = true;
            try
            {
                WindowState = WindowState.Normal;
                if (!ShowInTaskbar)
                    ShowInTaskbar = true;
                if (!IsVisible)
                    Show();
                WindowState = WindowState.Normal;

                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    WindowThemeHelper.BringWindowToFront(hwnd);
                }

                Activate();
                Focus();

                // Resume the 1 Hz UI timer only while the window is actually visible
                if (_activeSessionStartUtc.HasValue)
                {
                    UpdateElapsedTimerDisplay();
                    if (!_elapsedUiTimer.IsEnabled)
                        _elapsedUiTimer.Start();
                }
            }
            finally
            {
                _isRestoringFromTray = false;
            }
        }

        private void HideToTray(bool showFirstTimeTip, bool flushFocusedTextEdits = true)
        {
            // Flush uncommitted edits if the user minimized/closed to tray while a TextBox or PasswordBox still had focus
            if (flushFocusedTextEdits && !_isInitializingUi && Keyboard.FocusedElement is TextBox or PasswordBox)
            {
                if (_isSgdbKeyVisible)
                    SgdbApiKeyPasswordBox.Password = SgdbApiKeyBox.Text;

                string newSgdbKey = (_isSgdbKeyVisible ? SgdbApiKeyBox.Text : SgdbApiKeyPasswordBox.Password).Trim();
                string oldSgdbKey = _settings.ReadLocked(s => s.SteamGridDbApiKey);
                if (!string.Equals(newSgdbKey, oldSgdbKey, StringComparison.Ordinal))
                {
                    _artworkResolver.ClearCache();
                }

                SaveUiToSettings();

                string currentGamertag = _settings.ReadLocked(s => s.Gamertag);
                if (!string.IsNullOrWhiteSpace(currentGamertag))
                    ProfileGamertagText.Text = currentGamertag;
            }

            // Pause 1 Hz elapsed UI timer while hidden in tray so idle CPU wakeups drop to zero
            _elapsedUiTimer.Stop();
            Hide();

            if (showFirstTimeTip && !_hasShownTrayNotice)
            {
                _hasShownTrayNotice = true;
                _trayService?.ShowNotification(
                    "Running in System Tray",
                    "Xbox Discord Presence is still running in the background. Click or right-click the tray icon to open or exit.");
            }
        }

        private void InitializeSystemTray()
        {
            if (_trayService != null)
                return;

            try
            {
                _trayService = new SystemTrayService();
                _trayService.OpenRequested += () => Dispatcher.BeginInvoke(RestoreFromTray);
                _trayService.ToggleWatcherRequested += () => Dispatcher.BeginInvoke(() =>
                {
                    if (IsMonitoring) StopMonitoring();
                    else StartMonitoring();
                });
                _trayService.RefreshRequested += () => Dispatcher.BeginInvoke(() =>
                    _ = RunUiActionSafeAsync(() =>
                    {
                        _discordManager.ForceReconnect();
                        _pollCoordinator.LiftManualClear();
                        return RequestPollOrQueueAsync(forceDiscordResend: true);
                    }, "TrayRefresh"));
                _trayService.ClearPresenceRequested += () => Dispatcher.BeginInvoke(() =>
                    ClearPresenceBtn_Click(this, new RoutedEventArgs()));
                _trayService.ExitRequested += () => Dispatcher.BeginInvoke(() =>
                {
                    _isExplicitExit = true;
                    Close();
                });
                _trayService.UpdateStatus("Ready", IsMonitoring);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SystemTray] Init warning: {ex.Message}");
            }
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            await RunUiActionSafeAsync(async () =>
            {
                // No Xbox cache read here: RefreshLocalXboxAppSummaryAsync below reads it off the UI thread
                // and fills in a missing gamertag or XUID.
                _settings = _settingsService.Load();
                _effectivePollDelaySeconds = Math.Max(5, _settings.PollIntervalSeconds);

                CompleteInitialUiPopulation();

                if (!string.IsNullOrWhiteSpace(_settingsService.LastLoadWarning))
                {
                    Log(_settingsService.LastLoadWarning);
                    FooterStatusText.Text = _settingsService.LastLoadWarning;
                }

                InitializeSystemTray();
                StartupRegistrationService.Apply(_settings.StartWithWindows, _settings.MinimizeToTray);

                if (_startMinimizedToTray)
                {
                    if (_settings.MinimizeToTray && _trayService?.IsActive == true)
                    {
                        HideToTray(showFirstTimeTip: false, flushFocusedTextEdits: false);
                    }
                    else
                    {
                        // Never leave window orphaned invisible if tray mode is disabled or tray failed to init
                        RestoreFromTray();
                    }
                }

                _ = LoadDefaultDeviceIconsAsync();

                _discordManager.EnsureInitialized(_settings.DiscordClientId);
                var localCacheTask = RefreshLocalXboxAppSummaryAsync(forceRefresh: false, logResult: true);
                var authTask = _xboxClient.EnsureAuthenticatedDetailedAsync(_settings, _settingsService, cancellationToken: ShutdownToken);

                await Task.WhenAll(localCacheTask, authTask);
                if (_isClosed)
                    return;

                var authResult = authTask.Result;
                // Do not falsely show "Sign In Required" on startup during a brief Wi-Fi/Xbox outage if refresh token exists
                bool showConnectedBanner = authResult.IsAuthenticated || authResult.Status == AuthCheckStatus.TransientFailure;
                UpdateAuthBanner(showConnectedBanner);

                if (authResult.IsAuthenticated)
                {
                    await LoadXboxProfileBannerAsync(ShutdownToken);
                }
                else if (authResult.Status == AuthCheckStatus.TransientFailure)
                {
                    Log($"{authResult.ErrorSummary ?? "Temporary Xbox Live auth error"} — will retry automatically.", deduplicateConsecutive: true);
                }

                if (_settings.QuietMode && !_isClosed)
                {
                    StartMonitoring();
                }
            }, "Startup");
        }

        private async Task RunUiActionSafeAsync(Func<Task> action, string context)
        {
            try
            {
                await action();
            }
            catch (OperationCanceledException)
            {
                // Expected on Stop / Window Close
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MainWindow:{context}] {ex}");
                _logger.Error("UI", $"{context} action failed", ex);
                if (!_isClosed)
                {
                    Log($"{context} warning: {ex.Message}", deduplicateConsecutive: true, writeToFile: false);
                    FooterStatusText.Text = $"{context} error: {ex.Message}";
                }
            }
        }

        internal void CompleteInitialUiPopulation()
        {
            try
            {
                RunWithUiInitSuppressed(PopulateUiFromSettings);
            }
            finally
            {
                // Always clear initialization guard once initial settings are loaded so user toggles/combos take effect
                _isInitializingUi = false;
            }
        }

        private void RunWithUiInitSuppressed(Action action)
        {
            bool prev = _isInitializingUi;
            _isInitializingUi = true;
            try
            {
                action();
            }
            finally
            {
                _isInitializingUi = prev;
            }
        }

        private async Task LoadDefaultDeviceIconsAsync()
        {
            if (SmallDeviceIconImage.Tag == null && !_isClosed)
            {
                await SetImageSourceCachedAsync(
                    SmallDeviceIconImage,
                    XboxDevicePresence.GetDiscordDeviceIconUrl("Scarlett"),
                    decodePixelWidth: 64,
                    ShutdownToken);
            }
        }

        private void TabStatsBtn_Click(object sender, RoutedEventArgs e)
        {
            StatsTabView.Visibility = Visibility.Visible;
            SetupTabView.Visibility = Visibility.Collapsed;
            TabStatsBtn.Background = BrushTabActive;
            TabStatsBtn.Foreground = Brushes.White;
            TabSetupBtn.Background = Brushes.Transparent;
            TabSetupBtn.Foreground = BrushTextMuted;
        }

        private void TabSetupBtn_Click(object sender, RoutedEventArgs e)
        {
            StatsTabView.Visibility = Visibility.Collapsed;
            SetupTabView.Visibility = Visibility.Visible;
            TabSetupBtn.Background = BrushTabActive;
            TabSetupBtn.Foreground = Brushes.White;
            TabStatsBtn.Background = Brushes.Transparent;
            TabStatsBtn.Foreground = BrushTextMuted;
        }

        private void PopulateUiFromSettings()
        {
            AppSettings snap = _settings.Clone();
            GamertagBox.Text = snap.Gamertag;
            XuidBox.Text = snap.Xuid;
            SgdbApiKeyPasswordBox.Password = snap.SteamGridDbApiKey;
            // Never retain a duplicate plaintext copy in the hidden TextBox while masked
            SgdbApiKeyBox.Text = _isSgdbKeyVisible ? snap.SteamGridDbApiKey : "";
            LocalPcDetectCheck.IsChecked = snap.EnableLocalPcDetection;
            AdaptiveIdlePollingCheck.IsChecked = snap.AdaptiveIdlePolling;
            IgnoreMediaAppsCheck.IsChecked = snap.IgnoreMediaApps;
            MinimizeToTrayCheck.IsChecked = snap.MinimizeToTray;
            QuietModeCheck.IsChecked = snap.QuietMode;
            StartWithWindowsCheck.IsChecked = snap.StartWithWindows;

            if (!string.IsNullOrWhiteSpace(snap.AutoTriggerGameFilter) &&
                !string.Equals(snap.AutoTriggerGameFilter, "All", StringComparison.OrdinalIgnoreCase))
            {
                string fallbackName = !string.IsNullOrWhiteSpace(snap.LastSessionGameName) &&
                                      string.Equals(snap.LastSessionTitleId, snap.AutoTriggerGameFilter, StringComparison.OrdinalIgnoreCase)
                    ? snap.LastSessionGameName
                    : $"Title {snap.AutoTriggerGameFilter}";
                EnsureGameFilterOption(snap.AutoTriggerGameFilter, fallbackName);
            }

            SelectComboByTag(DeviceCombo, snap.SelectedDevice);
            SelectComboByTag(ImageSourceCombo, snap.ImageSourceMode);
            SelectComboByTag(PollIntervalCombo, snap.PollIntervalSeconds.ToString());
            SelectComboByTag(AutoTriggerCombo, snap.AutoTriggerGameFilter);
            SelectComboByTag(StatsPlacementCombo, snap.StatsDisplayPlacement);
            SelectComboByTag(Button1Combo, snap.Button1Mode);
            SelectComboByTag(Button2Combo, snap.Button2Mode);

            Button1LabelBox.Text = snap.Button1CustomLabel;
            Button1UrlBox.Text = snap.Button1CustomUrl;
            Button2LabelBox.Text = snap.Button2CustomLabel;
            Button2UrlBox.Text = snap.Button2CustomUrl;
            UpdateCustomButtonPanelsVisibility();

            StatPrimaryHeroCheck.IsChecked = snap.StatShowPrimaryHeroStat;
            StatHoursPlayedCheck.IsChecked = snap.StatShowHoursPlayed;
            StatAchievementsCheck.IsChecked = snap.StatShowAchievements;
            StatDeviceNameCheck.IsChecked = snap.StatShowDeviceName;
            StatExtraHeroCheck.IsChecked = snap.StatShowExtraHeroStats;
            StatLatestAchievementCheck.IsChecked = snap.StatShowLatestAchievement;

            ProfileGamertagText.Text = !string.IsNullOrWhiteSpace(snap.Gamertag)
                ? snap.Gamertag
                : "Xbox Player";
        }

        private static void SelectComboByTag(ComboBox combo, string tagValue)
        {
            foreach (ComboBoxItem item in combo.Items)
            {
                if (string.Equals(item.Tag?.ToString(), tagValue, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = item;
                    return;
                }
            }
        }

        private void SaveUiToSettings(bool synchronous = false)
        {
            if (_isInitializingUi)
                return;

            string gamertag = GamertagBox.Text.Trim();
            string xuid = XuidBox.Text.Trim();
            string sgdbKey = (_isSgdbKeyVisible ? SgdbApiKeyBox.Text : SgdbApiKeyPasswordBox.Password).Trim();
            string selectedDevice = (DeviceCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
            string imageSourceMode = (ImageSourceCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
            string autoTriggerFilter = (AutoTriggerCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "All";
            bool hasInterval = int.TryParse((PollIntervalCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int interval) && interval >= 5;
            bool enableLocalPc = LocalPcDetectCheck.IsChecked == true;
            bool adaptiveIdle = AdaptiveIdlePollingCheck.IsChecked == true;
            bool ignoreMedia = IgnoreMediaAppsCheck.IsChecked == true;
            bool minimizeToTray = MinimizeToTrayCheck.IsChecked == true;
            bool quietMode = QuietModeCheck.IsChecked == true;
            bool startWithWindows = StartWithWindowsCheck.IsChecked == true;
            string button1Mode = (Button1Combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "None";
            string button1Label = Button1LabelBox.Text.Trim();
            string button1Url = Button1UrlBox.Text.Trim();
            string button2Mode = (Button2Combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "None";
            string button2Label = Button2LabelBox.Text.Trim();
            string button2Url = Button2UrlBox.Text.Trim();
            string statsPlacement = (StatsPlacementCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "HoverTooltip";
            bool statPrimaryHero = StatPrimaryHeroCheck.IsChecked == true;
            bool statHoursPlayed = StatHoursPlayedCheck.IsChecked == true;
            bool statAchievements = StatAchievementsCheck.IsChecked == true;
            bool statDeviceName = StatDeviceNameCheck.IsChecked == true;
            bool statExtraHero = StatExtraHeroCheck.IsChecked == true;
            bool statLatestAch = StatLatestAchievementCheck.IsChecked == true;

            _settings.WithLock(s =>
            {
                s.Gamertag = gamertag;
                s.Xuid = xuid;
                s.SteamGridDbApiKey = sgdbKey;
                // Only clear a preserved unreadable SGDB blob when the user explicitly enters a replacement key
                if (!string.IsNullOrWhiteSpace(sgdbKey))
                    s.PreservedUnreadableSgdbApiKeyBlob = "";
                s.SelectedDevice = selectedDevice;
                s.ImageSourceMode = imageSourceMode;
                s.AutoTriggerGameFilter = autoTriggerFilter;

                if (hasInterval)
                    s.PollIntervalSeconds = interval;

                s.EnableLocalPcDetection = enableLocalPc;
                s.AdaptiveIdlePolling = adaptiveIdle;
                s.IgnoreMediaApps = ignoreMedia;
                s.MinimizeToTray = minimizeToTray;
                s.QuietMode = quietMode;
                s.StartWithWindows = startWithWindows;

                s.Button1Mode = button1Mode;
                s.Button1CustomLabel = button1Label;
                s.Button1CustomUrl = button1Url;
                s.Button2Mode = button2Mode;
                s.Button2CustomLabel = button2Label;
                s.Button2CustomUrl = button2Url;

                s.StatsDisplayPlacement = statsPlacement;
                s.StatShowPrimaryHeroStat = statPrimaryHero;
                s.StatShowHoursPlayed = statHoursPlayed;
                s.StatShowAchievements = statAchievements;
                s.StatShowDeviceName = statDeviceName;
                s.StatShowExtraHeroStats = statExtraHero;
                s.StatShowLatestAchievement = statLatestAch;
            });

            if (synchronous)
                _settingsService.Save(_settings);
            else
                _settingsService.EnqueueSave(_settings);
        }

        private void StartWithWindowsCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi)
                return;

            SaveUiToSettings();
            StartupRegistrationService.Apply(_settings.StartWithWindows, _settings.MinimizeToTray);
            Log(_settings.StartWithWindows
                ? "Enabled 'Launch automatically with Windows'."
                : "Disabled 'Launch automatically with Windows'.");
        }

        private void MinimizeToTrayCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi)
                return;

            SaveUiToSettings();
            if (_settings.StartWithWindows)
            {
                StartupRegistrationService.Apply(true, _settings.MinimizeToTray);
            }
        }

        private async void WatcherFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi)
                return;

            SaveUiToSettings();
            if (IsMonitoring)
            {
                await RunUiActionSafeAsync(() => RequestPollOrQueueAsync(forceDiscordResend: false), "FilterUpdate");
            }
        }

        private void AccountBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi)
                return;

            SaveUiToSettings();
            string gamertag = _settings.ReadLocked(s => s.Gamertag);
            if (!string.IsNullOrWhiteSpace(gamertag))
                ProfileGamertagText.Text = gamertag;

            if (_lastAuthBannerState == true)
                UpdateAuthBanner(true);
        }

        private async Task RefreshLocalXboxAppSummaryAsync(bool forceRefresh, bool logResult)
        {
            var summary = await Task.Run(() => _localReader.ReadLocalXboxCache(forceRefresh));
            if (_isClosed)
                return;

            bool changedAccountFields = false;

            if (summary.FoundDatabase)
            {
                if (!_forceAccountSelectOnNextLogin)
                {
                    if (string.IsNullOrWhiteSpace(GamertagBox.Text) && !string.IsNullOrWhiteSpace(summary.DetectedGamertag))
                    {
                        GamertagBox.Text = summary.DetectedGamertag;
                        changedAccountFields = true;
                    }

                    if (string.IsNullOrWhiteSpace(XuidBox.Text) && !string.IsNullOrWhiteSpace(summary.DetectedXuid))
                    {
                        XuidBox.Text = summary.DetectedXuid;
                        changedAccountFields = true;
                    }
                }

                if (!string.IsNullOrWhiteSpace(GamertagBox.Text))
                    ProfileGamertagText.Text = GamertagBox.Text;

                LocalCacheBannerText.Text =
                    $"Local Xbox App synced • Gamertag: {(string.IsNullOrEmpty(summary.DetectedGamertag) ? "N/A" : summary.DetectedGamertag)} • {summary.TitlesById.Count} cached titles";

                LocalGamesCombo.Items.Clear();
                foreach (var rec in summary.TitlesById.Values.OrderBy(t => t.Name))
                {
                    if (!string.IsNullOrWhiteSpace(rec.Name))
                    {
                        LocalGamesCombo.Items.Add(new ComboBoxItem
                        {
                            Content = rec.Name,
                            Tag = rec
                        });
                        EnsureGameFilterOption(rec.TitleId, rec.Name);
                    }
                }
                if (LocalGamesCombo.Items.Count > 0)
                    LocalGamesCombo.SelectedIndex = 0;

                RunWithUiInitSuppressed(() => SelectComboByTag(AutoTriggerCombo, _settings.AutoTriggerGameFilter));

                if (logResult)
                {
                    Log($"Synced local Xbox App cache ({summary.TitlesById.Count} titles, Gamertag: {summary.DetectedGamertag}).");
                }
            }
            else
            {
                LocalCacheBannerText.Text = "Local Xbox App database not found (using Direct Xbox Live API).";
            }

            if (changedAccountFields)
            {
                SaveUiToSettings();
            }
        }

        private void UpdateAuthBanner(bool isAuthed)
        {
            string gamertag = _settings.ReadLocked(s => s.Gamertag);
            string label = isAuthed
                ? (string.IsNullOrWhiteSpace(gamertag) ? "Xbox Live" : $"Xbox: {gamertag}")
                : "Sign In Required";

            if (_lastAuthBannerState == isAuthed && string.Equals(_lastAuthBannerLabel, label, StringComparison.Ordinal))
                return;

            _lastAuthBannerState = isAuthed;
            _lastAuthBannerLabel = label;

            if (isAuthed)
            {
                AuthPillBorder.Background = BrushAuthConnectedBg;
                AuthPillBorder.ToolTip = "Signed into Direct Xbox Live API";
                AuthStatusDot.Fill = BrushAuthConnectedFg;
                AuthStatusTitle.Text = label;
                AuthStatusTitle.Foreground = BrushAuthConnectedFg;
                AuthStatusSubtitle.Text = "Direct Xbox Live API • Encrypted local tokens • Auto-refresh active";
                XboxSignInBtn.Content = "Reconnect Account";
                XboxSignInBtn.Style = (Style)FindResource("SecondaryBtn");
            }
            else
            {
                AuthPillBorder.Background = BrushAuthNeededBg;
                AuthPillBorder.ToolTip = "Sign in with your Microsoft / Xbox account";
                AuthStatusDot.Fill = BrushAuthNeededFg;
                AuthStatusTitle.Text = label;
                AuthStatusTitle.Foreground = BrushAuthNeededFg;
                AuthStatusSubtitle.Text = "Click 'Sign In with Xbox' to start tracking console presence & live stats";
                XboxSignInBtn.Content = "Sign In with Xbox";
                XboxSignInBtn.Style = (Style)FindResource("PrimaryBtn");
            }
        }

        private void SetOnlineBadge(string text, BadgeVisualState state)
        {
            if (_lastOnlineBadgeState == state && string.Equals(_lastOnlineBadgeText, text, StringComparison.Ordinal))
                return;

            _lastOnlineBadgeText = text;
            _lastOnlineBadgeState = state;
            OnlineBadgeText.Text = text;

            switch (state)
            {
                case BadgeVisualState.Playing:
                    OnlineBadge.Background = BrushAuthConnectedBg;
                    OnlineStatusDot.Fill = BrushAuthConnectedFg;
                    OnlineBadgeText.Foreground = BrushAuthConnectedFg;
                    PreviewCardBorder.BorderBrush = BrushPreviewLiveBorder;
                    break;
                case BadgeVisualState.Home:
                    OnlineBadge.Background = BrushBadgeHomeBg;
                    OnlineStatusDot.Fill = BrushBadgeHomeFg;
                    OnlineBadgeText.Foreground = BrushBadgeHomeFg;
                    PreviewCardBorder.BorderBrush = BrushPreviewIdleBorder;
                    break;
                default:
                    OnlineBadge.Background = BrushBadgeIdleBg;
                    OnlineStatusDot.Fill = BrushTextMuted;
                    OnlineBadgeText.Foreground = BrushBadgeIdleFg;
                    PreviewCardBorder.BorderBrush = BrushPreviewIdleBorder;
                    break;
            }
        }

        private enum BadgeVisualState
        {
            Idle,
            Home,
            Playing
        }

        private void ClearActivePresenceState()
        {
            _lastActiveTitle = null;
            _lastActiveDevice = null;
            _lastActiveWasLocalPc = false;
            _lastLiveStats = null;
        }

        private void ClearPreviewArtwork()
        {
            GameIconImage.Source = null;
            GameIconImage.Tag = null;
            HeroBackgroundImage.Source = null;
            HeroBackgroundImage.Tag = null;
        }

        private void ShowPreviewStatusCard(string title, string details, bool clearArtwork = true)
        {
            PreviewActivityHeaderText.Text = "Playing";
            PreviewGameTitleText.Text = title;
            PreviewDetailsText.Text = details;
            PreviewDetailsText.Visibility = Visibility.Visible;
            PreviewStateText.Visibility = Visibility.Collapsed;
            PreviewTooltipChip.Visibility = Visibility.Collapsed;
            HideAllPreviewButtons();
            if (clearArtwork)
                ClearPreviewArtwork();
        }

        private async Task LoadXboxProfileBannerAsync(CancellationToken cancellationToken)
        {
            try
            {
                long authEpoch = _xboxClient.CurrentAuthEpoch;
                // Prefer users/me so profile lookup ALWAYS resolves the authenticated token's owner
                // rather than accidentally querying an old/cached Gamertag's public profile.
                XboxProfileInfo? profile = await _xboxClient.GetCurrentUserProfileAsync(_settings, _settingsService, cancellationToken);

                if (profile == null)
                {
                    var (xuid, gamertag) = _settings.ReadLocked(s => (s.Xuid, s.Gamertag));
                    if (!string.IsNullOrWhiteSpace(xuid))
                    {
                        profile = await _xboxClient.GetProfileAsync(xuid, isXuid: true, _settings, _settingsService, cancellationToken);
                    }
                    if (profile == null && !string.IsNullOrWhiteSpace(gamertag))
                    {
                        profile = await _xboxClient.GetProfileAsync(gamertag, isXuid: false, _settings, _settingsService, cancellationToken);
                    }
                }

                if (profile != null && !_isClosed && _xboxClient.CurrentAuthEpoch == authEpoch)
                {
                    bool changed = false;
                    _settings.WithLock(s =>
                    {
                        if (!string.IsNullOrWhiteSpace(profile.Gamertag) &&
                            !string.Equals(s.Gamertag, profile.Gamertag, StringComparison.Ordinal))
                        {
                            s.Gamertag = profile.Gamertag;
                            changed = true;
                        }
                        if (!string.IsNullOrWhiteSpace(profile.Xuid) &&
                            !string.Equals(s.Xuid, profile.Xuid, StringComparison.Ordinal))
                        {
                            s.Xuid = profile.Xuid;
                            changed = true;
                        }
                    });

                    RunWithUiInitSuppressed(() =>
                    {
                        if (!string.IsNullOrWhiteSpace(profile.Gamertag))
                        {
                            GamertagBox.Text = profile.Gamertag;
                            ProfileGamertagText.Text = profile.Gamertag;
                        }
                        if (!string.IsNullOrWhiteSpace(profile.Xuid))
                        {
                            XuidBox.Text = profile.Xuid;
                        }
                    });

                    string gsFormatted = int.TryParse(profile.Gamerscore, out int gsNum) ? gsNum.ToString("N0") : profile.Gamerscore;
                    ProfileSubText.Text = $"{gsFormatted} G Gamerscore • Direct Xbox Live";
                    _ = SetImageSourceCachedAsync(GamerpicImage, profile.GamerpicUrl, decodePixelWidth: 128, cancellationToken);

                    try
                    {
                        HeaderAccentBorder.BorderBrush = CreateFrozenBrush(profile.PrimaryColor);
                    }
                    catch (Exception colorEx)
                    {
                        Debug.WriteLine($"[MainWindow] Accent color warning: {colorEx.Message}");
                    }

                    if (changed)
                    {
                        _settingsService.EnqueueSave(_settings);
                    }
                    UpdateAuthBanner(true);
                    Log($"Loaded Xbox profile for {profile.Gamertag} ({gsFormatted} G).");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Ignored on close
            }
            catch (Exception ex)
            {
                Log($"Profile fetch warning: {ex.Message}");
            }
        }

        private async void XboxSignInBtn_Click(object sender, RoutedEventArgs e)
        {
            await RunUiActionSafeAsync(async () =>
            {
                // Prompt for account selection whenever switching/reconnecting an existing account or after Sign Out
                bool hasExistingAccount = _settings.ReadLocked(s =>
                    !string.IsNullOrWhiteSpace(s.OAuthRefreshToken) || !string.IsNullOrWhiteSpace(s.XstsToken));
                bool promptAccountSelect = _forceAccountSelectOnNextLogin || hasExistingAccount;

                var loginWin = new XboxLoginWindow(promptAccountSelect)
                {
                    Owner = this
                };

                if (loginWin.ShowDialog() == true && !string.IsNullOrWhiteSpace(loginWin.ExtractedAuthCode))
                {
                    try
                    {
                        string previousXuid = _settings.ReadLocked(s => s.Xuid);
                        FooterStatusText.Text = "Completing Xbox Live authentication...";
                        Log("Authenticating directly with Xbox Live...");
                        await _xboxClient.ExchangeAuthCodeAsync(loginWin.ExtractedAuthCode, _settings, _settingsService, loginWin.CodeVerifier, ShutdownToken);

                        string newXuid = _settings.ReadLocked(s => s.Xuid);
                        bool switchedAccount = !string.IsNullOrWhiteSpace(previousXuid) &&
                                               !string.Equals(previousXuid, newXuid, StringComparison.OrdinalIgnoreCase);

                        _forceAccountSelectOnNextLogin = false;
                        _pollCoordinator.ResetTransientState();
                        _xboxClient.ClearStatsCache();

                        if (switchedAccount)
                        {
                            _monitoringController.BumpGeneration();
                            _discordManager.ClearPresence();
                            StopPreviewTimer();
                            ClearActivePresenceState();
                            GamerpicImage.Source = null;
                            GamerpicImage.Tag = null;
                            HeaderAccentBorder.BorderBrush = BrushHeaderDefaultBorder;
                        }

                        RunWithUiInitSuppressed(PopulateUiFromSettings);

                        UpdateAuthBanner(true);
                        SetOnlineBadge("Connecting...", BadgeVisualState.Home);
                        ShowPreviewStatusCard(
                            "Signed into Xbox Live",
                            "Checking your live Xbox presence...",
                            clearArtwork: switchedAccount);
                        FooterStatusText.Text = "Signed into Xbox Live directly.";
                        Log("Xbox Live authentication succeeded (auto-refresh token saved).");

                        await LoadXboxProfileBannerAsync(ShutdownToken);

                        bool shouldAutoStart = PresenceSelector.ShouldStartMonitoringAfterSignIn(
                            IsMonitoring,
                            _resumeMonitoringAfterSignIn,
                            _settings.QuietMode);
                        _resumeMonitoringAfterSignIn = false;

                        if (shouldAutoStart)
                        {
                            StartMonitoring(forceFirstPollResend: true);
                        }
                        else if (IsMonitoring)
                        {
                            await RequestPollOrQueueAsync(forceDiscordResend: true);
                        }
                        else
                        {
                            SetOnlineBadge("Ready", BadgeVisualState.Idle);
                            ShowPreviewStatusCard(
                                "Signed into Xbox Live",
                                "Click Start to begin tracking your active Xbox game.",
                                clearArtwork: false);
                            _trayService?.UpdateStatus("Ready", IsMonitoring);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log($"Sign-In error: {ex.Message}");
                        MessageBox.Show($"Failed to complete Xbox Live authentication:\n{ex.Message}", "Authentication Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                }
            }, "XboxSignIn");
        }

        private void SignOutBtn_Click(object sender, RoutedEventArgs e)
        {
            var confirm = MessageBox.Show(
                "Sign out of Xbox Live and clear your saved tokens from this PC?\n\nYour app preferences (stats toggles, refresh rate, and filters) will be kept.",
                "Sign Out of Xbox Live",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
                return;

            bool wasMonitoring = IsMonitoring;
            _monitoringController.BumpGeneration();

            if (IsMonitoring)
            {
                StopMonitoring();
            }

            _resumeMonitoringAfterSignIn = wasMonitoring;

            _discordManager.ClearPresence();
            StopPreviewTimer();
            ClearActivePresenceState();
            _forceAccountSelectOnNextLogin = true;

            // Atomically advance the auth epoch, wipe credentials/session in memory, and persist
            // so no in-flight background token refresh can resurrect credentials after Sign Out.
            _xboxClient.InvalidateAuthentication(_settings, _settingsService);

            // Purge any residual WebView2 profile files on disk
            _ = Task.Run(XboxLoginWindow.PurgeWebView2Cache);

            RunWithUiInitSuppressed(() =>
            {
                GamertagBox.Text = "";
                XuidBox.Text = "";
            });

            ProfileGamertagText.Text = "Xbox Player";
            ProfileSubText.Text = "Sign in with Xbox Live to load Gamerscore and live presence";
            GamerpicImage.Source = null;
            GamerpicImage.Tag = null;
            HeaderAccentBorder.BorderBrush = BrushHeaderDefaultBorder;

            ShowPreviewStatusCard(
                "Sign in to start tracking",
                "Click 'Sign In with Xbox' in the top right to connect your account.",
                clearArtwork: true);

            _lastAuthBannerState = null;
            UpdateAuthBanner(false);
            SetOnlineBadge("Signed Out", BadgeVisualState.Idle);
            FooterStatusText.Text = "Signed out and cleared local Xbox Live tokens.";
            _trayService?.UpdateStatus("Signed Out", IsMonitoring);
            Log("Signed out of Xbox Live and cleared saved tokens.");
        }

        private async void SyncLocalAppBtn_Click(object sender, RoutedEventArgs e)
        {
            await RunUiActionSafeAsync(async () =>
            {
                _discordManager.ClearResolvedAppCache(deleteDiskCache: true);
                _artworkResolver.ClearCache();
                await RefreshLocalXboxAppSummaryAsync(forceRefresh: true, logResult: true);
                FooterStatusText.Text = "Re-scanned local Windows Xbox App cache & refreshed artwork/Discord caches.";
            }, "SyncLocalCache");
        }

        private void StartStopBtn_Click(object sender, RoutedEventArgs e)
        {
            if (IsMonitoring)
                StopMonitoring();
            else
                StartMonitoring();
        }

        private async void ForceRefreshBtn_Click(object sender, RoutedEventArgs e)
        {
            await RunUiActionSafeAsync(async () =>
            {
                SaveUiToSettings();
                _discordManager.ForceReconnect();
                _pollCoordinator.LiftManualClear();
                await RequestPollOrQueueAsync(forceDiscordResend: true);
            }, "ForceRefresh");
        }

        private void StartMonitoring(bool forceFirstPollResend = false)
        {
            SaveUiToSettings();
            if (!_monitoringController.Start(forceFirstPollResend))
                return;

            _resumeMonitoringAfterSignIn = false;
            _pollCoordinator.ResetTransientState();
            StartStopBtn.Content = "⏹  Stop";
            StartStopBtn.Background = BrushStopRed;

            _trayService?.UpdateStatus("Watching Xbox Live...", true);
            var (pollSecs, filter) = _settings.ReadLocked(s => (s.PollIntervalSeconds, s.AutoTriggerGameFilter));
            Log($"Watcher started (Interval: {pollSecs}s, Filter: {filter}).");
        }

        private void StopMonitoring()
        {
            _monitoringController.Stop();
            _pollCoordinator.ResetTransientState();

            StartStopBtn.Content = "▶  Start";
            StartStopBtn.Background = BrushStartGreen;
            _discordManager.ClearPresence();
            StopPreviewTimer();
            ClearActivePresenceState();
            ClearPreviewArtwork();

            SetOnlineBadge("Stopped", BadgeVisualState.Idle);
            FooterStatusText.Text = "Watcher stopped and Discord status cleared.";
            _trayService?.UpdateStatus("Stopped", false);
            Log("Stopped Rich Presence watcher.");
        }

        private Task RequestPollOrQueueAsync(bool forceDiscordResend) =>
            _monitoringController.RequestImmediatePollAsync(forceDiscordResend);

        private async Task PollAndBroadcastOnceAsync(bool forceDiscordResend, long expectedGeneration, CancellationToken cancellationToken)
        {
            if (IsPollStale(expectedGeneration, cancellationToken))
                return;

            int pollNum = ++_pollCount;
            PollCounterText.Text = $"Polls: {pollNum}";

            var pollSw = Stopwatch.StartNew();
            string currentStage = "Start";
            long applyElapsedMs = 0;

            // Lightweight non-blocking watchdog: logs exact in-flight stage if a poll ever stalls >= 15s
            using var stallWatchdog = new System.Threading.Timer(
                _ => _logger.Warn(
                    "Poll",
                    $"#{pollNum} STILL IN-FLIGHT after {pollSw.ElapsedMilliseconds}ms at stage={Volatile.Read(ref currentStage)} (forceResend={forceDiscordResend})"),
                state: null,
                dueTime: TimeSpan.FromSeconds(15),
                period: TimeSpan.FromSeconds(30));

            try
            {
                bool hasPriorActiveGame = _lastActiveTitle != null && _lastActiveDevice != null;
                bool priorActiveWasLocalPc = _lastActiveWasLocalPc;

                PollCycleResult cycle = await _pollCoordinator.ExecutePollAsync(
                    _settings,
                    forceDiscordResend,
                    hasPriorActiveGame,
                    priorActiveWasLocalPc,
                    isStale: () => IsPollStale(expectedGeneration, cancellationToken),
                    ensureAuthAsync: ct => _xboxClient.EnsureAuthenticatedDetailedAsync(_settings, _settingsService, cancellationToken: ct),
                    loadProfileIfMissingXuidAsync: LoadXboxProfileBannerAsync,
                    getPresenceAsync: (xuid, ct) => _xboxClient.GetPresenceAsync(xuid, _settings, _settingsService, ct),
                    detectLocalPcGameAsync: ct => Task.Run(() => _localReader.DetectRunningLocalXboxGame(), ct),
                    cancellationToken,
                    onStageChanged: stage => Volatile.Write(ref currentStage, stage),
                    isNonGameAsync: IsStoreNonGameAsync);

                if (cycle.Outcome == PollOutcomeKind.StaleOrCanceled || IsPollStale(expectedGeneration, cancellationToken))
                {
                    _logger.Info("Poll", $"#{pollNum} stale/canceled in {pollSw.ElapsedMilliseconds}ms at stage={Volatile.Read(ref currentStage)}");
                    return;
                }

                Volatile.Write(ref _effectivePollDelaySeconds, cycle.NextPollDelaySeconds);

                if (cycle.UpdateAuthBannerTo.HasValue)
                {
                    UpdateAuthBanner(cycle.UpdateAuthBannerTo.Value);
                }

                if (!string.IsNullOrWhiteSpace(cycle.AuthStatusMessage))
                {
                    Log(cycle.AuthStatusMessage, deduplicateConsecutive: true);
                }

                if (cycle.RecoveredFromOffline)
                {
                    Log("Network connection restored.", deduplicateConsecutive: true);
                }

                if (cycle.DiscoveredDevices != null)
                {
                    UpdateDynamicDevicesDropdown(cycle.DiscoveredDevices);
                }

                switch (cycle.Outcome)
                {
                    case PollOutcomeKind.ActiveGameBroadcast:
                    {
                        var activeTitle = cycle.ActiveTitle!;
                        var activeDevice = cycle.ActiveDevice!;

                        if (!string.IsNullOrWhiteSpace(activeTitle.TitleId) && !string.IsNullOrWhiteSpace(activeTitle.Name))
                        {
                            EnsureGameFilterOption(activeTitle.TitleId, activeTitle.Name);
                        }

                        if (cycle.IsTransientCloudOutage && !string.IsNullOrWhiteSpace(cycle.OutageMessage))
                        {
                            Log($"{cycle.OutageMessage} (continuing local PC detection; cloud retry in {cycle.NextPollDelaySeconds}s)", deduplicateConsecutive: true);
                        }

                        SetOnlineBadge(
                            cycle.ActiveIsLocalPc
                                ? "Playing on PC"
                                : $"Playing on {PresenceSelector.FormatShortDeviceLabel(activeDevice)}",
                            BadgeVisualState.Playing);

                        var applySw = Stopwatch.StartNew();
                        await ApplyPresenceCoreAsync(
                            activeTitle,
                            activeDevice,
                            forceDiscordResend: cycle.ForceDiscordResend,
                            persistSession: true,
                            expectedGeneration,
                            cancellationToken,
                            isLocalPcDetection: cycle.ActiveIsLocalPc,
                            onStageChanged: stage => Volatile.Write(ref currentStage, stage));
                        applySw.Stop();
                        applyElapsedMs = applySw.ElapsedMilliseconds;
                        break;
                    }

                    case PollOutcomeKind.PausedByGameFilter:
                    {
                        var activeTitle = cycle.ActiveTitle!;
                        if (!string.IsNullOrWhiteSpace(activeTitle.TitleId) && !string.IsNullOrWhiteSpace(activeTitle.Name))
                        {
                            EnsureGameFilterOption(activeTitle.TitleId, activeTitle.Name);
                        }

                        _discordManager.ClearPresence();
                        StopPreviewTimer();
                        ClearActivePresenceState();
                        SetOnlineBadge($"Paused • {activeTitle.Name}", BadgeVisualState.Home);
                        ShowPreviewStatusCard(
                            $"Paused (Playing {activeTitle.Name})",
                            "Game Filter is set to a different title.");
                        FooterStatusText.Text = $"Detected '{activeTitle.Name}', waiting for filtered game.";
                        _trayService?.UpdateStatus($"Paused ({activeTitle.Name})", IsMonitoring);
                        break;
                    }

                    case PollOutcomeKind.PendingIdleConfirmation:
                        // Single-poll Xbox Live Offline/Idle blip while a console game was active:
                        // keep current UI & Discord presence intact and re-check quickly on the next base interval.
                        break;

                    case PollOutcomeKind.HeldAfterManualClear:
                        // The user cleared this game: leave Discord and the dashboard as they are
                        break;

                    case PollOutcomeKind.PreservedActiveCloudDuringOutage:
                    case PollOutcomeKind.TransientOutageIdle:
                    {
                        if (cycle.ShouldClearPresence)
                        {
                            _discordManager.ClearPresence();
                            StopPreviewTimer();
                            ClearActivePresenceState();
                            SessionTimerService.ClearPersistedIfNeeded(_settings, _settingsService);
                        }

                        string msg = cycle.OutageMessage ?? "Temporary Xbox Live service error.";
                        if (cycle.IsNetworkOffline)
                        {
                            SetOnlineBadge("Reconnecting...", BadgeVisualState.Home);
                            FooterStatusText.Text = "Network offline — waiting to reconnect...";
                            _trayService?.UpdateStatus("Reconnecting...", IsMonitoring);
                            Log(msg, deduplicateConsecutive: true);
                        }
                        else
                        {
                            Log($"{msg} (retry in {cycle.NextPollDelaySeconds}s)", deduplicateConsecutive: true);
                            FooterStatusText.Text = $"{msg} Retrying in {cycle.NextPollDelaySeconds}s...";

                            if (cycle.ConsecutiveTransientErrors >= MaxConsecutiveTransientErrorsBeforeIdle)
                            {
                                SetOnlineBadge("Xbox Live Issue", BadgeVisualState.Home);
                                _trayService?.UpdateStatus("Xbox Live Issue", IsMonitoring);
                            }
                        }
                        break;
                    }

                    case PollOutcomeKind.ClearedIdle:
                    {
                        _discordManager.ClearPresence();
                        StopPreviewTimer();
                        ClearActivePresenceState();
                        SessionTimerService.ClearPersistedIfNeeded(_settings, _settingsService);

                        if (cycle.AuthExpired)
                        {
                            SetOnlineBadge("Sign In Required", BadgeVisualState.Idle);
                            ShowPreviewStatusCard(
                                "Xbox Live session expired",
                                "Click 'Sign In with Xbox' in the top right to reconnect your account.");
                            FooterStatusText.Text = "Xbox Live authorization expired — please reconnect.";
                            _trayService?.UpdateStatus("Sign In Required", IsMonitoring);
                        }
                        else if (!string.IsNullOrWhiteSpace(cycle.SkippedMediaAppName))
                        {
                            SetOnlineBadge($"Ignored • {cycle.SkippedMediaAppName}", BadgeVisualState.Home);
                            ShowPreviewStatusCard(
                                $"Ignored Media App ({cycle.SkippedMediaAppName})",
                                "Media & utility apps are hidden from Discord.");
                            FooterStatusText.Text = $"Ignoring '{cycle.SkippedMediaAppName}' — checking every {cycle.NextPollDelaySeconds}s.";
                            _trayService?.UpdateStatus($"Ignored ({cycle.SkippedMediaAppName})", IsMonitoring);
                        }
                        else
                        {
                            SetOnlineBadge(
                                cycle.IsOnlineOnDashboard ? "On Home" : "Offline",
                                cycle.IsOnlineOnDashboard ? BadgeVisualState.Home : BadgeVisualState.Idle);

                            var (baseInterval, autoFilter, adaptiveIdle) = _settings.ReadLocked(s => (
                                Math.Max(5, s.PollIntervalSeconds),
                                s.AutoTriggerGameFilter,
                                s.AdaptiveIdlePolling));

                            string idleTitle = cycle.IsOnlineOnDashboard
                                ? "Xbox is on Home / Dashboard"
                                : (cycle.IsAuthed ? "Xbox is Offline / Idle" : "Sign in to start tracking");
                            string idleDetails = string.Equals(autoFilter, "All", StringComparison.OrdinalIgnoreCase)
                                ? $"Watching Xbox Live every {cycle.NextPollDelaySeconds} seconds..."
                                : "Discord Rich Presence will activate automatically when your filtered game launches.";
                            ShowPreviewStatusCard(idleTitle, idleDetails);

                            FooterStatusText.Text = adaptiveIdle && cycle.NextPollDelaySeconds > baseInterval
                                ? $"Idle — smart polling every {cycle.NextPollDelaySeconds}s (snaps to {baseInterval}s in-game)."
                                : "Idle — waiting for an active game.";
                            _trayService?.UpdateStatus(cycle.IsOnlineOnDashboard ? "Xbox Online (Home)" : "Idle", IsMonitoring);
                        }
                        break;
                    }
                }

                pollSw.Stop();
                string localTag = !string.IsNullOrWhiteSpace(cycle.LocalDetectedTitle)
                    ? $" local='{cycle.LocalDetectedTitle}'"
                    : "";
                string pollLog = $"#{pollNum} {pollSw.ElapsedMilliseconds}ms (cloud={cycle.CloudElapsedMs}ms, local={cycle.LocalScanElapsedMs}ms, apply={applyElapsedMs}ms) outcome={cycle.Outcome} cloud={cycle.CloudDiagnosticSummary}{localTag} next={cycle.NextPollDelaySeconds}s";
                if (pollSw.ElapsedMilliseconds >= 5000 || cycle.IsTransientCloudOutage || cycle.AuthExpired)
                    _logger.Warn("Poll", pollLog);
                else
                    _logger.Info("Poll", pollLog);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Intentional stop / window close — do NOT flag as network offline
                _logger.Info("Poll", $"#{pollNum} canceled after {pollSw.ElapsedMilliseconds}ms at stage={Volatile.Read(ref currentStage)} (Stop/Shutdown).");
            }
            catch (Exception ex)
            {
                _logger.Error("Poll", $"#{pollNum} failed after {pollSw.ElapsedMilliseconds}ms at stage={Volatile.Read(ref currentStage)}", ex);
                if (!IsPollStale(expectedGeneration, cancellationToken))
                {
                    Log($"Poll error: {ex.Message}", deduplicateConsecutive: true, writeToFile: false);
                    FooterStatusText.Text = $"Poll warning: {ex.Message}";
                }
            }
        }

        private async Task<bool> IsStoreNonGameAsync(XboxTitlePresence title, CancellationToken cancellationToken)
        {
            try
            {
                var artwork = await _artworkResolver.ResolveArtworkAsync(title.TitleId, title.Name, _settings, cancellationToken);
                return artwork.ActivityType != 1;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // A failed lookup must not look like a cloud outage; treat the title as a game
                _logger.Warn("Poll", $"Non-game lookup failed: {ex.Message}");
                return false;
            }
        }

        private bool IsPollStale(long expectedGeneration, CancellationToken cancellationToken) =>
            _isClosed || !_monitoringController.IsGenerationCurrent(expectedGeneration, cancellationToken);

        private void EnsureGameFilterOption(string titleId, string titleName)
        {
            if (string.IsNullOrWhiteSpace(titleId) || string.IsNullOrWhiteSpace(titleName))
                return;

            if (_knownGameFilterIds.Contains(titleId))
            {
                // Upgrade placeholder label ("Only Title <id>") if full name was just discovered
                foreach (ComboBoxItem item in AutoTriggerCombo.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), titleId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (item.Content?.ToString()?.StartsWith("Only Title ", StringComparison.OrdinalIgnoreCase) == true)
                            item.Content = $"Only {titleName}";
                        return;
                    }
                }
                return;
            }

            _knownGameFilterIds.Add(titleId);
            AutoTriggerCombo.Items.Add(new ComboBoxItem
            {
                Content = $"Only {titleName}",
                Tag = titleId
            });
        }

        private void SgdbApiKeyBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isSgdbKeyVisible)
                SgdbApiKeyPasswordBox.Password = SgdbApiKeyBox.Text;

            // Skip redundant disk save when focus simply moved to the Show/Hide eye toggle button
            if (ReferenceEquals(Keyboard.FocusedElement, ToggleSgdbKeyBtn))
                return;

            string newKey = (_isSgdbKeyVisible ? SgdbApiKeyBox.Text : SgdbApiKeyPasswordBox.Password).Trim();
            string oldKey = _settings.ReadLocked(s => s.SteamGridDbApiKey);
            if (!string.Equals(newKey, oldKey, StringComparison.Ordinal))
            {
                _artworkResolver.ClearCache();
            }

            SaveUiToSettings();
        }

        private void ToggleSgdbKeyBtn_Click(object sender, RoutedEventArgs e)
        {
            _isSgdbKeyVisible = !_isSgdbKeyVisible;
            if (_isSgdbKeyVisible)
            {
                SgdbApiKeyBox.Text = SgdbApiKeyPasswordBox.Password;
                SgdbApiKeyPasswordBox.Visibility = Visibility.Collapsed;
                SgdbApiKeyBox.Visibility = Visibility.Visible;
                EyeOnIcon.Visibility = Visibility.Collapsed;
                EyeOffIcon.Visibility = Visibility.Visible;
                ToggleSgdbKeyBtn.ToolTip = "Hide API key";
                SgdbApiKeyBox.Focus();
                SgdbApiKeyBox.CaretIndex = SgdbApiKeyBox.Text.Length;
            }
            else
            {
                SgdbApiKeyPasswordBox.Password = SgdbApiKeyBox.Text;
                // Clear plaintext from the hidden TextBox when switching back to masked mode
                SgdbApiKeyBox.Text = "";
                SgdbApiKeyBox.Visibility = Visibility.Collapsed;
                SgdbApiKeyPasswordBox.Visibility = Visibility.Visible;
                EyeOffIcon.Visibility = Visibility.Collapsed;
                EyeOnIcon.Visibility = Visibility.Visible;
                ToggleSgdbKeyBtn.ToolTip = "Show API key";
                SgdbApiKeyPasswordBox.Focus();
            }
        }

        private void UpdateDynamicDevicesDropdown(List<XboxDevicePresence> devices)
        {
            if (devices == null || devices.Count == 0)
                return;

            foreach (var d in devices)
            {
                if (!string.IsNullOrWhiteSpace(d.DeviceType) && _knownDeviceTags.Add(d.DeviceType))
                {
                    DeviceCombo.Items.Add(new ComboBoxItem
                    {
                        Content = d.FriendlyName,
                        Tag = d.DeviceType
                    });
                }
            }
        }

        /// <summary>
        /// Serializes ad-hoc UI updates (stats toggles, button edits, manual preview) through MonitoringLoopController
        /// so they never interleave concurrently with an active background poll.
        /// </summary>
        private Task ApplyPresenceSerializedAsync(
            XboxTitlePresence title,
            XboxDevicePresence device,
            bool forceDiscordResend,
            bool persistSession,
            bool? isLocalPcDetection = null)
        {
            return _monitoringController.RunSerializedAsync((expectedGeneration, token) =>
                Dispatcher.InvokeAsync(
                    () => ApplyPresenceCoreAsync(title, device, forceDiscordResend, persistSession, expectedGeneration, token, isLocalPcDetection),
                    DispatcherPriority.Normal,
                    token).Task.Unwrap());
        }

        private async Task ApplyPresenceCoreAsync(
            XboxTitlePresence title,
            XboxDevicePresence device,
            bool forceDiscordResend,
            bool persistSession,
            long expectedGeneration,
            CancellationToken cancellationToken,
            bool? isLocalPcDetection = null,
            Action<string>? onStageChanged = null)
        {
            onStageChanged?.Invoke("ApplyArtworkAndStats");
            string currentXuid = _settings.ReadLocked(s => s.Xuid);
            var artworkTask = _artworkResolver.ResolveArtworkAsync(title.TitleId, title.Name, _settings, cancellationToken);
            Task<XboxGameLiveStats?> statsTask =
                (!string.IsNullOrWhiteSpace(currentXuid) && !string.IsNullOrWhiteSpace(title.TitleId) && XboxLiveDirectClient.HasValidXstsToken(_settings))
                    ? _xboxClient.GetGameLiveStatsAsync(currentXuid, title.TitleId, _settings, cancellationToken: cancellationToken)
                    : Task.FromResult<XboxGameLiveStats?>(null);

            await Task.WhenAll(artworkTask, statsTask);
            if (IsPollStale(expectedGeneration, cancellationToken))
                return;

            var artwork = artworkTask.Result;
            var liveStats = statsTask.Result;

            if (_settings.ReadLocked(s => s.IgnoreMediaApps) && artwork.ActivityType != 1)
            {
                _discordManager.ClearPresence();
                StopPreviewTimer();
                ClearActivePresenceState();
                SetOnlineBadge($"Ignored • {title.Name}", BadgeVisualState.Home);
                ShowPreviewStatusCard(
                    $"Ignored Media App ({title.Name})",
                    "Media & utility apps are hidden from Discord.");
                FooterStatusText.Text = $"Ignoring non-game app '{title.Name}'.";
                _trayService?.UpdateStatus($"Ignored ({title.Name})", IsMonitoring);
                return;
            }

            _lastActiveTitle = title;
            _lastActiveDevice = device;
            if (isLocalPcDetection.HasValue)
                _lastActiveWasLocalPc = isLocalPcDetection.Value;
            _lastLiveStats = liveStats;

            if ((string.IsNullOrWhiteSpace(title.Name) || title.Name.StartsWith("Xbox Title ", StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrWhiteSpace(artwork.TitleName))
            {
                title.Name = artwork.TitleName;
            }

            DateTime sessionStartUtc = SessionTimerService.ResolveAndPersist(title, liveStats, _settings, _settingsService, persistSession);
            StartPreviewTimer(sessionStartUtc);

            onStageChanged?.Invoke("DiscordUpdate");
            var (headline, details, state, hoverTooltip, matchedAppId) =
                await _discordManager.UpdatePresenceAsync(title, device, artwork, _settings, liveStats, sessionStartUtc, forceDiscordResend, cancellationToken);

            if (IsPollStale(expectedGeneration, cancellationToken))
                return;

            onStageChanged?.Invoke("UiUpdate");

            PreviewActivityHeaderText.Text = artwork.ActivityType switch
            {
                2 => "Watching",
                3 => "Using",
                _ => "Playing"
            };
            PreviewGameTitleText.Text = headline;
            PreviewDetailsText.Text = details;
            PreviewDetailsText.Visibility = string.IsNullOrWhiteSpace(details) ? Visibility.Collapsed : Visibility.Visible;
            PreviewStateText.Text = state;
            PreviewStateText.Visibility = string.IsNullOrWhiteSpace(state) ? Visibility.Collapsed : Visibility.Visible;
            GameIconHoverBorder.ToolTip = hoverTooltip;
            SmallDeviceHoverBorder.ToolTip = $"Playing on {device.FriendlyName}";

            if (_settings.StatsDisplayPlacement == "HoverTooltip" || _settings.StatsDisplayPlacement == "Both")
            {
                PreviewHoverTooltipText.Text = $"Hover Cover Art: {hoverTooltip}";
                PreviewTooltipChip.Visibility = Visibility.Visible;
            }
            else
            {
                PreviewTooltipChip.Visibility = Visibility.Collapsed;
            }

            DeviceBadgeShortText.Text = PresenceSelector.FormatDeviceBadgeShortCode(device.DeviceType);

            if (SharedHttp.IsHttpOrHttpsUri(artwork.IconUrl, out _))
            {
                _ = SetImageSourceCachedAsync(GameIconImage, artwork.IconUrl, decodePixelWidth: 200, cancellationToken);
            }
            else
            {
                GameIconImage.Source = null;
                GameIconImage.Tag = null;
            }

            if (SharedHttp.IsHttpOrHttpsUri(device.DiscordSmallImageUrl, out _))
            {
                _ = SetImageSourceCachedAsync(SmallDeviceIconImage, device.DiscordSmallImageUrl, decodePixelWidth: 64, cancellationToken);
            }

            if (SharedHttp.IsHttpOrHttpsUri(artwork.BackgroundUrl, out _))
            {
                _ = SetImageSourceCachedAsync(HeroBackgroundImage, artwork.BackgroundUrl, decodePixelWidth: 960, cancellationToken);
            }
            else
            {
                HeroBackgroundImage.Source = null;
                HeroBackgroundImage.Tag = null;
            }

            var resolvedButtons = DiscordPresenceManager.ResolveConfiguredButtons(artwork, _settings);
            _previewButton1Url = UpdatePreviewButton(PreviewButton1Btn, resolvedButtons.Count >= 1 ? resolvedButtons[0] : null);
            _previewButton2Url = UpdatePreviewButton(PreviewButton2Btn, resolvedButtons.Count >= 2 ? resolvedButtons[1] : null);

            FooterStatusText.Text = $"Live on Discord • {headline} ({device.FriendlyName})";
            FooterMetaText.Text = $"Artwork: {artwork.SourceName} • Discord App: {matchedAppId}";

            string trayLine = string.IsNullOrWhiteSpace(details) ? headline : $"{headline} — {details}";
            _trayService?.UpdateStatus(trayLine, IsMonitoring);

            string logSummary = FormatActivityLogSummary(headline, details, state, hoverTooltip);
            Log(logSummary, deduplicateConsecutive: true, writeToFile: false);
        }

        internal static string FormatActivityLogSummary(string headline, string details, string state, string hoverTooltip)
        {
            var parts = new List<string>(4);
            if (!string.IsNullOrWhiteSpace(headline))
                parts.Add(headline.Trim());
            if (!string.IsNullOrWhiteSpace(details))
                parts.Add(details.Trim());
            if (!string.IsNullOrWhiteSpace(state))
                parts.Add(state.Trim());
            if (!string.IsNullOrWhiteSpace(hoverTooltip))
                parts.Add($"Hover: {hoverTooltip.Trim()}");

            return string.Join(" | ", parts);
        }

        private static string UpdatePreviewButton(Button btn, (string Label, string Url)? config)
        {
            if (config.HasValue)
            {
                btn.Content = $"{config.Value.Label} ↗";
                btn.ToolTip = config.Value.Url;
                btn.Visibility = Visibility.Visible;
                return config.Value.Url;
            }

            btn.Visibility = Visibility.Collapsed;
            return "";
        }

        private void StartPreviewTimer(DateTime sessionStartUtc)
        {
            _activeSessionStartUtc = sessionStartUtc;
            PreviewTimerPanel.Visibility = Visibility.Visible;
            UpdateElapsedTimerDisplay();
            if (IsVisible && !_elapsedUiTimer.IsEnabled)
                _elapsedUiTimer.Start();
        }

        private void StopPreviewTimer()
        {
            _activeSessionStartUtc = null;
            _elapsedUiTimer.Stop();
            PreviewTimerPanel.Visibility = Visibility.Collapsed;
        }

        private void UpdateElapsedTimerDisplay()
        {
            if (_activeSessionStartUtc == null || !IsVisible)
                return;

            TimeSpan elapsed = DateTime.UtcNow - _activeSessionStartUtc.Value;
            if (elapsed < TimeSpan.Zero)
                elapsed = TimeSpan.Zero;

            PreviewElapsedText.Text = elapsed.TotalHours >= 1
                ? $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
                : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        }

        private async void TestLocalGameBtn_Click(object sender, RoutedEventArgs e)
        {
            await RunUiActionSafeAsync(async () =>
            {
                SaveUiToSettings();
                if (LocalGamesCombo.SelectedItem is not ComboBoxItem item || item.Tag is not CachedTitleRecord rec)
                {
                    MessageBox.Show("Select a game from the cached games dropdown first.", "No Game Selected", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                string chosenDeviceType = _settings.SelectedDevice == "Auto" ? "Scarlett" : _settings.SelectedDevice;
                var testDevice = new XboxDevicePresence { DeviceType = chosenDeviceType };
                var testTitle = new XboxTitlePresence
                {
                    TitleId = rec.TitleId,
                    Name = rec.Name,
                    State = "Active",
                    Placement = "Full",
                    RichPresence = $"On {testDevice.FriendlyName}"
                };

                SetOnlineBadge($"Preview • {PresenceSelector.FormatShortDeviceLabel(testDevice)}", BadgeVisualState.Playing);
                // persistSession: false ensures manual test previews never overwrite real session start timers
                await ApplyPresenceSerializedAsync(testTitle, testDevice, forceDiscordResend: true, persistSession: false);
            }, "TestPreview");
        }

        private void ClearPresenceBtn_Click(object sender, RoutedEventArgs e)
        {
            _monitoringController.BumpGeneration();
            _pollCoordinator.HoldCurrentTitle();
            _discordManager.ClearPresence();
            StopPreviewTimer();
            ClearActivePresenceState();
            SetOnlineBadge("Cleared", BadgeVisualState.Idle);
            ShowPreviewStatusCard("Discord Rich Presence Cleared", "Ready", clearArtwork: true);
            FooterStatusText.Text = IsMonitoring
                ? "Cleared Discord Rich Presence — stays off until the game changes."
                : "Cleared Discord Rich Presence.";
            _trayService?.UpdateStatus("Cleared", IsMonitoring);
            Log("Cleared Discord Rich Presence manually.");
        }

        private void OpenLogBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!_logger.IsEnabled || !_logger.EnsureLogFileExists())
            {
                FooterStatusText.Text = "Diagnostic log file is not available.";
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = _logger.LogFilePath,
                    UseShellExecute = true
                });
                FooterStatusText.Text = $"Opened diagnostic log: {_logger.LogFilePath}";
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MainWindow] OpenLogBtn warning: {ex.Message}");
                FooterStatusText.Text = $"Could not open log file: {ex.Message}";
            }
        }

        private void ClearLogBtn_Click(object sender, RoutedEventArgs e)
        {
            _logEntries.Clear();
            _lastLogMessage = "";
        }

        private async void StatsSetting_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi)
                return;

            SaveUiToSettings();
            await ScheduleDebouncedActivePresenceReapplyAsync();
        }

        private void UpdateCustomButtonPanelsVisibility()
        {
            string m1 = (Button1Combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "None";
            string m2 = (Button2Combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "None";
            Button1CustomPanel.Visibility = string.Equals(m1, "Custom", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;
            Button2CustomPanel.Visibility = string.Equals(m2, "Custom", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private async void ButtonConfig_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializingUi)
                return;

            UpdateCustomButtonPanelsVisibility();
            SaveUiToSettings();
            await ScheduleDebouncedActivePresenceReapplyAsync();
        }

        private async void ButtonCustom_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi)
                return;

            SaveUiToSettings();
            await ScheduleDebouncedActivePresenceReapplyAsync();
        }

        private async Task ScheduleDebouncedActivePresenceReapplyAsync()
        {
            if (_lastActiveTitle == null || _lastActiveDevice == null)
                return;

            var prevCts = _uiDebounceCts;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ShutdownToken);
            _uiDebounceCts = cts;
            try { prevCts?.Cancel(); prevCts?.Dispose(); } catch (ObjectDisposedException) { }

            await RunUiActionSafeAsync(async () =>
            {
                await Task.Delay(180, cts.Token);
                if (cts.Token.IsCancellationRequested || _lastActiveTitle == null || _lastActiveDevice == null)
                    return;

                await ApplyPresenceSerializedAsync(_lastActiveTitle, _lastActiveDevice, forceDiscordResend: true, persistSession: true);
            }, "PresenceSettingUpdate");
        }

        private void HideAllPreviewButtons()
        {
            _previewButton1Url = "";
            _previewButton2Url = "";
            PreviewButton1Btn.Visibility = Visibility.Collapsed;
            PreviewButton2Btn.Visibility = Visibility.Collapsed;
        }

        private void PreviewButton1Btn_Click(object sender, RoutedEventArgs e) => OpenUrlSafe(_previewButton1Url);

        private void PreviewButton2Btn_Click(object sender, RoutedEventArgs e) => OpenUrlSafe(_previewButton2Url);

        /// <summary>
        /// Defense-in-depth URL launcher: strictly enforces http/https schemes before invoking ShellExecute.
        /// </summary>
        public static bool OpenUrlSafe(string? url)
        {
            if (!SharedHttp.IsHttpOrHttpsUri(url, out var parsed) || parsed == null)
                return false;

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = parsed.AbsoluteUri,
                    UseShellExecute = true
                });
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MainWindow] OpenUrlSafe warning: {ex.Message}");
                return false;
            }
        }

        private async void SettingsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializingUi)
                return;

            SaveUiToSettings();
            Volatile.Write(ref _effectivePollDelaySeconds, Math.Max(5, _settings.PollIntervalSeconds));

            if (IsMonitoring && (sender == AutoTriggerCombo || sender == DeviceCombo || sender == ImageSourceCombo))
            {
                await RunUiActionSafeAsync(() => RequestPollOrQueueAsync(forceDiscordResend: false), "ComboSelectionPoll");
            }
        }

        private void SettingsCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializingUi)
                return;

            SaveUiToSettings();
            if (sender == AdaptiveIdlePollingCheck && AdaptiveIdlePollingCheck.IsChecked != true)
            {
                Volatile.Write(ref _effectivePollDelaySeconds, Math.Max(5, _settings.ReadLocked(s => s.PollIntervalSeconds)));
            }
        }

        private async Task SetImageSourceCachedAsync(Image imgControl, string? url, int decodePixelWidth, CancellationToken cancellationToken)
        {
            if (!SharedHttp.IsHttpOrHttpsUri(url, out var parsed) || parsed == null)
                return;

            string normalizedUrl = parsed.AbsoluteUri;
            if (string.Equals(imgControl.Tag as string, normalizedUrl, StringComparison.OrdinalIgnoreCase))
                return;

            imgControl.Tag = normalizedUrl;
            var bmp = await _imageCache.GetOrDownloadAsync(normalizedUrl, decodePixelWidth, cancellationToken);

            if (_isClosed)
                return;

            if (bmp != null)
            {
                if (string.Equals(imgControl.Tag as string, normalizedUrl, StringComparison.OrdinalIgnoreCase))
                {
                    imgControl.Source = bmp;
                }
            }
            else if (string.Equals(imgControl.Tag as string, normalizedUrl, StringComparison.OrdinalIgnoreCase))
            {
                // Clear Tag on transient failure so the next poll retries automatically
                imgControl.Tag = null;
            }
        }

        private void Log(string message, bool deduplicateConsecutive = false, bool writeToFile = true)
        {
            if (_isClosed)
                return;

            if (deduplicateConsecutive && string.Equals(message, _lastLogMessage, StringComparison.Ordinal))
                return;

            _lastLogMessage = message;
            if (writeToFile)
                _logger.Info("UI", message);

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed)
                    return;

                string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
                _logEntries.Insert(0, line);
                while (_logEntries.Count > 120)
                {
                    _logEntries.RemoveAt(_logEntries.Count - 1);
                }
            });
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            _isClosed = true;
            _logger.Info("App", "MainWindow closing — releasing services.");

            SystemEvents.PowerModeChanged -= SystemEvents_PowerModeChanged;
            _discordManager.OnStatusChanged -= OnDiscordStatusChanged;
            _settingsService.SaveErrorOccurred -= OnSettingsSaveError;
            _monitoringController.LoopErrorOccurred -= OnMonitoringLoopError;

            _elapsedUiTimer.Stop();

            try { _uiDebounceCts?.Cancel(); _uiDebounceCts?.Dispose(); } catch (ObjectDisposedException) { }
            _monitoringController.Dispose();

            _settingsService.FlushPendingSaves();
            _trayService?.Dispose();
            _discordManager.Dispose();
            _xboxClient.Dispose();
            _artworkResolver.Dispose();
            _imageCache.Clear();
            _logger.Flush();
        }
    }
}
