using System.Net.Http.Json;

namespace LeaseGateLite.Contracts;

/// <summary>
/// Shared HTTP client for all local LeaseGate-Lite daemon endpoints (used by both the MAUI Control Panel and Tray app).
/// </summary>
public sealed class DaemonApiClient
{
    private readonly HttpClient _httpClient;

    public DaemonApiClient(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
    }

    public async Task<StatusSnapshot?> GetStatusAsync(CancellationToken cancellationToken)
    {
        return await _httpClient.GetFromJsonAsync<StatusSnapshot>("/status", cancellationToken).ConfigureAwait(false);
    }

    public async Task<LiteConfig?> GetConfigAsync(CancellationToken cancellationToken)
    {
        return await _httpClient.GetFromJsonAsync<LiteConfig>("/config", cancellationToken).ConfigureAwait(false);
    }

    public async Task<LiteConfig?> GetDefaultConfigAsync(CancellationToken cancellationToken)
    {
        return await _httpClient.GetFromJsonAsync<LiteConfig>("/config/defaults", cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigApplyResponse?> ApplyConfigAsync(LiteConfig config, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync("/config", config, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<ConfigApplyResponse>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigApplyResponse?> ResetConfigAsync(bool apply, CancellationToken cancellationToken)
    {
        var applyValue = apply ? "true" : "false";
        using var response = await _httpClient.PostAsync($"/config/reset?apply={applyValue}", null, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ConfigApplyResponse>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ServiceCommandResponse?> ServiceCommandAsync(string command, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsync($"/service/{command}", null, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ServiceCommandResponse>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ServiceCommandResponse?> SetBackgroundPauseAsync(bool paused, CancellationToken cancellationToken)
    {
        var pausedParam = paused ? "true" : "false";
        using var response = await _httpClient.PostAsync($"/service/pause-background?paused={pausedParam}", null, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ServiceCommandResponse>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ServiceCommandResponse?> ExitDaemonAsync(CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsync("/service/exit", null, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ServiceCommandResponse>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AutostartStatusResponse?> GetAutostartStatusAsync(CancellationToken cancellationToken)
    {
        return await _httpClient.GetFromJsonAsync<AutostartStatusResponse>("/autostart/status", cancellationToken).ConfigureAwait(false);
    }

    public async Task<ServiceCommandResponse?> SetAutostartAsync(bool enabled, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync("/autostart", new AutostartUpdateRequest { Enabled = enabled }, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<ServiceCommandResponse>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<NotificationsSettingsResponse?> GetNotificationsSettingsAsync(CancellationToken cancellationToken)
    {
        return await _httpClient.GetFromJsonAsync<NotificationsSettingsResponse>("/notifications", cancellationToken).ConfigureAwait(false);
    }

    public async Task<ServiceCommandResponse?> SetNotificationsSettingsAsync(bool enabled, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync("/notifications", new NotificationsUpdateRequest { Enabled = enabled }, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<ServiceCommandResponse>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DiagnosticsExportResponse?> ExportDiagnosticsAsync(bool includePaths, bool includeVerbose, CancellationToken cancellationToken)
    {
        var pathsValue = includePaths ? "true" : "false";
        var verboseValue = includeVerbose ? "true" : "false";
        using var response = await _httpClient.PostAsync($"/diagnostics/export?includePaths={pathsValue}&includeVerbose={verboseValue}", null, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DiagnosticsExportResponse>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DiagnosticsPreviewResponse?> GetDiagnosticsPreviewAsync(bool includePaths, bool includeVerbose, CancellationToken cancellationToken)
    {
        var pathsValue = includePaths ? "true" : "false";
        var verboseValue = includeVerbose ? "true" : "false";
        return await _httpClient.GetFromJsonAsync<DiagnosticsPreviewResponse>($"/diagnostics/preview?includePaths={pathsValue}&includeVerbose={verboseValue}", cancellationToken).ConfigureAwait(false);
    }

    public async Task<EventTailResponse?> GetEventsAsync(int n, CancellationToken cancellationToken)
    {
        return await _httpClient.GetFromJsonAsync<EventTailResponse>($"/events/tail?n={n}", cancellationToken).ConfigureAwait(false);
    }

    public async Task<EventStreamResponse?> GetEventsStreamAsync(long sinceId, int timeoutMs, CancellationToken cancellationToken = default)
    {
        return await _httpClient.GetFromJsonAsync<EventStreamResponse>($"/events/stream?sinceId={sinceId}&timeoutMs={timeoutMs}", cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<PresetDefinition>?> GetPresetsAsync(CancellationToken cancellationToken)
    {
        return await _httpClient.GetFromJsonAsync<List<PresetDefinition>>("/presets", cancellationToken).ConfigureAwait(false);
    }

    public async Task<ProfilesSnapshotResponse?> GetProfilesAsync(CancellationToken cancellationToken)
    {
        return await _httpClient.GetFromJsonAsync<ProfilesSnapshotResponse>("/profiles", cancellationToken).ConfigureAwait(false);
    }

    public async Task<ServiceCommandResponse?> SetAppProfileAsync(SetAppProfileRequest request, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync("/profiles/apply", request, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<ServiceCommandResponse>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<PresetPreviewResponse?> PreviewPresetAsync(string name, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync("/preset/preview", new PresetApplyRequest { Name = name }, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PresetPreviewResponse>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigApplyResponse?> ApplyPresetAsync(string name, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync("/preset/apply", new PresetApplyRequest { Name = name }, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<ConfigApplyResponse>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ServiceCommandResponse?> SetPressureModeAsync(PressureMode mode, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync("/simulate/pressure", new SimulatePressureRequest { Mode = mode }, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ServiceCommandResponse>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ServiceCommandResponse?> SimulateFloodAsync(int interactiveRequests, int backgroundRequests, CancellationToken cancellationToken, string clientAppId = "", string processName = "", string signature = "")
    {
        using var response = await _httpClient.PostAsJsonAsync("/simulate/flood", new SimulateFloodRequest
        {
            InteractiveRequests = interactiveRequests,
            BackgroundRequests = backgroundRequests,
            ClientAppId = clientAppId,
            ProcessName = processName,
            Signature = signature
        }, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ServiceCommandResponse>(cancellationToken).ConfigureAwait(false);
    }
}
