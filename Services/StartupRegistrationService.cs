using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Manages HKCU\...\Run Windows startup registration safely by checking read-only first
    /// and only opening a writable registry handle when an actual change is required.
    /// </summary>
    public static class StartupRegistrationService
    {
        private const string WindowsRunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string WindowsRunValueName = "XboxRichPresenceLocal";

        public static void Apply(bool enable, bool startMinimized)
        {
            try
            {
                string? desiredValue = null;
                if (enable)
                {
                    string exePath = Environment.ProcessPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "xbox-discord-presence.exe");
                    if (!File.Exists(exePath))
                        return;

                    string launchArg = startMinimized ? " --minimized" : "";
                    desiredValue = $"\"{exePath}\"{launchArg}";
                }

                // Read-only check first so launching with StartWithWindows=false never opens a writable Run key handle
                string? currentValue;
                using (var readKey = Registry.CurrentUser.OpenSubKey(WindowsRunRegistryKey, writable: false))
                {
                    currentValue = readKey?.GetValue(WindowsRunValueName) as string;
                }

                if (string.Equals(currentValue, desiredValue, StringComparison.Ordinal))
                    return;

                using var writeKey = Registry.CurrentUser.OpenSubKey(WindowsRunRegistryKey, writable: true);
                if (writeKey == null)
                    return;

                if (desiredValue != null)
                {
                    writeKey.SetValue(WindowsRunValueName, desiredValue);
                }
                else
                {
                    writeKey.DeleteValue(WindowsRunValueName, throwOnMissingValue: false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[StartupRegistrationService] Registry update warning: {ex.Message}");
            }
        }
    }
}
