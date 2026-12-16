using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using XboxDiscordPresence.Services;
using Xunit;

namespace XboxDiscordPresence.Tests
{
    /// <summary>
    /// Renders docs/preview.png from the real MainWindow layout at 2x resolution, filled with sample data (cover art: docs/sample-cover.png).
    /// It never shows the window, so no real account, settings, Xbox cache or Discord connection is read.
    /// Does nothing unless the XRPC_SCREENSHOT environment variable is set:
    ///   $env:XRPC_SCREENSHOT=1; dotnet test Tests/xbox-discord-presence.Tests/xbox-discord-presence.Tests.csproj --filter ScreenshotGenerator
    /// </summary>
    public sealed class ScreenshotGenerator
    {
        private const int Width = 1120;
        private const int Height = 740;
        private const int Scale = 2;

        [Fact]
        public void RenderReadmeScreenshot()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("XRPC_SCREENSHOT")))
                return;

            string outputPath = Path.Combine(FindRepositoryRoot(), "docs", "preview.png");
            Exception? staError = null;

            var staThread = new Thread(() =>
            {
                try
                {
                    Render(outputPath);
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
            });

            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            Assert.True(staThread.Join(TimeSpan.FromSeconds(30)), "Screenshot thread timed out.");
            if (staError != null)
                throw new Exception("Screenshot rendering failed.", staError);
        }

        private static string FindRepositoryRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "xbox-discord-presence.csproj")))
                    return dir.FullName;
            }
            throw new DirectoryNotFoundException("Could not find xbox-discord-presence.csproj above the test output folder.");
        }

        private static void Render(string outputPath)
        {
            if (Application.Current == null)
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/xbox-discord-presence;component/Themes/DarkTheme.xaml", UriKind.Absolute)
                });
            }

            string tempSettings = Path.Combine(Path.GetTempPath(), $"XboxRpcShot_{Guid.NewGuid():N}.json");
            var win = new MainWindow(
                startMinimizedToTray: false,
                logger: DiagnosticLogger.CreateNull(),
                settingsService: new SettingsService(tempSettings));

            FillWithSampleData(win, Path.Combine(Path.GetDirectoryName(outputPath)!, "sample-cover.png"));

            // Lay the window's content out off screen. The window is never shown, so Loaded never runs.
            var content = (UIElement)win.Content;
            win.Content = null;
            var host = new Border
            {
                Width = Width,
                Height = Height,
                Background = win.Background,
                UseLayoutRounding = true,
                Child = content
            };
            TextElement.SetForeground(host, win.Foreground);

            var size = new Size(Width, Height);
            for (int pass = 0; pass < 2; pass++)
            {
                host.Measure(size);
                host.Arrange(new Rect(size));
                host.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            }

            var bitmap = new RenderTargetBitmap(Width * Scale, Height * Scale, 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
            bitmap.Render(host);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            // Keep the previous picture once (*.bak is git-ignored)
            if (File.Exists(outputPath) && !File.Exists(outputPath + ".bak"))
                File.Copy(outputPath, outputPath + ".bak");
            using (var stream = File.Create(outputPath))
                encoder.Save(stream);

            win.Close();
        }

        private static void FillWithSampleData(MainWindow win, string coverPath)
        {
            var cover = new BitmapImage(new Uri(coverPath));
            Brush green = Solid("#4ADE80");
            Brush greenBackground = Solid("#14532D");

            // Header
            win.AuthPillBorder.Background = greenBackground;
            win.AuthStatusDot.Fill = green;
            win.AuthStatusTitle.Text = "Xbox: XboxPlayer";
            win.AuthStatusTitle.Foreground = green;
            win.AuthStatusSubtitle.Text = "Direct Xbox Live API • Encrypted local tokens • Auto-refresh active";
            win.DiscordPillBorder.Background = Solid("#1E2246");
            win.DiscordStatusDot.Fill = green;
            win.DiscordStatusText.Text = "Discord: XboxPlayer";
            win.DiscordStatusText.Foreground = Solid("#A5B4FC");
            win.StartStopBtn.Content = "⏹  Stop";
            win.StartStopBtn.Background = Solid("#DC2626");
            win.XboxSignInBtn.Content = "Reconnect Account";

            win.PollIntervalCombo.SelectedIndex = 0;

            // Profile and Discord preview card
            win.GamerpicImage.Source = new BitmapImage(new Uri("pack://application:,,,/xbox-discord-presence;component/app_logo.png"));
            win.ProfileGamertagText.Text = "XboxPlayer";
            win.ProfileSubText.Text = "42,850 G Gamerscore • Direct Xbox Live";
            win.OnlineBadge.Background = greenBackground;
            win.OnlineStatusDot.Fill = green;
            win.OnlineBadgeText.Text = "Playing on Series X|S";
            win.OnlineBadgeText.Foreground = green;
            win.PreviewCardBorder.BorderBrush = Solid("#22543D");
            win.HeroBackgroundImage.Source = cover;
            win.GameIconImage.Source = cover;
            win.PreviewGameTitleText.Text = "Grand Theft Auto VI";
            win.PreviewDetailsText.Text = "In a Mission in Vice City";
            win.PreviewTimerPanel.Visibility = Visibility.Visible;
            win.PreviewElapsedText.Text = "01:42:18";
            win.PreviewTooltipChip.Visibility = Visibility.Visible;
            win.PreviewHoverTooltipText.Text = "Hover Cover Art: Story 47.5% • 60.2h played • 320/1000G (14🏆)";
            win.PreviewButton1Btn.Content = "View on Xbox Store ↗";
            win.PreviewButton1Btn.Visibility = Visibility.Visible;
            win.PreviewButton2Btn.Content = "Xbox Profile ↗";
            win.PreviewButton2Btn.Visibility = Visibility.Visible;

            // Log and footer
            win.PollCounterText.Text = "Polls: 18";
            win.ActivityLogList.ItemsSource = new[]
            {
                "[21:42:10] Grand Theft Auto VI | In a Mission in Vice City | Hover: Story 47.5% • 60.2h played • 320/1000G (14🏆)",
                "[21:38:05] Watcher started (Interval: 5s, Filter: All).",
                "[21:38:04] Loaded Xbox profile for XboxPlayer (42,850 G).",
                "[21:38:03] Synced local Xbox App cache (18 titles, Gamertag: XboxPlayer)."
            };
            win.FooterStatusText.Text = "Live on Discord • Grand Theft Auto VI (Xbox Series X|S)";
            win.FooterMetaText.Text = "Artwork: Microsoft Store Official API • Discord App: 123456789012345678";
        }

        private static SolidColorBrush Solid(string hex) => new((Color)ColorConverter.ConvertFromString(hex));
    }
}
