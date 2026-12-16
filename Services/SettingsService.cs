using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XboxDiscordPresence.Models;

namespace XboxDiscordPresence.Services
{
    public class SettingsService
    {
        private const string LegacyDpapiPrefix = "dpapi:";
        private const string DpapiV2Prefix = "dpapi2:";
        private const string SettingsFileName = "xbox_rpc_settings.json";

        // App-specific DPAPI optional entropy (adds defense-in-depth over bare CurrentUser DPAPI)
        private static readonly byte[] DpapiV2Entropy = Encoding.UTF8.GetBytes("XboxRichPresenceLocal.DPAPI.v2::9F7C2B14");

        private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

        private readonly string _settingsFilePath;
        private readonly Func<byte[], byte[]?, byte[]> _dpapiProtect;
        private readonly Func<byte[], byte[]?, byte[]> _dpapiUnprotect;
        private readonly object _saveLock = new();
        private readonly object _queueLock = new();
        private AppSettings? _pendingAsyncSnapshot;
        private long _pendingSnapshotVersion;
        private long _lastPersistedVersion;
        private Task _activeSaveTask = Task.CompletedTask;
        private bool _saveWriterRunning; // guarded by _queueLock

        public string SettingsFilePath => _settingsFilePath;
        public string? LastLoadWarning { get; private set; }
        public string? LastSaveError { get; private set; }

        public event Action<string>? SaveErrorOccurred;

        public SettingsService(string? customSettingsPath = null)
            : this(customSettingsPath, dpapiProtect: null, dpapiUnprotect: null)
        {
        }

        internal SettingsService(
            string? customSettingsPath,
            Func<byte[], byte[]?, byte[]>? dpapiProtect,
            Func<byte[], byte[]?, byte[]>? dpapiUnprotect)
        {
            _settingsFilePath = !string.IsNullOrWhiteSpace(customSettingsPath)
                ? customSettingsPath
                : ResolveWritableSettingsPath();
            _dpapiProtect = dpapiProtect ?? DpapiProtect;
            _dpapiUnprotect = dpapiUnprotect ?? DpapiUnprotect;
        }

