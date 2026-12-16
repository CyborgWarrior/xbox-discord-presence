using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using XboxDiscordPresence.Models;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Reads the local Windows Xbox App (Microsoft.GamingApp) SQLite cache (AsyncCache.db) in read-only,
    /// non-pooled mode and detects locally running Xbox / PC Game Pass games via lightweight Win32
    /// EnumWindows + QueryFullProcessImageNameW with zero Process.GetProcesses() overhead.
    /// </summary>
    public class LocalXboxAppReader
    {
        private const uint ProcessQueryLimitedInformation = 0x1000;

        private static readonly Regex GamertagRegex = new(@"gamertag=([^&]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "explorer", "XboxPcApp", "XboxPcAppFT", "GameBar", "GameBarFTServer",
            "Discord", "chrome", "msedge", "firefox", "brave", "opera", "vivaldi",
            "arc", "waterfox", "zen", "devenv", "Code", "pwsh", "powershell", "cmd",
            "notepad", "notepad++", "vlc", "wmplayer", "WinStore.App", "CalculatorApp",
            "Photos", "Microsoft.Photos", "Spotify", "Slack", "ms-teams", "obs64", "obs32",
            "ShareX", "TextInputHost", "ApplicationFrameHost", "SystemSettings",
            "xbox-discord-presence", "XboxRichPresence", "steamwebhelper", "steam", "EpicGamesLauncher", "Taskmgr",
            "WindowsTerminal", "ShellExperienceHost", "SearchHost", "StartMenuExperienceHost"
        };

        private readonly object _cacheLock = new();
        private LocalXboxCacheSummary? _cachedSummary;
        private DateTime _lastCacheReadUtc = DateTime.MinValue;

        public static string GetXboxAppAsyncCachePath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string packagesDir = Path.Combine(localAppData, "Packages");
            if (!Directory.Exists(packagesDir))
                return "";

            string defaultPath = Path.Combine(packagesDir, "Microsoft.GamingApp_8wekyb3d8bbwe", "LocalState", "AsyncCache.db");
            if (File.Exists(defaultPath))
                return defaultPath;

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(packagesDir, "Microsoft.GamingApp*"))
                {
                    string candidate = Path.Combine(dir, "LocalState", "AsyncCache.db");
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LocalXboxAppReader] Directory scan warning: {ex.Message}");
            }

            return "";
        }

        public LocalXboxCacheSummary ReadLocalXboxCache(bool forceRefresh = false)
        {
            lock (_cacheLock)
            {
                if (!forceRefresh && _cachedSummary != null && (DateTime.UtcNow - _lastCacheReadUtc).TotalMinutes < 5)
                {
                    return _cachedSummary;
                }

                var summary = new LocalXboxCacheSummary();
                string dbPath = GetXboxAppAsyncCachePath();
                if (string.IsNullOrEmpty(dbPath) || !File.Exists(dbPath))
                {
                    summary.FoundDatabase = false;
                    _cachedSummary = summary;
                    _lastCacheReadUtc = DateTime.UtcNow;
                    return summary;
                }

                summary.FoundDatabase = true;

                try
                {
                    // Pooling=false ensures the SQLite file handle to Microsoft.GamingApp's AsyncCache.db
                    // is closed immediately on Dispose() instead of remaining locked in the connection pool.
                    var connString = new SqliteConnectionStringBuilder
                    {
                        DataSource = dbPath,
                        Mode = SqliteOpenMode.ReadOnly,
                        Cache = SqliteCacheMode.Private,
                        Pooling = false,
                        DefaultTimeout = 2
                    }.ToString();

                    using var conn = new SqliteConnection(connString);
                    conn.Open();

                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT key, value FROM AsyncCache
                        WHERE key LIKE 'titleInfo_%'
                           OR key LIKE 'achievements_%'
                           OR key LIKE 'userStats_%'
                           OR key LIKE '%gamertag=%'";

                    var xuidCounts = new Dictionary<string, int>();

                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        string key = reader.IsDBNull(0) ? "" : reader.GetString(0);
                        if (string.IsNullOrEmpty(key))
                            continue;

                        if (string.IsNullOrEmpty(summary.DetectedGamertag) && key.Contains("gamertag=", StringComparison.OrdinalIgnoreCase))
                        {
                            var match = GamertagRegex.Match(key);
                            if (match.Success)
                            {
                                summary.DetectedGamertag = Uri.UnescapeDataString(match.Groups[1].Value);
                            }
                        }

                        if (key.StartsWith("titleInfo_", StringComparison.OrdinalIgnoreCase))
                        {
                            var parts = key.Split('_');
                            if (parts.Length >= 3)
                            {
                                string xuid = parts[1];
                                string titleId = parts[2];
                                if (xuid.Length >= 15 && xuid.All(char.IsDigit))
                                    xuidCounts[xuid] = xuidCounts.GetValueOrDefault(xuid) + 1;

                                string val = reader.IsDBNull(1) ? "" : reader.GetString(1);
                                ParseTitleInfoRecord(val, titleId, summary);
                            }
                        }
                        else if (key.StartsWith("achievements_", StringComparison.OrdinalIgnoreCase) ||
                                 key.StartsWith("userStats_", StringComparison.OrdinalIgnoreCase))
                        {
                            var parts = key.Split('_');
                            if (parts.Length >= 3)
                            {
                                string xuid = parts[1];
                                if (xuid.Length >= 15 && xuid.All(char.IsDigit))
                                    xuidCounts[xuid] = xuidCounts.GetValueOrDefault(xuid) + 1;
                            }
                        }
                    }

                    if (xuidCounts.Count > 0)
                    {
                        summary.DetectedXuid = xuidCounts.OrderByDescending(kv => kv.Value).First().Key;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[LocalXboxAppReader] Warning reading AsyncCache.db: {ex.Message}");
                }

                _cachedSummary = summary;
                _lastCacheReadUtc = DateTime.UtcNow;
                return summary;
            }
        }

        private static void ParseTitleInfoRecord(string jsonValue, string fallbackTitleId, LocalXboxCacheSummary summary)
        {
            if (string.IsNullOrWhiteSpace(jsonValue))
                return;

            try
            {
                using var doc = JsonDocument.Parse(jsonValue);
                var root = doc.RootElement;
                string name = root.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? "") : "";
                string displayImage = root.TryGetProperty("displayImage", out var imgProp) ? (imgProp.GetString() ?? "") : "";
                string titleId = root.TryGetProperty("titleId", out var tProp) ? (tProp.GetString() ?? fallbackTitleId) : fallbackTitleId;

                if (!string.IsNullOrWhiteSpace(displayImage))
                {
                    displayImage = ArtworkResolverService.NormalizeHttpsUrl(displayImage);
                }

                if (!string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(displayImage))
                {
                    var record = new CachedTitleRecord
                    {
                        TitleId = titleId,
                        Name = name,
                        DisplayImageUrl = displayImage
                    };

                    if (!string.IsNullOrWhiteSpace(titleId))
                        summary.TitlesById[titleId] = record;

                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        summary.TitlesByName[CleanTitleName(name)] = record;
                        summary.TitlesByName[name] = record;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LocalXboxAppReader] Malformed titleInfo row: {ex.Message}");
            }
        }

        /// <summary>
        /// Scans visible top-level desktop windows using lightweight Win32 EnumWindows + QueryFullProcessImageNameW
        /// (~10-25 windows instead of 350+ background processes) to detect locally running Xbox / PC Game Pass games.
        /// </summary>
        public XboxTitlePresence? DetectRunningLocalXboxGame()
        {
            var summary = ReadLocalXboxCache();
            XboxTitlePresence? detected = null;
            var seenPids = new HashSet<uint>();
            var titleBuf = new StringBuilder(256);

            try
            {
                EnumWindows((hwnd, lParam) =>
                {
                    if (detected != null)
                        return false;

                    if (!IsWindowVisible(hwnd))
                        return true;

                    int titleLen = GetWindowTextLength(hwnd);
                    if (titleLen <= 0)
                        return true;

                    _ = GetWindowThreadProcessId(hwnd, out uint pid);
                    if (pid == 0 || !seenPids.Add(pid))
                        return true;

                    titleBuf.Clear();
                    if (titleBuf.Capacity <= titleLen)
                        titleBuf.EnsureCapacity(titleLen + 1);
                    if (GetWindowText(hwnd, titleBuf, titleBuf.Capacity) <= 0)
                        return true;

                    string winTitle = titleBuf.ToString().Trim();
                    if (string.IsNullOrWhiteSpace(winTitle))
                        return true;

                    if (!TryQueryProcessInfo(pid, out string? exePath, out DateTime? startUtc))
                        return true;

                    var matched = TryMatchLocalWindowCandidate(winTitle, exePath, startUtc, summary);
                    if (matched != null)
                    {
                        detected = matched;
                        return false;
                    }

                    return true;
                }, IntPtr.Zero);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LocalXboxAppReader] Local game scan warning: {ex.Message}");
            }

            return detected;
        }

        /// <summary>
        /// Evaluates a single visible top-level window + executable path pair against the local Xbox App cache
        /// and verified GDK/XboxGames paths. Always verifies process identity before matching cached titles
        /// so browsers, Notepad, Microsoft Store, and OS utilities with game-like titles are never misclassified.
        /// </summary>
        public static XboxTitlePresence? TryMatchLocalWindowCandidate(
            string? winTitle,
            string? exePath,
            DateTime? startUtc,
            LocalXboxCacheSummary summary,
            Func<string, bool>? fileExists = null)
        {
            if (string.IsNullOrWhiteSpace(winTitle) || string.IsNullOrWhiteSpace(exePath))
                return null;

            string procName = Path.GetFileNameWithoutExtension(exePath);
            if (string.IsNullOrEmpty(procName) || IgnoredProcesses.Contains(procName))
                return null;

            bool isVerifiedXboxExe = IsVerifiedXboxGameExecutablePath(exePath, fileExists);
            bool isEligibleForTitleMatch = isVerifiedXboxExe || IsEligibleNonSystemGamePath(exePath, fileExists);

            // 1. Dictionary lookup against local Xbox App cached titles (ONLY for verified/eligible game executables!)
            if (isEligibleForTitleMatch)
            {
                string trimmedTitle = winTitle.Trim();
                string cleanWinTitle = CleanTitleName(trimmedTitle);
                if (summary.TitlesByName.TryGetValue(cleanWinTitle, out var rec) ||
                    summary.TitlesByName.TryGetValue(trimmedTitle, out rec))
                {
                    return new XboxTitlePresence
                    {
                        TitleId = rec.TitleId,
                        Name = rec.Name,
                        State = "Active",
                        Placement = "Full",
                        RichPresence = "On Windows",
                        SessionStartUtc = startUtc
                    };
                }
            }

            // 2. Verified Xbox PC / GDK game directory check (\XboxGames\ or \WindowsApps\ with MicrosoftGame.config)
            if (isVerifiedXboxExe)
            {
                return new XboxTitlePresence
                {
                    TitleId = "",
                    Name = winTitle.Trim(),
                    State = "Active",
                    Placement = "Full",
                    RichPresence = "On Windows",
                    SessionStartUtc = startUtc
                };
            }

            return null;
        }

        /// <summary>
        /// Determines whether an executable path is eligible for cached-title matching:
        /// rejects Windows OS binaries and unverified UWP \WindowsApps\ packages lacking MicrosoftGame.config.
        /// </summary>
        public static bool IsEligibleNonSystemGamePath(string? exePath, Func<string, bool>? fileExists = null)
        {
            if (string.IsNullOrWhiteSpace(exePath))
                return false;

            string procName = Path.GetFileNameWithoutExtension(exePath);
            if (string.IsNullOrEmpty(procName) || IgnoredProcesses.Contains(procName))
                return false;

            // Reject Windows OS binaries (System32, SysWOW64, SystemApps, WinSxS, etc.)
            if (exePath.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase))
                return false;

            // Any UWP/MSIX package under \WindowsApps\ MUST contain MicrosoftGame.config
            // so Notepad, Calculator, Microsoft Store, Photos, Spotify, etc. are never matched by title alone.
            if (exePath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
                return IsVerifiedXboxGameExecutablePath(exePath, fileExists);

            return true;
        }

        /// <summary>
        /// Verifies whether an executable path belongs to a genuine PC Xbox / Game Pass title.
        /// Accepts paths inside \XboxGames\, or inside \WindowsApps\ ONLY when a MicrosoftGame.config
        /// manifest exists in the package root (present in all Xbox GDK games, absent in Calculator/Notepad/Photos).
        /// </summary>
        public static bool IsVerifiedXboxGameExecutablePath(string? exePath, Func<string, bool>? fileExists = null)
        {
            if (string.IsNullOrWhiteSpace(exePath))
                return false;

            if (exePath.Contains(@"\XboxGames\", StringComparison.OrdinalIgnoreCase))
                return true;

            int winAppsIdx = exePath.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
            if (winAppsIdx < 0)
                return false;

            // Locate the immediate package directory: ...\WindowsApps\<PackageFolderName>\...
            int afterWinApps = winAppsIdx + @"\WindowsApps\".Length;
            int nextSlash = exePath.IndexOf('\\', afterWinApps);
            if (nextSlash <= afterWinApps)
                return false;

            string packageRoot = exePath.Substring(0, nextSlash);
            string packageName = exePath.Substring(afterWinApps, nextSlash - afterWinApps);

            if (packageName.StartsWith("Microsoft.GamingApp", StringComparison.OrdinalIgnoreCase) ||
                packageName.StartsWith("Microsoft.XboxGamingOverlay", StringComparison.OrdinalIgnoreCase) ||
                packageName.StartsWith("Microsoft.WindowsTerminal", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            Func<string, bool> exists = fileExists ?? File.Exists;
            string? exeDir = Path.GetDirectoryName(exePath);

            // GDK / PC Game Pass games place MicrosoftGame.config in the package root or Content folder
            if (exists(Path.Combine(packageRoot, "MicrosoftGame.config")))
                return true;
            if (exists(Path.Combine(packageRoot, "Content", "MicrosoftGame.config")))
                return true;
            if (!string.IsNullOrEmpty(exeDir) && exists(Path.Combine(exeDir, "MicrosoftGame.config")))
                return true;

            return false;
        }

        private static bool TryQueryProcessInfo(uint pid, out string? exePath, out DateTime? startUtc)
        {
            exePath = null;
            startUtc = null;

            IntPtr hProcess = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (hProcess == IntPtr.Zero)
                return false;

            try
            {
                uint size = 1024;
                var pathBuf = new StringBuilder((int)size);
                if (QueryFullProcessImageName(hProcess, 0, pathBuf, ref size))
                {
                    exePath = pathBuf.ToString();
                }

                if (GetProcessTimes(hProcess, out long creationFileTime, out _, out _, out _) && creationFileTime > 0)
                {
                    startUtc = DateTime.FromFileTimeUtc(creationFileTime);
                }

                return !string.IsNullOrEmpty(exePath);
            }
            finally
            {
                CloseHandle(hProcess);
            }
        }

        public static string CleanTitleName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "";
            return name
                .Replace("®", "")
                .Replace("©", "")
                .Replace("™", "")
                .Replace("?", "")
                .Trim();
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }
}
