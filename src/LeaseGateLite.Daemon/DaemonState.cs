using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using LeaseGateLite.Contracts;

namespace LeaseGateLite.Daemon;

public sealed partial class DaemonState : IDisposable
{
    private const int MaxQueuedItems = 500;
    private const int MaxInMemoryEvents = 2000;
    private const int MaxStatusSamples = 2000;
    private const int MaxThrottleReasonHistory = 64;
    private const long MaxEventLogBytes = 5 * 1024 * 1024; // 5 MB
    private const int EventLogChannelCapacity = 4096;
    private const int EventWriterBatchSize = 64;
    private const int MaxRetryEventBufferLines = 1000;
    internal const int MaxEventStreamTimeoutMs = 3500;
    internal const int DefaultEventStreamTimeoutMs = 3000;

    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private static readonly IReadOnlyList<PresetDefinition> BuiltinPresets =
    [
        new PresetDefinition
        {
            Name = "Quiet",
            Description = "Laptop-first profile with aggressive cooldown and tighter caps.",
            Config = new LiteConfig
            {
                ConfigVersion = 1,
                MaxConcurrency = 4,
                InteractiveReserve = 2,
                BackgroundCap = 2,
                CooldownBehavior = CooldownBehavior.Aggressive,
                SoftThresholdPercent = 60,
                HardThresholdPercent = 80,
                RecoveryRatePercent = 15,
                SmoothingPercent = 70,
                MaxOutputTokensClamp = 512,
                MaxPromptTokensClamp = 2048,
                OverflowBehavior = OverflowBehavior.QueueOnly,
                MaxRetries = 1,
                RetryBackoffMs = 700,
                RequestsPerMinute = 80,
                TokensPerMinute = 80_000,
                BurstAllowance = 8
            }
        },
        new PresetDefinition
        {
            Name = "Balanced",
            Description = "Default home profile for mixed interactive and background work.",
            Config = new LiteConfig()
        },
        new PresetDefinition
        {
            Name = "Performance",
            Description = "Desktop profile with higher throughput and lighter damping.",
            Config = new LiteConfig
            {
                ConfigVersion = 1,
                MaxConcurrency = 14,
                InteractiveReserve = 2,
                BackgroundCap = 12,
                CooldownBehavior = CooldownBehavior.Off,
                SoftThresholdPercent = 78,
                HardThresholdPercent = 95,
                RecoveryRatePercent = 35,
                SmoothingPercent = 25,
                MaxOutputTokensClamp = 2048,
                MaxPromptTokensClamp = 8192,
                OverflowBehavior = OverflowBehavior.TrimOldest,
                MaxRetries = 3,
                RetryBackoffMs = 400,
                RequestsPerMinute = 240,
                TokensPerMinute = 240_000,
                BurstAllowance = 20
            }
        }
    ];

    private sealed record MetricSample(int CpuPercent, int AvailableRamPercent, bool Degraded, string DegradedReason);

