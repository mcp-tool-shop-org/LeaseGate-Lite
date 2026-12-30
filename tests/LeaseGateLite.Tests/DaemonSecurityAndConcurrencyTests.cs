using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using LeaseGateLite.Contracts;
using LeaseGateLite.Daemon;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace LeaseGateLite.Tests;

public sealed class DaemonSecurityAndConcurrencyTests
{
    private static readonly string[] ExpectedRotatedTokens = ["stale-token", "fresh-token"];
    private sealed class BlockingSystemMetrics : ISystemMetrics, IDisposable
    {
        private readonly ManualResetEventSlim _gate = new(false);
        public int CpuCalls;

        public void Release() => _gate.Set();

        public int GetCpuPercent()
        {
            Interlocked.Increment(ref CpuCalls);
            _gate.Wait(TimeSpan.FromSeconds(5));
            return 42;
        }

        public int GetAvailableRamPercent() => 60;

        public void Dispose() => _gate.Dispose();
    }

    private sealed class FailingPathSystemMetrics : ISystemMetrics
    {
        public string FailureMessage { get; set; } = @"Sampler failed at C:\Users\alice\secret\counters.dat with prompt=top secret";

        public int GetCpuPercent() => throw new InvalidOperationException(FailureMessage);
        public int GetAvailableRamPercent() => throw new InvalidOperationException(FailureMessage);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return _handler(request, cancellationToken);
        }
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"leasegatelite-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private static DefaultHttpContext CreateHttpContext(
        string host = "localhost:5177",
        string? authToken = null,
        string? origin = null,
        string? referer = null,
        string? secFetchSite = null,
        string? clientAppId = null)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        if (!string.IsNullOrEmpty(host))
        {
            context.Request.Host = new HostString(host);
        }

        if (authToken is not null)
        {
            context.Request.Headers[DaemonAuthHandler.AuthHeaderName] = authToken;
        }

        if (origin is not null)
        {
            context.Request.Headers["Origin"] = origin;
        }

        if (referer is not null)
        {
            context.Request.Headers["Referer"] = referer;
        }

        if (secFetchSite is not null)
        {
            context.Request.Headers["Sec-Fetch-Site"] = secFetchSite;
        }

        if (clientAppId is not null)
        {
            context.Request.Headers["X-Client-AppId"] = clientAppId;
        }

        return context;
    }

    // =========================================================================
    // LEASEGATE-LITE-01: Async Long-Polling on WaitForEventsAsync
    // =========================================================================

    [Fact]
    public async Task WaitForEventsAsync_ReturnsImmediately_WhenEventsExist()
    {
        var tempDir = CreateTempDir();
        try
        {
            using var state = new DaemonState(new FakeSystemMetrics(), tempDir);
            var sw = Stopwatch.StartNew();

            var response = await state.WaitForEventsAsync(sinceId: 0, timeoutMs: 3000);

            sw.Stop();
            Assert.NotEmpty(response.Events);
            Assert.Equal(response.Events[^1].Id, response.LastEventId);
            Assert.True(sw.ElapsedMilliseconds < 500, $"Expected immediate return, took {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task WaitForEventsAsync_TimeoutZero_ReturnsImmediatelyWhenNoNewEvents()
    {
        var tempDir = CreateTempDir();
        try
        {
            using var state = new DaemonState(new FakeSystemMetrics(), tempDir);
            var initial = state.GetEventsSince(0, 0);
            var sw = Stopwatch.StartNew();

            var response = await state.WaitForEventsAsync(initial.LastEventId, timeoutMs: 0);

            sw.Stop();
            Assert.Empty(response.Events);
            Assert.Equal(initial.LastEventId, response.LastEventId);
            Assert.True(sw.ElapsedMilliseconds < 250, $"Expected instant poll, took {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task WaitForEventsAsync_WaitsBoundedDuration_AndReturnsEmptyOnTimeout()
    {
        var tempDir = CreateTempDir();
        try
        {
            using var state = new DaemonState(new FakeSystemMetrics(), tempDir);
            var initial = state.GetEventsSince(0, 0);
            var sw = Stopwatch.StartNew();

            var response = await state.WaitForEventsAsync(initial.LastEventId, timeoutMs: 150);

            sw.Stop();
            Assert.Empty(response.Events);
            Assert.Equal(initial.LastEventId, response.LastEventId);
            Assert.InRange(sw.ElapsedMilliseconds, 80, 1500);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task WaitForEventsAsync_WakesImmediately_WhenNewEventArrives()
    {
        var tempDir = CreateTempDir();
        try
        {
            using var state = new DaemonState(new FakeSystemMetrics(), tempDir);
            var initial = state.GetEventsSince(0, 0);
            var sw = Stopwatch.StartNew();

            var waitTask = state.WaitForEventsAsync(initial.LastEventId, timeoutMs: 3000);

            await Task.Delay(60);
            state.SetPressureMode(PressureMode.Spiky);

            var response = await waitTask;
            sw.Stop();

            Assert.NotEmpty(response.Events);
            Assert.Contains(response.Events, e => e.Message == "pressure mode updated");
            Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected early wakeup, took {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task WaitForEventsAsync_UnblocksImmediately_OnCancellation()
    {
        var tempDir = CreateTempDir();
        try
        {
            using var state = new DaemonState(new FakeSystemMetrics(), tempDir);
            var initial = state.GetEventsSince(0, 0);
            using var cts = new CancellationTokenSource(80);
            var sw = Stopwatch.StartNew();

            var response = await state.WaitForEventsAsync(initial.LastEventId, timeoutMs: 3000, cts.Token);

            sw.Stop();
            Assert.Empty(response.Events);
            Assert.Equal(initial.LastEventId, response.LastEventId);
            Assert.True(sw.ElapsedMilliseconds < 1200, $"Expected fast cancellation wakeup, took {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task WaitForEventsAsync_UnblocksImmediately_OnNotifyHostStopping()
    {
        var tempDir = CreateTempDir();
        try
        {
            using var state = new DaemonState(new FakeSystemMetrics(), tempDir);
            var initial = state.GetEventsSince(0, 0);
            var sw = Stopwatch.StartNew();

            var waitTask = state.WaitForEventsAsync(initial.LastEventId, timeoutMs: 3000);
            await Task.Delay(50);
            state.NotifyHostStopping();

            var response = await waitTask;
            sw.Stop();

            Assert.Contains(response.Events, e => e.Message == "daemon host stopping");
            Assert.True(sw.ElapsedMilliseconds < 1200, $"Expected immediate stop wakeup, took {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-50, 3000)]
    [InlineData(500, 500)]
    [InlineData(3500, 3500)]
    [InlineData(99999, 3500)]
    public void ClampEventStreamTimeoutMs_EnforcesSafeRange(int input, int expected)
    {
        Assert.Equal(expected, DaemonState.ClampEventStreamTimeoutMs(input));
    }

    // =========================================================================
    // LEASEGATE-LITE-04: Loopback Auth, Host Filtering, Browser Origin Checks, ACLs
    // =========================================================================

    [Theory]
    [InlineData("attacker.example")]
    [InlineData("attacker.example:5177")]
    [InlineData("evil.localhost")]
    [InlineData("192.168.1.10:5177")]
    [InlineData("")]
    public async Task SecurityMiddleware_RejectsNonLoopbackHost_WithHttp400(string host)
    {
        var tempDir = CreateTempDir();
        try
        {
            using var state = new DaemonState(new FakeSystemMetrics(), tempDir);
            var calledNext = false;
            var middleware = new DaemonSecurityMiddleware(_ =>
            {
                calledNext = true;
                return Task.CompletedTask;
            }, "expected-secret-token");

            var context = CreateHttpContext(host: host, authToken: "expected-secret-token");
            await middleware.InvokeAsync(context, state);

            Assert.False(calledNext);
            Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Theory]
    [InlineData("https://evil.example", null, null)]
    [InlineData(null, "https://evil.example/page", null)]
    [InlineData(null, null, "cross-site")]
    [InlineData(null, null, "same-site")]
    public async Task SecurityMiddleware_RejectsBrowserHeaders_WithHttp403(
        string? origin,
        string? referer,
        string? secFetchSite)
    {
        var tempDir = CreateTempDir();
        try
        {
            using var state = new DaemonState(new FakeSystemMetrics(), tempDir);
            var calledNext = false;
            var middleware = new DaemonSecurityMiddleware(_ =>
            {
                calledNext = true;
                return Task.CompletedTask;
            }, "expected-secret-token");

            var context = CreateHttpContext(
                host: "localhost:5177",
                authToken: "expected-secret-token",
                origin: origin,
                referer: referer,
                secFetchSite: secFetchSite);

            await middleware.InvokeAsync(context, state);

            Assert.False(calledNext);
            Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("wrong")]
    [InlineData("expected-secret-tokeX")]
    public async Task SecurityMiddleware_RejectsMissingOrInvalidToken_WithHttp401(string? providedToken)
    {
        var tempDir = CreateTempDir();
        try
        {
            using var state = new DaemonState(new FakeSystemMetrics(), tempDir);
            var calledNext = false;
            var middleware = new DaemonSecurityMiddleware(_ =>
            {
                calledNext = true;
                return Task.CompletedTask;
            }, "expected-secret-token");

            var context = CreateHttpContext(
                host: "localhost:5177",
                authToken: providedToken,
                clientAppId: "unauth-caller");

            await middleware.InvokeAsync(context, state);

            Assert.False(calledNext);
            Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
            Assert.DoesNotContain(state.GetProfiles().RecentlySeenApps, c => c.ClientAppId == "unauth-caller");
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Theory]
    [InlineData("localhost:5177")]
    [InlineData("127.0.0.1:5177")]
    [InlineData("[::1]:5177")]
    public async Task SecurityMiddleware_AllowsLoopbackWithValidToken_AndRegistersClient(string host)
    {
        var tempDir = CreateTempDir();
        try
        {
            using var state = new DaemonState(new FakeSystemMetrics(), tempDir);
            var calledNext = false;
            var middleware = new DaemonSecurityMiddleware(_ =>
            {
                calledNext = true;
                return Task.CompletedTask;
            }, "expected-secret-token");

            var context = CreateHttpContext(
                host: host,
                authToken: "expected-secret-token",
                clientAppId: "trusted-app");

            await middleware.InvokeAsync(context, state);

            Assert.True(calledNext);
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            Assert.Contains(state.GetProfiles().RecentlySeenApps, c => c.ClientAppId == "trusted-app");
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public void DaemonAuthValidator_ValidateToken_UsesConstantTimeComparison()
    {
        const string expected = "0123456789abcdef0123456789abcdef";

        Assert.True(DaemonAuthValidator.ValidateToken(expected, expected));
        Assert.False(DaemonAuthValidator.ValidateToken("0123456789abcdef0123456789abcde0", expected));
        Assert.False(DaemonAuthValidator.ValidateToken("short", expected));
        Assert.False(DaemonAuthValidator.ValidateToken(null, expected));
        Assert.False(DaemonAuthValidator.ValidateToken(string.Empty, expected));
    }

    [Fact]
    public async Task DaemonAuthHandler_AttachesToken_AndReloadsOnceOn401_IncludingPostBody()
    {
        var tempDir = CreateTempDir();
        try
        {
            var tokenPath = Path.Combine(tempDir, "daemon.token");
            File.WriteAllText(tokenPath, "stale-token");

            var loader = new DaemonAuthTokenLoader(tokenPath);
            var seenTokens = new List<string?>();
            var seenBodies = new List<string>();
            var attempts = 0;

            var inner = new StubHttpMessageHandler(async (req, ct) =>
            {
                attempts++;
                req.Headers.TryGetValues(DaemonAuthHandler.AuthHeaderName, out var vals);
                var token = vals?.FirstOrDefault();
                seenTokens.Add(token);
                if (req.Content is not null)
                {
                    seenBodies.Add(await req.Content.ReadAsStringAsync(ct));
                }

                if (attempts == 1)
                {
                    // Simulate daemon rotating token on disk before retry
                    File.WriteAllText(tokenPath, "fresh-token");
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                return new HttpResponseMessage(HttpStatusCode.OK);
            });

            using var client = new HttpClient(new DaemonAuthHandler(loader, inner))
            {
                BaseAddress = new Uri("http://localhost:5177")
            };

            var response = await client.PostAsJsonAsync("/preset/apply", new PresetApplyRequest { Name = "Quiet" });

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2, attempts);
            Assert.Equal(ExpectedRotatedTokens, seenTokens);
            Assert.Equal(2, seenBodies.Count);
            Assert.Contains("Quiet", seenBodies[1], StringComparison.Ordinal);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public void DaemonTokenStore_CreatesOwnerOnlyAclTokenFile_OnWindows()
    {
        var tempDir = CreateTempDir();
        try
        {
            var tokenPath = Path.Combine(tempDir, "daemon.token");
            var (token, returnedPath) = DaemonTokenStore.LoadOrCreateToken(tokenPath);

            Assert.Equal(tokenPath, returnedPath);
            Assert.Equal(64, token.Length); // 32 bytes hex-encoded
            Assert.Equal(token, File.ReadAllText(tokenPath).Trim());

            if (OperatingSystem.IsWindows())
            {
                var security = new FileInfo(tokenPath).GetAccessControl();
                Assert.True(security.AreAccessRulesProtected);

                using var identity = WindowsIdentity.GetCurrent();
                var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>()
                    .ToList();

                var singleRule = Assert.Single(rules);
                Assert.Equal(identity.User, singleRule.IdentityReference);
                Assert.Equal(AccessControlType.Allow, singleRule.AccessControlType);
                Assert.True(singleRule.FileSystemRights.HasFlag(FileSystemRights.FullControl));
            }
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    // =========================================================================
    // LEASEGATE-LITE-06: Lock-Free I/O, Non-Blocking Metrics, Atomic Persistence, Dispose
    // =========================================================================

    [Fact]
    public async Task Concurrency_SlowMetrics_DoesNotBlockStatusConfigProfilesOrRegisterClient()
    {
        var tempDir = CreateTempDir();
        var blockingMetrics = new BlockingSystemMetrics();
        try
        {
            using var state = new DaemonState(blockingMetrics, tempDir);
            // Allow background sampler to enter GetCpuPercent() and block on the gate
            await Task.Delay(50);

            var sw = Stopwatch.StartNew();

            var registerTask = Task.Run(() =>
            {
                for (var i = 0; i < 50; i++)
                {
                    state.RegisterClient($"fast-client-{i}", "proc", "sig");
                }
            });
            var configTask = Task.Run(() => state.GetConfig());
            var profilesTask = Task.Run(() => state.GetProfiles());
            var statusTask = Task.Run(() => state.GetStatus());

            await Task.WhenAll(registerTask, configTask, profilesTask, statusTask);
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 5000,
                $"Expected non-blocking completion while metrics blocked, took {sw.ElapsedMilliseconds}ms");
            Assert.NotNull(await statusTask);
            Assert.NotNull(await configTask);
            Assert.NotNull(await profilesTask);
            Assert.NotEmpty(state.GetProfiles().RecentlySeenApps);
        }
        finally
        {
            blockingMetrics.Release();
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task Concurrency_ExportDiagnostics_DoesNotStallConcurrentReadsOrRegistrations()
    {
        var tempDir = CreateTempDir();
        string? exportedZip = null;
        try
        {
            using var state = new DaemonState(new FakeSystemMetrics(), tempDir);
            for (var i = 0; i < 50; i++)
            {
                state.SetPressureMode(i % 2 == 0 ? PressureMode.Normal : PressureMode.Spiky);
            }

            var exportTask = Task.Run(() => state.ExportDiagnostics(includePaths: false, includeVerbose: true));
            var readers = Enumerable.Range(0, 8).Select(idx => Task.Run(() =>
            {
                state.RegisterClient($"reader-{idx}", "proc", "sig");
                _ = state.GetConfig();
                _ = state.GetProfiles();
                _ = state.GetStatus();
            })).ToArray();

            await Task.WhenAll(readers);
            var export = await exportTask;
            exportedZip = export.OutputPath;

            Assert.True(export.Exported);
            Assert.True(File.Exists(export.OutputPath));
        }
        finally
        {
            if (exportedZip is not null && File.Exists(exportedZip))
            {
                File.Delete(exportedZip);
            }
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public void AtomicPersistence_SurvivesReload_WithNoStrayTempFiles()
    {
        var tempDir = CreateTempDir();
        try
        {
            using (var state = new DaemonState(new FakeSystemMetrics(), tempDir))
            {
                var config = state.GetConfig();
                config.MaxConcurrency = 12;
                config.RequestsPerMinute = 333;
                Assert.True(state.ApplyConfig(config).Success);
                Assert.True(state.SetNotificationsEnabled(true).Success);
            }

            var strayTemps = Directory.GetFiles(tempDir, "*.tmp");
            Assert.Empty(strayTemps);

            using (var reloaded = new DaemonState(new FakeSystemMetrics(), tempDir))
            {
                var loadedConfig = reloaded.GetConfig();
                Assert.Equal(12, loadedConfig.MaxConcurrency);
                Assert.Equal(333, loadedConfig.RequestsPerMinute);
                Assert.True(reloaded.GetNotificationsSettings().Enabled);
            }
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public void BackgroundEventWriter_DrainsPendingEventsOnDispose_WithoutDeadlock()
    {
        var tempDir = CreateTempDir();
        try
        {
            using (var state = new DaemonState(new FakeSystemMetrics(), tempDir))
            {
                for (var i = 0; i < 25; i++)
                {
                    state.SetBackgroundPause(i % 2 == 0);
                }
            }

            var eventLogPath = Path.Combine(tempDir, "leasegatelite-events.jsonl");
            Assert.True(File.Exists(eventLogPath));
            var lines = File.ReadAllLines(eventLogPath);
            Assert.True(lines.Length >= 26, $"Expected startup + 25 events drained, got {lines.Length}");
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    // =========================================================================
    // LEASEGATE-LITE-07: Diagnostics Redaction, Shared Redactor, Hardened Crash Logs
    // =========================================================================

    [Theory]
    [InlineData("prefix prompt=line1\nline2\nsecret line3", false, "prefix prompt=[REDACTED]")]
    [InlineData("prefix PROMPT: multi\r\nline\r\nsecret", true, "prefix prompt=[REDACTED]")]
    [InlineData(@"unc error \\host\share\secret\file.txt", false, "unc error [PATH]")]
    [InlineData("forward slash C:/Users/alice/secret/config.json", false, "forward slash [PATH]")]
    [InlineData("forward slash C:/Users/alice/secret/config.json", true, "forward slash C:/Users/alice/secret/config.json")]
    public void SensitiveDataRedactor_RedactsMultilinePromptsUncAndForwardSlashPaths(
        string input,
        bool includePaths,
        string expected)
    {
        Assert.Equal(expected, SensitiveDataRedactor.RedactSensitiveText(input, includePaths));
        Assert.Equal(expected, DaemonState.RedactSensitiveText(input, includePaths));
    }

    [Fact]
    public void ExportDiagnostics_RedactsStatusConfigPathAndDegradedReason_WhenIncludePathsFalse()
    {
        var tempDir = CreateTempDir();
        string? zipRedacted = null;
        string? zipWithPaths = null;
        try
        {
            var metrics = new FailingPathSystemMetrics
            {
                FailureMessage = @"Failed reading C:\Users\alice\private\metrics.dat and \\fileserver\team\secret with prompt=hidden line1" + "\nline2"
            };
            using var state = new DaemonState(metrics, tempDir);
            var liveStatus = state.GetStatus();

            // Live status preserves full paths and raw degraded reason
            Assert.True(liveStatus.DegradedMode);
            Assert.Contains(tempDir, liveStatus.ConfigFilePath, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"C:\Users\alice\private\metrics.dat", liveStatus.DegradedReason, StringComparison.Ordinal);

            // Privacy-first export redacts status.ConfigFilePath and status.DegradedReason
            var exportRedacted = state.ExportDiagnostics(includePaths: false, includeVerbose: false);
            zipRedacted = exportRedacted.OutputPath;

            var bundleJsonRedacted = ReadBundleJsonFromZip(zipRedacted);
            using (var doc = JsonDocument.Parse(bundleJsonRedacted))
            {
                var statusElem = doc.RootElement.GetProperty("status");
                var exportedConfigPath = statusElem.GetProperty("ConfigFilePath").GetString();
                var exportedDegradedReason = statusElem.GetProperty("DegradedReason").GetString();

                Assert.Equal("leasegatelite.config.json", exportedConfigPath);
                Assert.DoesNotContain(tempDir, exportedConfigPath!, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("alice", exportedDegradedReason!, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("fileserver", exportedDegradedReason!, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("hidden", exportedDegradedReason!, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("line2", exportedDegradedReason!, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("[PATH]", exportedDegradedReason!, StringComparison.Ordinal);
            }

            // Export with includePaths: true preserves paths while still redacting prompts
            var exportWithPaths = state.ExportDiagnostics(includePaths: true, includeVerbose: false);
            zipWithPaths = exportWithPaths.OutputPath;

            var bundleJsonWithPaths = ReadBundleJsonFromZip(zipWithPaths);
            using (var doc = JsonDocument.Parse(bundleJsonWithPaths))
            {
                var statusElem = doc.RootElement.GetProperty("status");
                var exportedConfigPath = statusElem.GetProperty("ConfigFilePath").GetString();
                var exportedDegradedReason = statusElem.GetProperty("DegradedReason").GetString();

                Assert.Contains(tempDir, exportedConfigPath!, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(@"C:\Users\alice\private\metrics.dat", exportedDegradedReason!, StringComparison.Ordinal);
                Assert.DoesNotContain("hidden", exportedDegradedReason!, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("line2", exportedDegradedReason!, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("prompt=[REDACTED]", exportedDegradedReason!, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (zipRedacted is not null && File.Exists(zipRedacted))
            {
                File.Delete(zipRedacted);
            }
            if (zipWithPaths is not null && File.Exists(zipWithPaths))
            {
                File.Delete(zipWithPaths);
            }
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public void CrashLogWriter_RedactsSensitiveData_EnforcesOwnerOnlyAcl_AndRotatesAtSizeCap()
    {
        var tempDir = CreateTempDir();
        try
        {
            var logDir = Path.Combine(tempDir, "logs");
            var writer = new CrashLogWriter(logDir, maxFileBytes: 1024);

            Assert.True(writer.EnsureSecureDirectory());

            if (OperatingSystem.IsWindows())
            {
                var security = new DirectoryInfo(logDir).GetAccessControl();
                Assert.True(security.AreAccessRulesProtected);

                using var identity = WindowsIdentity.GetCurrent();
                var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>()
                    .ToList();

                var singleRule = Assert.Single(rules);
                Assert.Equal(identity.User, singleRule.IdentityReference);
                Assert.Equal(AccessControlType.Allow, singleRule.AccessControlType);
                Assert.True(singleRule.FileSystemRights.HasFlag(FileSystemRights.FullControl));
            }

            writer.Append(
                "leasegate-crash.log",
                "UNHANDLED",
                @"Crash at C:\Users\alice\secret.cs and \\corp\share\key.pem with prompt=my secret" + "\nsecond line");

            var logPath = Path.Combine(logDir, "leasegate-crash.log");
            var content = File.ReadAllText(logPath);
            Assert.DoesNotContain("alice", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("corp", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("my secret", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("second line", content, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[PATH]", content, StringComparison.Ordinal);

            // Exceed 1024-byte cap to trigger single-file .old rotation
            var filler = new string('x', 300);
            for (var i = 0; i < 6; i++)
            {
                writer.Append("leasegate-crash.log", "UNHANDLED", $"entry-{i}-{filler}");
            }

            var rotatedPath = logPath + ".old";
            Assert.True(File.Exists(logPath));
            Assert.True(File.Exists(rotatedPath));
            Assert.True(new FileInfo(logPath).Length <= 1024);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public void DaemonAppSettings_RestrictsAllowedHostsToLoopback()
    {
        var appSettingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        Assert.True(File.Exists(appSettingsPath), $"Expected appsettings.json at {appSettingsPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(appSettingsPath));
        var allowedHosts = doc.RootElement.GetProperty("AllowedHosts").GetString();
        Assert.Equal("localhost;127.0.0.1;[::1]", allowedHosts);
    }

    private static string ReadBundleJsonFromZip(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entry = archive.GetEntry("bundle.json");
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open());
        return reader.ReadToEnd();
    }
}
