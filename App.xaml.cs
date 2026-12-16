using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using XboxDiscordPresence.Models;
using XboxDiscordPresence.Services;

namespace XboxDiscordPresence
{
    public partial class App : Application
    {
        private SingleInstanceService? _singleInstance;
        private MainWindow? _mainWindow;
        private bool _isSelfTestMode;

        static App()
        {
            // Set before WPF's media/graphics layer initializes to minimize GPU/D3D shader overhead
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }

        protected override async void OnStartup(StartupEventArgs e)
        {
            DispatcherUnhandledException += (_, exArgs) =>
            {
                LogFatal(exArgs.Exception);

                // Never swallow fatal memory/startup corruption; let the process exit cleanly after logging
                bool isFatal = exArgs.Exception is OutOfMemoryException || _mainWindow == null;
                if (!isFatal)
                {
                    if (_mainWindow?.IsVisible == true)
                    {
                        MessageBox.Show(
                            $"Unexpected error:\n{exArgs.Exception.Message}",
                            "Xbox Discord Presence Error",
                            MessageBoxButton.OK,
                            MessageBoxImage.Error);
                    }
                    exArgs.Handled = true;
                }
            };

            AppDomain.CurrentDomain.UnhandledException += (_, exArgs) =>
            {
                if (exArgs.ExceptionObject is Exception ex)
                    LogFatal(ex);
            };

            TaskScheduler.UnobservedTaskException += (_, exArgs) =>
            {
                LogFatal(exArgs.Exception);
                exArgs.SetObserved();
            };

            base.OnStartup(e);

            try
            {
                if (e.Args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
                {
                    _isSelfTestMode = true;
                    int exitCode = RunOfflineSelfTest();
                    // The generated Main() discards Application.Run()'s return value
                    Environment.ExitCode = exitCode;
                    Shutdown(exitCode);
                    return;
                }

                _singleInstance = new SingleInstanceService();
                bool isPrimary = _singleInstance.TryAcquirePrimaryInstance(() =>
                {
                    Dispatcher.BeginInvoke(() => _mainWindow?.RestoreFromTray());
                });

                if (!isPrimary)
                {
                    Shutdown(0);
                    return;
                }

                bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
                DiagnosticLogger.Shared.Info(
                    "App",
                    $"Starting XboxDiscordPresence (PID={Environment.ProcessId}, .NET={Environment.Version}, StartMinimized={startMinimized}, Log='{DiagnosticLogger.Shared.LogFilePath}')");
                _mainWindow = new MainWindow(startMinimized);
                MainWindow = _mainWindow;
                if (!startMinimized)
                {
                    _mainWindow.Show();
                }
                else
                {
                    // Initialize hidden in system tray cleanly on Windows Startup (zero window flash)
                    _mainWindow.ShowInTaskbar = false;
                    _mainWindow.Opacity = 0;
                    _mainWindow.Show();
                    _mainWindow.Hide();
                    _mainWindow.Opacity = 1;
                }
            }
            catch (Exception ex)
            {
                LogFatal(ex);
                MessageBox.Show($"Startup failed:\n{ex.Message}", "Xbox Discord Presence Error", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // _mainWindow is null in a second instance, which must not write to the running app's log
            if (!_isSelfTestMode && _mainWindow != null)
            {
                DiagnosticLogger.Shared.Info("App", $"Application exiting (ExitCode={e.ApplicationExitCode}).");
                DiagnosticLogger.Shared.Dispose();
            }
            _singleInstance?.Dispose();
            base.OnExit(e);
        }

        private static void LogFatal(Exception ex)
        {
            try
            {
                DiagnosticLogger.Shared.Error("Fatal", "Unhandled exception", ex);
                DiagnosticLogger.Shared.Flush();
            }
            catch (Exception logEx)
            {
                Debug.WriteLine($"[App] DiagnosticLogger fatal write failed: {logEx.Message}");
            }

            try
            {
                string dir = SettingsService.ResolveWritableDataDirectory();
                // Same redaction as xbox_rpc.log, applied per line so the stack trace stays readable
                string detail = string.Join('\n', ex.ToString().Split('\n').Select(DiagnosticLogger.SanitizeMessage));
                File.WriteAllText(Path.Combine(dir, "last_error.log"), $"[{DateTime.Now:o}]\n{detail}\n");
            }
            catch (Exception logEx)
            {
                Debug.WriteLine($"[App] LogFatal write failed: {logEx.Message}");
            }
        }

        /// <summary>
        /// Fast, deterministic offline smoke test verifying XAML/theme loading, parsers, UTF-8 byte safety,
        /// and DPAPI round-trip without touching live network APIs or real user settings.
        /// </summary>
        private static int RunOfflineSelfTest()
        {
            try
            {
                Console.WriteLine("=== Xbox Discord Presence Offline Smoke Test ===");

                // 1. Presence parser
                string samplePresenceJson = @"{
                    ""xuid"": ""0000000000000000"",
                    ""state"": ""Online"",
                    ""devices"": [
                        {
                            ""type"": ""Scarlett"",
                            ""titles"": [
                                {
                                    ""id"": ""2035456122"",
                                    ""name"": ""Grand Theft Auto VI"",
                                    ""placement"": ""Full"",
                                    ""state"": ""Active"",
                                    ""activity"": { ""richPresence"": ""Story Mode"" }
                                }
                            ]
                        }
                    ]
                }";
                var parsedPresence = XboxLiveDirectClient.ParsePresenceJson(samplePresenceJson);
                if (parsedPresence.Devices.Count != 1 || parsedPresence.Devices[0].Titles[0].RichPresence != "Story Mode")
                    throw new InvalidOperationException("Presence JSON parser failed.");
                Console.WriteLine($"[1/5] Presence Parser OK ({parsedPresence.Devices[0].FriendlyName} / {parsedPresence.Devices[0].Titles[0].Name})");

                // 2. Hero stats parser (string Ordinal + MinutesPlayed)
                string sampleStatsJson = @"{
                    ""groups"": [{
                        ""name"": ""Hero"",
                        ""statlistscollection"": [{
                            ""stats"": [{
                                ""name"": ""HeroStat1"",
                                ""value"": ""49.5"",
                                ""groupproperties"": { ""Ordinal"": ""1"", ""DisplayName"": ""Story Completed"", ""DisplayFormat"": ""Percentage"" }
                            }]
                        }]
                    }],
                    ""statlistscollection"": [{
                        ""stats"": [{ ""name"": ""MinutesPlayed"", ""value"": ""4380"" }]
                    }]
                }";
                var parsedStats = new XboxGameLiveStats();
                XboxLiveDirectClient.ParseUserStatsBatchJson(sampleStatsJson, parsedStats);
                if (parsedStats.HeroStats.Count != 1 || parsedStats.HeroStats[0].FormatCompact() != "Story 49.5%" || parsedStats.MinutesPlayed != 4380)
                    throw new InvalidOperationException("Hero stats parser failed.");
                Console.WriteLine($"[2/5] Hero Stats Parser OK ('{parsedStats.HeroStats[0].FormatCompact()}', '{parsedStats.FormatHoursPlayed()}')");

                // 3. UTF-8 byte-limit truncation safety (emojis + bullets)
                string emojiLabel = "🎮 Watch Live on Twitch Stream!!";
                string truncated = DiscordPresenceManager.TruncateUtf8Bytes(emojiLabel, 32, appendEllipsis: false);
                if (System.Text.Encoding.UTF8.GetByteCount(truncated) > 32)
                    throw new InvalidOperationException("UTF-8 button truncation exceeded 32 bytes.");
                Console.WriteLine($"[3/5] UTF-8 Byte Truncation OK ({System.Text.Encoding.UTF8.GetByteCount(truncated)} bytes)");

                // 4. DPAPI v2 encrypt/decrypt round-trip
                string protectedSecret = SettingsService.ProtectSecret("smoke-test-token-value");
                string roundTripped = SettingsService.UnprotectSecret(protectedSecret);
                if (!protectedSecret.StartsWith("dpapi2:", StringComparison.Ordinal) || roundTripped != "smoke-test-token-value")
                    throw new InvalidOperationException("DPAPI v2 round-trip failed.");
                Console.WriteLine("[4/5] DPAPI v2 Encryption OK");

                // 5. MainWindow + shared DarkTheme XAML construction & clean teardown (disk-silent logger)
                var testWin = new MainWindow(startMinimizedToTray: false, logger: DiagnosticLogger.CreateNull());
                testWin.Close();
                Console.WriteLine("[5/5] MainWindow XAML & Shared DarkTheme verified cleanly.");
                Console.WriteLine("=== ALL OFFLINE SMOKE TESTS PASSED ===");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"SELF-TEST FAILED: {ex}");
                return 1;
            }
        }
    }
}
