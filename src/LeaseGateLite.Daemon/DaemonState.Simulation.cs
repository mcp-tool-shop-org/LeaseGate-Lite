using LeaseGateLite.Contracts;

namespace LeaseGateLite.Daemon;

public sealed partial class DaemonState
{
    public ServiceCommandResponse SimulateFlood(SimulateFloodRequest request)
    {
        if (request is null)
        {
            return new ServiceCommandResponse { Success = false, Message = "request is required" };
        }

        var appId = string.IsNullOrWhiteSpace(request.ClientAppId) ? "unknown-client" : request.ClientAppId.Trim();
        RegisterClient(appId, request.ProcessName, request.Signature);

        lock (_lock)
        {
            var interactive = Math.Clamp(request.InteractiveRequests, 0, 200);
            var background = Math.Clamp(request.BackgroundRequests, 0, 200);
            _appDemands[appId] = (interactive, background);

            if (_appDemands.Count > 100)
            {
                var overflowCount = _appDemands.Count - 100;
                _appDemandKeysScratch.Clear();
                foreach (var key in _appDemands.Keys)
                {
                    _appDemandKeysScratch.Add(key);
                    if (_appDemandKeysScratch.Count == overflowCount)
                    {
                        break;
                    }
                }

                for (var i = 0; i < _appDemandKeysScratch.Count; i++)
                {
                    _appDemands.Remove(_appDemandKeysScratch[i]);
                }
            }

            var totalDemand = 0;
            foreach (var demand in _appDemands.Values)
            {
                totalDemand += demand.Interactive + demand.Background;
            }

            if (totalDemand > MaxQueuedItems)
            {
                var scale = MaxQueuedItems / (double)totalDemand;
                _appDemandKeysScratch.Clear();
                _appDemandKeysScratch.AddRange(_appDemands.Keys);
                for (var i = 0; i < _appDemandKeysScratch.Count; i++)
                {
                    var key = _appDemandKeysScratch[i];
                    var demand = _appDemands[key];
                    _appDemands[key] = (
                        (int)Math.Floor(demand.Interactive * scale),
                        (int)Math.Floor(demand.Background * scale));
                }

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

    private async Task RunMetricSamplerLoopAsync(CancellationToken cancellationToken)
    {
        await StartOrJoinSampleTask().Task.ConfigureAwait(false);

        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await StartOrJoinSampleTask().Task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private (Task Task, bool StartedNew) StartOrJoinSampleTask()
    {
        lock (_sampleGate)
        {
            if (!_activeSampleTask.IsCompleted)
            {
                return (_activeSampleTask, false);
            }

            _activeSampleTask = Task.Run(SampleMetricsOnce);
            return (_activeSampleTask, true);
        }
    }

    private void SampleMetricsOnce()
    {
        try
        {
            var cpu = Math.Clamp(_systemMetrics.GetCpuPercent(), 0, 100);
            var ram = Math.Clamp(_systemMetrics.GetAvailableRamPercent(), 0, 100);
            _latestMetricSample = new MetricSample(cpu, ram, false, string.Empty);
        }
        catch (Exception ex)
        {
            _latestMetricSample = new MetricSample(65, 35, true, ex.Message);
        }
    }

    private void RefreshMetricsOutsideLock()
    {
        if (_disposed)
        {
            return;
        }

        var (sampleTask, startedNew) = StartOrJoinSampleTask();
        if (startedNew || _latestMetricSample is null)
        {
            sampleTask.Wait(75);
        }
    }

    private async Task RefreshMetricsOutsideLockAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        var (sampleTask, startedNew) = StartOrJoinSampleTask();
        if (startedNew || _latestMetricSample is null)
        {
            try
            {
                await sampleTask.WaitAsync(TimeSpan.FromMilliseconds(75), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Keep request threads non-blocking when a slow sampler misses the 75ms budget.
            }
        }
    }

    private void SimulateTick()
    {
        if (!_running)
        {
            return;
        }

        var sample = _latestMetricSample;
        if (sample is not null)
        {
            _cpuPercent = sample.CpuPercent;
            _availableRamPercent = sample.AvailableRamPercent;
            _degradedMode = sample.Degraded;
            _degradedReason = sample.DegradedReason;
        }
        else
        {
            _cpuPercent = 50;
            _availableRamPercent = 50;
            _degradedMode = false;
            _degradedReason = string.Empty;
        }

        if (_appDemands.Count == 0)
        {
            _appDemands["default-client"] = (_random.Next(0, 10), _random.Next(0, 14));
            RegisterClient("default-client", "default-client", string.Empty);
        }

        _appDemandKeysScratch.Clear();
        _appDemandKeysScratch.AddRange(_appDemands.Keys);
        for (var i = 0; i < _appDemandKeysScratch.Count; i++)
        {
            var appId = _appDemandKeysScratch[i];
            var current = _appDemands[appId];
            var nextInteractive = Math.Clamp(current.Interactive + _random.Next(-1, 3), 0, 30);
            var nextBackground = Math.Clamp(current.Background + _random.Next(-1, 4), 0, 40);
            _appDemands[appId] = (nextInteractive, nextBackground);
        }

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
            var (maxConcurrency, interactiveReserve, backgroundCap) = ResolveAppConcurrencyBounds(appId);
            var appCap = Math.Max(1, Math.Min(_effectiveConcurrency, maxConcurrency));
            var reservedInteractive = Math.Min(interactiveReserve, appCap);
            var availableForBackground = Math.Max(0, Math.Min(backgroundCap, appCap - reservedInteractive));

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

    private (int MaxConcurrency, int InteractiveReserve, int BackgroundCap) ResolveAppConcurrencyBounds(string clientAppId)
    {
        if (!_profileOverrides.TryGetValue(clientAppId, out var appProfile))
        {
            return (_config.MaxConcurrency, _config.InteractiveReserve, _config.BackgroundCap);
        }

        var baseConfig = _config;
        if (!string.IsNullOrWhiteSpace(appProfile.PresetName))
        {
            var preset = FindPreset(appProfile.PresetName);
            if (preset is not null)
            {
                baseConfig = preset.Config;
            }
        }

        var maxConcurrency = appProfile.MaxConcurrency ?? baseConfig.MaxConcurrency;
        var interactiveReserve = Math.Min(baseConfig.InteractiveReserve, maxConcurrency);
        var backgroundCap = Math.Min(appProfile.BackgroundCap ?? baseConfig.BackgroundCap, maxConcurrency);
        return (maxConcurrency, interactiveReserve, backgroundCap);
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
}
