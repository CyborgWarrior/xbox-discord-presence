using System;
using System.Collections.Generic;
using System.Linq;
using XboxDiscordPresence.Models;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Pure, UI-agnostic presence filtering, device selection, and adaptive poll interval logic.
    /// </summary>
    public static class PresenceSelector
    {
        public static (XboxDevicePresence? Device, XboxTitlePresence? Title, string? IgnoredMediaApp) SelectBestDeviceAndTitle(
            XboxUserPresenceResult presence,
            string selectedDeviceType,
            bool ignoreMediaApps,
            ISet<string>? excludedTitleKeys = null)
        {
            if (presence.Devices == null || presence.Devices.Count == 0)
                return (null, null, null);

            IEnumerable<XboxDevicePresence> candidateDevices = presence.Devices;
            if (!string.IsNullOrWhiteSpace(selectedDeviceType) &&
                !string.Equals(selectedDeviceType, "Auto", StringComparison.OrdinalIgnoreCase))
            {
                candidateDevices = presence.Devices.Where(d =>
                    string.Equals(d.DeviceType, selectedDeviceType, StringComparison.OrdinalIgnoreCase));
            }

            string? firstIgnoredMedia = null;

            bool IsCandidate(XboxTitlePresence t) =>
                !string.IsNullOrWhiteSpace(t.Name) &&
                !IsDashboardTitle(t.Name) &&
                excludedTitleKeys?.Contains(TitleKey(t)) != true;

            bool IsForeground(XboxTitlePresence t) =>
                string.Equals(t.State, "Active", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(t.Placement, "Background", StringComparison.OrdinalIgnoreCase);

            // A foreground game on any device beats a background app on an earlier one
            foreach (var device in candidateDevices)
            {
                var foreground = device.Titles.FirstOrDefault(t =>
                    IsCandidate(t) && IsForeground(t) &&
                    !(ignoreMediaApps && ArtworkResolverService.IsMediaOrUtilityApp(t.Name)));
                if (foreground != null)
                    return (device, foreground, null);
            }

            foreach (var device in candidateDevices)
            {
                var activeGame = device.Titles.FirstOrDefault(t => IsCandidate(t) && IsForeground(t))
                                 ?? device.Titles.FirstOrDefault(IsCandidate);

                if (activeGame != null)
                {
                    if (ignoreMediaApps && ArtworkResolverService.IsMediaOrUtilityApp(activeGame.Name))
                    {
                        firstIgnoredMedia ??= activeGame.Name;
                        continue;
                    }
                    return (device, activeGame, null);
                }
            }

            return (null, null, firstIgnoredMedia);
        }

        public static string TitleKey(XboxTitlePresence title) =>
            string.IsNullOrWhiteSpace(title.TitleId) ? title.Name : title.TitleId;

        public static bool IsDashboardTitle(string name)
        {
            return string.Equals(name, "Home", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Xbox 360 Dashboard", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Xbox Dashboard", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Xbox App", StringComparison.OrdinalIgnoreCase) ||
                   // The Xbox app on Windows reports a placeholder title literally named "Online"
                   string.Equals(name, "Online", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Settings", StringComparison.OrdinalIgnoreCase);
        }

        public static bool MatchesAutoTriggerFilter(XboxTitlePresence title, string filter)
        {
            if (string.IsNullOrWhiteSpace(filter) || string.Equals(filter, "All", StringComparison.OrdinalIgnoreCase))
                return true;

            return string.Equals(title.TitleId, filter, StringComparison.OrdinalIgnoreCase);
        }

        public static int ComputeAdaptivePollDelaySeconds(
            int configuredIntervalSeconds,
            bool adaptiveIdlePolling,
            bool hasActiveBroadcast,
            bool isOnlineOnDashboard,
            bool isPausedByFilter)
        {
            int baseInterval = Math.Max(5, configuredIntervalSeconds);
            if (!adaptiveIdlePolling || hasActiveBroadcast)
                return baseInterval;

            if (isPausedByFilter || isOnlineOnDashboard)
                return Math.Max(baseInterval, 15);

            return Math.Max(baseInterval, 30);
        }

        public static string FormatShortDeviceLabel(XboxDevicePresence device) => device.DeviceType switch
        {
            "Scarlett" => "Series X|S",
            "WindowsOneCore" or "PC" => "PC",
            "Web" => "Cloud",
            _ => device.FriendlyName
        };

        public static string FormatDeviceBadgeShortCode(string deviceType) => deviceType switch
        {
            "Scarlett" => "X|S",
            "XboxOne" => "X1",
            "Xbox360" => "360",
            "WindowsOneCore" or "PC" => "PC",
            _ => "X"
        };

        /// <summary>
        /// Determines whether the watcher loop should automatically start after a successful Xbox sign-in.
        /// </summary>
        public static bool ShouldStartMonitoringAfterSignIn(
            bool isCurrentlyMonitoring,
            bool wasMonitoringBeforeSignOut,
            bool quietModeEnabled)
        {
            return !isCurrentlyMonitoring && (wasMonitoringBeforeSignOut || quietModeEnabled);
        }

        /// <summary>
        /// Determines whether a poll cycle should continue to local PC game detection even when cloud
        /// Xbox Live authentication is expired, unavailable, or signed out.
        /// </summary>
        public static bool ShouldAttemptLocalPcDetection(
            bool hasCloudGame,
            bool enableLocalPcDetection,
            bool isTransientCloudOutage)
        {
            // Keep existing cloud presence untouched during brief transient outages;
            // otherwise always allow local PC Xbox/Game Pass detection when enabled (including InvalidGrant / 401 / NotSignedIn).
            return !hasCloudGame && enableLocalPcDetection && !isTransientCloudOutage;
        }
    }
}
