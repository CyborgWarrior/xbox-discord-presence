using System;
using System.IO;
using System.Linq;
using XboxDiscordPresence.Models;
using XboxDiscordPresence.Services;
using Xunit;

namespace XboxDiscordPresence.Tests
{
    public sealed class SettingsServiceTests : IDisposable
    {
        private readonly string _tempDir;

        public SettingsServiceTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "XboxRpcTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [Fact]
        public void ProtectAndUnprotect_UsesDpapiV2AndRoundTrips()
        {
            string secret = "super-secret-refresh-token-12345";
            string encrypted = SettingsService.ProtectSecret(secret);

            Assert.StartsWith("dpapi2:", encrypted, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, encrypted, StringComparison.Ordinal);
            Assert.Equal(secret, SettingsService.UnprotectSecret(encrypted));
        }

        [Fact]
        public void Load_MigratesLegacyDpapiV1AndPlaintextToDpapiV2_AndStripsOldAccessToken()
        {
            string path = Path.Combine(_tempDir, "settings.json");
            string legacyV1Refresh = SettingsService.ProtectLegacyV1ForTest("legacy-refresh-token");

            File.WriteAllText(path, $@"{{
                ""Gamertag"": ""MasterChief"",
                ""Xuid"": ""2535412345678901"",
                ""OAuthRefreshToken"": ""{legacyV1Refresh}"",
                ""OAuthAccessToken"": ""old-unused-msa-access-token"",
                ""XstsToken"": ""plaintext-xsts-token"",
                ""SteamGridDbApiKey"": ""plaintext-sgdb-key"",
                ""ShowStoreButton"": false
            }}");

            var svc = new SettingsService(path);
            var loaded = svc.Load();

            // Decrypted values available in memory
            Assert.Equal("legacy-refresh-token", loaded.OAuthRefreshToken);
            Assert.Equal("plaintext-xsts-token", loaded.XstsToken);
            Assert.Equal("plaintext-sgdb-key", loaded.SteamGridDbApiKey);
            // Legacy ShowStoreButton=false migrated cleanly
            Assert.Equal("None", loaded.Button1Mode);

