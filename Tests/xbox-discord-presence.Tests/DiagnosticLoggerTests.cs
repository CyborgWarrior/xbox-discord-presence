using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XboxDiscordPresence.Models;
using XboxDiscordPresence.Services;
using Xunit;

namespace XboxDiscordPresence.Tests
{
    public class DiagnosticLoggerTests : IDisposable
    {
        private readonly string _tempDir;

        public DiagnosticLoggerTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"XboxRpcLoggerTests_{Guid.NewGuid():N}");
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
        public void DiagnosticLogger_WritesTimestampedEntriesAndNullLoggerNeverTouchesDisk()
        {
            string logPath = Path.Combine(_tempDir, "xbox_rpc.log");
            var fakeTime = new TestTimeProvider(new DateTimeOffset(2026, 11, 28, 0, 55, 12, 345, TimeSpan.Zero));

            using (var logger = new DiagnosticLogger(logPath, maxFileBytes: 64 * 1024, timeProvider: fakeTime))
            {
                Assert.True(logger.IsEnabled);
                logger.Info("Poll", "#1 120ms outcome=ActiveGameBroadcast");
                logger.Warn("Poll", "#2 STILL IN-FLIGHT after 15000ms at stage=GetPresence");
                logger.Error("Discord", "IPC write failed", new InvalidOperationException("Pipe broken"));
                logger.Flush();
            }

            Assert.True(File.Exists(logPath));
            string[] lines = File.ReadAllLines(logPath);
            Assert.Equal(3, lines.Length);
            Assert.Contains("[INFO] [Poll] #1 120ms outcome=ActiveGameBroadcast", lines[0]);
            Assert.Contains("[WARN] [Poll] #2 STILL IN-FLIGHT after 15000ms at stage=GetPresence", lines[1]);
            Assert.Contains("[ERR ] [Discord] IPC write failed | InvalidOperationException: Pipe broken", lines[2]);

            using var nullLogger = DiagnosticLogger.CreateNull();
            Assert.False(nullLogger.IsEnabled);
            Assert.False(nullLogger.EnsureLogFileExists());
            nullLogger.Info("App", "Should not throw or write");
            nullLogger.Flush();
        }

        [Fact]
        public void DiagnosticLogger_ScrubsSensitiveTokensHeadersDpapiAndNewlines()
        {
            string logPath = Path.Combine(_tempDir, "scrub.log");
            string raw = "Auth failed: Authorization=XBL3.0 x=123456789;eyJhbGciOiJSUzI1NiJ9.secret\r\n" +
                         "Bearer sgdb_super_secret_key_999 dpapi2:AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA " +
                         "{\"refresh_token\":\"M.C501_SECRET_REFRESH\",\"access_token\":\"EwB4_SECRET_ACCESS\"} " +
                         "https://login.live.com/oauth20_desktop.srf?code=M.R3_AUTH_CODE_123&lc=1033";

            using (var logger = new DiagnosticLogger(logPath))
            {
                logger.Warn("Auth", raw);
                logger.Flush();
            }

            string content = File.ReadAllText(logPath);
            Assert.DoesNotContain("eyJhbGciOiJSUzI1NiJ9", content);
            Assert.DoesNotContain("sgdb_super_secret_key_999", content);
            Assert.DoesNotContain("AQAAANCMnd8BFdERjHoAwE", content);
            Assert.DoesNotContain("M.C501_SECRET_REFRESH", content);
            Assert.DoesNotContain("EwB4_SECRET_ACCESS", content);
            Assert.DoesNotContain("M.R3_AUTH_CODE_123", content);
            Assert.Contains("XBL3.0 [REDACTED]", content);
            Assert.Contains("Bearer [REDACTED]", content);
            Assert.Contains("[REDACTED_DPAPI]", content);
            Assert.Contains("\"refresh_token\":\"[REDACTED]\"", content);
            Assert.Contains("?code=[REDACTED]", content);

            // Multi-line payload must be collapsed into a single log line (no log forging)
            string[] lines = File.ReadAllLines(logPath);
            Assert.Single(lines);
        }

        [Fact]
        public async Task DiagnosticLogger_RotatesUnderConcurrentWritesWhenSizeCeilingExceeded()
        {
            string logPath = Path.Combine(_tempDir, "rotate.log");
            string rotatedPath = logPath + ".1";

            using (var logger = new DiagnosticLogger(logPath, maxFileBytes: 4096))
            {
                var tasks = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
                {
                    for (int i = 0; i < 40; i++)
                    {
                        logger.Info("Poll", $"worker={worker} iter={i} payload={new string('x', 80)}");
                    }
                })).ToArray();

