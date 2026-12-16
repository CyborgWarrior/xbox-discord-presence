using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Lightweight, thread-safe, non-blocking rolling file logger (xbox_rpc.log) with automatic
    /// size-capped rotation (1 MB active + 1 MB backup = 2 MB ceiling), bounded in-memory queue,
    /// strict secret/token redaction, and clean shutdown flushing.
    /// </summary>
    public sealed class DiagnosticLogger : IDisposable
    {
        public const string DefaultLogFileName = "xbox_rpc.log";
        public const long DefaultMaxFileBytes = 1024 * 1024; // 1 MB active (+ 1 MB .1 backup)
        private const int MaxPendingEntries = 512;

        // Defense-in-depth scrubbing patterns so credentials/tokens can never be persisted to xbox_rpc.log
        private static readonly Regex DpapiBlobRegex = new(
            @"\bdpapi2?:[A-Za-z0-9+/=]{8,}",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex XblAuthHeaderRegex = new(
            @"XBL3\.0\s+x=[^\s;""']+;[^\s""']+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex BearerTokenRegex = new(
            @"\bBearer\s+[A-Za-z0-9\-._~+/=]{6,}",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SensitiveJsonFieldRegex = new(
            @"(""(?:access_token|refresh_token|OAuthRefreshToken|XstsToken|SteamGridDbApiKey|RpsTicket|code|client_secret)""\s*:\s*"")([^""]*)("")",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SensitiveQueryParamRegex = new(
            @"([?&](?:code|access_token|refresh_token|api_key)=)([^&\s#]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Lazy<DiagnosticLogger> SharedInstance =
            new(() => new DiagnosticLogger(customLogFilePath: null));

        public static DiagnosticLogger Shared => SharedInstance.Value;

        private readonly string? _logFilePath;
        private readonly long _maxFileBytes;
        private readonly TimeProvider _timeProvider;
        private readonly object _queueLock = new();
        private readonly object _fileLock = new();
        private readonly Queue<string> _pendingLines = new();
        private Task _activeWriterTask = Task.CompletedTask;
        private bool _writerRunning; // guarded by _queueLock
        private int _droppedLines;
        private bool _disposed;

        public string LogFilePath => _logFilePath ?? "";
        public bool IsEnabled => !string.IsNullOrEmpty(_logFilePath);

        public DiagnosticLogger(
            string? customLogFilePath = null,
            long maxFileBytes = DefaultMaxFileBytes,
            TimeProvider? timeProvider = null)
        {
            _logFilePath = string.IsNullOrWhiteSpace(customLogFilePath)
                ? Path.Combine(SettingsService.ResolveWritableDataDirectory(), DefaultLogFileName)
                : customLogFilePath;
            _maxFileBytes = Math.Max(4096, maxFileBytes);
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        private DiagnosticLogger(TimeProvider? timeProvider)
        {
            _logFilePath = null;
            _maxFileBytes = DefaultMaxFileBytes;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        /// <summary>
        /// Creates a no-op logger that never touches disk (used by --self-test and isolated tests).
        /// </summary>
        public static DiagnosticLogger CreateNull() => new DiagnosticLogger((TimeProvider?)null);

        public void Info(string category, string message) => Write("INFO", category, message);

        public void Warn(string category, string message) => Write("WARN", category, message);

        public void Error(string category, string message, Exception? ex = null)
        {
            if (ex == null)
            {
                Write("ERR ", category, message);
                return;
            }

            string detail = $"{message} | {ex.GetType().Name}: {ex.Message}";
            Write("ERR ", category, detail);
        }

        public void Write(string level, string category, string message)
        {
            if (string.IsNullOrEmpty(_logFilePath) || string.IsNullOrWhiteSpace(message))
                return;

            DateTime localNow = _timeProvider.GetLocalNow().DateTime;
            string safeCategory = string.IsNullOrWhiteSpace(category) ? "App" : category.Trim();
            string sanitized = SanitizeMessage(message);
            string formatted = $"{localNow:yyyy-MM-dd HH:mm:ss.fff} [{level}] [{safeCategory}] {sanitized}";

            lock (_queueLock)
            {
                if (_disposed)
                    return;

                if (_pendingLines.Count >= MaxPendingEntries)
                {
                    _pendingLines.Dequeue();
                    _droppedLines++;
                }

                _pendingLines.Enqueue(formatted);
                if (!_writerRunning)
                {
                    _writerRunning = true;
                    _activeWriterTask = Task.Run(DrainQueue);
                }
            }
        }

        /// <summary>
        /// Waits up to <paramref name="timeoutMs"/> for any queued log lines to finish flushing to disk.
        /// </summary>
        public void Flush(int timeoutMs = 2000)
        {
            if (string.IsNullOrEmpty(_logFilePath))
                return;

            Task writerTask;
            lock (_queueLock)
            {
                writerTask = _activeWriterTask;
            }

            try
            {
                writerTask.Wait(timeoutMs);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiagnosticLogger] Flush warning: {ex.Message}");
            }
        }

        /// <summary>
        /// Ensures the log file exists on disk (flushing pending lines first) so "Open Log" always opens a valid file.
        /// </summary>
        public bool EnsureLogFileExists()
        {
            if (string.IsNullOrEmpty(_logFilePath))
                return false;

            Flush();
            lock (_fileLock)
            {
                try
                {
                    string? dir = Path.GetDirectoryName(_logFilePath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    if (!File.Exists(_logFilePath))
                    {
                        DateTime localNow = _timeProvider.GetLocalNow().DateTime;
                        File.WriteAllText(
                            _logFilePath,
                            $"{localNow:yyyy-MM-dd HH:mm:ss.fff} [INFO] [App] Diagnostic log initialized.{Environment.NewLine}",
                            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[DiagnosticLogger] EnsureLogFileExists warning: {ex.Message}");
                    return false;
                }
            }
        }

        public static string SanitizeMessage(string? message)
        {
            if (string.IsNullOrEmpty(message))
                return "";

            string cleaned = message
                .Replace("\r\n", " ", StringComparison.Ordinal)
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Trim();

            cleaned = DpapiBlobRegex.Replace(cleaned, "[REDACTED_DPAPI]");
            cleaned = XblAuthHeaderRegex.Replace(cleaned, "XBL3.0 [REDACTED]");
            cleaned = BearerTokenRegex.Replace(cleaned, "Bearer [REDACTED]");
            cleaned = SensitiveJsonFieldRegex.Replace(cleaned, "$1[REDACTED]$3");
            cleaned = SensitiveQueryParamRegex.Replace(cleaned, "$1[REDACTED]");

            if (cleaned.Length > 1000)
                cleaned = string.Concat(cleaned.AsSpan(0, 997), "...");

            return cleaned;
        }

        private void DrainQueue()
        {
            if (string.IsNullOrEmpty(_logFilePath))
                return;

            var batch = new List<string>(32);
            while (true)
            {
                batch.Clear();
                int dropped = 0;

                lock (_queueLock)
                {
                    if (_pendingLines.Count == 0)
                    {
                        _writerRunning = false;
                        return;
                    }

                    dropped = _droppedLines;
                    _droppedLines = 0;

                    while (_pendingLines.Count > 0 && batch.Count < 64)
                    {
                        batch.Add(_pendingLines.Dequeue());
                    }
                }

                WriteBatchToDisk(batch, dropped);
            }
        }

        private void WriteBatchToDisk(List<string> lines, int droppedCount)
        {
            if (string.IsNullOrEmpty(_logFilePath) || (lines.Count == 0 && droppedCount == 0))
                return;

            lock (_fileLock)
            {
                try
                {
                    string? dir = Path.GetDirectoryName(_logFilePath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    RotateIfNeededLocked();

                    using var fs = new FileStream(
                        _logFilePath,
                        FileMode.Append,
                        FileAccess.Write,
                        FileShare.ReadWrite);
                    using var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                    if (droppedCount > 0)
                    {
                        DateTime localNow = _timeProvider.GetLocalNow().DateTime;
                        writer.WriteLine($"{localNow:yyyy-MM-dd HH:mm:ss.fff} [WARN] [Logger] Dropped {droppedCount} buffered log line(s) under backpressure.");
                    }

                    foreach (string line in lines)
                    {
                        writer.WriteLine(line);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[DiagnosticLogger] Disk write warning: {ex.Message}");
                }
            }
        }

        private void RotateIfNeededLocked()
        {
            if (string.IsNullOrEmpty(_logFilePath) || !File.Exists(_logFilePath))
                return;

            try
            {
                var info = new FileInfo(_logFilePath);
                if (info.Length < _maxFileBytes)
                    return;

                string rotatedPath = _logFilePath + ".1";
                File.Move(_logFilePath, rotatedPath, overwrite: true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiagnosticLogger] Rotation warning: {ex.Message}");
            }
        }

        public void Dispose()
        {
            Task writerTask;
            lock (_queueLock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                writerTask = _activeWriterTask;
            }

            try
            {
                writerTask.Wait(2000);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiagnosticLogger] Dispose flush warning: {ex.Message}");
            }
        }
    }
}
