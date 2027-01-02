using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using LeaseGateLite.Contracts;

namespace LeaseGateLite.Daemon;

public sealed partial class DaemonState
{
    public DiagnosticsExportResponse ExportDiagnostics(bool includePaths, bool includeVerbose)
    {
        var snapshot = CaptureDiagnosticsSnapshot(includeVerbose);
        return WriteDiagnosticsBundle(snapshot, includePaths, includeVerbose);
    }

    public Task<DiagnosticsExportResponse> ExportDiagnosticsAsync(
        bool includePaths,
        bool includeVerbose,
        CancellationToken cancellationToken = default)
    {
        var snapshot = CaptureDiagnosticsSnapshot(includeVerbose);
        return Task.Run(() => WriteDiagnosticsBundle(snapshot, includePaths, includeVerbose), cancellationToken);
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

    private sealed record DiagnosticsSnapshotData(
        StatusSnapshot Status,
        LiteConfig Config,
        List<AppProfileOverride> Profiles,
        List<EventEntry> Events,
        List<StatusSampleEntry> Samples);

    private DiagnosticsSnapshotData CaptureDiagnosticsSnapshot(bool includeVerbose)
    {
        lock (_lock)
        {
            var statusSnapshot = BuildStatusSnapshot();
            var configSnapshot = _config.Clone();
            var profileSnapshot = _profileOverrides.Values
                .OrderBy(v => v.ClientAppId)
                .Select(CloneOverride)
                .ToList();
            var eventSnapshot = _events.CopyLast(
                includeVerbose ? 1000 : 250,
                static e => new EventEntry
                {
                    Id = e.Id,
                    TimestampUtc = e.TimestampUtc,
                    Category = e.Category,
                    Level = e.Level,
                    Message = e.Message,
                    Detail = e.Detail
                });
            var sampleSnapshot = _statusSamples.CopyLast(includeVerbose ? 1000 : 120);
            return new DiagnosticsSnapshotData(statusSnapshot, configSnapshot, profileSnapshot, eventSnapshot, sampleSnapshot);
        }
    }

    private DiagnosticsExportResponse WriteDiagnosticsBundle(DiagnosticsSnapshotData snapshot, bool includePaths, bool includeVerbose)
    {
        var statusSnapshot = snapshot.Status;
        if (!includePaths)
        {
            statusSnapshot.ConfigFilePath = Path.GetFileName(_configPath);
        }

        statusSnapshot.DegradedReason = RedactSensitiveText(statusSnapshot.DegradedReason, includePaths);

        var redactedProfiles = snapshot.Profiles.Select(profile => new AppProfileOverride
        {
            ClientAppId = RedactSensitiveText(profile.ClientAppId, includePaths),
            PresetName = RedactSensitiveText(profile.PresetName, includePaths),
            MaxConcurrency = profile.MaxConcurrency,
            BackgroundCap = profile.BackgroundCap,
            MaxOutputTokensClamp = profile.MaxOutputTokensClamp,
            MaxPromptTokensClamp = profile.MaxPromptTokensClamp,
            RequestsPerMinute = profile.RequestsPerMinute,
            TokensPerMinute = profile.TokensPerMinute
        }).ToList();

        var redactedEvents = snapshot.Events.Select(e => new EventEntry
        {
            Id = e.Id,
            TimestampUtc = e.TimestampUtc,
            Category = e.Category,
            Level = e.Level,
            Message = RedactSensitiveText(e.Message, includePaths),
            Detail = RedactSensitiveText(e.Detail, includePaths)
        }).ToList();

        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var uniqueSuffix = Guid.NewGuid().ToString("N")[..8];
        var bundleDirectory = Path.Combine(_diagnosticsDirectory, $"leasegatelite-support-{timestamp}-{uniqueSuffix}");
        var outputPath = Path.Combine(_diagnosticsDirectory, $"leasegatelite-support-{timestamp}.zip");
        var tempZipPath = Path.Combine(_diagnosticsDirectory, $".leasegatelite-support-{timestamp}-{uniqueSuffix}.zip.tmp");
        var redactedConfigPath = includePaths ? _configPath : Path.GetFileName(_configPath);

        var payload = new
        {
            generatedAtUtc = DateTimeOffset.UtcNow,
            status = statusSnapshot,
            config = snapshot.Config,
            profiles = redactedProfiles,
            events = redactedEvents,
            statusSamples = snapshot.Samples,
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

        var json = JsonSerializer.Serialize(payload, IndentedJsonOptions);

        EnsureDirectoryBestEffort(_diagnosticsDirectory);
        EnsureDirectoryBestEffort(bundleDirectory);

        try
        {
            File.WriteAllText(Path.Combine(bundleDirectory, "bundle.json"), json);

            ZipFile.CreateFromDirectory(bundleDirectory, tempZipPath);
            File.Move(tempZipPath, outputPath, overwrite: true);
            ApplyFileAclBestEffort(outputPath);
        }
        finally
        {
            try
            {
                if (Directory.Exists(bundleDirectory))
                {
                    Directory.Delete(bundleDirectory, true);
                }
            }
            catch
            {
                // Best-effort cleanup
            }

            try
            {
                if (File.Exists(tempZipPath))
                {
                    File.Delete(tempZipPath);
                }
            }
            catch
            {
                // Best-effort cleanup
            }
        }

        var bytes = new FileInfo(outputPath).Length;
        var eventDetail = includePaths ? outputPath : Path.GetFileName(outputPath);

        lock (_lock)
        {
            AddEvent(EventCategory.Diagnostics, "info", "support bundle exported", eventDetail);
        }

        return new DiagnosticsExportResponse
        {
            Exported = true,
            OutputPath = outputPath,
            BytesWritten = bytes,
            Message = "support bundle exported"
        };
    }

    private ConfigApplyResponse PersistAndCommitConfig(
        LiteConfig candidate,
        string successMessage,
        string? extraPresetName,
        bool isReset = false)
    {
        _configWriteLock.Wait();
        try
        {
            try
            {
                EnsureDirectoryBestEffort(_runtimeDirectory);
                var json = JsonSerializer.Serialize(candidate, IndentedJsonOptions);
                WriteFileAtomically(_configPath, json);
                ApplyFileAclBestEffort(_configPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return BuildPersistConfigFailureResponse(ex);
            }

            return CommitConfigInMemory(candidate, successMessage, extraPresetName, isReset);
        }
        finally
        {
            _configWriteLock.Release();
        }
    }

    private async Task<ConfigApplyResponse> PersistAndCommitConfigAsync(
        LiteConfig candidate,
        string successMessage,
        string? extraPresetName,
        CancellationToken cancellationToken,
        bool isReset = false)
    {
        await _configWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                EnsureDirectoryBestEffort(_runtimeDirectory);
                var json = JsonSerializer.Serialize(candidate, IndentedJsonOptions);
                await WriteFileAtomicallyAsync(_configPath, json, cancellationToken).ConfigureAwait(false);
                ApplyFileAclBestEffort(_configPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return BuildPersistConfigFailureResponse(ex);
            }

            return CommitConfigInMemory(candidate, successMessage, extraPresetName, isReset);
        }
        finally
        {
            _configWriteLock.Release();
        }
    }

    private ConfigApplyResponse BuildPersistConfigFailureResponse(Exception ex)
    {
        lock (_lock)
        {
            AddEvent(EventCategory.Config, "error", "configuration persist failed; live state unchanged", ex.Message);
            return new ConfigApplyResponse
            {
                Success = false,
                Message = $"failed to persist configuration: {ex.Message}",
                AppliedConfig = _config.Clone(),
                Errors = new List<ValidationError>
                {
                    new() { Field = "persistence", Message = ex.Message }
                }
            };
        }
    }

    private ConfigApplyResponse CommitConfigInMemory(
        LiteConfig candidate,
        string successMessage,
        string? extraPresetName,
        bool isReset)
    {
        lock (_lock)
        {
            _config = candidate.Clone();
            _effectiveConcurrency = Math.Clamp(_effectiveConcurrency, 1, Math.Max(1, _config.MaxConcurrency));
            if (isReset)
            {
                AddEvent(EventCategory.Config, "info", "configuration reset to defaults", "local user");
            }
            else
            {
                AddEvent(EventCategory.Config, "info", "configuration applied", "local user");
                AddEvent(EventCategory.Service, "info", "policy reloaded in-place", "no lease reset");
            }

            if (!string.IsNullOrWhiteSpace(extraPresetName))
            {
                AddEvent(EventCategory.Preset, "info", "preset applied", extraPresetName);
            }

            return new ConfigApplyResponse
            {
                Success = true,
                Message = successMessage,
                AppliedConfig = _config.Clone()
            };
        }
    }

    private ServiceCommandResponse PersistAndCommitNotifications(bool enabled)
    {
        _notificationsWriteLock.Wait();
        try
        {
            try
            {
                EnsureDirectoryBestEffort(_runtimeDirectory);
                var json = SerializeNotificationsPayload(enabled);
                WriteFileAtomically(_notificationsPath, json);
                ApplyFileAclBestEffort(_notificationsPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return BuildPersistNotificationsFailureResponse(ex);
            }

            return CommitNotificationsInMemory(enabled);
        }
        finally
        {
            _notificationsWriteLock.Release();
        }
    }

    private async Task<ServiceCommandResponse> PersistAndCommitNotificationsAsync(bool enabled, CancellationToken cancellationToken)
    {
        await _notificationsWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                EnsureDirectoryBestEffort(_runtimeDirectory);
                var json = SerializeNotificationsPayload(enabled);
                await WriteFileAtomicallyAsync(_notificationsPath, json, cancellationToken).ConfigureAwait(false);
                ApplyFileAclBestEffort(_notificationsPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return BuildPersistNotificationsFailureResponse(ex);
            }

            return CommitNotificationsInMemory(enabled);
        }
        finally
        {
            _notificationsWriteLock.Release();
        }
    }

    private static string SerializeNotificationsPayload(bool enabled)
    {
        return JsonSerializer.Serialize(new NotificationsSettingsResponse
        {
            Enabled = enabled,
            Message = enabled ? "notifications enabled" : "notifications disabled"
        }, IndentedJsonOptions);
    }

    private ServiceCommandResponse BuildPersistNotificationsFailureResponse(Exception ex)
    {
        lock (_lock)
        {
            AddEvent(EventCategory.Diagnostics, "error", "notifications persist failed; live state unchanged", ex.Message);
        }

        return new ServiceCommandResponse
        {
            Success = false,
            Message = $"failed to persist notification settings: {ex.Message}"
        };
    }

    private ServiceCommandResponse CommitNotificationsInMemory(bool enabled)
    {
        lock (_lock)
        {
            _notificationsEnabled = enabled;
            AddEvent(EventCategory.Diagnostics, "info", enabled ? "notifications enabled" : "notifications disabled", "tray opt-in");
            return new ServiceCommandResponse
            {
                Success = true,
                Message = enabled ? "notifications enabled" : "notifications disabled"
            };
        }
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
            var loaded = JsonSerializer.Deserialize<LiteConfig>(json);
            if (loaded is null)
            {
                QuarantineCorruptFile(_configPath);
                AddEvent(EventCategory.Config, "warn", "invalid configuration quarantined; using defaults", "deserialized config was null");
                return null;
            }

            var validationErrors = ValidateConfig(loaded);
            if (validationErrors.Count > 0)
            {
                QuarantineCorruptFile(_configPath);
                var first = validationErrors[0];
                AddEvent(EventCategory.Config, "warn", "invalid configuration quarantined; using defaults", $"{first.Field}: {first.Message}");
                return null;
            }

            return loaded;
        }
        catch (Exception ex)
        {
            QuarantineCorruptFile(_configPath);
            AddEvent(EventCategory.Config, "warn", "corrupt configuration quarantined; using defaults", ex.Message);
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
            if (payload is null)
            {
                QuarantineCorruptFile(_notificationsPath);
                AddEvent(EventCategory.Diagnostics, "warn", "corrupt notifications file quarantined; defaulting to disabled", "deserialized payload was null");
                return false;
            }

            return payload.Enabled;
        }
        catch (Exception ex)
        {
            QuarantineCorruptFile(_notificationsPath);
            AddEvent(EventCategory.Diagnostics, "warn", "corrupt notifications file quarantined; defaulting to disabled", ex.Message);
            return false;
        }
    }

    private static void QuarantineCorruptFile(string sourcePath)
    {
        try
        {
            if (!File.Exists(sourcePath))
            {
                return;
            }

            var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var backupPath = $"{sourcePath}.corrupt.{timestamp}.{Guid.NewGuid().ToString("N")[..6]}.bak";
            MoveFileWithRetry(sourcePath, backupPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to quarantine corrupt file '{sourcePath}': {ex.Message}");
        }
    }

    private static void EnsureDirectoryBestEffort(string directoryPath)
    {
        try
        {
            OwnerOnlyAcl.EnsureOwnerOnlyDirectory(directoryPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"OwnerOnlyAcl directory fallback for '{directoryPath}': {ex.Message}");
            Directory.CreateDirectory(directoryPath);
        }
    }

    private static void ApplyFileAclBestEffort(string filePath)
    {
        try
        {
            OwnerOnlyAcl.ApplyOwnerOnlyFileAcl(filePath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"OwnerOnlyAcl file fallback for '{filePath}': {ex.Message}");
        }
    }

    private static void WriteFileAtomically(string targetPath, string content)
    {
        var directory = Path.GetDirectoryName(targetPath);
        var tempPath = Path.Combine(
            string.IsNullOrWhiteSpace(directory) ? "." : directory,
            $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.WriteAllText(tempPath, content);
            MoveFileWithRetry(tempPath, targetPath);
        }
        catch
        {
            DeleteTempBestEffort(tempPath);
            throw;
        }
    }

    private static async Task WriteFileAtomicallyAsync(string targetPath, string content, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(targetPath);
        var tempPath = Path.Combine(
            string.IsNullOrWhiteSpace(directory) ? "." : directory,
            $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await File.WriteAllTextAsync(tempPath, content, cancellationToken).ConfigureAwait(false);
            await MoveFileWithRetryAsync(tempPath, targetPath, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            DeleteTempBestEffort(tempPath);
            throw;
        }
    }

    private static void DeleteTempBestEffort(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    private static void MoveFileWithRetry(string sourcePath, string destinationPath)
    {
        const int maxAttempts = 6;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is UnauthorizedAccessException or IOException)
            {
                Thread.Sleep(attempt * 20);
            }
        }
    }

    private static async Task MoveFileWithRetryAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        const int maxAttempts = 6;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is UnauthorizedAccessException or IOException)
            {
                await Task.Delay(attempt * 20, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RunEventLogWriterAsync()
    {
        var pendingLines = new List<string>(EventWriterBatchSize);

        try
        {
            while (await _eventLogChannel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                var readCount = 0;
                while (readCount < EventWriterBatchSize && _eventLogChannel.Reader.TryRead(out var entry))
                {
                    var persistedEntry = new EventEntry
                    {
                        Id = entry.Id,
                        TimestampUtc = entry.TimestampUtc,
                        Category = entry.Category,
                        Level = entry.Level,
                        Message = RedactSensitiveText(entry.Message, includePaths: false),
                        Detail = RedactSensitiveText(entry.Detail, includePaths: false)
                    };
                    pendingLines.Add(JsonSerializer.Serialize(persistedEntry));
                    readCount++;
                }

                if (pendingLines.Count > MaxRetryEventBufferLines)
                {
                    pendingLines.RemoveRange(0, pendingLines.Count - MaxRetryEventBufferLines);
                }

                if (pendingLines.Count == 0)
                {
                    continue;
                }

                try
                {
                    EnsureDirectoryBestEffort(_runtimeDirectory);
                    var payload = string.Join(Environment.NewLine, pendingLines) + Environment.NewLine;
                    await File.AppendAllTextAsync(_eventLogPath, payload).ConfigureAwait(false);
                    ApplyFileAclBestEffort(_eventLogPath);
                    pendingLines.Clear();
                    RotateEventLogIfNeeded();
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _eventLogWriteErrors);
                    Debug.WriteLine($"Event log write failed ({pendingLines.Count} pending lines retained): {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _eventLogWriteErrors);
            Debug.WriteLine($"Event log writer exited with error: {ex.Message}");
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

            File.Move(_eventLogPath, _eventLogRotatedPath, overwrite: true);
            ApplyFileAclBestEffort(_eventLogRotatedPath);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _eventLogWriteErrors);
            Debug.WriteLine($"Event log rotation failed: {ex.Message}");
        }
    }
}