                await Task.WhenAll(tasks);
                logger.Flush(5000);
            }

            Assert.True(File.Exists(logPath), "Active log file should exist after rotation.");
            Assert.True(File.Exists(rotatedPath), "Rotated .1 backup log should exist after exceeding 4096 bytes.");
            Assert.True(new FileInfo(rotatedPath).Length >= 4096);
        }

        [Fact]
        public void FormatActivityLogSummary_OmitsEmptyDetailsWithoutDoublePipe()
        {
            // Exact regression for [00:39:33] screenshot where Xbox Live sent empty richPresence
            string emptyDetails = MainWindow.FormatActivityLogSummary(
                headline: "Grand Theft Auto VI",
                details: "",
                state: "",
                hoverTooltip: "Story 50.5% • 78.6h played");
            Assert.Equal("Grand Theft Auto VI | Hover: Story 50.5% • 78.6h played", emptyDetails);
            Assert.DoesNotContain("|  |", emptyDetails);

            string withDetails = MainWindow.FormatActivityLogSummary(
                headline: "Grand Theft Auto VI",
                details: "Exploring Vice City",
                state: "",
                hoverTooltip: "Story 50.5% • 78.6h played");
            Assert.Equal("Grand Theft Auto VI | Exploring Vice City | Hover: Story 50.5% • 78.6h played", withDetails);

            string withDetailsAndState = MainWindow.FormatActivityLogSummary(
                headline: "Grand Theft Auto VI",
                details: "Exploring Vice City",
                state: "Story 50.5% • 78.6h played",
                hoverTooltip: "Grand Theft Auto VI");
            Assert.Equal("Grand Theft Auto VI | Exploring Vice City | Story 50.5% • 78.6h played | Hover: Grand Theft Auto VI", withDetailsAndState);
        }

        [Fact]
        public async Task PresencePollCoordinator_ReportsStageTransitionsAndCloudDiagnosticSummary()
        {
            var coordinator = new PresencePollCoordinator();
            var settings = new AppSettings
            {
                Xuid = "2533274812345678",
                Gamertag = "TestPlayer",
                PollIntervalSeconds = 5,
                EnableLocalPcDetection = true
            };

            var stages = new List<string>();
            var activeResult = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: false,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Ok(new XboxUserPresenceResult
                {
                    State = "Online",
                    Devices = new List<XboxDevicePresence>
                    {
                        new()
                        {
                            DeviceType = "Scarlett",
                            Titles = new List<XboxTitlePresence>
                            {
                                new()
                                {
                                    TitleId = "2035456122",
                                    Name = "Grand Theft Auto VI",
                                    State = "Active",
                                    Placement = "Full",
                                    RichPresence = "Exploring Vice City"
                                }
                            }
                        }
                    }
                })),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(null),
                cancellationToken: CancellationToken.None,
                onStageChanged: stages.Add);

            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, activeResult.Outcome);
            Assert.Contains("EnsureAuth", stages);
            Assert.Contains("GetPresence", stages);
            Assert.Contains("BuildResult", stages);
            Assert.Contains("Grand Theft Auto VI", activeResult.CloudDiagnosticSummary);
            Assert.Contains("Exploring Vice City", activeResult.CloudDiagnosticSummary);
            Assert.Contains("Scarlett", activeResult.CloudDiagnosticSummary);

            // Idle cloud falls through to LocalPcScan stage and reports detected local title
            stages.Clear();
            var localResult = await coordinator.ExecutePollAsync(
                settings,
                forceDiscordResend: false,
                hasPriorActiveGame: false,
                priorActiveWasLocalPc: false,
                isStale: () => false,
                ensureAuthAsync: _ => Task.FromResult(AuthCheckResult.Ok()),
                loadProfileIfMissingXuidAsync: _ => Task.CompletedTask,
                getPresenceAsync: (_, _) => Task.FromResult(PresenceFetchResult.Ok(new XboxUserPresenceResult
                {
                    State = "Offline"
                })),
                detectLocalPcGameAsync: _ => Task.FromResult<XboxTitlePresence?>(new XboxTitlePresence
                {
                    TitleId = "1234",
                    Name = "Halo Infinite",
                    State = "Active",
                    Placement = "Full"
                }),
                cancellationToken: CancellationToken.None,
                onStageChanged: stages.Add);

            Assert.Equal(PollOutcomeKind.ActiveGameBroadcast, localResult.Outcome);
            Assert.Contains("LocalPcScan", stages);
            Assert.Equal("Ok(state=Offline)", localResult.CloudDiagnosticSummary);
            Assert.Equal("Halo Infinite", localResult.LocalDetectedTitle);
        }
    }
}
