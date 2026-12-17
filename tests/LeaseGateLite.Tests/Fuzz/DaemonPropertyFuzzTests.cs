using System.Text;
using FsCheck;
using FsCheck.Xunit;
using LeaseGateLite.Contracts;
using LeaseGateLite.Daemon;

namespace LeaseGateLite.Tests.Fuzz;

/// <summary>
/// Property-based fuzz tests exercising DaemonState validation, lease/queue bounds,
/// metric clamping, concurrency safety, preset lookup, and diagnostic redaction.
/// </summary>
public sealed class DaemonPropertyFuzzTests
{
    private sealed class FuzzSystemMetrics : ISystemMetrics
    {
        public int CpuPercent { get; set; } = 42;
        public int AvailableRamPercent { get; set; } = 55;
        public bool ShouldThrow { get; set; }

        public int GetCpuPercent() => ShouldThrow ? throw new InvalidOperationException("simulated sampler failure") : CpuPercent;
        public int GetAvailableRamPercent() => ShouldThrow ? throw new InvalidOperationException("simulated sampler failure") : AvailableRamPercent;
    }

    private static (DaemonState State, string TempDir) CreateIsolatedState(ISystemMetrics? metrics = null)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"leasegatelite-fuzz-{Guid.NewGuid():N}");
        var state = new DaemonState(metrics ?? new FuzzSystemMetrics(), tempDir);
        return (state, tempDir);
    }

    private static void CleanupDir(string tempDir)
    {
        try
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
        catch
        {
            // Best-effort temp directory cleanup
        }
    }

    [Property(MaxTest = 100)]
    public bool ApplyConfig_ArbitraryInputs_NeverThrows_AndPreservesValidState(
        int configVersion,
        int maxConcurrency,
        int interactiveReserve,
        int backgroundCap,
        int softThreshold,
        int hardThreshold,
        int recoveryRate,
        int smoothing,
        int maxOutputTokens,
        int maxPromptTokens,
        int maxRetries,
        int retryBackoffMs,
        int requestsPerMinute,
        int tokensPerMinute,
        int burstAllowance,
        int cooldownRaw,
        int overflowRaw)
    {
        var (state, tempDir) = CreateIsolatedState();
        try
        {
            var nullResult = state.ApplyConfig(null!);
            if (nullResult.Success || nullResult.Errors.Count == 0)
            {
                return false;
            }

            var before = state.GetConfig();
            var candidate = new LiteConfig
            {
                ConfigVersion = configVersion,
                MaxConcurrency = maxConcurrency,
                InteractiveReserve = interactiveReserve,
                BackgroundCap = backgroundCap,
                CooldownBehavior = (CooldownBehavior)cooldownRaw,
                SoftThresholdPercent = softThreshold,
                HardThresholdPercent = hardThreshold,
                RecoveryRatePercent = recoveryRate,
                SmoothingPercent = smoothing,
                MaxOutputTokensClamp = maxOutputTokens,
                MaxPromptTokensClamp = maxPromptTokens,
                OverflowBehavior = (OverflowBehavior)overflowRaw,
                MaxRetries = maxRetries,
                RetryBackoffMs = retryBackoffMs,
                RequestsPerMinute = requestsPerMinute,
                TokensPerMinute = tokensPerMinute,
                BurstAllowance = burstAllowance
            };

            var expectedValid = configVersion == 1
                && maxConcurrency is >= 1 and <= 32
                && interactiveReserve is >= 0 and <= 16
                && backgroundCap is >= 0 and <= 32
                && softThreshold is >= 40 and <= 95
                && hardThreshold is >= 50 and <= 99
                && recoveryRate is >= 5 and <= 100
                && smoothing is >= 5 and <= 95
                && maxOutputTokens is >= 64 and <= 4096
                && maxPromptTokens is >= 256 and <= 32000
                && maxRetries is >= 0 and <= 8
                && retryBackoffMs is >= 100 and <= 5000
                && requestsPerMinute is >= 10 and <= 1000
                && tokensPerMinute is >= 1000 and <= 500000
                && burstAllowance is >= 1 and <= 100
                && hardThreshold > softThreshold
                && interactiveReserve <= maxConcurrency
                && backgroundCap <= maxConcurrency
                && Enum.IsDefined((CooldownBehavior)cooldownRaw)
                && Enum.IsDefined((OverflowBehavior)overflowRaw);

            var response = state.ApplyConfig(candidate);
            if (response.Success != expectedValid)
            {
                return false;
            }

            var current = state.GetConfig();
            if (expectedValid)
            {
                return current.MaxConcurrency == maxConcurrency
                    && current.RequestsPerMinute == requestsPerMinute
                    && current.CooldownBehavior == (CooldownBehavior)cooldownRaw
                    && current.OverflowBehavior == (OverflowBehavior)overflowRaw;
            }

            return response.Errors.Count > 0
                && current.MaxConcurrency == before.MaxConcurrency
                && current.RequestsPerMinute == before.RequestsPerMinute;
        }
        finally
        {
            state.Dispose();
            CleanupDir(tempDir);
        }
    }

    [Property(MaxTest = 100)]
    public bool SimulateTick_ArbitraryMetricsAndModes_ClampsAndMaintainsLeaseInvariants(
        int rawCpu,
        int rawRam,
        bool shouldThrow,
        bool backgroundPaused,
        PressureMode mode,
        byte ticks)
    {
        var metrics = new FuzzSystemMetrics
        {
            CpuPercent = rawCpu,
            AvailableRamPercent = rawRam,
            ShouldThrow = shouldThrow
        };
        var (state, tempDir) = CreateIsolatedState(metrics);
        try
        {
            state.SetBackgroundPause(backgroundPaused);
            state.SetPressureMode(mode);

            var config = state.GetConfig();
            var tickCount = Math.Clamp((int)ticks, 1, 15);
            StatusSnapshot? status = null;
            for (var i = 0; i < tickCount; i++)
            {
                status = state.GetStatus();
            }

            return status is not null
                && status.DaemonRunning
                && status.CpuPercent is >= 0 and <= 100
                && status.AvailableRamPercent is >= 0 and <= 100
                && status.EffectiveConcurrency >= 1
                && status.EffectiveConcurrency <= config.MaxConcurrency
                && status.ActiveCalls >= 0
                && status.ActiveCalls <= status.EffectiveConcurrency
                && status.InteractiveQueueDepth >= 0
                && status.BackgroundQueueDepth >= 0
                && (status.InteractiveQueueDepth + status.BackgroundQueueDepth) <= 500
                && status.DegradedMode == shouldThrow;
        }
        finally
        {
            state.Dispose();
            CleanupDir(tempDir);
        }
    }

    [Property(MaxTest = 80)]
    public bool SimulateFlood_ArbitraryBatches_BoundsQueueAt500_AndNeverThrows(
        int interactiveRequests,
        int backgroundRequests,
        string? clientAppId,
        byte appFanout)
    {
        var (state, tempDir) = CreateIsolatedState();
        try
        {
            var nullRes = state.SimulateFlood(null!);
            if (nullRes.Success)
            {
                return false;
            }

            var count = Math.Clamp((int)appFanout, 1, 35);
            for (var i = 0; i < count; i++)
            {
                var res = state.SimulateFlood(new SimulateFloodRequest
                {
                    InteractiveRequests = interactiveRequests,
                    BackgroundRequests = backgroundRequests,
                    ClientAppId = $"{clientAppId}-{i}",
                    ProcessName = "fuzz-proc",
                    Signature = "fuzz-sig"
                });
                if (!res.Success)
                {
                    return false;
                }
            }

            var status = state.GetStatus();
            return status.InteractiveQueueDepth >= 0
                && status.BackgroundQueueDepth >= 0
                && (status.InteractiveQueueDepth + status.BackgroundQueueDepth) <= 500
                && status.ActiveCalls >= 0
                && status.ActiveCalls <= status.EffectiveConcurrency;
        }
        finally
        {
            state.Dispose();
            CleanupDir(tempDir);
        }
    }

    [Property(MaxTest = 100)]
    public bool SetAppProfile_ArbitraryInputs_ValidatesBoundsAndNormalizesId(
        string? rawAppId,
        int? maxConcurrency,
        int? backgroundCap,
        int? requestsPerMinute)
    {
        var (state, tempDir) = CreateIsolatedState();
        try
        {
            if (state.SetAppProfile(null!).Success)
            {
                return false;
            }

            var req = new SetAppProfileRequest
            {
                ClientAppId = rawAppId!,
                ProcessName = "fuzz-proc",
                Signature = "fuzz-sig",
                PresetName = "Balanced",
                MaxConcurrency = maxConcurrency,
                BackgroundCap = backgroundCap,
                RequestsPerMinute = requestsPerMinute
            };

            var expectedValid = !string.IsNullOrWhiteSpace(rawAppId)
                && (maxConcurrency is null || maxConcurrency is >= 1 and <= 32)
                && (backgroundCap is null || backgroundCap is >= 0 and <= 32)
                && (requestsPerMinute is null || requestsPerMinute is >= 10 and <= 1000);

            var res = state.SetAppProfile(req);
            if (res.Success != expectedValid)
            {
                return false;
            }

            if (!expectedValid)
            {
                return true;
            }

            var trimmed = rawAppId!.Trim();
            var profiles = state.GetProfiles();
            return profiles.Overrides.Any(o => o.ClientAppId == trimmed)
                && profiles.RecentlySeenApps.Any(c => c.ClientAppId == trimmed);
        }
        finally
        {
            state.Dispose();
            CleanupDir(tempDir);
        }
    }

    [Property(MaxTest = 250)]
    public bool RedactSensitiveText_ArbitraryInputs_NeverThrows_AndRedactsPromptsAndPaths(
        string? rawInput,
        NonEmptyString rawToken,
        bool includePaths)
    {
        _ = DaemonState.RedactSensitiveText(rawInput!, includePaths);

        var rawChars = new string(rawToken.Get.Where(char.IsLetterOrDigit).Take(16).ToArray());
        var safeToken = rawChars.Length == 0 ? "tok_secret123" : $"tok_{rawChars}";

        var promptText = $"event prompt={safeToken}";
        var redactedPrompt = DaemonState.RedactSensitiveText(promptText, includePaths);
        if (redactedPrompt.Contains(safeToken, StringComparison.Ordinal))
        {
            return false;
        }

        var winPathInput = $@"file at C:\Work\{safeToken}\config.json";
        var redactedWinPath = DaemonState.RedactSensitiveText(winPathInput, includePaths: false);
        if (redactedWinPath.Contains(safeToken, StringComparison.Ordinal) || !redactedWinPath.Contains("[PATH]", StringComparison.Ordinal))
        {
            return false;
        }

        var unixPathInput = $"file at /home/{safeToken}/config.json";
        var redactedUnixPath = DaemonState.RedactSensitiveText(unixPathInput, includePaths: false);
        return !redactedUnixPath.Contains(safeToken, StringComparison.Ordinal)
            && redactedUnixPath.Contains("[PATH]", StringComparison.Ordinal);
    }

    [Property(MaxTest = 100)]
    public bool EventsAndPresets_ArbitraryQueries_NeverThrow_AndMaintainOrdering(
        int requestedTail,
        long sinceId,
        string? presetName)
    {
        var (state, tempDir) = CreateIsolatedState();
        try
        {
            state.GetStatus();
            var tail = state.GetEvents(requestedTail);
            if (tail.Events.Count == 0 || tail.Events.Count > 1000)
            {
                return false;
            }

            if (!tail.Events.SequenceEqual(tail.Events.OrderBy(e => e.Id)))
            {
                return false;
            }

            var stream = state.GetEventsSince(sinceId, 50);
            if (stream.Events.Count > 300)
            {
                return false;
            }

            var preview = state.PreviewPreset(presetName!);
            if (preview.Name is null)
            {
                return false;
            }

            var apply = state.ApplyPreset(presetName!);
            var isKnown = presetName is not null && new[] { "Quiet", "Balanced", "Performance" }
                .Contains(presetName.Trim(), StringComparer.OrdinalIgnoreCase);

            return apply.Success == isKnown;
        }
        finally
        {
            state.Dispose();
            CleanupDir(tempDir);
        }
    }

    [Property(MaxTest = 40)]
    public bool ConcurrentOperations_MaintainStateAndQueueInvariants(PositiveInt seed)
    {
        var (state, tempDir) = CreateIsolatedState();
        try
        {
            var rng = new Random(seed.Get);
            var tasks = Enumerable.Range(0, 6).Select(worker => Task.Run(() =>
            {
                for (var step = 0; step < 10; step++)
                {
                    switch ((worker + step) % 4)
                    {
                        case 0:
                            var s = state.GetStatus();
                            if (s.ActiveCalls < 0 || s.ActiveCalls > s.EffectiveConcurrency ||
                                (s.InteractiveQueueDepth + s.BackgroundQueueDepth) > 500)
                            {
                                throw new InvalidOperationException("Status invariant violated under concurrency");
                            }
                            break;
                        case 1:
                            state.SimulateFlood(new SimulateFloodRequest
                            {
                                ClientAppId = $"worker-{worker}",
                                InteractiveRequests = rng.Next(0, 80),
                                BackgroundRequests = rng.Next(0, 80)
                            });
                            break;
                        case 2:
                            state.SetAppProfile(new SetAppProfileRequest
                            {
                                ClientAppId = $"worker-{worker}",
                                MaxConcurrency = 4,
                                BackgroundCap = 2
                            });
                            break;
                        case 3:
                            _ = state.GetEvents(50);
                            break;
                    }
                }
            })).ToArray();

            Task.WaitAll(tasks);
            var finalStatus = state.GetStatus();
            return finalStatus.ActiveCalls >= 0
                && finalStatus.ActiveCalls <= finalStatus.EffectiveConcurrency
                && (finalStatus.InteractiveQueueDepth + finalStatus.BackgroundQueueDepth) <= 500;
        }
        finally
        {
            state.Dispose();
            CleanupDir(tempDir);
        }
    }
}