    private readonly object _lock = new();
    private readonly Random _random = new();
    private readonly ISystemMetrics _systemMetrics;
    private readonly bool _ownsSystemMetrics;
    private readonly BoundedRingBuffer<EventEntry> _events = new(MaxInMemoryEvents);
    private readonly string _runtimeDirectory;
    private readonly string _configPath;
    private readonly string _diagnosticsDirectory;
    private readonly string _eventLogPath;
    private readonly string _eventLogRotatedPath;
    private readonly string _notificationsPath;
    private readonly SemaphoreSlim _configWriteLock = new(1, 1);
    private readonly SemaphoreSlim _notificationsWriteLock = new(1, 1);
    private readonly Channel<EventEntry> _eventLogChannel;
    private readonly Task _eventWriterTask;
    private readonly CancellationTokenSource _samplerCts = new();
    private readonly Task _metricSamplerTask;
    private readonly object _sampleGate = new();
    private Task _activeSampleTask = Task.CompletedTask;
    private readonly ConcurrentDictionary<string, SeenClient> _recentClients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AppProfileOverride> _profileOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Interactive, int Background)> _appDemands = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _appDemandKeysScratch = new();
    private readonly BoundedRingBuffer<StatusSampleEntry> _statusSamples = new(MaxStatusSamples);
    private readonly BoundedRingBuffer<ThrottleReasonEntry> _throttleReasonHistory = new(MaxThrottleReasonHistory);
    private TaskCompletionSource<bool> _eventSignal = CreateEventSignal();
    private volatile MetricSample? _latestMetricSample;
    private LiteConfig _config;
    private bool _running;
    private DateTimeOffset _startedAtUtc;
    private int _activeCalls;
    private int _interactiveQueueDepth;
    private int _backgroundQueueDepth;
    private int _effectiveConcurrency;
    private int _cpuPercent;
    private int _availableRamPercent;
    private ThrottleReason _lastThrottleReason = ThrottleReason.None;
    private bool _adaptiveClampActive;
    private PressureMode _pressureMode = PressureMode.Normal;
    private long _nextEventId = 1;
    private DateTimeOffset _lastPressureSampleUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastLeaseSignalUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastStatusSampleUtc = DateTimeOffset.MinValue;
    private bool _lastClampState;
    private double _smoothedPressure;
    private bool _degradedMode;
    private string _degradedReason = string.Empty;
    private bool _backgroundPaused;
    private bool _notificationsEnabled;
    private bool _hostStopping;
    private bool _disposed;
    private long _eventLogWriteErrors;

    internal long EventLogWriteErrorCount => Interlocked.Read(ref _eventLogWriteErrors);

    public DaemonState(ISystemMetrics? systemMetrics = null)
        : this(systemMetrics, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LeaseGateLite"))
    {
    }

    internal DaemonState(ISystemMetrics? systemMetrics, string runtimeDirectory)
    {
        _ownsSystemMetrics = systemMetrics is null;
        _systemMetrics = systemMetrics ?? (OperatingSystem.IsWindows()
            ? new WindowsSystemMetrics()
            : new UnsupportedPlatformSystemMetrics());
        _runtimeDirectory = string.IsNullOrWhiteSpace(runtimeDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LeaseGateLite")
            : runtimeDirectory;
        _configPath = Path.Combine(_runtimeDirectory, "leasegatelite.config.json");
        _diagnosticsDirectory = Path.Combine(_runtimeDirectory, "diagnostics");
        _eventLogPath = Path.Combine(_runtimeDirectory, "leasegatelite-events.jsonl");
        _eventLogRotatedPath = Path.Combine(_runtimeDirectory, "leasegatelite-events.1.jsonl");
        _notificationsPath = Path.Combine(_runtimeDirectory, "leasegatelite.notifications.json");

        EnsureDirectoryBestEffort(_runtimeDirectory);
        EnsureDirectoryBestEffort(_diagnosticsDirectory);

        _eventLogChannel = Channel.CreateBounded<EventEntry>(new BoundedChannelOptions(EventLogChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _eventWriterTask = Task.Run(RunEventLogWriterAsync);

        _config = LoadConfig() ?? DefaultConfig();
        _notificationsEnabled = LoadNotificationsEnabled();
        _running = true;
        _startedAtUtc = DateTimeOffset.UtcNow;
        _effectiveConcurrency = _config.MaxConcurrency;
        _smoothedPressure = 45;
        RecordThrottleReason(ThrottleReason.None, "startup");

        AddEvent(EventCategory.Service, "info", "daemon started", "startup");

        _metricSamplerTask = Task.Run(() => RunMetricSamplerLoopAsync(_samplerCts.Token));
    }

    public void Dispose()
    {
        TaskCompletionSource<bool> signalToRelease;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _hostStopping = true;
            signalToRelease = _eventSignal;
            _eventSignal = CreateEventSignal();
        }

        signalToRelease.TrySetResult(true);

        try
        {
            _samplerCts.Cancel();
            _metricSamplerTask.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch
        {
            // Best-effort metric sampler stop; never deadlock on custom blocking providers.
        }

        _eventLogChannel.Writer.TryComplete();
        try
        {
            _eventWriterTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Best-effort event drain
        }

        DisposeWriteSemaphore(_configWriteLock);
        DisposeWriteSemaphore(_notificationsWriteLock);
        _samplerCts.Dispose();

        if (_ownsSystemMetrics && _systemMetrics is IDisposable disposableMetrics)
        {
            disposableMetrics.Dispose();
        }
    }

    private static void DisposeWriteSemaphore(SemaphoreSlim semaphore)
    {
        var acquired = false;
        try
        {
            acquired = semaphore.Wait(TimeSpan.FromSeconds(2));
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        finally
        {
            if (acquired)
            {
                semaphore.Release();
            }

            semaphore.Dispose();
        }
    }

    public StatusSnapshot GetStatus()
    {
        RefreshMetricsOutsideLock();

        lock (_lock)
        {
            SimulateTick();
            return BuildStatusSnapshot();
        }
    }

    public async Task<StatusSnapshot> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await RefreshMetricsOutsideLockAsync(cancellationToken).ConfigureAwait(false);

        lock (_lock)
        {
            SimulateTick();
            return BuildStatusSnapshot();
        }
    }

    public LiteConfig GetConfig()
    {
        lock (_lock)
        {
            return _config.Clone();
        }
    }

    public LiteConfig GetDefaults()
    {
        return DefaultConfig();
    }

    public ConfigApplyResponse ApplyConfig(LiteConfig incoming)
    {
        var validationFailure = ValidateIncomingConfig(incoming);
        if (validationFailure is not null)
        {
            return validationFailure;
        }

        var candidate = incoming.Clone();
        return PersistAndCommitConfig(candidate, "configuration applied", extraPresetName: null);
    }

    public Task<ConfigApplyResponse> ApplyConfigAsync(LiteConfig incoming, CancellationToken cancellationToken = default)
    {
        var validationFailure = ValidateIncomingConfig(incoming);
        if (validationFailure is not null)
        {
            return Task.FromResult(validationFailure);
        }

        var candidate = incoming.Clone();
        return PersistAndCommitConfigAsync(candidate, "configuration applied", extraPresetName: null, cancellationToken);
    }

    public ConfigApplyResponse ResetConfig(bool apply)
    {
        var defaults = DefaultConfig();
        if (!apply)
        {
            lock (_lock)
            {
                AddEvent(EventCategory.Config, "info", "defaults requested", "local user");
            }

            return new ConfigApplyResponse
            {
                Success = true,
                Message = "defaults returned",
                AppliedConfig = defaults
            };
        }

        return PersistAndCommitConfig(defaults, "defaults applied", extraPresetName: null, isReset: true);
    }

    public Task<ConfigApplyResponse> ResetConfigAsync(bool apply, CancellationToken cancellationToken = default)
    {
        var defaults = DefaultConfig();
        if (!apply)
        {
            lock (_lock)
            {
                AddEvent(EventCategory.Config, "info", "defaults requested", "local user");
            }

            return Task.FromResult(new ConfigApplyResponse
            {
                Success = true,
                Message = "defaults returned",
                AppliedConfig = defaults
            });
        }

        return PersistAndCommitConfigAsync(defaults, "defaults applied", extraPresetName: null, cancellationToken, isReset: true);
    }

    public List<PresetDefinition> GetPresets()
    {
        var list = new List<PresetDefinition>(BuiltinPresets.Count);
        foreach (var preset in BuiltinPresets)
        {
            list.Add(new PresetDefinition
            {
                Name = preset.Name,
                Description = preset.Description,
                Config = preset.Config.Clone()
            });
        }

        return list;
    }

    public PresetPreviewResponse PreviewPreset(string name)
    {
        var preset = FindPreset(name);
        if (preset is null)
        {
            return new PresetPreviewResponse { Name = name ?? string.Empty };
        }

        lock (_lock)
        {
            return new PresetPreviewResponse
            {
                Name = preset.Name,
                Diffs = _config.DiffTo(preset.Config)
            };
        }
    }

    public ConfigApplyResponse ApplyPreset(string name)
    {
        var preset = FindPreset(name);
        if (preset is null)
        {
            return UnknownPresetResponse();
        }

        return PersistAndCommitConfig(preset.Config.Clone(), "configuration applied", extraPresetName: preset.Name);
    }

    public Task<ConfigApplyResponse> ApplyPresetAsync(string name, CancellationToken cancellationToken = default)
    {
        var preset = FindPreset(name);
        if (preset is null)
        {
            return Task.FromResult(UnknownPresetResponse());
        }

        return PersistAndCommitConfigAsync(preset.Config.Clone(), "configuration applied", extraPresetName: preset.Name, cancellationToken);
    }

    private static PresetDefinition? FindPreset(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var trimmed = name.Trim();
        foreach (var preset in BuiltinPresets)
        {
            if (string.Equals(preset.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return preset;
            }
        }

        return null;
    }

    private ConfigApplyResponse UnknownPresetResponse()
    {
        return new ConfigApplyResponse
        {
            Success = false,
            Message = "preset not found",
            AppliedConfig = GetConfig(),
            Errors = new List<ValidationError>
            {
                new() { Field = "name", Message = "preset name is unknown" }
            }
        };
    }

    private ConfigApplyResponse? ValidateIncomingConfig(LiteConfig? incoming)
    {
        if (incoming is null)
        {
            return new ConfigApplyResponse
            {
                Success = false,
                Message = "config payload is required",
                AppliedConfig = GetConfig(),
                Errors = new List<ValidationError>
                {
                    new() { Field = "config", Message = "config payload is required" }
                }
            };
        }

        var errors = ValidateConfig(incoming);
        if (errors.Count > 0)
        {
            return new ConfigApplyResponse
            {
                Success = false,
                Message = "config validation failed",
                AppliedConfig = GetConfig(),
                Errors = errors
            };
        }

        return null;
    }

    public ServiceCommandResponse Start()
    {
        lock (_lock)
        {
            if (_running)
            {
                return new ServiceCommandResponse { Success = true, Message = "daemon already running" };
            }

            _running = true;
            _startedAtUtc = DateTimeOffset.UtcNow;
            AddEvent(EventCategory.Service, "info", "daemon started", "service command");
            return new ServiceCommandResponse { Success = true, Message = "daemon started" };
        }
    }

    public ServiceCommandResponse Stop()
    {
        lock (_lock)
        {
            if (!_running)
            {
                return new ServiceCommandResponse { Success = true, Message = "daemon already stopped" };
            }

            _running = false;
            _activeCalls = 0;
            _interactiveQueueDepth = 0;
            _backgroundQueueDepth = 0;
            _effectiveConcurrency = 0;
            _lastThrottleReason = ThrottleReason.ManualClamp;
            RecordThrottleReason(_lastThrottleReason, "daemon stopped");
            AddEvent(EventCategory.Service, "warn", "daemon stopped", "service command");
            return new ServiceCommandResponse { Success = true, Message = "daemon stopped" };
        }
    }

    public ServiceCommandResponse Restart()
    {
        lock (_lock)
        {
            _running = true;
            _startedAtUtc = DateTimeOffset.UtcNow;
            _lastThrottleReason = ThrottleReason.None;
            RecordThrottleReason(_lastThrottleReason, "daemon restarted");
            AddEvent(EventCategory.Service, "info", "daemon restarted", "service command");
            return new ServiceCommandResponse { Success = true, Message = "daemon restarted" };
        }
    }

    public ServiceCommandResponse SetBackgroundPause(bool paused)
    {
        lock (_lock)
        {
            _backgroundPaused = paused;
            AddEvent(EventCategory.Service, paused ? "warn" : "info", paused ? "background work paused" : "background work resumed", "soft stop");
            return new ServiceCommandResponse
            {
                Success = true,
                Message = paused ? "background work paused" : "background work resumed"
            };
        }
    }

    public NotificationsSettingsResponse GetNotificationsSettings()
    {
        lock (_lock)
        {
            return new NotificationsSettingsResponse
            {
                Enabled = _notificationsEnabled,
                Message = _notificationsEnabled ? "notifications enabled" : "notifications disabled"
            };
        }
    }

    public ServiceCommandResponse SetNotificationsEnabled(bool enabled)
    {
        return PersistAndCommitNotifications(enabled);
    }

    public Task<ServiceCommandResponse> SetNotificationsEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        return PersistAndCommitNotificationsAsync(enabled, cancellationToken);
    }

    public void NotifyHostStopping()
    {
        TaskCompletionSource<bool> signalToRelease;
        lock (_lock)
        {
            _hostStopping = true;
            AddEvent(EventCategory.Service, "warn", "daemon host stopping", "graceful shutdown");
            signalToRelease = _eventSignal;
            _eventSignal = CreateEventSignal();
        }

        signalToRelease.TrySetResult(true);
    }

    public EventTailResponse GetEvents(int n)
    {
        lock (_lock)
        {
            var limit = Math.Clamp(n, 1, 1000);
            var items = _events.CopyLast(limit);
            return new EventTailResponse { Events = items };
        }
    }

    public EventStreamResponse GetEventsSince(long sinceId, int timeoutMs)
    {
        lock (_lock)
        {
            return BuildEventStreamResponse(sinceId, ReadEventsSinceLocked(sinceId));
        }
    }

    public async Task<EventStreamResponse> WaitForEventsAsync(
        long sinceId,
        int timeoutMs,
        CancellationToken cancellationToken = default)
    {
        var clampedTimeoutMs = ClampEventStreamTimeoutMs(timeoutMs);
        var deadlineMs = Environment.TickCount64 + clampedTimeoutMs;

        while (true)
        {
            Task signalTask;
            lock (_lock)
            {
                var events = ReadEventsSinceLocked(sinceId);
                if (events.Count > 0 || clampedTimeoutMs == 0 || _disposed || _hostStopping)
                {
                    return BuildEventStreamResponse(sinceId, events);
                }

                signalTask = _eventSignal.Task;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return new EventStreamResponse
                {
                    LastEventId = sinceId,
                    Events = new List<EventEntry>()
                };
            }

            var remainingMs = (int)(deadlineMs - Environment.TickCount64);
            if (remainingMs <= 0)
            {
                lock (_lock)
                {
                    return BuildEventStreamResponse(sinceId, ReadEventsSinceLocked(sinceId));
                }
            }

            try
            {
                await signalTask.WaitAsync(TimeSpan.FromMilliseconds(remainingMs), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                lock (_lock)
                {
                    return BuildEventStreamResponse(sinceId, ReadEventsSinceLocked(sinceId));
                }
            }
            catch (OperationCanceledException)
            {
                return new EventStreamResponse
                {
                    LastEventId = sinceId,
                    Events = new List<EventEntry>()
                };
            }
        }
    }

    internal static int ClampEventStreamTimeoutMs(int timeoutMs)
    {
        if (timeoutMs == 0)
        {
            return 0;
        }

        if (timeoutMs < 0)
        {
            return DefaultEventStreamTimeoutMs;
        }

        return Math.Min(timeoutMs, MaxEventStreamTimeoutMs);
    }

    public void RegisterClient(string clientAppId, string processName, string signature)
    {
        var key = string.IsNullOrWhiteSpace(clientAppId) ? "unknown-client" : clientAppId.Trim();
        _recentClients[key] = new SeenClient
        {
            ClientAppId = key,
            ProcessName = string.IsNullOrWhiteSpace(processName) ? key : processName.Trim(),
            Signature = signature?.Trim() ?? string.Empty,
            LastSeenUtc = DateTimeOffset.UtcNow
        };
    }

    public ProfilesSnapshotResponse GetProfiles()
    {
        LiteConfig defaultProfile;
        List<AppProfileOverride> overrides;

        lock (_lock)
        {
            defaultProfile = _config.Clone();
            overrides = _profileOverrides.Values.OrderBy(v => v.ClientAppId).Select(CloneOverride).ToList();
        }

        var recentApps = _recentClients.Values
            .OrderByDescending(v => v.LastSeenUtc)
            .Take(50)
            .ToList();

        return new ProfilesSnapshotResponse
        {
            DefaultProfile = defaultProfile,
            RecentlySeenApps = recentApps,
            Overrides = overrides
        };
    }

    public ServiceCommandResponse SetAppProfile(SetAppProfileRequest request)
    {
        if (request is null)
        {
            return new ServiceCommandResponse { Success = false, Message = "request is required" };
        }

        if (string.IsNullOrWhiteSpace(request.ClientAppId))
        {
            return new ServiceCommandResponse { Success = false, Message = "clientAppId is required" };
        }

        if (request.MaxConcurrency is < 1 or > 32
            || request.BackgroundCap is < 0 or > 32
            || request.MaxOutputTokensClamp is < 64 or > 4096
            || request.MaxPromptTokensClamp is < 256 or > 32000
            || request.RequestsPerMinute is < 10 or > 1000
            || request.TokensPerMinute is < 1000 or > 500000)
        {
            return new ServiceCommandResponse { Success = false, Message = "app profile overrides must be within valid config bounds" };
        }

        var appId = request.ClientAppId.Trim();
        RegisterClient(appId, request.ProcessName, request.Signature);

        lock (_lock)
        {
            _profileOverrides[appId] = new AppProfileOverride
            {
                ClientAppId = appId,
                PresetName = request.PresetName?.Trim() ?? string.Empty,
                MaxConcurrency = request.MaxConcurrency,
                BackgroundCap = request.BackgroundCap,
                MaxOutputTokensClamp = request.MaxOutputTokensClamp,
                MaxPromptTokensClamp = request.MaxPromptTokensClamp,
                RequestsPerMinute = request.RequestsPerMinute,
                TokensPerMinute = request.TokensPerMinute
            };

            AddEvent(EventCategory.Config, "info", "app profile updated", appId);
            return new ServiceCommandResponse { Success = true, Message = "app profile updated" };
        }
    }

    public ServiceCommandResponse SetPressureMode(PressureMode mode)
    {
        lock (_lock)
        {
            if (!Enum.IsDefined(mode))
            {
                return new ServiceCommandResponse { Success = false, Message = "invalid pressure mode" };
            }

            _pressureMode = mode;
            AddEvent(EventCategory.Pressure, "info", "pressure mode updated", mode.ToString());
            return new ServiceCommandResponse
            {
                Success = true,
                Message = $"pressure mode set to {mode}"
            };
        }
    }

    internal static List<ValidationError> ValidateConfig(LiteConfig incoming)
    {
        return incoming.Validate();
    }

    private static LiteConfig DefaultConfig()
    {
        return new LiteConfig();
    }

    private static AppProfileOverride CloneOverride(AppProfileOverride source)
    {
        return new AppProfileOverride
        {
            ClientAppId = source.ClientAppId,
            PresetName = source.PresetName,
            MaxConcurrency = source.MaxConcurrency,
            BackgroundCap = source.BackgroundCap,
            MaxOutputTokensClamp = source.MaxOutputTokensClamp,
            MaxPromptTokensClamp = source.MaxPromptTokensClamp,
            RequestsPerMinute = source.RequestsPerMinute,
            TokensPerMinute = source.TokensPerMinute
        };
    }

    private List<EventEntry> ReadEventsSinceLocked(long sinceId)
    {
        return _events.CopyWhereGreaterThan(sinceId, 300, static entry => entry.Id);
    }

    private static EventStreamResponse BuildEventStreamResponse(long sinceId, List<EventEntry> events)
    {
        if (events.Count > 0)
        {
            return new EventStreamResponse
            {
                LastEventId = events[^1].Id,
                Events = events
            };
        }

        return new EventStreamResponse
        {
            LastEventId = sinceId,
            Events = new List<EventEntry>()
        };
    }

    private static TaskCompletionSource<bool> CreateEventSignal()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void AddEvent(EventCategory category, string level, string message, string detail)
    {
        var entry = new EventEntry
        {
            Id = _nextEventId++,
            TimestampUtc = DateTimeOffset.UtcNow,
            Category = category,
            Level = level,
            Message = message,
            Detail = detail
        };

        _events.Add(entry);
        _eventLogChannel.Writer.TryWrite(entry);

        var previousSignal = _eventSignal;
        _eventSignal = CreateEventSignal();
        previousSignal.TrySetResult(true);
    }

    private StatusSnapshot BuildStatusSnapshot()
    {
        return new StatusSnapshot
        {
            Connected = true,
            DaemonRunning = _running,
            DaemonVersion = DaemonVersionInfo.Current,
            Uptime = _running ? DateTimeOffset.UtcNow - _startedAtUtc : TimeSpan.Zero,
            Endpoint = "http://localhost:5177",
            ConfigFilePath = _configPath,
            HeatState = DeriveHeatState(),
            ActiveCalls = _activeCalls,
            InteractiveQueueDepth = _interactiveQueueDepth,
            BackgroundQueueDepth = _backgroundQueueDepth,
            EffectiveConcurrency = _effectiveConcurrency,
            CpuPercent = _cpuPercent,
            AvailableRamPercent = _availableRamPercent,
            LastThrottleReason = _lastThrottleReason,
            AdaptiveClampActive = _adaptiveClampActive,
            PressureMode = _pressureMode,
            DegradedMode = _degradedMode,
            DegradedReason = _degradedReason,
            BackgroundPaused = _backgroundPaused,
            RecentThrottleReasons = _throttleReasonHistory.CopyLast(3)
        };
    }

    private void RecordThrottleReason(ThrottleReason reason, string detail)
    {
        if (_throttleReasonHistory.Count > 0)
        {
            var last = _throttleReasonHistory.Last;
            if (last.Reason == reason && string.Equals(last.Detail, detail, StringComparison.Ordinal))
            {
                return;
            }
        }

        _throttleReasonHistory.Add(new ThrottleReasonEntry
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Reason = reason,
            Detail = detail
        });
    }

    internal static string RedactSensitiveText(string input, bool includePaths = false)
    {
        return SensitiveDataRedactor.RedactSensitiveText(input, includePaths);
    }
}