        public static string GetAppDataDirectory()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "XboxRichPresenceLocal");
        }

        public static string ResolveWritableDataDirectory()
        {
            string exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppDomain.CurrentDomain.BaseDirectory;
            if (IsDirectoryWritable(exeDir))
                return exeDir;

            string fallbackDir = GetAppDataDirectory();
            try { Directory.CreateDirectory(fallbackDir); } catch (Exception ex) { Debug.WriteLine($"[SettingsService] CreateDirectory warning: {ex.Message}"); }
            return fallbackDir;
        }

        private static string ResolveWritableSettingsPath()
        {
            string exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppDomain.CurrentDomain.BaseDirectory;
            string portablePath = Path.Combine(exeDir, SettingsFileName);
            string appDataDir = GetAppDataDirectory();
            string appDataPath = Path.Combine(appDataDir, SettingsFileName);

            // Prefer portable path next to the exe when that folder is writable
            if (IsDirectoryWritable(exeDir))
            {
                // If user previously ran from Program Files (settings in AppData) and later moved the exe, prefer existing file
                if (!File.Exists(portablePath) && File.Exists(appDataPath))
                    return appDataPath;
                return portablePath;
            }

            // Read-only install directory (e.g. C:\Program Files): fall back cleanly to %LocalAppData%
            try { Directory.CreateDirectory(appDataDir); } catch (Exception ex) { Debug.WriteLine($"[SettingsService] AppData mkdir warning: {ex.Message}"); }
            return appDataPath;
        }

        private static bool IsDirectoryWritable(string dirPath)
        {
            if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
                return false;

            string probePath = Path.Combine(dirPath, $".write_probe_{Guid.NewGuid():N}.tmp");
            try
            {
                using (File.Create(probePath, 1, FileOptions.DeleteOnClose)) { }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public AppSettings Load(LocalXboxAppReader? localReader = null)
        {
            AppSettings settings = new();
            LastLoadWarning = null;
            bool needsMigrationSave = false;

            try
            {
                if (File.Exists(_settingsFilePath))
                {
                    string json = File.ReadAllText(_settingsFilePath);
                    using var rawDoc = JsonDocument.Parse(json);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json);

                    if (loaded != null)
                    {
                        settings = loaded;

                        // Legacy migration: preserve ShowStoreButton=false if upgrading from pre-Button1/Button2 config
                        if (rawDoc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            if (!rawDoc.RootElement.TryGetProperty(nameof(AppSettings.Button1Mode), out _) &&
                                rawDoc.RootElement.TryGetProperty("ShowStoreButton", out var legacyStoreProp) &&
                                legacyStoreProp.ValueKind == JsonValueKind.False)
                            {
                                settings.Button1Mode = "None";
                                needsMigrationSave = true;
                            }

                            // Strip deprecated OAuthAccessToken from disk on next save
                            if (rawDoc.RootElement.TryGetProperty("OAuthAccessToken", out var oldAccessProp) &&
                                oldAccessProp.ValueKind == JsonValueKind.String &&
                                !string.IsNullOrWhiteSpace(oldAccessProp.GetString()))
                            {
                                needsMigrationSave = true;
                            }
                        }

                        // Automatically upgrade any plaintext or legacy dpapi: secrets to dpapi2: (with app entropy)
                        if (NeedsSecretUpgrade(settings.OAuthRefreshToken) ||
                            NeedsSecretUpgrade(settings.XstsToken) ||
                            NeedsSecretUpgrade(settings.SteamGridDbApiKey))
                        {
                            needsMigrationSave = true;
                        }

                        string rawRefresh = settings.OAuthRefreshToken;
                        string rawXsts = settings.XstsToken;
                        string rawSgdb = settings.SteamGridDbApiKey;

                        bool anyDecryptFailed = false;
                        if (!TryUnprotectSecretCore(rawRefresh, out string refreshPlain))
                        {
                            anyDecryptFailed = true;
                            settings.PreservedUnreadableRefreshTokenBlob = rawRefresh;
                        }
                        if (!TryUnprotectSecretCore(rawXsts, out string xstsPlain))
                        {
                            anyDecryptFailed = true;
                            settings.PreservedUnreadableXstsTokenBlob = rawXsts;
                        }
                        if (!TryUnprotectSecretCore(rawSgdb, out string sgdbPlain))
                        {
                            anyDecryptFailed = true;
                            settings.PreservedUnreadableSgdbApiKeyBlob = rawSgdb;
                        }

                        settings.OAuthRefreshToken = refreshPlain;
                        settings.XstsToken = xstsPlain;
                        settings.SteamGridDbApiKey = sgdbPlain;

                        if (anyDecryptFailed)
                        {
                            // Preserve original encrypted settings file on disk and warn the user instead of silently wiping tokens
                            needsMigrationSave = false;
                            string? backupPath = TryBackupSettingsFile(_settingsFilePath, "dpapi-unreadable");
                            LastLoadWarning = backupPath != null
                                ? $"Saved credentials could not be decrypted under this Windows profile (original preserved & backed up to {Path.GetFileName(backupPath)}). Sign in again to replace them or click Sign Out to clear them."
                                : "Saved credentials could not be decrypted under this Windows profile (original encrypted values preserved). Sign in again to replace them or click Sign Out to clear them.";
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SettingsService] Load error: {ex.Message}");
                string? backupPath = TryBackupSettingsFile(_settingsFilePath, "corrupt");
                LastLoadWarning = backupPath != null
                    ? $"Settings file was corrupted and reset to defaults (backup saved to {Path.GetFileName(backupPath)})."
                    : "Settings file could not be read and was reset to defaults.";
            }

            // Only hit local SQLite cache during Load if Gamertag or XUID is still empty
            if (localReader != null &&
                (string.IsNullOrWhiteSpace(settings.Gamertag) || string.IsNullOrWhiteSpace(settings.Xuid)))
            {
                var localSummary = localReader.ReadLocalXboxCache();
                if (string.IsNullOrWhiteSpace(settings.Gamertag) && !string.IsNullOrWhiteSpace(localSummary.DetectedGamertag))
                    settings.Gamertag = localSummary.DetectedGamertag;

                if (string.IsNullOrWhiteSpace(settings.Xuid) && !string.IsNullOrWhiteSpace(localSummary.DetectedXuid))
                    settings.Xuid = localSummary.DetectedXuid;
            }

            if (string.IsNullOrWhiteSpace(settings.AutoTriggerGameFilter))
                settings.AutoTriggerGameFilter = "All";

            if (settings.PollIntervalSeconds < 5)
                settings.PollIntervalSeconds = 10;

            if (needsMigrationSave)
            {
                Save(settings);
            }

            return settings;
        }

        /// <summary>
        /// Snapshots settings immediately and persists on a background thread (coalescing rapid UI changes
        /// so the WPF UI thread is never blocked by DPAPI or disk I/O).
        /// </summary>
        public void EnqueueSave(AppSettings settings)
        {
            lock (_queueLock)
            {
                _pendingAsyncSnapshot = settings.Clone();
                _pendingSnapshotVersion++;
                if (!_saveWriterRunning)
                {
                    // Not Task.IsCompleted: the writer can have decided to exit before its task completes
                    _saveWriterRunning = true;
                    _activeSaveTask = Task.Run(DrainAsyncSaveQueue);
                }
            }
        }

        private void DrainAsyncSaveQueue()
        {
            while (true)
            {
                AppSettings? next;
                long version;
                lock (_queueLock)
                {
                    next = _pendingAsyncSnapshot;
                    version = _pendingSnapshotVersion;
                    _pendingAsyncSnapshot = null;
                    if (next == null)
                    {
                        _saveWriterRunning = false;
                        return;
                    }
                }

                try
                {
                    SaveCore(next, version);
                }
                catch (Exception ex)
                {
                    // e.g. a SaveErrorOccurred subscriber threw; the writer must keep draining
                    Debug.WriteLine($"[SettingsService] Background save warning: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Waits for any queued background saves to finish (call on window close / exit).
        /// </summary>
        public void FlushPendingSaves(int timeoutMs = 2000)
        {
            Task toWait;
            lock (_queueLock)
            {
                toWait = _activeSaveTask;
            }

            try
            {
                toWait.Wait(timeoutMs);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SettingsService] Flush warning: {ex.Message}");
            }
        }

        public bool Save(AppSettings settings)
        {
            AppSettings snapshot;
            long version;
            lock (_queueLock)
            {
                snapshot = settings.Clone();
                // Supersede any older queued async snapshot so it can never overwrite this newer synchronous save
                _pendingAsyncSnapshot = null;
                version = ++_pendingSnapshotVersion;
            }

            return SaveCore(snapshot, version);
        }

        private bool SaveCore(AppSettings snapshot, long version)
        {
            lock (_saveLock)
            {
                // Skip if a newer synchronous/queued save already wrote to disk while this task waited for _saveLock
                if (version < _lastPersistedVersion)
                    return true;

                string tempPath = _settingsFilePath + ".tmp";
                try
                {
                    string? parentDir = Path.GetDirectoryName(_settingsFilePath);
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);

                    var toPersist = snapshot.Clone();
                    toPersist.OAuthRefreshToken = !string.IsNullOrWhiteSpace(snapshot.OAuthRefreshToken)
                        ? ProtectSecretCore(snapshot.OAuthRefreshToken)
                        : snapshot.PreservedUnreadableRefreshTokenBlob;
                    toPersist.XstsToken = !string.IsNullOrWhiteSpace(snapshot.XstsToken)
                        ? ProtectSecretCore(snapshot.XstsToken)
                        : snapshot.PreservedUnreadableXstsTokenBlob;
                    toPersist.SteamGridDbApiKey = !string.IsNullOrWhiteSpace(snapshot.SteamGridDbApiKey)
                        ? ProtectSecretCore(snapshot.SteamGridDbApiKey)
                        : snapshot.PreservedUnreadableSgdbApiKeyBlob;

                    string json = JsonSerializer.Serialize(toPersist, IndentedOptions);
                    File.WriteAllText(tempPath, json);
                    File.Move(tempPath, _settingsFilePath, overwrite: true);
                    _lastPersistedVersion = version;
                    LastSaveError = null;
                    return true;
                }
                catch (Exception ex)
                {
                    LastSaveError = ex.Message;
                    Debug.WriteLine($"[SettingsService] Save error ({_settingsFilePath}): {ex.Message}");
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch (Exception cleanupEx)
                    {
                        Debug.WriteLine($"[SettingsService] Temp cleanup warning: {cleanupEx.Message}");
                    }

                    SaveErrorOccurred?.Invoke(ex.Message);
                    return false;
                }
            }
        }

        private static string? TryBackupSettingsFile(string path, string reasonTag)
        {
            try
            {
                if (!File.Exists(path))
                    return null;

                string backupPath = $"{path}.{reasonTag}.{DateTime.UtcNow:yyyyMMddHHmmss}.bak";
                File.Copy(path, backupPath, overwrite: true);
                return backupPath;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SettingsService] Backup failed: {ex.Message}");
                return null;
            }
        }

        private static bool NeedsSecretUpgrade(string? value)
        {
            return !string.IsNullOrWhiteSpace(value) && !value.StartsWith(DpapiV2Prefix, StringComparison.Ordinal);
        }

        internal static string ProtectSecret(string? plaintext) =>
            ProtectSecretWith(plaintext, DpapiProtect, DpapiUnprotect);

        internal static string UnprotectSecret(string? storedValue) =>
            TryUnprotectSecretWith(storedValue, DpapiUnprotect, out string plain) ? plain : "";

        private string ProtectSecretCore(string? plaintext) =>
            ProtectSecretWith(plaintext, _dpapiProtect, _dpapiUnprotect);

        private bool TryUnprotectSecretCore(string? storedValue, out string plaintext) =>
            TryUnprotectSecretWith(storedValue, _dpapiUnprotect, out plaintext);

        private static string ProtectSecretWith(
            string? plaintext,
            Func<byte[], byte[]?, byte[]> protectFn,
            Func<byte[], byte[]?, byte[]> unprotectFn)
        {
            if (string.IsNullOrWhiteSpace(plaintext))
                return "";
            if (plaintext.StartsWith(DpapiV2Prefix, StringComparison.Ordinal))
                return plaintext;
            if (plaintext.StartsWith(LegacyDpapiPrefix, StringComparison.Ordinal))
            {
                // Unprotect legacy blob first and re-encrypt with v2 entropy; fail loudly rather than wiping secret
                if (!TryUnprotectSecretWith(plaintext, unprotectFn, out string unwrapped) || string.IsNullOrWhiteSpace(unwrapped))
                    throw new InvalidOperationException("Failed to decrypt legacy DPAPI credential during upgrade.");
                plaintext = unwrapped;
            }

            byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
            try
            {
                byte[] encryptedBytes = protectFn(plainBytes, DpapiV2Entropy);
                return DpapiV2Prefix + Convert.ToBase64String(encryptedBytes);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SettingsService] DPAPI protect failed: {ex.Message}");
                throw new InvalidOperationException($"Failed to encrypt credential with Windows DPAPI: {ex.Message}", ex);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }

        private static bool TryUnprotectSecretWith(
            string? storedValue,
            Func<byte[], byte[]?, byte[]> unprotectFn,
            out string plaintext)
        {
            if (string.IsNullOrWhiteSpace(storedValue))
            {
                plaintext = "";
                return true;
            }

            if (storedValue.StartsWith(DpapiV2Prefix, StringComparison.Ordinal))
            {
                byte[]? plainBytes = null;
                try
                {
                    byte[] encryptedBytes = Convert.FromBase64String(storedValue.Substring(DpapiV2Prefix.Length));
                    plainBytes = unprotectFn(encryptedBytes, DpapiV2Entropy);
                    plaintext = Encoding.UTF8.GetString(plainBytes);
                    return true;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[SettingsService] DPAPI v2 unprotect failed: {ex.Message}");
                    plaintext = "";
                    return false;
                }
                finally
                {
                    if (plainBytes != null)
                        CryptographicOperations.ZeroMemory(plainBytes);
                }
            }

            if (storedValue.StartsWith(LegacyDpapiPrefix, StringComparison.Ordinal))
            {
                byte[]? plainBytes = null;
                try
                {
                    byte[] encryptedBytes = Convert.FromBase64String(storedValue.Substring(LegacyDpapiPrefix.Length));
                    plainBytes = unprotectFn(encryptedBytes, null);
                    plaintext = Encoding.UTF8.GetString(plainBytes);
                    return true;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[SettingsService] Legacy DPAPI unprotect failed: {ex.Message}");
                    plaintext = "";
                    return false;
                }
                finally
                {
                    if (plainBytes != null)
                        CryptographicOperations.ZeroMemory(plainBytes);
                }
            }

            // Legacy plaintext value; will be migrated to dpapi2: on save
            plaintext = storedValue;
            return true;
        }

        internal static string ProtectLegacyV1ForTest(string plaintext)
        {
            byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
            try
            {
                byte[] encryptedBytes = DpapiProtect(plainBytes, entropy: null);
                return LegacyDpapiPrefix + Convert.ToBase64String(encryptedBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn,
            string? szDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn,
            IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DATA_BLOB pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static void ZeroUnmanagedBuffer(IntPtr ptr, int length)
        {
            if (ptr == IntPtr.Zero || length <= 0)
                return;

            // Safe managed zeroing without unsafe blocks (avoids leaving plaintext tokens in freed heap blocks)
            byte[] zeros = new byte[Math.Min(length, 4096)];
            int offset = 0;
            while (offset < length)
            {
                int chunk = Math.Min(zeros.Length, length - offset);
                Marshal.Copy(zeros, 0, IntPtr.Add(ptr, offset), chunk);
                offset += chunk;
            }
        }

        private static byte[] DpapiProtect(byte[] data, byte[]? entropy)
        {
            DATA_BLOB input = new() { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
            DATA_BLOB output = default;
            IntPtr entropyBlobPtr = IntPtr.Zero;
            IntPtr entropyDataPtr = IntPtr.Zero;
            int entropyLen = entropy?.Length ?? 0;

            try
            {
                Marshal.Copy(data, 0, input.pbData, data.Length);
                if (entropy is { Length: > 0 })
                {
                    entropyDataPtr = Marshal.AllocHGlobal(entropy.Length);
                    Marshal.Copy(entropy, 0, entropyDataPtr, entropy.Length);
                    var entropyBlob = new DATA_BLOB { cbData = entropy.Length, pbData = entropyDataPtr };
                    entropyBlobPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DATA_BLOB>());
                    Marshal.StructureToPtr(entropyBlob, entropyBlobPtr, fDeleteOld: false);
                }

                if (!CryptProtectData(ref input, "XboxRichPresenceToken", entropyBlobPtr, IntPtr.Zero, IntPtr.Zero, 0x1, out output))
                    throw new InvalidOperationException($"CryptProtectData failed (Win32 error {Marshal.GetLastWin32Error()}).");

                byte[] result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                if (input.pbData != IntPtr.Zero)
                {
                    ZeroUnmanagedBuffer(input.pbData, input.cbData);
                    Marshal.FreeHGlobal(input.pbData);
                }
                if (entropyBlobPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlobPtr);
                if (entropyDataPtr != IntPtr.Zero)
                {
                    ZeroUnmanagedBuffer(entropyDataPtr, entropyLen);
                    Marshal.FreeHGlobal(entropyDataPtr);
                }
                if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
            }
        }

        private static byte[] DpapiUnprotect(byte[] data, byte[]? entropy)
        {
            DATA_BLOB input = new() { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
            DATA_BLOB output = default;
            IntPtr entropyBlobPtr = IntPtr.Zero;
            IntPtr entropyDataPtr = IntPtr.Zero;
            int entropyLen = entropy?.Length ?? 0;

            try
            {
                Marshal.Copy(data, 0, input.pbData, data.Length);
                if (entropy is { Length: > 0 })
                {
                    entropyDataPtr = Marshal.AllocHGlobal(entropy.Length);
                    Marshal.Copy(entropy, 0, entropyDataPtr, entropy.Length);
                    var entropyBlob = new DATA_BLOB { cbData = entropy.Length, pbData = entropyDataPtr };
                    entropyBlobPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DATA_BLOB>());
                    Marshal.StructureToPtr(entropyBlob, entropyBlobPtr, fDeleteOld: false);
                }

                if (!CryptUnprotectData(ref input, IntPtr.Zero, entropyBlobPtr, IntPtr.Zero, IntPtr.Zero, 0x1, out output))
                    throw new InvalidOperationException($"CryptUnprotectData failed (Win32 error {Marshal.GetLastWin32Error()}).");

                byte[] result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                if (input.pbData != IntPtr.Zero) Marshal.FreeHGlobal(input.pbData);
                if (entropyBlobPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlobPtr);
                if (entropyDataPtr != IntPtr.Zero)
                {
                    ZeroUnmanagedBuffer(entropyDataPtr, entropyLen);
                    Marshal.FreeHGlobal(entropyDataPtr);
                }
                if (output.pbData != IntPtr.Zero)
                {
                    ZeroUnmanagedBuffer(output.pbData, output.cbData);
                    LocalFree(output.pbData);
                }
            }
        }
    }
}
