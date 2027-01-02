using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LeaseGateLite.Contracts;
using LeaseGateLite.Daemon;
using Xunit;

namespace LeaseGateLite.Tests;

public sealed class DaemonLifecycleAndHostTests
{
    private sealed class InMemoryAutostartRegistryStore : IAutostartRegistryStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        public bool FailOpenKey { get; set; }

        public string? GetValue(string keyPath, string valueName)
        {
            return _values.TryGetValue($"{keyPath}::{valueName}", out var value) ? value : null;
        }

        public bool SetValue(string keyPath, string valueName, string value)
        {
            if (FailOpenKey)
            {
                return false;
            }

            _values[$"{keyPath}::{valueName}"] = value;
            return true;
        }

        public bool DeleteValue(string keyPath, string valueName)
        {
            if (FailOpenKey)
            {
                return false;
            }

            _values.Remove($"{keyPath}::{valueName}");
            return true;
        }
    }

    private sealed class FakeAutostartService : IAutostartService
    {
        public bool Enabled { get; set; }
        public bool ShouldFailSet { get; set; }

        public AutostartStatusResponse GetStatus()
        {
            return new AutostartStatusResponse
            {
                Supported = true,
                Enabled = Enabled,
                Mechanism = "fake-test-store",
                Command = "\"LeaseGateLite.Daemon.exe\" --run --require-auth",
                Message = Enabled ? "autostart enabled" : "autostart disabled"
            };
        }

        public ServiceCommandResponse SetEnabled(bool enabled)
        {
            if (ShouldFailSet)
            {
                return new ServiceCommandResponse { Success = false, Message = "simulated autostart failure" };
            }

            Enabled = enabled;
            return new ServiceCommandResponse
            {
                Success = true,
                Message = enabled ? "autostart enabled" : "autostart disabled"
            };
        }
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"leasegatelite-hosttest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private static HttpClient CreateAuthenticatedClient(string baseUrl, string tokenPath)
    {
        var loader = new DaemonAuthTokenLoader(tokenPath);
        var authHandler = new DaemonAuthHandler(loader, new HttpClientHandler());
        var client = new HttpClient(authHandler, disposeHandler: true)
        {
            BaseAddress = new Uri(baseUrl),
            Timeout = TimeSpan.FromSeconds(5)
        };
        client.DefaultRequestHeaders.Add("X-Client-AppId", "LeaseGateLite.Tests");
        client.DefaultRequestHeaders.Add("X-Process-Name", "LeaseGateLite.Tests");
        return client;
    }

    // =========================================================================
    // AutostartManager Unit Tests (Cross-platform, zero live HKCU writes)
    // =========================================================================

    [Fact]
    public void AutostartManager_FormatLaunchCommand_HandlesDotnetHostAndStandaloneExe()
    {
        var hostedWin = AutostartManager.FormatLaunchCommand(
            @"C:\Program Files\dotnet\dotnet.exe",
            @"C:\Apps\LeaseGateLite\LeaseGateLite.Daemon.dll");
        Assert.Equal("\"C:\\Program Files\\dotnet\\dotnet.exe\" \"C:\\Apps\\LeaseGateLite\\LeaseGateLite.Daemon.dll\" --run --require-auth", hostedWin);

        // Must reject duplicate dotnet.exe as the assembly path
        var duplicateDotnet = AutostartManager.FormatLaunchCommand(
            @"C:\Program Files\dotnet\dotnet.exe",
            @"C:\Program Files\dotnet\dotnet.exe");
        Assert.Equal(string.Empty, duplicateDotnet);

        // Must reject missing entry assembly under dotnet.exe
        var missingDll = AutostartManager.FormatLaunchCommand(@"C:\Program Files\dotnet\dotnet.exe", string.Empty);
        Assert.Equal(string.Empty, missingDll);

        // Standalone apphost executable
        var standalone = AutostartManager.FormatLaunchCommand(
            @"C:\Users\demo\AppData\Local\LeaseGateLite\daemon\LeaseGateLite.Daemon.exe",
            @"C:\Users\demo\AppData\Local\LeaseGateLite\daemon\LeaseGateLite.Daemon.dll");
        Assert.Equal("\"C:\\Users\\demo\\AppData\\Local\\LeaseGateLite\\daemon\\LeaseGateLite.Daemon.exe\" --run --require-auth", standalone);

        // Empty process path returns empty command
        Assert.Equal(string.Empty, AutostartManager.FormatLaunchCommand(string.Empty, "ignored.dll"));
    }

    [Fact]
    public void AutostartManager_SetEnabledCore_RejectsEmptyCommandAndTogglesRegistryStore()
    {
        var store = new InMemoryAutostartRegistryStore();

        // Empty command must fail without writing an empty registry value
        var emptyResult = AutostartManager.SetEnabledCore(true, isWindows: true, store, () => string.Empty);
        Assert.False(emptyResult.Success);
        Assert.Null(store.GetValue(AutostartManager.RunKeyPath, AutostartManager.ValueName));

        // Valid command writes value and enables status
        const string validCmd = "\"C:\\Apps\\LeaseGateLite.Daemon.exe\" --run --require-auth";
        var enableResult = AutostartManager.SetEnabledCore(true, isWindows: true, store, () => validCmd);
        Assert.True(enableResult.Success);
        Assert.Equal(validCmd, store.GetValue(AutostartManager.RunKeyPath, AutostartManager.ValueName));

        var statusEnabled = AutostartManager.GetStatusCore(true, store, () => validCmd);
        Assert.True(statusEnabled.Supported);
        Assert.True(statusEnabled.Enabled);
        Assert.Equal(validCmd, statusEnabled.Command);

        // Disabling removes value
        var disableResult = AutostartManager.SetEnabledCore(false, isWindows: true, store, () => validCmd);
        Assert.True(disableResult.Success);
        Assert.Null(store.GetValue(AutostartManager.RunKeyPath, AutostartManager.ValueName));

        var statusDisabled = AutostartManager.GetStatusCore(true, store, () => validCmd);
        Assert.True(statusDisabled.Supported);
        Assert.False(statusDisabled.Enabled);

        // Non-Windows fallback reports unsupported cleanly
        var nonWinStatus = AutostartManager.GetStatusCore(false, store, () => validCmd);
        Assert.False(nonWinStatus.Supported);
        Assert.False(nonWinStatus.Enabled);

        var nonWinEnable = AutostartManager.SetEnabledCore(true, isWindows: false, store, () => validCmd);
        Assert.False(nonWinEnable.Success);
    }

    // =========================================================================
    // SingleInstanceGuard Idempotency Tests
    // =========================================================================

    [Fact]
    public void SingleInstanceGuard_EnforcesSingleAcquisition_AndDisposeIsIdempotent()
    {
        var mutexName = $"Local\\LeaseGateLite.Test.{Guid.NewGuid():N}";
        var first = new SingleInstanceGuard(mutexName);
        var second = new SingleInstanceGuard(mutexName);

        Assert.True(first.Acquired);
        Assert.False(second.Acquired);

        // Repeated Dispose() calls must never throw ObjectDisposedException
        second.Dispose();
        second.Dispose();

        first.Dispose();
        first.Dispose();
        first.Dispose();
    }

    // =========================================================================
    // DaemonCliRouter Unit Tests
    // =========================================================================

    [Fact]
    public void DaemonCliRouter_HandlesAllFlagsAndRejectsUnknownFlags()
    {
        var fakeAutostart = new FakeAutostartService();

        using (var sw = new StringWriter())
        {
            var res = DaemonCliRouter.TryHandleCliArgs(["--install-autostart"], sw, fakeAutostart.SetEnabled, fakeAutostart.GetStatus, () => false);
            Assert.True(res.Handled);
            Assert.Equal(0, res.ExitCode);
            Assert.True(fakeAutostart.Enabled);
            Assert.Contains("autostart enabled", sw.ToString(), StringComparison.Ordinal);
        }

        using (var sw = new StringWriter())
        {
            var res = DaemonCliRouter.TryHandleCliArgs(["--status"], sw, fakeAutostart.SetEnabled, fakeAutostart.GetStatus, () => true);
            Assert.True(res.Handled);
            Assert.Equal(0, res.ExitCode);
            var text = sw.ToString();
            Assert.Contains("running=True", text, StringComparison.Ordinal);
            Assert.Contains("autostartEnabled=True", text, StringComparison.Ordinal);
        }

        using (var sw = new StringWriter())
        {
            var res = DaemonCliRouter.TryHandleCliArgs(["--uninstall-autostart"], sw, fakeAutostart.SetEnabled, fakeAutostart.GetStatus, () => false);
            Assert.True(res.Handled);
            Assert.Equal(0, res.ExitCode);
            Assert.False(fakeAutostart.Enabled);
        }

        using (var sw = new StringWriter())
        {
            var res = DaemonCliRouter.TryHandleCliArgs(["--not-a-real-flag"], sw, fakeAutostart.SetEnabled, fakeAutostart.GetStatus, () => false);
            Assert.True(res.Handled);
            Assert.Equal(1, res.ExitCode);
            Assert.Contains("Unknown flag", sw.ToString(), StringComparison.Ordinal);
        }

        using (var sw = new StringWriter())
        {
            var res = DaemonCliRouter.TryHandleCliArgs(["--run", "--require-auth", "--enable-simulation"], sw, fakeAutostart.SetEnabled, fakeAutostart.GetStatus, () => false);
            Assert.False(res.Handled);
            Assert.Equal(0, res.ExitCode);
            Assert.True(res.EnableSimulation);
        }
    }

    // =========================================================================
    // Real Kestrel Host Integration Tests (ephemeral port 127.0.0.1:0)
    // =========================================================================

    [Fact]
    public async Task DaemonHost_AllEndpointsAuthEventLongPollAndSimulationGating_WorkEndToEnd()
    {
        var tempDir = CreateTempDir();
        var tokenPath = Path.Combine(tempDir, "daemon.token");
        var fakeAutostart = new FakeAutostartService();

        await using var app = DaemonAppBuilder.BuildApp(
            Array.Empty<string>(),
            new DaemonHostOptions(
                EnableSimulation: false,
                RequireAuth: true,
                ListenUrl: "http://127.0.0.1:0",
                TokenPath: tokenPath,
                RuntimeDirectory: tempDir,
                SystemMetrics: new FakeSystemMetrics(),
                AutostartService: fakeAutostart,
                EnvironmentName: "Production"));

        try
        {
            await app.StartAsync();
            var baseUrl = app.Urls.Single();

            // 1. Unauthenticated and invalid-token requests are rejected with HTTP 401
            using var rawClient = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(5) };
            var missingAuth = await rawClient.GetAsync("/status");
            Assert.Equal(HttpStatusCode.Unauthorized, missingAuth.StatusCode);

            using (var wrongTokenReq = new HttpRequestMessage(HttpMethod.Get, "/status"))
            {
                wrongTokenReq.Headers.Add(DaemonAuthHandler.AuthHeaderName, "wrong-token");
                var wrongAuth = await rawClient.SendAsync(wrongTokenReq);
                Assert.Equal(HttpStatusCode.Unauthorized, wrongAuth.StatusCode);
            }

            // 2. Browser cross-origin headers are rejected with HTTP 403
            var token = (await File.ReadAllTextAsync(tokenPath)).Trim();
            using (var originReq = new HttpRequestMessage(HttpMethod.Get, "/status"))
            {
                originReq.Headers.Add(DaemonAuthHandler.AuthHeaderName, token);
                originReq.Headers.Add("Origin", "https://evil.example");
                var originRes = await rawClient.SendAsync(originReq);
                Assert.Equal(HttpStatusCode.Forbidden, originRes.StatusCode);
            }

            // 3. Authenticated client using DaemonAuthHandler succeeds across ALL Minimal API endpoints
            using var client = CreateAuthenticatedClient(baseUrl, tokenPath);

            var status = await client.GetFromJsonAsync<StatusSnapshot>("/status");
            Assert.NotNull(status);
            Assert.True(status!.Connected);
            Assert.Equal(DaemonVersionInfo.Current, status.DaemonVersion);

            var config = await client.GetFromJsonAsync<LiteConfig>("/config");
            Assert.NotNull(config);
            var defaults = await client.GetFromJsonAsync<LiteConfig>("/config/defaults");
            Assert.NotNull(defaults);

            config!.MaxConcurrency = 10;
            var applyOk = await client.PostAsJsonAsync("/config", config);
            Assert.Equal(HttpStatusCode.OK, applyOk.StatusCode);

            var invalidConfig = new LiteConfig { MaxConcurrency = 999 };
            var applyBad = await client.PostAsJsonAsync("/config", invalidConfig);
            Assert.Equal(HttpStatusCode.BadRequest, applyBad.StatusCode);

            var resetRes = await client.PostAsync("/config/reset?apply=true", null);
            Assert.Equal(HttpStatusCode.OK, resetRes.StatusCode);

            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/service/stop", null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/service/start", null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/service/restart", null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/service/pause-background?paused=true", null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/service/pause-background?paused=false", null)).StatusCode);

            var autostartStatus = await client.GetFromJsonAsync<AutostartStatusResponse>("/autostart/status");
            Assert.NotNull(autostartStatus);
            Assert.False(autostartStatus!.Enabled);

            var autostartEnable = await client.PostAsJsonAsync("/autostart", new AutostartUpdateRequest { Enabled = true });
            Assert.Equal(HttpStatusCode.OK, autostartEnable.StatusCode);
            Assert.True(fakeAutostart.Enabled);

            fakeAutostart.ShouldFailSet = true;
            var autostartFail = await client.PostAsJsonAsync("/autostart", new AutostartUpdateRequest { Enabled = false });
            Assert.Equal(HttpStatusCode.BadRequest, autostartFail.StatusCode);
            fakeAutostart.ShouldFailSet = false;

            var notifications = await client.GetFromJsonAsync<NotificationsSettingsResponse>("/notifications");
            Assert.NotNull(notifications);
            var notificationsUpdate = await client.PostAsJsonAsync("/notifications", new NotificationsUpdateRequest { Enabled = true });
            Assert.Equal(HttpStatusCode.OK, notificationsUpdate.StatusCode);

            var preview = await client.GetFromJsonAsync<DiagnosticsPreviewResponse>("/diagnostics/preview?includePaths=false&includeVerbose=false");
            Assert.NotNull(preview);
            var exportRes = await client.PostAsync("/diagnostics/export?includePaths=false&includeVerbose=false", null);
            Assert.Equal(HttpStatusCode.OK, exportRes.StatusCode);
            var exported = await exportRes.Content.ReadFromJsonAsync<DiagnosticsExportResponse>();
            Assert.NotNull(exported);
            Assert.True(exported!.Exported);
            Assert.True(File.Exists(exported.OutputPath));

            var presets = await client.GetFromJsonAsync<List<PresetDefinition>>("/presets");
            Assert.NotNull(presets);
            Assert.Equal(3, presets!.Count);

            var presetPreview = await client.PostAsJsonAsync("/preset/preview", new PresetApplyRequest { Name = "Quiet" });
            Assert.Equal(HttpStatusCode.OK, presetPreview.StatusCode);
            var presetApplyOk = await client.PostAsJsonAsync("/preset/apply", new PresetApplyRequest { Name = "Balanced" });
            Assert.Equal(HttpStatusCode.OK, presetApplyOk.StatusCode);
            var presetApplyBad = await client.PostAsJsonAsync("/preset/apply", new PresetApplyRequest { Name = "DoesNotExist" });
            Assert.Equal(HttpStatusCode.BadRequest, presetApplyBad.StatusCode);

            var profileApplyOk = await client.PostAsJsonAsync("/profiles/apply", new SetAppProfileRequest
            {
                ClientAppId = "host-test-app",
                ProcessName = "host-test-proc",
                MaxConcurrency = 4
            });
            Assert.Equal(HttpStatusCode.OK, profileApplyOk.StatusCode);
            var profileApplyBad = await client.PostAsJsonAsync("/profiles/apply", new SetAppProfileRequest { ClientAppId = "" });
            Assert.Equal(HttpStatusCode.BadRequest, profileApplyBad.StatusCode);

            var profiles = await client.GetFromJsonAsync<ProfilesSnapshotResponse>("/profiles");
            Assert.NotNull(profiles);
            Assert.Contains(profiles!.Overrides, o => o.ClientAppId == "host-test-app");

            var tail = await client.GetFromJsonAsync<EventTailResponse>("/events/tail?n=20");
            Assert.NotNull(tail);
            Assert.NotEmpty(tail!.Events);

            // 4. /events/stream long-poll timeout & early wakeup over live HTTP
            var lastId = tail.Events[^1].Id;
            var swTimeout = Stopwatch.StartNew();
            var emptyStream = await client.GetFromJsonAsync<EventStreamResponse>($"/events/stream?sinceId={lastId}&timeoutMs=150");
            swTimeout.Stop();
            Assert.NotNull(emptyStream);
            Assert.Empty(emptyStream!.Events);
            Assert.InRange(swTimeout.ElapsedMilliseconds, 80, 4500);

            var swWake = Stopwatch.StartNew();
            var wakeTask = client.GetFromJsonAsync<EventStreamResponse>($"/events/stream?sinceId={lastId}&timeoutMs=2500");
            await Task.Delay(75);
            await client.PostAsync("/service/pause-background?paused=true", null);
            var woken = await wakeTask;
            swWake.Stop();
            Assert.NotNull(woken);
            Assert.NotEmpty(woken!.Events);
            Assert.True(swWake.ElapsedMilliseconds < 2000, $"Expected early HTTP stream wakeup, took {swWake.ElapsedMilliseconds}ms");

            // 5. Simulation routes are disabled (404) when EnableSimulation is false in Production
            var simPressureDisabled = await client.PostAsJsonAsync("/simulate/pressure", new SimulatePressureRequest { Mode = PressureMode.Spiky });
            Assert.Equal(HttpStatusCode.NotFound, simPressureDisabled.StatusCode);
            var simFloodDisabled = await client.PostAsJsonAsync("/simulate/flood", new SimulateFloodRequest { InteractiveRequests = 5 });
            Assert.Equal(HttpStatusCode.NotFound, simFloodDisabled.StatusCode);

            // 6. Oversized payload (> 64 KiB) is rejected by Kestrel MaxRequestBodySize
            using var hugeBody = new StringContent(new string('x', 80 * 1024), Encoding.UTF8, "application/json");
            var oversized = await client.PostAsync("/config", hugeBody);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);

            // 7. /service/exit triggers graceful host stop
            var exitRes = await client.PostAsync("/service/exit", null);
            Assert.Equal(HttpStatusCode.OK, exitRes.StatusCode);
        }
        finally
        {
            await app.StopAsync();
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task DaemonHost_SimulationEndpoints_EnabledWhenFlagIsSet()
    {
        var tempDir = CreateTempDir();
        var tokenPath = Path.Combine(tempDir, "daemon.token");

        await using var app = DaemonAppBuilder.BuildApp(
            Array.Empty<string>(),
            new DaemonHostOptions(
                EnableSimulation: true,
                RequireAuth: true,
                ListenUrl: "http://127.0.0.1:0",
                TokenPath: tokenPath,
                RuntimeDirectory: tempDir,
                SystemMetrics: new FakeSystemMetrics(),
                AutostartService: new FakeAutostartService(),
                EnvironmentName: "Production"));

        try
        {
            await app.StartAsync();
            var baseUrl = app.Urls.Single();
            using var client = CreateAuthenticatedClient(baseUrl, tokenPath);

            var pressureRes = await client.PostAsJsonAsync("/simulate/pressure", new SimulatePressureRequest { Mode = PressureMode.Spiky });
            Assert.Equal(HttpStatusCode.OK, pressureRes.StatusCode);

            var floodRes = await client.PostAsJsonAsync("/simulate/flood", new SimulateFloodRequest
            {
                ClientAppId = "sim-app",
                InteractiveRequests = 10,
                BackgroundRequests = 5
            });
            Assert.Equal(HttpStatusCode.OK, floodRes.StatusCode);
        }
        finally
        {
            await app.StopAsync();
            CleanupDir(tempDir);
        }
    }

    // =========================================================================
    // WindowsSystemMetrics, Config Quarantine & Event Log Redaction Tests
    // =========================================================================

    [Fact]
    public void WindowsSystemMetrics_ProbeErrorsPropagate_AndTriggerDaemonDegradedMode()
    {
        // Valid readings clamp to [0, 100]
        using var clampingMetrics = new WindowsSystemMetrics(() => 140, () => -10);
        Assert.Equal(100, clampingMetrics.GetCpuPercent());
        Assert.Equal(0, clampingMetrics.GetAvailableRamPercent());
        Assert.Equal(100, clampingMetrics.GetMemoryPressurePercent());

        // Zero total physical memory throws instead of dividing by zero or returning hardcoded 35
        Assert.Throws<InvalidOperationException>(() => WindowsSystemMetrics.ComputeAvailableRamPercent(0, 0));
        Assert.Equal(50, WindowsSystemMetrics.ComputeAvailableRamPercent(1000, 500));

        // Failing probe propagates exception so DaemonState enters DegradedMode and halves EffectiveConcurrency
        var tempDir = CreateTempDir();
        try
        {
            using var failingMetrics = new WindowsSystemMetrics(
                () => throw new InvalidOperationException("perf counter broken"),
                () => 60);
            using var state = new DaemonState(failingMetrics, tempDir);

            var status = state.GetStatus();
            Assert.True(status.DegradedMode);
            Assert.Contains("perf counter broken", status.DegradedReason, StringComparison.Ordinal);
            Assert.True(status.EffectiveConcurrency <= Math.Max(1, state.GetConfig().MaxConcurrency / 2));

            // Idempotent Dispose() on WindowsSystemMetrics
            failingMetrics.Dispose();
            failingMetrics.Dispose();
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public void DaemonState_LoadConfigAndNotifications_QuarantinesInvalidAndCorruptFiles()
    {
        var tempDir = CreateTempDir();
        try
        {
            var configPath = Path.Combine(tempDir, "leasegatelite.config.json");
            var notificationsPath = Path.Combine(tempDir, "leasegatelite.notifications.json");

            // 1. Out-of-range config JSON must fail ValidateConfig, quarantine, and fall back to defaults
            File.WriteAllText(configPath, """{"ConfigVersion":1,"MaxConcurrency":999,"SoftThresholdPercent":90,"HardThresholdPercent":60}""");
            File.WriteAllText(notificationsPath, "{not valid json!!!");

            using var state = new DaemonState(new FakeSystemMetrics(), tempDir);
            var loaded = state.GetConfig();
            Assert.Equal(state.GetDefaults().MaxConcurrency, loaded.MaxConcurrency);
            Assert.False(state.GetNotificationsSettings().Enabled);

            var backups = Directory.GetFiles(tempDir, "*.corrupt.*.bak");
            Assert.Equal(2, backups.Length);
            Assert.False(File.Exists(configPath), "Quarantine must move corrupt config file aside instead of copying.");
            Assert.False(File.Exists(notificationsPath), "Quarantine must move corrupt notifications file aside instead of copying.");

            var events = state.GetEvents(50).Events;
            Assert.Contains(events, e => e.Message.Contains("invalid configuration quarantined", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(events, e => e.Message.Contains("corrupt notifications file quarantined", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task DaemonState_QuarantineDoesNotDuplicateOnRestart_AndPersistenceFailureDoesNotMutateLiveState()
    {
        var tempDir = CreateTempDir();
        try
        {
            var configPath = Path.Combine(tempDir, "leasegatelite.config.json");
            File.WriteAllText(configPath, "{corrupt-json");

            using (var first = new DaemonState(new FakeSystemMetrics(), tempDir))
            {
                Assert.Equal(first.GetDefaults().MaxConcurrency, first.GetConfig().MaxConcurrency);
            }

            var backupsAfterFirst = Directory.GetFiles(tempDir, "*.corrupt.*.bak");
            Assert.Single(backupsAfterFirst);

            // Second restart must NOT create another backup because the corrupt source was moved aside.
            using (var second = new DaemonState(new FakeSystemMetrics(), tempDir))
            {
                Assert.Equal(second.GetDefaults().MaxConcurrency, second.GetConfig().MaxConcurrency);
            }

            var backupsAfterSecond = Directory.GetFiles(tempDir, "*.corrupt.*.bak");
            Assert.Single(backupsAfterSecond);

            // Force persistence failure by occupying config & notifications paths with directories.
            var failDir = CreateTempDir();
            try
            {
                using var state = new DaemonState(new FakeSystemMetrics(), failDir);
                var originalMax = state.GetConfig().MaxConcurrency;
                Directory.CreateDirectory(Path.Combine(failDir, "leasegatelite.config.json"));
                Directory.CreateDirectory(Path.Combine(failDir, "leasegatelite.notifications.json"));

                var candidate = state.GetConfig();
                candidate.MaxConcurrency = 16;

                var syncConfigFail = state.ApplyConfig(candidate);
                Assert.False(syncConfigFail.Success);
                Assert.Equal(originalMax, state.GetConfig().MaxConcurrency);

                var asyncConfigFail = await state.ApplyConfigAsync(candidate);
                Assert.False(asyncConfigFail.Success);
                Assert.Equal(originalMax, state.GetConfig().MaxConcurrency);

                var syncNotifFail = state.SetNotificationsEnabled(true);
                Assert.False(syncNotifFail.Success);
                Assert.False(state.GetNotificationsSettings().Enabled);

                var asyncNotifFail = await state.SetNotificationsEnabledAsync(true);
                Assert.False(asyncNotifFail.Success);
                Assert.False(state.GetNotificationsSettings().Enabled);
            }
            finally
            {
                CleanupDir(failDir);
            }
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task SharedDaemonApiClient_RoundTripsStatusPresetsPauseNotificationsAndExport()
    {
        var tempDir = CreateTempDir();
        var tokenPath = Path.Combine(tempDir, "daemon.token");

        await using var app = DaemonAppBuilder.BuildApp(
            Array.Empty<string>(),
            new DaemonHostOptions(
                EnableSimulation: false,
                RequireAuth: true,
                ListenUrl: "http://127.0.0.1:0",
                TokenPath: tokenPath,
                RuntimeDirectory: tempDir,
                SystemMetrics: new FakeSystemMetrics(),
                AutostartService: new FakeAutostartService(),
                EnvironmentName: "Production"));

        try
        {
            await app.StartAsync();
            var baseUrl = app.Urls.Single();
            using var http = CreateAuthenticatedClient(baseUrl, tokenPath);
            var api = new DaemonApiClient(http);

            var status = await api.GetStatusAsync(CancellationToken.None);
            Assert.NotNull(status);
            Assert.True(status!.Connected);

            var preset = await api.ApplyPresetAsync("Quiet", CancellationToken.None);
            Assert.NotNull(preset);
            Assert.True(preset!.Success);
            Assert.Equal(4, preset.AppliedConfig.MaxConcurrency);

            var pause = await api.SetBackgroundPauseAsync(true, CancellationToken.None);
            Assert.NotNull(pause);
            Assert.True(pause!.Success);

            var notif = await api.SetNotificationsSettingsAsync(true, CancellationToken.None);
            Assert.NotNull(notif);
            Assert.True(notif!.Success);
            Assert.True((await api.GetNotificationsSettingsAsync(CancellationToken.None))?.Enabled);

            var export = await api.ExportDiagnosticsAsync(includePaths: false, includeVerbose: false, CancellationToken.None);
            Assert.NotNull(export);
            Assert.True(export!.Exported);
            Assert.True(File.Exists(export.OutputPath));
        }
        finally
        {
            await app.StopAsync();
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public void DaemonState_PersistedEventLogAndDiagnosticsProfiles_RedactSensitivePathsAndPrompts()
    {
        var tempDir = CreateTempDir();
        try
        {
            string zipPath;
            using (var state = new DaemonState(new FakeSystemMetrics(), tempDir))
            {
                state.SetAppProfile(new SetAppProfileRequest
                {
                    ClientAppId = @"C:\Users\alice\secret\app.exe",
                    ProcessName = "secret-app",
                    PresetName = "prompt=my hidden prompt",
                    MaxConcurrency = 4
                });

                var exported = state.ExportDiagnostics(includePaths: false, includeVerbose: false);
                zipPath = exported.OutputPath;
            }

            // Event log JSONL must redact paths and prompts
            var eventLogPath = Path.Combine(tempDir, "leasegatelite-events.jsonl");
            Assert.True(File.Exists(eventLogPath));
            var eventLogText = File.ReadAllText(eventLogPath);
            Assert.DoesNotContain(@"C:\Users\alice", eventLogText, StringComparison.OrdinalIgnoreCase);

            // Exported bundle.json must redact profile ClientAppId and PresetName when includePaths is false
            using var archive = ZipFile.OpenRead(zipPath);
            var entry = archive.GetEntry("bundle.json");
            Assert.NotNull(entry);
            using var reader = new StreamReader(entry!.Open());
            var bundleJson = reader.ReadToEnd();
            Assert.DoesNotContain("alice", bundleJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("my hidden prompt", bundleJson, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    // =========================================================================
    // Desktop Client Core Helpers & SingleFlightPoller Unit Tests
    // =========================================================================

    [Fact]
    public async Task SingleFlightPoller_PreventsOverlap_BacksOffOnFailure_AndResetsOnRecovery()
    {
        var concurrentCount = 0;
        var maxConcurrent = 0;
        var attempt = 0;
        var observedDelays = new List<TimeSpan>();
        var doneSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var poller = new SingleFlightPoller(
            pollAction: async ct =>
            {
                var active = Interlocked.Increment(ref concurrentCount);
                maxConcurrent = Math.Max(maxConcurrent, active);
                try
                {
                    await Task.Delay(15, ct);
                    var n = Interlocked.Increment(ref attempt);
                    // Fail attempts 1, 2, 3 -> delays 200ms, 400ms, 800ms (capped at 800ms); succeed on 4 -> resets to 100ms
                    return n >= 4;
                }
                finally
                {
                    Interlocked.Decrement(ref concurrentCount);
                }
            },
            baseInterval: TimeSpan.FromMilliseconds(100),
            maxBackoffInterval: TimeSpan.FromMilliseconds(800),
            delayAsync: (delay, ct) =>
            {
                lock (observedDelays)
                {
                    observedDelays.Add(delay);
                    if (observedDelays.Count >= 4)
                    {
                        doneSignal.TrySetResult(true);
                    }
                }

                return Task.Delay(5, ct);
            });

        poller.Start();
        await doneSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // TriggerImmediateAsync must also respect single-flight while running
        var immediateTasks = new[]
        {
            poller.TriggerImmediateAsync(),
            poller.TriggerImmediateAsync()
        };
        await Task.WhenAll(immediateTasks);

        poller.Stop();
        Assert.False(poller.IsRunning);
        Assert.Equal(1, maxConcurrent);

        lock (observedDelays)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(200), observedDelays[0]);
            Assert.Equal(TimeSpan.FromMilliseconds(400), observedDelays[1]);
            Assert.Equal(TimeSpan.FromMilliseconds(800), observedDelays[2]);
            Assert.Equal(TimeSpan.FromMilliseconds(100), observedDelays[3]);
        }

        // Idempotent Dispose()
        poller.Dispose();
        poller.Dispose();
    }

    [Fact]
    public void DesktopClientHelpers_PresetCodecAuditMarkersTooltipAndVersion_WorkSafely()
    {
        // CustomPresetCodec handles valid, empty, corrupted, and out-of-range JSON safely
        var validJson = JsonSerializer.Serialize(new LiteConfig { MaxConcurrency = 6 });
        Assert.True(CustomPresetCodec.TryDeserialize(validJson, out var parsed, out var err));
        Assert.NotNull(parsed);
        Assert.Null(err);
        Assert.Equal(6, parsed!.MaxConcurrency);

        Assert.False(CustomPresetCodec.TryDeserialize("{corrupt-json", out var badParsed, out var badErr));
        Assert.Null(badParsed);
        Assert.Contains("corrupted", badErr!, StringComparison.OrdinalIgnoreCase);

        Assert.False(CustomPresetCodec.TryDeserialize("""{"ConfigVersion":99,"MaxConcurrency":8}""", out _, out var rangeErr));
        Assert.Contains("range", rangeErr!, StringComparison.OrdinalIgnoreCase);

        Assert.False(CustomPresetCodec.TryDeserialize(string.Empty, out _, out _));

        // AuditHarnessHelpers matches actual "support bundle exported" event (not broken "diagnostics exported")
        var brokenEvents = new[]
        {
            new EventEntry { Message = "configuration applied" },
            new EventEntry { Message = "adaptive clamp engaged" },
            new EventEntry { Message = "diagnostics exported" }
        };
        Assert.False(AuditHarnessHelpers.HasExpectedEventMarkers(brokenEvents));

        var realEvents = new[]
        {
            new EventEntry { Message = "configuration applied" },
            new EventEntry { Message = "adaptive clamp engaged" },
            new EventEntry { Message = "support bundle exported" }
        };
        Assert.True(AuditHarnessHelpers.HasExpectedEventMarkers(realEvents));

        // TrayTextFormatter bounds NotifyIcon tooltip to <= 63 characters
        var longText = new string('A', 120);
        var formatted = TrayTextFormatter.FormatTooltip(longText);
        Assert.Equal(TrayTextFormatter.MaxNotifyIconTextLength, formatted.Length);
        Assert.EndsWith("...", formatted, StringComparison.Ordinal);

        // DaemonVersionInfo resolves semantic version from assembly metadata
        Assert.Equal("1.0.2", DaemonVersionInfo.Current);
    }

    [Fact]
    public void OwnerOnlyAcl_EnforcesCrossPlatformPermissions()
    {
        var tempDir = CreateTempDir();
        try
        {
            var secureDir = Path.Combine(tempDir, "secure");
            var secureFile = Path.Combine(secureDir, "secret.token");

            OwnerOnlyAcl.WriteOwnerOnlyFile(secureFile, "super-secret-token");
            Assert.Equal("super-secret-token", File.ReadAllText(secureFile));

            if (!OperatingSystem.IsWindows())
            {
                var dirMode = File.GetUnixFileMode(secureDir);
                var fileMode = File.GetUnixFileMode(secureFile);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, dirMode);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, fileMode);
            }
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }
}
