using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Text.Json;
using LeaseGateLite.Contracts;

namespace LeaseGateLite.Daemon;

public sealed partial class DaemonState : IDisposable
{
    private const int MaxQueuedItems = 500;

    [GeneratedRegex(@"prompt\s*[:=].*", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex PromptRedactionRegex();

    [GeneratedRegex(@"[A-Za-z]:\\[^""\r\n]*", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex(@"/[^\s]+", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex UnixPathRegex();
    private const long MaxEventLogBytes = 5 * 1024 * 1024; // 5 MB
    private const int EventWriteBufferLimit = 50;

    private readonly object _lock = new();
    private readonly Random _random = new();
    private readonly ISystemMetrics _systemMetrics;
    private readonly List<EventEntry> _events = new();
    private readonly string _runtimeDirectory;
    private readonly string _configPath;
    private readonly string _diagnosticsDirectory;
    private readonly string _eventLogPath;
    private readonly string _eventLogRotatedPath;
    private readonly string _notificationsPath;
    private readonly List<string> _eventWriteBuffer = new();
    private readonly Timer _eventFlushTimer;
    private readonly Dictionary<string, SeenClient> _recentClients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AppProfileOverride> _profileOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Interactive, int Background)> _appDemands = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<StatusSampleEntry> _statusSamples = new();
    private readonly List<ThrottleReasonEntry> _throttleReasonHistory = new();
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
    private int _interactiveDemand;
    private int _backgroundDemand;
    private bool _degradedMode;
    private string _degradedReason = string.Empty;
    private bool _backgroundPaused;
    private bool _notificationsEnabled;
    private bool _disposed;

    public DaemonState(ISystemMetrics? systemMetrics = null)
        : this(systemMetrics, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LeaseGateLite"))
    {
    }

    internal DaemonState(ISystemMetrics? systemMetrics, string runtimeDirectory)
    {
        _systemMetrics = systemMetrics ?? new WindowsSystemMetrics();
        _runtimeDirectory = string.IsNullOrWhiteSpace(runtimeDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LeaseGateLite")
            : runtimeDirectory;
        _configPath = Path.Combine(_runtimeDirectory, "leasegatelite.config.json");
        _diagnosticsDirectory = Path.Combine(_runtimeDirectory, "diagnostics");
        _eventLogPath = Path.Combine(_runtimeDirectory, "leasegatelite-events.jsonl");
        _eventLogRotatedPath = Path.Combine(_runtimeDirectory, "leasegatelite-events.1.jsonl");
        _notificationsPath = Path.Combine(_runtimeDirectory, "leasegatelite.notifications.json");
        _eventFlushTimer = new Timer(_ => FlushEventBuffer(), null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));
        Directory.CreateDirectory(_runtimeDirectory);
        Directory.CreateDirectory(_diagnosticsDirectory);

        _config = LoadConfig() ?? DefaultConfig();
        _notificationsEnabled = LoadNotificationsEnabled();
        _running = true;
        _startedAtUtc = DateTimeOffset.UtcNow;
        _effectiveConcurrency = _config.MaxConcurrency;
        _smoothedPressure = 45;
        RecordThrottleReason(ThrottleReason.None, "startup");

        AddEvent(EventCategory.Service, "info", "daemon started", "startup");
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _eventFlushTimer.Dispose();
            FlushEventBufferCore();
        }
    }

    public StatusSnapshot GetStatus()
    {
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
            return Clone(_config);
        }
    }

    public LiteConfig GetDefaults()
    {
        return DefaultConfig();
    }

    public ConfigApplyResponse ApplyConfig(LiteConfig incoming)
    {
        lock (_lock)
        {
            return ApplyConfigCore(incoming);
        }
    }

    public ConfigApplyResponse ResetConfig(bool apply)
    {
        lock (_lock)
        {
            var defaults = DefaultConfig();
            if (apply)
            {
                _config = defaults;
                PersistConfig();
                AddEvent(EventCategory.Config, "info", "configuration reset to defaults", "local user");
                return new ConfigApplyResponse
                {
                    Success = true,
                    Message = "defaults applied",
                    AppliedConfig = Clone(_config)
                };
            }

            AddEvent(EventCategory.Config, "info", "defaults requested", "local user");
            return new ConfigApplyResponse
            {
                Success = true,
                Message = "defaults returned",
                AppliedConfig = defaults
            };
        }
    }

    public List<PresetDefinition> GetPresets()
    {
        return new List<PresetDefinition>
        {
            new()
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
            new()
            {
                Name = "Balanced",
                Description = "Default home profile for mixed interactive and background work.",
                Config = new LiteConfig()
            },
            new()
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
        };
    }

    public PresetPreviewResponse PreviewPreset(string name)
    {
        lock (_lock)
        {
            var preset = string.IsNullOrWhiteSpace(name)
                ? null
                : GetPresets().FirstOrDefault(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (preset is null)
            {
                return new PresetPreviewResponse { Name = name ?? string.Empty };
            }

            return new PresetPreviewResponse
            {
                Name = preset.Name,
                Diffs = BuildDiff(_config, preset.Config)
            };
        }
    }

    public ConfigApplyResponse ApplyPreset(string name)
    {
        lock (_lock)
        {
            var preset = string.IsNullOrWhiteSpace(name)
                ? null
                : GetPresets().FirstOrDefault(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (preset is null)
            {
                return new ConfigApplyResponse
                {
                    Success = false,
                    Message = "preset not found",
                    AppliedConfig = Clone(_config),
                    Errors = new List<ValidationError>
                    {
                        new() { Field = "name", Message = "preset name is unknown" }
                    }
                };
            }

            var applied = ApplyConfigCore(preset.Config);
            if (applied.Success)
            {
                AddEvent(EventCategory.Preset, "info", "preset applied", preset.Name);
            }

            return applied;
        }
    }

    private ConfigApplyResponse ApplyConfigCore(LiteConfig incoming)
    {
        if (incoming is null)
        {
            return new ConfigApplyResponse
            {
                Success = false,
                Message = "config payload is required",
                AppliedConfig = Clone(_config),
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
                AppliedConfig = Clone(_config),
                Errors = errors
            };
        }

        _config = Clone(incoming);
        PersistConfig();
        _effectiveConcurrency = Math.Clamp(_effectiveConcurrency, 1, Math.Max(1, _config.MaxConcurrency));
        AddEvent(EventCategory.Config, "info", "configuration applied", "local user");
        AddEvent(EventCategory.Service, "info", "policy reloaded in-place", "no lease reset");

        return new ConfigApplyResponse
        {
            Success = true,
            Message = "configuration applied",
            AppliedConfig = Clone(_config)
        };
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
        lock (_lock)
        {
            _notificationsEnabled = enabled;
            PersistNotificationsEnabled();
            AddEvent(EventCategory.Diagnostics, "info", enabled ? "notifications enabled" : "notifications disabled", "tray opt-in");
            return new ServiceCommandResponse
            {
                Success = true,
                Message = enabled ? "notifications enabled" : "notifications disabled"
            };
        }
    }

    public void NotifyHostStopping()
    {
        lock (_lock)
        {
            AddEvent(EventCategory.Service, "warn", "daemon host stopping", "graceful shutdown");
        }
    }

    public EventTailResponse GetEvents(int n)
    {
        lock (_lock)
        {
            var limit = Math.Clamp(n, 1, 1000);
            var items = _events.TakeLast(limit).ToList();
            return new EventTailResponse { Events = items };
        }
    }

    public EventStreamResponse GetEventsSince(long sinceId, int timeoutMs)
    {
        lock (_lock)
        {
            var events = _events.Where(e => e.Id > sinceId).Take(300).ToList();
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
    }

    public DiagnosticsExportResponse ExportDiagnostics(bool includePaths, bool includeVerbose)
    {
        lock (_lock)
        {
            var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
            var bundleDirectory = Path.Combine(_diagnosticsDirectory, $"leasegatelite-support-{timestamp}");
            Directory.CreateDirectory(bundleDirectory);

            var outputPath = Path.Combine(_diagnosticsDirectory, $"leasegatelite-support-{timestamp}.zip");
            var redactedConfigPath = includePaths ? _configPath : Path.GetFileName(_configPath);

            var payload = new
            {
                generatedAtUtc = DateTimeOffset.UtcNow,
                status = BuildStatusSnapshot(),
                config = _config,
                profiles = _profileOverrides.Values.OrderBy(v => v.ClientAppId).ToList(),
                events = _events.TakeLast(includeVerbose ? 1000 : 250).Select(e => new EventEntry
                {
                    Id = e.Id,
                    TimestampUtc = e.TimestampUtc,
                    Category = e.Category,
                    Level = e.Level,
                    Message = RedactSensitiveText(e.Message),
                    Detail = RedactSensitiveText(e.Detail, includePaths)
                }).ToList(),
                statusSamples = _statusSamples.TakeLast(includeVerbose ? 1000 : 120).ToList(),
                environment = new
                {
                    osVersion = Environment.OSVersion.ToString(),
                    cpuCount = Environment.ProcessorCount,
                    totalMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                    configPath = redactedConfigPath
                },
                redaction = new
                {
                    includePaths,
                    includeVerbose,
                    promptTextIncluded = false
                }
            };

            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            try
            {
                File.WriteAllText(Path.Combine(bundleDirectory, "bundle.json"), json);

                if (File.Exists(outputPath))
                {
                    File.Delete(outputPath);
                }

                ZipFile.CreateFromDirectory(bundleDirectory, outputPath);
            }
            finally
            {
                if (Directory.Exists(bundleDirectory))
                {
                    Directory.Delete(bundleDirectory, true);
                }
            }

            var bytes = new FileInfo(outputPath).Length;
            AddEvent(EventCategory.Diagnostics, "info", "support bundle exported", outputPath);

            return new DiagnosticsExportResponse
            {
                Exported = true,
                OutputPath = outputPath,
                BytesWritten = bytes,
                Message = "support bundle exported"
            };
        }
    }

    public DiagnosticsPreviewResponse GetDiagnosticsPreview(bool includePaths, bool includeVerbose)
    {
        return new DiagnosticsPreviewResponse
        {
            IncludePaths = includePaths,
            IncludeVerbose = includeVerbose,
            IncludedSections = new List<string>
            {
                "status snapshot",
                "active config",
                "app profiles",
                includeVerbose ? "events (up to 1000)" : "events (up to 250)",
                includeVerbose ? "status samples (up to 1000)" : "status samples (up to 120)",
                "environment basics (OS, CPU count, total memory)"
            },
            RedactionRules = new List<string>
            {
                "Prompt text is never exported by default.",
                includePaths ? "Local paths are included because path export is enabled." : "Local paths are redacted by default.",
                "Only event summaries are exported; no request bodies are stored."
            },
            Summary = includeVerbose
                ? "Verbose diagnostics adds more event and status history for troubleshooting."
                : "Standard diagnostics keeps the export small and privacy-first."
        };
    }

    public void RegisterClient(string clientAppId, string processName, string signature)
    {
        lock (_lock)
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
    }

    public ProfilesSnapshotResponse GetProfiles()
    {
        lock (_lock)
        {
            return new ProfilesSnapshotResponse
            {
                DefaultProfile = Clone(_config),
                RecentlySeenApps = _recentClients.Values.OrderByDescending(v => v.LastSeenUtc).Take(50).ToList(),
                Overrides = _profileOverrides.Values.OrderBy(v => v.ClientAppId).ToList()
            };
        }
    }

    public ServiceCommandResponse SetAppProfile(SetAppProfileRequest request)
    {
        lock (_lock)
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

    public ServiceCommandResponse SimulateFlood(SimulateFloodRequest request)
    {
        lock (_lock)
        {
            if (request is null)
            {
                return new ServiceCommandResponse { Success = false, Message = "request is required" };
            }

            var appId = string.IsNullOrWhiteSpace(request.ClientAppId) ? "unknown-client" : request.ClientAppId.Trim();
            RegisterClient(appId, request.ProcessName, request.Signature);

            var interactive = Math.Clamp(request.InteractiveRequests, 0, 200);
            var background = Math.Clamp(request.BackgroundRequests, 0, 200);
            _appDemands[appId] = (interactive, background);

            if (_appDemands.Count > 100)
            {
                foreach (var stale in _appDemands.Keys.Take(_appDemands.Count - 100).ToList())
                {
                    _appDemands.Remove(stale);
                }
            }

            _interactiveDemand = _appDemands.Values.Sum(v => v.Interactive);
            _backgroundDemand = _appDemands.Values.Sum(v => v.Background);

            var totalDemand = _interactiveDemand + _backgroundDemand;
            if (totalDemand > MaxQueuedItems)
            {
                var scale = MaxQueuedItems / (double)totalDemand;
                foreach (var key in _appDemands.Keys.ToList())
                {
                    var demand = _appDemands[key];
                    _appDemands[key] = (
                        (int)Math.Floor(demand.Interactive * scale),
                        (int)Math.Floor(demand.Background * scale));
                }

                _interactiveDemand = _appDemands.Values.Sum(v => v.Interactive);
                _backgroundDemand = _appDemands.Values.Sum(v => v.Background);
                AddEvent(EventCategory.Lease, "warn", "queue demand bounded", $"maxQueuedItems={MaxQueuedItems}");
            }

            AddEvent(EventCategory.Lease, "warn", "flood simulation triggered", $"app={appId}; interactive={interactive}; background={background}");
            return new ServiceCommandResponse
            {
                Success = true,
                Message = "flood simulation queued"
            };
        }
    }

    private void SimulateTick()
    {
        if (!_running)
        {
            return;
        }

        try
        {
            // Read REAL system metrics from Windows and clamp to valid percentage bounds
            _cpuPercent = Math.Clamp(_systemMetrics.GetCpuPercent(), 0, 100);
            _availableRamPercent = Math.Clamp(_systemMetrics.GetAvailableRamPercent(), 0, 100);

            _degradedMode = false;
            _degradedReason = string.Empty;
        }
        catch (Exception ex)
        {
            _degradedMode = true;
            _degradedReason = ex.Message;
            _cpuPercent = 65;
            _availableRamPercent = 35;
        }

        if (_appDemands.Count == 0)
        {
            _appDemands["default-client"] = (_random.Next(0, 10), _random.Next(0, 14));
            RegisterClient("default-client", "default-client", string.Empty);
        }

        foreach (var appId in _appDemands.Keys.ToList())
        {
            var current = _appDemands[appId];
            var nextInteractive = Math.Clamp(current.Interactive + _random.Next(-1, 3), 0, 30);
            var nextBackground = Math.Clamp(current.Background + _random.Next(-1, 4), 0, 40);
            _appDemands[appId] = (nextInteractive, nextBackground);
        }

        _interactiveDemand = _appDemands.Values.Sum(v => v.Interactive);
        _backgroundDemand = _appDemands.Values.Sum(v => v.Background);

        var rawPressure = Math.Max(_cpuPercent, 100 - _availableRamPercent);
        var alpha = 0.05 + ((100 - Math.Clamp(_config.SmoothingPercent, 5, 95)) / 100.0) * 0.55;
        _smoothedPressure = (_smoothedPressure * (1 - alpha)) + (rawPressure * alpha);

        var soft = _config.SoftThresholdPercent;
        var hard = _config.HardThresholdPercent;
        var target = _config.MaxConcurrency;

        if (_smoothedPressure > soft)
        {
            var ratio = Math.Clamp((_smoothedPressure - soft) / Math.Max(1.0, hard - soft), 0.0, 1.0);
            var reduction = (int)Math.Round((target - 1) * ratio);
            target = Math.Max(1, target - reduction);
            _adaptiveClampActive = true;
            _lastThrottleReason = _cpuPercent >= (100 - _availableRamPercent) ? ThrottleReason.CpuPressure : ThrottleReason.MemoryPressure;
            RecordThrottleReason(_lastThrottleReason, "soft-threshold clamp");
        }
        else
        {
            _adaptiveClampActive = false;
            _lastThrottleReason = ThrottleReason.None;
        }

        if (_smoothedPressure >= hard)
        {
            if (_config.CooldownBehavior != CooldownBehavior.Off)
            {
                target = Math.Max(1, Math.Min(target, _config.InteractiveReserve + 1));
                _lastThrottleReason = ThrottleReason.Cooldown;
                RecordThrottleReason(_lastThrottleReason, "hard-threshold cooldown");
            }
        }

        if (_config.RequestsPerMinute < 30)
        {
            target = Math.Max(1, Math.Min(target, _config.MaxConcurrency / 2));
            _lastThrottleReason = ThrottleReason.RateLimit;
            RecordThrottleReason(_lastThrottleReason, "requests/min guard");
        }

        var recoverLerp = Math.Clamp(_config.RecoveryRatePercent, 5, 100) / 100.0;
        _effectiveConcurrency = (int)Math.Round((_effectiveConcurrency * (1 - recoverLerp)) + (target * recoverLerp));
        _effectiveConcurrency = Math.Clamp(_effectiveConcurrency, _running ? 1 : 0, _config.MaxConcurrency);

        if (_degradedMode)
        {
            _effectiveConcurrency = Math.Min(_effectiveConcurrency, Math.Max(1, _config.MaxConcurrency / 2));
            _lastThrottleReason = ThrottleReason.ManualClamp;
            RecordThrottleReason(_lastThrottleReason, "degraded sampler fallback");
        }

        var activeInteractive = 0;
        var activeBackground = 0;
        var interactiveQueued = 0;
        var backgroundQueued = 0;

        foreach (var (appId, demand) in _appDemands)
        {
            var appConfig = ResolveConfigForApp(appId);
            var appCap = Math.Max(1, Math.Min(_effectiveConcurrency, appConfig.MaxConcurrency));
            var reservedInteractive = Math.Min(appConfig.InteractiveReserve, appCap);
            var availableForBackground = Math.Max(0, Math.Min(appConfig.BackgroundCap, appCap - reservedInteractive));

            if (_backgroundPaused)
            {
                availableForBackground = 0;
                _lastThrottleReason = ThrottleReason.ManualClamp;
                RecordThrottleReason(_lastThrottleReason, "background paused");
            }

            var appActiveInteractive = Math.Min(demand.Interactive, Math.Max(1, reservedInteractive));
            var appActiveBackground = Math.Min(demand.Background, availableForBackground);

            activeInteractive += appActiveInteractive;
            activeBackground += appActiveBackground;
            interactiveQueued += Math.Max(0, demand.Interactive - appActiveInteractive);
            backgroundQueued += Math.Max(0, demand.Background - appActiveBackground);
        }

        var totalActive = activeInteractive + activeBackground;
        if (totalActive > _effectiveConcurrency)
        {
            var overflow = totalActive - _effectiveConcurrency;
            var trimBackground = Math.Min(overflow, activeBackground);
            activeBackground -= trimBackground;
            backgroundQueued += trimBackground;
            overflow -= trimBackground;
            if (overflow > 0)
            {
                var trimInteractive = Math.Min(overflow, activeInteractive);
                activeInteractive -= trimInteractive;
                interactiveQueued += trimInteractive;
            }
        }

        _activeCalls = activeInteractive + activeBackground;
        var totalQueue = interactiveQueued + backgroundQueued;
        if (totalQueue > MaxQueuedItems)
        {
            var overflow = totalQueue - MaxQueuedItems;
            var trimBackgroundQueue = Math.Min(overflow, backgroundQueued);
            backgroundQueued -= trimBackgroundQueue;
            overflow -= trimBackgroundQueue;
            if (overflow > 0)
            {
                interactiveQueued = Math.Max(0, interactiveQueued - overflow);
            }
            AddEvent(EventCategory.Lease, "warn", "queue bounded", $"maxQueuedItems={MaxQueuedItems}");
        }

        _interactiveQueueDepth = interactiveQueued;
        _backgroundQueueDepth = backgroundQueued;

        EmitPressureSample((int)Math.Round(_smoothedPressure));
        EmitLeaseSignals();
        EmitClampTransitions();
        CaptureStatusSample();
    }

    private void CaptureStatusSample()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastStatusSampleUtc < TimeSpan.FromSeconds(1))
        {
            return;
        }

        _lastStatusSampleUtc = now;
        _statusSamples.Add(new StatusSampleEntry
        {
            TimestampUtc = now,
            HeatState = DeriveHeatState(),
            EffectiveConcurrency = _effectiveConcurrency,
            ActiveCalls = _activeCalls,
            InteractiveQueueDepth = _interactiveQueueDepth,
            BackgroundQueueDepth = _backgroundQueueDepth,
            CpuPercent = _cpuPercent,
            AvailableRamPercent = _availableRamPercent,
            LastThrottleReason = _lastThrottleReason
        });

        if (_statusSamples.Count > 2000)
        {
            _statusSamples.RemoveRange(0, _statusSamples.Count - 2000);
        }
    }

    private void EmitPressureSample(int pressure)
    {
        var now = DateTimeOffset.UtcNow;
        var cadence = _pressureMode == PressureMode.Spiky ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(2);
        if (now - _lastPressureSampleUtc < cadence)
        {
            return;
        }

        _lastPressureSampleUtc = now;
        AddEvent(
            EventCategory.Pressure,
            "info",
            "pressure sample",
            $"cpu={_cpuPercent}; availableRam={_availableRamPercent}; pressure={pressure}; effectiveConcurrency={_effectiveConcurrency}");
    }

    private void EmitLeaseSignals()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastLeaseSignalUtc < TimeSpan.FromSeconds(2))
        {
            return;
        }

        _lastLeaseSignalUtc = now;

        if (_activeCalls < _effectiveConcurrency)
        {
            AddEvent(EventCategory.Lease, "info", "lease granted", $"active={_activeCalls}; effective={_effectiveConcurrency}");
            return;
        }

        if (_interactiveQueueDepth + _backgroundQueueDepth > 15)
        {
            AddEvent(EventCategory.Lease, "warn", "lease denied", "queue pressure high");
        }
        else
        {
            AddEvent(EventCategory.Lease, "info", "lease queued", $"interactive={_interactiveQueueDepth}; background={_backgroundQueueDepth}");
        }
    }

    private void EmitClampTransitions()
    {
        if (_adaptiveClampActive == _lastClampState)
        {
            return;
        }

        _lastClampState = _adaptiveClampActive;
        if (_adaptiveClampActive)
        {
            AddEvent(EventCategory.Pressure, "warn", "adaptive clamp engaged", _lastThrottleReason.ToString());
        }
        else
        {
            AddEvent(EventCategory.Pressure, "info", "adaptive clamp released", "pressure normalized");
        }
    }

    private HeatState DeriveHeatState()
    {
        var pressure = _smoothedPressure;
        if (pressure >= _config.HardThresholdPercent)
        {
            return HeatState.Spicy;
        }

        if (pressure >= _config.SoftThresholdPercent)
        {
            return HeatState.Warm;
        }

        return HeatState.Calm;
    }

    private List<ValidationError> ValidateConfig(LiteConfig incoming)
    {
        var errors = new List<ValidationError>();

        if (incoming.ConfigVersion != 1)
        {
            errors.Add(new ValidationError { Field = nameof(LiteConfig.ConfigVersion), Message = "unsupported configVersion; expected 1" });
        }

        ValidateRange(errors, nameof(LiteConfig.MaxConcurrency), incoming.MaxConcurrency, 1, 32);
        ValidateRange(errors, nameof(LiteConfig.InteractiveReserve), incoming.InteractiveReserve, 0, 16);
        ValidateRange(errors, nameof(LiteConfig.BackgroundCap), incoming.BackgroundCap, 0, 32);
        ValidateRange(errors, nameof(LiteConfig.SoftThresholdPercent), incoming.SoftThresholdPercent, 40, 95);
        ValidateRange(errors, nameof(LiteConfig.HardThresholdPercent), incoming.HardThresholdPercent, 50, 99);
        ValidateRange(errors, nameof(LiteConfig.RecoveryRatePercent), incoming.RecoveryRatePercent, 5, 100);
        ValidateRange(errors, nameof(LiteConfig.SmoothingPercent), incoming.SmoothingPercent, 5, 95);
        ValidateRange(errors, nameof(LiteConfig.MaxOutputTokensClamp), incoming.MaxOutputTokensClamp, 64, 4096);
        ValidateRange(errors, nameof(LiteConfig.MaxPromptTokensClamp), incoming.MaxPromptTokensClamp, 256, 32000);
        ValidateRange(errors, nameof(LiteConfig.MaxRetries), incoming.MaxRetries, 0, 8);
        ValidateRange(errors, nameof(LiteConfig.RetryBackoffMs), incoming.RetryBackoffMs, 100, 5000);
        ValidateRange(errors, nameof(LiteConfig.RequestsPerMinute), incoming.RequestsPerMinute, 10, 1000);
        ValidateRange(errors, nameof(LiteConfig.TokensPerMinute), incoming.TokensPerMinute, 1000, 500000);
        ValidateRange(errors, nameof(LiteConfig.BurstAllowance), incoming.BurstAllowance, 1, 100);

        if (!Enum.IsDefined(incoming.CooldownBehavior))
        {
            errors.Add(new ValidationError
            {
                Field = nameof(LiteConfig.CooldownBehavior),
                Message = "unsupported cooldown behavior"
            });
        }

        if (!Enum.IsDefined(incoming.OverflowBehavior))
        {
            errors.Add(new ValidationError
            {
                Field = nameof(LiteConfig.OverflowBehavior),
                Message = "unsupported overflow behavior"
            });
        }

        if (incoming.HardThresholdPercent <= incoming.SoftThresholdPercent)
        {
            errors.Add(new ValidationError
            {
                Field = nameof(LiteConfig.HardThresholdPercent),
                Message = "hard threshold must be greater than soft threshold"
            });
        }

        if (incoming.InteractiveReserve > incoming.MaxConcurrency)
        {
            errors.Add(new ValidationError
            {
                Field = nameof(LiteConfig.InteractiveReserve),
                Message = "interactive reserve cannot exceed max concurrency"
            });
        }

        if (incoming.BackgroundCap > incoming.MaxConcurrency)
        {
            errors.Add(new ValidationError
            {
                Field = nameof(LiteConfig.BackgroundCap),
                Message = "background cap cannot exceed max concurrency"
            });
        }

        return errors;
    }

    private static void ValidateRange(List<ValidationError> errors, string field, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            errors.Add(new ValidationError { Field = field, Message = $"must be between {min} and {max}" });
        }
    }

    private void PersistConfig()
    {
        var json = JsonSerializer.Serialize(_config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_configPath, json);
    }

    private LiteConfig? LoadConfig()
    {
        if (!File.Exists(_configPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(_configPath);
            return JsonSerializer.Deserialize<LiteConfig>(json);
        }
        catch
        {
            return null;
        }
    }

    private bool LoadNotificationsEnabled()
    {
        if (!File.Exists(_notificationsPath))
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(_notificationsPath);
            var payload = JsonSerializer.Deserialize<NotificationsSettingsResponse>(json);
            return payload?.Enabled == true;
        }
        catch
        {
            return false;
        }
    }

    private void PersistNotificationsEnabled()
    {
        var json = JsonSerializer.Serialize(new NotificationsSettingsResponse
        {
            Enabled = _notificationsEnabled,
            Message = _notificationsEnabled ? "notifications enabled" : "notifications disabled"
        }, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_notificationsPath, json);
    }

    private static LiteConfig DefaultConfig()
    {
        return new LiteConfig();
    }

    private static LiteConfig Clone(LiteConfig config)
    {
        return new LiteConfig
        {
            ConfigVersion = config.ConfigVersion,
            MaxConcurrency = config.MaxConcurrency,
            InteractiveReserve = config.InteractiveReserve,
            BackgroundCap = config.BackgroundCap,
            CooldownBehavior = config.CooldownBehavior,
            SoftThresholdPercent = config.SoftThresholdPercent,
            HardThresholdPercent = config.HardThresholdPercent,
            RecoveryRatePercent = config.RecoveryRatePercent,
            SmoothingPercent = config.SmoothingPercent,
            MaxOutputTokensClamp = config.MaxOutputTokensClamp,
            MaxPromptTokensClamp = config.MaxPromptTokensClamp,
            OverflowBehavior = config.OverflowBehavior,
            MaxRetries = config.MaxRetries,
            RetryBackoffMs = config.RetryBackoffMs,
            RequestsPerMinute = config.RequestsPerMinute,
            TokensPerMinute = config.TokensPerMinute,
            BurstAllowance = config.BurstAllowance
        };
    }

    private static List<PresetDiffItem> BuildDiff(LiteConfig current, LiteConfig target)
    {
        var diffs = new List<PresetDiffItem>();
        var properties = typeof(LiteConfig).GetProperties();
        foreach (var property in properties)
        {
            var before = property.GetValue(current)?.ToString() ?? string.Empty;
            var after = property.GetValue(target)?.ToString() ?? string.Empty;
            if (!string.Equals(before, after, StringComparison.Ordinal))
            {
                diffs.Add(new PresetDiffItem
                {
                    Field = property.Name,
                    Before = before,
                    After = after
                });
            }
        }

        return diffs;
    }

    private LiteConfig ResolveConfigForApp(string clientAppId)
    {
        var resolved = Clone(_config);
        if (!_profileOverrides.TryGetValue(clientAppId, out var appProfile))
        {
            return resolved;
        }

        if (!string.IsNullOrWhiteSpace(appProfile.PresetName))
        {
            var preset = GetPresets().FirstOrDefault(p => string.Equals(p.Name, appProfile.PresetName, StringComparison.OrdinalIgnoreCase));
            if (preset is not null)
            {
                resolved = Clone(preset.Config);
            }
        }

        resolved.MaxConcurrency = appProfile.MaxConcurrency ?? resolved.MaxConcurrency;
        resolved.BackgroundCap = appProfile.BackgroundCap ?? resolved.BackgroundCap;
        resolved.InteractiveReserve = Math.Min(resolved.InteractiveReserve, resolved.MaxConcurrency);
        resolved.BackgroundCap = Math.Min(resolved.BackgroundCap, resolved.MaxConcurrency);
        resolved.MaxOutputTokensClamp = appProfile.MaxOutputTokensClamp ?? resolved.MaxOutputTokensClamp;
        resolved.MaxPromptTokensClamp = appProfile.MaxPromptTokensClamp ?? resolved.MaxPromptTokensClamp;
        resolved.RequestsPerMinute = appProfile.RequestsPerMinute ?? resolved.RequestsPerMinute;
        resolved.TokensPerMinute = appProfile.TokensPerMinute ?? resolved.TokensPerMinute;

        return resolved;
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

        if (_events.Count > 2000)
        {
            _events.RemoveRange(0, _events.Count - 2000);
        }

        _eventWriteBuffer.Add(JsonSerializer.Serialize(entry));

        if (_eventWriteBuffer.Count >= EventWriteBufferLimit)
        {
            FlushEventBufferCore();
        }
    }

    private void FlushEventBuffer()
    {
        lock (_lock)
        {
            FlushEventBufferCore();
        }
    }

    private void FlushEventBufferCore()
    {
        if (_eventWriteBuffer.Count == 0)
        {
            return;
        }

        try
        {
            var payload = string.Join(Environment.NewLine, _eventWriteBuffer) + Environment.NewLine;
            _eventWriteBuffer.Clear();
            File.AppendAllText(_eventLogPath, payload);
            RotateEventLogIfNeeded();
        }
        catch
        {
            // Swallow I/O errors — event log is best-effort
        }
    }

    private void RotateEventLogIfNeeded()
    {
        try
        {
            var info = new FileInfo(_eventLogPath);
            if (!info.Exists || info.Length < MaxEventLogBytes)
            {
                return;
            }

            if (File.Exists(_eventLogRotatedPath))
            {
                File.Delete(_eventLogRotatedPath);
            }

            File.Move(_eventLogPath, _eventLogRotatedPath);
        }
        catch
        {
            // Rotation is best-effort
        }
    }

    private StatusSnapshot BuildStatusSnapshot()
    {
        return new StatusSnapshot
        {
            Connected = true,
            DaemonRunning = _running,
            DaemonVersion = "1.0.1",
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
            RecentThrottleReasons = _throttleReasonHistory.TakeLast(3).ToList()
        };
    }

    private void RecordThrottleReason(ThrottleReason reason, string detail)
    {
        if (_throttleReasonHistory.Count > 0)
        {
            var last = _throttleReasonHistory[^1];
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

        if (_throttleReasonHistory.Count > 64)
        {
            _throttleReasonHistory.RemoveRange(0, _throttleReasonHistory.Count - 64);
        }
    }

    internal static string RedactSensitiveText(string input, bool includePaths = false)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var redacted = PromptRedactionRegex().Replace(input, "prompt=[REDACTED]");

        if (!includePaths)
        {
            redacted = WindowsPathRegex().Replace(redacted, "[PATH]");
            redacted = UnixPathRegex().Replace(redacted, "[PATH]");
        }

        return redacted;
    }
}
