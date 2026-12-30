using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Windows.Forms;
using LeaseGateLite.Contracts;

namespace LeaseGateLite.Tray;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly HttpClient _httpClient;
    private readonly NotifyIcon _notifyIcon;
    private readonly SingleFlightPoller _statusPoller;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly SynchronizationContext? _uiContext;
    private readonly ToolStripMenuItem _pauseBackgroundItem;
    private readonly ToolStripMenuItem _notificationsItem;
    private DateTimeOffset _lastNotificationUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastNotificationsPollUtc = DateTimeOffset.MinValue;
    private int _disposed;

    public TrayApplicationContext()
    {
        _uiContext = SynchronizationContext.Current;

        var authHandler = new DaemonAuthHandler(new DaemonAuthTokenLoader(), new HttpClientHandler());
        _httpClient = new HttpClient(authHandler, disposeHandler: true)
        {
            BaseAddress = new Uri("http://localhost:5177"),
            Timeout = TimeSpan.FromSeconds(4)
        };
        _httpClient.DefaultRequestHeaders.Add("X-Client-AppId", "LeaseGateLite.Tray");
        _httpClient.DefaultRequestHeaders.Add("X-Process-Name", "LeaseGateLite.Tray");

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Control Panel", null, (_, _) => OpenControlPanel());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Preset: Quiet", null, OnPresetQuietClicked);
        menu.Items.Add("Preset: Balanced", null, OnPresetBalancedClicked);
        menu.Items.Add("Preset: Performance", null, OnPresetPerformanceClicked);

        _pauseBackgroundItem = new ToolStripMenuItem("Pause background work")
        {
            CheckOnClick = true
        };
        _pauseBackgroundItem.Click += OnPauseBackgroundClicked;
        menu.Items.Add(_pauseBackgroundItem);

        _notificationsItem = new ToolStripMenuItem("Enable notifications")
        {
            CheckOnClick = true
        };
        _notificationsItem.Click += OnNotificationsClicked;
        menu.Items.Add(_notificationsItem);

        menu.Items.Add("Exit daemon", null, OnExitDaemonClicked);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit tray", null, (_, _) => ExitThread());

        _notifyIcon = new NotifyIcon
        {
            Visible = true,
            Icon = SystemIcons.Information,
            Text = "LeaseGate Lite",
            ContextMenuStrip = menu
        };

        _statusPoller = new SingleFlightPoller(
            RefreshStatusAsync,
            SingleFlightPoller.DefaultBaseInterval,
            SingleFlightPoller.DefaultMaxBackoffInterval);
        _statusPoller.Start();
    }

    protected override void ExitThreadCore()
    {
        CleanupResources();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CleanupResources();
        }

        base.Dispose(disposing);
    }

    private void CleanupResources()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _statusPoller.Stop();
        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed
        }

        _statusPoller.Dispose();

        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed
        }

        _httpClient.Dispose();
        _shutdownCts.Dispose();
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private void PostToUi(Action action)
    {
        if (IsDisposed)
        {
            return;
        }

        if (_uiContext is null || ReferenceEquals(SynchronizationContext.Current, _uiContext))
        {
            if (!IsDisposed)
            {
                action();
            }

            return;
        }

        _uiContext.Post(_ =>
        {
            if (!IsDisposed)
            {
                action();
            }
        }, null);
    }

    private async void OnPresetQuietClicked(object? sender, EventArgs e)
    {
        await RunMenuActionAsync("apply Quiet preset", ct => ApplyPresetAsync("Quiet", ct));
    }

    private async void OnPresetBalancedClicked(object? sender, EventArgs e)
    {
        await RunMenuActionAsync("apply Balanced preset", ct => ApplyPresetAsync("Balanced", ct));
    }

    private async void OnPresetPerformanceClicked(object? sender, EventArgs e)
    {
        await RunMenuActionAsync("apply Performance preset", ct => ApplyPresetAsync("Performance", ct));
    }

    private async void OnPauseBackgroundClicked(object? sender, EventArgs e)
    {
        var requested = _pauseBackgroundItem.Checked;
        await RunMenuActionAsync(
            requested ? "pause background work" : "resume background work",
            ct => SetPauseBackgroundAsync(requested, ct),
            onFailure: () => _pauseBackgroundItem.Checked = !requested);
    }

    private async void OnNotificationsClicked(object? sender, EventArgs e)
    {
        var requested = _notificationsItem.Checked;
        await RunMenuActionAsync(
            requested ? "enable notifications" : "disable notifications",
            ct => SetNotificationsEnabledAsync(requested, ct),
            onFailure: () => _notificationsItem.Checked = !requested);
    }

    private async void OnExitDaemonClicked(object? sender, EventArgs e)
    {
        await RunMenuActionAsync("exit daemon", ExitDaemonAsync);
    }

    private async Task RunMenuActionAsync(string actionName, Func<CancellationToken, Task> action, Action? onFailure = null)
    {
        if (IsDisposed)
        {
            return;
        }

        try
        {
            await action(_shutdownCts.Token);
            if (!IsDisposed)
            {
                _ = _statusPoller.TriggerImmediateAsync(_shutdownCts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown in progress
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Tray action '{actionName}' failed: {ex.Message}");
            PostToUi(() =>
            {
                onFailure?.Invoke();
                _notifyIcon.Icon = SystemIcons.Warning;
                _notifyIcon.Text = TrayTextFormatter.FormatTooltip($"LeaseGate Lite: failed to {actionName}");
                _notifyIcon.ShowBalloonTip(
                    2500,
                    "LeaseGate Lite",
                    $"Could not {actionName}. Check that the local daemon is running.",
                    ToolTipIcon.Warning);
            });
        }
    }

    private async Task<bool> RefreshStatusAsync(CancellationToken cancellationToken)
    {
        if (IsDisposed || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            var status = await _httpClient.GetFromJsonAsync<StatusSnapshot>("/status", linkedCts.Token).ConfigureAwait(false);
            if (status is null || IsDisposed)
            {
                return false;
            }

            bool? notificationsEnabled = null;
            var now = DateTimeOffset.UtcNow;
            if (now - _lastNotificationsPollUtc >= TimeSpan.FromSeconds(30))
            {
                _lastNotificationsPollUtc = now;
                var notificationSettings = await _httpClient
                    .GetFromJsonAsync<NotificationsSettingsResponse>("/notifications", linkedCts.Token)
                    .ConfigureAwait(false);
                notificationsEnabled = notificationSettings?.Enabled == true;
            }

            var queueDepth = status.InteractiveQueueDepth + status.BackgroundQueueDepth;
            PostToUi(() =>
            {
                _notifyIcon.Icon = status.HeatState switch
                {
                    HeatState.Calm => SystemIcons.Information,
                    HeatState.Warm => SystemIcons.Warning,
                    _ => SystemIcons.Error
                };

                var tooltip = string.Create(
                    CultureInfo.InvariantCulture,
                    $"LeaseGate Lite: {status.HeatState} | Eff {status.EffectiveConcurrency} | Q {queueDepth}");
                _notifyIcon.Text = TrayTextFormatter.FormatTooltip(tooltip);
                _pauseBackgroundItem.Checked = status.BackgroundPaused;

                if (notificationsEnabled.HasValue)
                {
                    _notificationsItem.Checked = notificationsEnabled.Value;
                }

                MaybeNotify(status, queueDepth, _notificationsItem.Checked);
            });

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch
        {
            PostToUi(() =>
            {
                _notifyIcon.Icon = SystemIcons.Application;
                _notifyIcon.Text = "LeaseGate Lite: daemon unreachable";
            });
            return false;
        }
    }

    private void MaybeNotify(StatusSnapshot status, int queueDepth, bool enabled)
    {
        if (!enabled || IsDisposed)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _lastNotificationUtc < TimeSpan.FromMinutes(2))
        {
            return;
        }

        if (status.LastThrottleReason == ThrottleReason.CpuPressure)
        {
            _notifyIcon.ShowBalloonTip(2500, "LeaseGate Lite", "Clamping due to high CPU", ToolTipIcon.Warning);
            _lastNotificationUtc = now;
            return;
        }

        if (queueDepth > 0)
        {
            _notifyIcon.ShowBalloonTip(2500, "LeaseGate Lite", "Queueing requests", ToolTipIcon.Info);
            _lastNotificationUtc = now;
        }
    }

    private async Task ApplyPresetAsync(string preset, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            "/preset/apply",
            new PresetApplyRequest { Name = preset },
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private async Task SetPauseBackgroundAsync(bool paused, CancellationToken cancellationToken)
    {
        var pausedParam = paused ? "true" : "false";
        using var response = await _httpClient.PostAsync(
            $"/service/pause-background?paused={pausedParam}",
            null,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private async Task SetNotificationsEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            "/notifications",
            new NotificationsUpdateRequest { Enabled = enabled },
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private async Task ExitDaemonAsync(CancellationToken cancellationToken)
    {
        var result = MessageBox.Show(
            "Stopping the daemon will pause throttling for all apps until it is started again. Continue?",
            "Stop daemon",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);
        if (result != DialogResult.Yes)
        {
            return;
        }

        using var response = await _httpClient.PostAsync("/service/exit", null, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private static void OpenControlPanel()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            // Packaged layout: tray/ and app/ are siblings
            Path.GetFullPath(Path.Combine(baseDir, "..", "app", "LeaseGateLite.App.exe")),
            // Dev layout: navigate from tray bin to app bin
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "LeaseGateLite.App", "bin", "Debug", "net10.0-windows10.0.19041.0", "win-x64", "LeaseGateLite.App.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "LeaseGateLite.App", "bin", "Release", "net10.0-windows10.0.19041.0", "win-x64", "LeaseGateLite.App.exe")),
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                try
                {
                    using var launched = Process.Start(new ProcessStartInfo
                    {
                        FileName = candidate,
                        UseShellExecute = true
                    });
                    return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to launch control panel '{candidate}': {ex.Message}");
                    MessageBox.Show(
                        $"Could not open the Control Panel: {ex.Message}",
                        "LeaseGate Lite",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                    return;
                }
            }
        }

        MessageBox.Show("Control panel executable not found. Launch LeaseGateLite.App manually.", "LeaseGate Lite", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