            // Re-written disk file uses dpapi2: and strips deprecated OAuthAccessToken
            string savedJson = File.ReadAllText(path);
            Assert.Contains("dpapi2:", savedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("dpapi:", savedJson.Replace("dpapi2:", "", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.DoesNotContain("plaintext-xsts-token", savedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("plaintext-sgdb-key", savedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("OAuthAccessToken", savedJson, StringComparison.Ordinal);
        }

        [Fact]
        public void Load_BacksUpCorruptJsonAndSetsWarning()
        {
            string path = Path.Combine(_tempDir, "settings.json");
            File.WriteAllText(path, "{ invalid json :::");

            var svc = new SettingsService(path);
            var settings = svc.Load();

            Assert.NotNull(settings);
            Assert.Equal("All", settings.AutoTriggerGameFilter);
            Assert.False(string.IsNullOrWhiteSpace(svc.LastLoadWarning));

            var backups = Directory.GetFiles(_tempDir, "settings.json.corrupt.*.bak");
            Assert.Single(backups);
        }

        [Fact]
        public void EnqueueSave_CoalescesAndPersistsFinalState()
        {
            string path = Path.Combine(_tempDir, "async_settings.json");
            var svc = new SettingsService(path);
            var settings = new AppSettings { Gamertag = "Initial", PollIntervalSeconds = 10 };

            for (int i = 1; i <= 5; i++)
            {
                settings.Gamertag = $"Player_{i}";
                settings.PollIntervalSeconds = 5 * i;
                svc.EnqueueSave(settings);
            }

            svc.FlushPendingSaves();

            var reloaded = svc.Load();
            Assert.Equal("Player_5", reloaded.Gamertag);
            Assert.Equal(25, reloaded.PollIntervalSeconds);
        }

        [Fact]
        public void Save_SupersedesOlderQueuedAsyncSnapshotAndReportsWriteFailures()
        {
            string path = Path.Combine(_tempDir, "ordered_settings.json");
            var svc = new SettingsService(path);

            // Enqueue older state then immediately write newer state synchronously (shutdown scenario)
            svc.EnqueueSave(new AppSettings { Gamertag = "OlderQueued", PollIntervalSeconds = 30 });
            bool saved = svc.Save(new AppSettings { Gamertag = "FinalShutdownState", PollIntervalSeconds = 5 });
            svc.FlushPendingSaves();

            Assert.True(saved);
            var reloaded = svc.Load();
            Assert.Equal("FinalShutdownState", reloaded.Gamertag);
            Assert.Equal(5, reloaded.PollIntervalSeconds);

            // Verify write failure triggers SaveErrorOccurred and returns false cleanly
            // Point settings file to an existing directory path so File.Move fails deterministically
            string blockingDir = Path.Combine(_tempDir, "blocking_dir");
            Directory.CreateDirectory(blockingDir);
            string unwritablePath = Path.Combine(blockingDir, "sub", "settings.json");
            File.WriteAllText(Path.Combine(blockingDir, "sub"), "file-blocks-directory-creation");

            var failingSvc = new SettingsService(unwritablePath);
            string? observedError = null;
            failingSvc.SaveErrorOccurred += err => observedError = err;

            Assert.False(failingSvc.Save(new AppSettings { Gamertag = "Test" }));
            Assert.False(string.IsNullOrWhiteSpace(observedError));
            Assert.False(string.IsNullOrWhiteSpace(failingSvc.LastSaveError));
        }

        [Fact]
        public void Save_WhenDpapiProtectionFails_PreservesExistingValidCredentialsAndReportsError()
        {
            string path = Path.Combine(_tempDir, "dpapi_protect_fail.json");

            // 1. Save valid settings first using real DPAPI
            var normalSvc = new SettingsService(path);
            var validSettings = new AppSettings
            {
                Gamertag = "MasterChief",
                OAuthRefreshToken = "valid-refresh-token-123",
                XstsToken = "valid-xsts-token-456"
            };
            Assert.True(normalSvc.Save(validSettings));
            string originalDiskContent = File.ReadAllText(path);

            // 2. Attempt another save when DPAPI CryptProtectData fails -> MUST fail cleanly & preserve existing file!
            var failingDpapiSvc = new SettingsService(
                path,
                dpapiProtect: (_, _) => throw new InvalidOperationException("Simulated CryptProtectData failure"),
                dpapiUnprotect: null);

            string? observedError = null;
            failingDpapiSvc.SaveErrorOccurred += err => observedError = err;

            bool saveOk = failingDpapiSvc.Save(new AppSettings
            {
                Gamertag = "MasterChief",
                OAuthRefreshToken = "valid-refresh-token-123",
                XstsToken = "valid-xsts-token-456",
                PollIntervalSeconds = 15
            });

            Assert.False(saveOk);
            Assert.False(string.IsNullOrWhiteSpace(observedError));
            Assert.Equal(originalDiskContent, File.ReadAllText(path));

            // Original valid tokens remain intact when reloaded cleanly
            var reloaded = normalSvc.Load();
            Assert.Equal("valid-refresh-token-123", reloaded.OAuthRefreshToken);
            Assert.Equal("valid-xsts-token-456", reloaded.XstsToken);
        }

        [Fact]
        public void Load_WhenDpapiDecryptionFails_BacksUpOriginalFileWarnsUserAndDoesNotOverwriteDisk()
        {
            string path = Path.Combine(_tempDir, "dpapi_decrypt_fail.json");

            // Write a settings file containing a dpapi2: token and a legacy OAuthAccessToken field
            // (which would otherwise trigger needsMigrationSave = true)
            var normalSvc = new SettingsService(path);
            Assert.True(normalSvc.Save(new AppSettings
            {
                Gamertag = "Spartan",
                OAuthRefreshToken = "encrypted-refresh-token",
                XstsToken = "encrypted-xsts-token"
            }));
            string originalDiskContent = File.ReadAllText(path);

            // Simulate loading under a different Windows profile where CryptUnprotectData throws
            var unreadableSvc = new SettingsService(
                path,
                dpapiProtect: null,
                dpapiUnprotect: (_, _) => throw new InvalidOperationException("Simulated CryptUnprotectData failure"));

            var loaded = unreadableSvc.Load();

            Assert.Equal("Spartan", loaded.Gamertag);
            Assert.Equal("", loaded.OAuthRefreshToken);
            Assert.False(string.IsNullOrWhiteSpace(unreadableSvc.LastLoadWarning));
            // Original encrypted file on disk must NOT be overwritten, AND a backup copy must exist
            Assert.Equal(originalDiskContent, File.ReadAllText(path));
            var backups = Directory.GetFiles(_tempDir, "dpapi_decrypt_fail.json.dpapi-unreadable.*.bak");
            Assert.Single(backups);
        }

        [Fact]
        public void Load_WhenDpapiDecryptionFails_OrdinaryUiSavePreservesOriginalCiphertextUntilExplicitlyReplacedOrCleared()
        {
            string path = Path.Combine(_tempDir, "dpapi_preserve_across_ui_save.json");

            // 1. Save valid settings with real DPAPI
            var normalSvc = new SettingsService(path);
            Assert.True(normalSvc.Save(new AppSettings
            {
                Gamertag = "Spartan",
                PollIntervalSeconds = 10,
                AdaptiveIdlePolling = true,
                OAuthRefreshToken = "original-refresh-secret",
                XstsToken = "original-xsts-secret",
                SteamGridDbApiKey = "original-sgdb-secret"
            }));

            // 2. Load under simulated DPAPI failure (e.g. roaming/different Windows profile)
            var unreadableSvc = new SettingsService(
                path,
                dpapiProtect: null,
                dpapiUnprotect: (_, _) => throw new InvalidOperationException("Simulated CryptUnprotectData failure"));

            var loaded = unreadableSvc.Load();
            Assert.True(loaded.HasPreservedUnreadableCredentials);
            Assert.Equal("", loaded.OAuthRefreshToken);
            Assert.Equal("", loaded.XstsToken);
            Assert.Equal("", loaded.SteamGridDbApiKey);
            Assert.False(string.IsNullOrWhiteSpace(unreadableSvc.LastLoadWarning));
            Assert.Single(Directory.GetFiles(_tempDir, "dpapi_preserve_across_ui_save.json.dpapi-unreadable.*.bak"));

            // 3. Perform an ordinary UI preference edit & save while DPAPI unprotect is still unavailable
            loaded.WithLock(s =>
            {
                s.PollIntervalSeconds = 30;
                s.AdaptiveIdlePolling = false;
                s.IgnoreMediaApps = true;
            });
            Assert.True(unreadableSvc.Save(loaded));

            // 4. Reload under the original healthy Windows profile -> UI preferences saved AND all 3 encrypted secrets intact!
            var recovered = normalSvc.Load();
            Assert.Equal(30, recovered.PollIntervalSeconds);
            Assert.False(recovered.AdaptiveIdlePolling);
            Assert.True(recovered.IgnoreMediaApps);
            Assert.Equal("original-refresh-secret", recovered.OAuthRefreshToken);
            Assert.Equal("original-xsts-secret", recovered.XstsToken);
            Assert.Equal("original-sgdb-secret", recovered.SteamGridDbApiKey);

            // 5. Explicit replacement of SGDB key replaces ONLY SGDB while preserving unreadable Xbox tokens
            var loadedAgain = unreadableSvc.Load();
            loadedAgain.WithLock(s =>
            {
                s.SteamGridDbApiKey = "replacement-sgdb-key";
                s.PreservedUnreadableSgdbApiKeyBlob = "";
            });
            Assert.True(unreadableSvc.Save(loadedAgain));

            var afterSgdbReplace = normalSvc.Load();
            Assert.Equal("replacement-sgdb-key", afterSgdbReplace.SteamGridDbApiKey);
            Assert.Equal("original-refresh-secret", afterSgdbReplace.OAuthRefreshToken);
            Assert.Equal("original-xsts-secret", afterSgdbReplace.XstsToken);

            // 6. Explicit ClearPreservedUnreadableCredentials() + Save removes preserved ciphertext intentionally
            var loadedThird = unreadableSvc.Load();
            loadedThird.ClearPreservedUnreadableCredentials();
            Assert.False(loadedThird.HasPreservedUnreadableCredentials);
            Assert.True(unreadableSvc.Save(loadedThird));

            var afterExplicitClear = normalSvc.Load();
            Assert.Equal("", afterExplicitClear.OAuthRefreshToken);
            Assert.Equal("", afterExplicitClear.XstsToken);
            Assert.Equal("", afterExplicitClear.SteamGridDbApiKey);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
