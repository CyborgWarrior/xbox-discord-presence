using System;
using System.IO;
using System.Threading;
using System.Windows;
using XboxDiscordPresence.Models;
using XboxDiscordPresence.Services;
using Xunit;

namespace XboxDiscordPresence.Tests
{
    public class UiToggleRegressionTests : IDisposable
    {
        private readonly string _tempDir;

        public UiToggleRegressionTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"XboxRpcUiToggleTests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }

        [Fact]
        public void MainWindow_AfterInitialUiPopulation_AllExtraTogglesUpdateSettingsAndPersistToDisk()
        {
            Exception? staError = null;
            string settingsPath = Path.Combine(_tempDir, "test_settings.json");

            var staThread = new Thread(() =>
            {
                try
                {
                    if (Application.Current == null)
                    {
                        var app = new Application
                        {
                            ShutdownMode = ShutdownMode.OnExplicitShutdown
                        };
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary
                        {
                            Source = new Uri("pack://application:,,,/xbox-discord-presence;component/Themes/DarkTheme.xaml", UriKind.Absolute)
                        });
                    }

                    var settingsService = new SettingsService(settingsPath);
                    var seed = new AppSettings
                    {
                        StatShowPrimaryHeroStat = true,
                        StatShowHoursPlayed = true,
                        StatShowAchievements = false,
                        StatShowDeviceName = false,
                        StatShowExtraHeroStats = false,
                        StatShowLatestAchievement = false,
                        AdaptiveIdlePolling = true,
                        IgnoreMediaApps = false,
                        EnableLocalPcDetection = true,
                        QuietMode = true,
                        MinimizeToTray = true
                    };
                    Assert.True(settingsService.Save(seed));

                    var win = new MainWindow(
                        startMinimizedToTray: false,
                        logger: DiagnosticLogger.CreateNull(),
                        settingsService: settingsService);

                    try
                    {
                        // Simulate MainWindow_Loaded populating UI from persisted settings
                        var loaded = settingsService.Load();
                        typeof(MainWindow)
                            .GetField("_settings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                            .SetValue(win, loaded);

                        win.CompleteInitialUiPopulation();

                        // Flip every extra option toggle and verify handlers no longer short-circuit on _isInitializingUi
                        win.StatAchievementsCheck.IsChecked = true;
                        win.StatDeviceNameCheck.IsChecked = true;
                        win.StatExtraHeroCheck.IsChecked = true;
                        win.StatLatestAchievementCheck.IsChecked = true;
                        win.IgnoreMediaAppsCheck.IsChecked = true;
                        win.AdaptiveIdlePollingCheck.IsChecked = false;
                        win.LocalPcDetectCheck.IsChecked = false;
                        win.QuietModeCheck.IsChecked = false;

                        settingsService.FlushPendingSaves(3000);

                        AppSettings persisted = settingsService.Load();
                        Assert.True(persisted.StatShowAchievements);
                        Assert.True(persisted.StatShowDeviceName);
                        Assert.True(persisted.StatShowExtraHeroStats);
                        Assert.True(persisted.StatShowLatestAchievement);
                        Assert.True(persisted.IgnoreMediaApps);
                        Assert.False(persisted.AdaptiveIdlePolling);
                        Assert.False(persisted.EnableLocalPcDetection);
                        Assert.False(persisted.QuietMode);
                    }
                    finally
                    {
                        win.Close();
                    }
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
            });

            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            Assert.True(staThread.Join(TimeSpan.FromSeconds(15)), "STA UI test thread timed out.");
            if (staError != null)
                throw new Exception("STA UI test failed.", staError);
        }
    }
}
