using System.Diagnostics;
using System.Globalization;
using LeaseGateLite.Contracts;

namespace LeaseGateLite.App;

public sealed partial class MainPage : ContentPage, IDisposable
{
	private const string CustomPresetKey = "leasegatelite.custom.preset";
	private const string FirstRunCompletedKey = "leasegatelite.firstRun.completed";
	private const string ToastDurationPreferenceKey = "leasegatelite.toastDurationMs";
	private const int DefaultToastDurationMs = 6000;
	private readonly DaemonApiClient _daemonApiClient;
	private readonly IAccessibilityAnnouncer _announcer;
	private readonly Dictionary<string, Border> _sectionCards;
	private readonly SingleFlightPoller _statusPoller;
	private StatusSnapshot? _latestStatus;
	private LiteConfig _currentConfig = new();
	private LiteConfig _draftConfig = new();
	private bool _ignoreConfigEvents;
	private bool _hasPendingChanges;
	private bool _pauseEvents;
	private bool _ignoreAutostartToggle;
	private bool _ignoreNotificationsToggle;
	private bool _ignoreProfileEvents;
	private int _eventReconnectDelayMs = 500;
	private bool _daemonReachable = true;
	private readonly bool _animationsEnabled = !Preferences.Default.Get("leasegatelite.reduceMotion", false);
	private long _lastEventId;
	private CancellationTokenSource? _eventStreamCts;
	private CancellationTokenSource? _toastDismissCts;
	private bool _loadedInitialized;
	private int _disposed;
	private View? _applyToastReturnFocusTarget;
	private string? _lastConnectionAnnouncement;
	private string? _lastHeatAnnouncement;
	private string? _lastClampAnnouncement;
	private string? _lastPendingAnnouncement;
	private readonly List<EventEntry> _eventBuffer = new();
	private readonly List<SeenClient> _recentProfileApps = new();
	private ProfilesSnapshotResponse? _profiles;
	private string _firstRunGoal = "Balanced";
	private bool _firstRunKeepUiResponsive = true;
	private bool _firstRunStartOnLogin;

	private void SetStatusAndAnnounce(Label label, string message)
	{
		label.Text = message;
		_announcer.Announce(message);
	}

	private void AnnounceIfChanged(ref string? lastValue, string message)
	{
		if (string.IsNullOrWhiteSpace(message) || string.Equals(lastValue, message, StringComparison.Ordinal))
		{
			return;
		}

		lastValue = message;
		_announcer.Announce(message);
	}

	private long AdvanceLastEventId(long candidateId)
	{
		while (true)
		{
			var current = Interlocked.Read(ref _lastEventId);
			if (candidateId <= current)
			{
				return current;
			}

			if (Interlocked.CompareExchange(ref _lastEventId, candidateId, current) == current)
			{
				return candidateId;
			}
		}
	}

	private static bool IsDarkTheme()
	{
		return Application.Current?.RequestedTheme == AppTheme.Dark;
	}

	private static Color GetThemeColor(string lightKey, string darkKey, string lightFallback, string darkFallback)
	{
		var isDark = IsDarkTheme();
		var key = isDark ? darkKey : lightKey;
		if (Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color color)
		{
			return color;
		}

		return Color.FromArgb(isDark ? darkFallback : lightFallback);
	}

	private void ApplyDisconnectedStatusUi(string connectionLabel, string detailText)
	{
		ConnectionStateLabel.Text = connectionLabel;
		DiagnosticsPathLabel.Text = detailText;
		StatusHeatLabel.Text = "Disconnected";
		StatusDot.Color = GetThemeColor("StatusDisconnectedLight", "StatusDisconnectedDark", "#6E6E6E", "#B0B0B0");
		SemanticProperties.SetDescription(StatusDot, "Daemon status: Disconnected");
		if (_latestStatus is null)
		{
			ApplyDecisionRow(Decision1Label, Decision1Button, default);
			ApplyDecisionRow(Decision2Label, Decision2Button, default);
			ApplyDecisionRow(Decision3Label, Decision3Button, default);
		}
		AnnounceIfChanged(ref _lastConnectionAnnouncement, $"{connectionLabel}. {detailText}");
	}

	// Centralized daemon call wrapper for error handling
	private async Task SafeDaemonCallAsync(string actionName, Func<Task> action)
	{
		try
		{
			await action();
		}
		catch (HttpRequestException)
		{
			_daemonReachable = false;
			var message = $"Cannot {actionName} - daemon not running";
			ConfigStatusLabel.Text = message;
			ApplyDisconnectedStatusUi("Daemon unreachable", message);
		}
		catch (TaskCanceledException)
		{
			var message = $"Timeout while trying to {actionName}";
			ConfigStatusLabel.Text = message;
			_announcer.Announce(message);
		}
		catch (System.Text.Json.JsonException ex)
		{
			var message = $"JSON error: {ex.Message}";
			ConfigStatusLabel.Text = message;
			_announcer.Announce(message);
		}
		catch (Exception ex)
		{
			var message = $"{actionName} failed: {ex.Message}";
			ConfigStatusLabel.Text = message;
			_announcer.Announce(message);
		}
	}

	public MainPage(DaemonApiClient daemonApiClient, IAccessibilityAnnouncer? announcer = null)
	{
		InitializeComponent();
		_daemonApiClient = daemonApiClient;
		_announcer = announcer ?? new MauiAccessibilityAnnouncer();
		_statusPoller = new SingleFlightPoller(
			PollStatusOnceAsync,
			SingleFlightPoller.DefaultBaseInterval,
			SingleFlightPoller.DefaultMaxBackoffInterval);
		_sectionCards = new Dictionary<string, Border>(StringComparer.OrdinalIgnoreCase)
		{
			["Service"] = CardService,
			["LiveStatus"] = CardLiveStatus,
			["Concurrency"] = CardConcurrency,
			["Adaptive"] = CardAdaptive,
			["Shaping"] = CardShaping,
			["RateLimits"] = CardRateLimits,
			["Presets"] = CardPresets,
			["Profiles"] = CardProfiles,
			["Diagnostics"] = CardDiagnostics,
			["Audit"] = CardAudit
		};

		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
		SizeChanged += OnSizeChanged;
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		StopEventStreamLoop();
		CancelToastDismissTimer();
		_statusPoller.Dispose();
	}

	protected override void OnAppearing()
	{
		base.OnAppearing();
		if (Volatile.Read(ref _disposed) != 0)
		{
			return;
		}

		StartEventStreamLoop();
		if (_loadedInitialized)
		{
			_statusPoller.Start();
		}
	}

	protected override void OnDisappearing()
	{
		_statusPoller.Stop();
		StopEventStreamLoop();
		CancelToastDismissTimer();
		base.OnDisappearing();
	}

	private void OnUnloaded(object? sender, EventArgs e)
	{
		_statusPoller.Stop();
		StopEventStreamLoop();
		CancelToastDismissTimer();
	}

	private void StartEventStreamLoop()
	{
		if (_eventStreamCts is not null && !_eventStreamCts.IsCancellationRequested)
		{
			return;
		}

		StopEventStreamLoop();
		_eventStreamCts = new CancellationTokenSource();
		var token = _eventStreamCts.Token;
		_ = RunEventStreamLoopAsync(token);
	}

	private void StopEventStreamLoop()
	{
		var cts = _eventStreamCts;
		_eventStreamCts = null;
		if (cts is null)
		{
			return;
		}

		try
		{
			cts.Cancel();
		}
		catch
		{
			// Ignore cancellation errors on shutdown.
		}
		finally
		{
			cts.Dispose();
		}
	}

	private void CancelToastDismissTimer()
	{
		var cts = _toastDismissCts;
		_toastDismissCts = null;
		if (cts is null)
		{
			return;
		}

		try
		{
			cts.Cancel();
		}
		catch
		{
			// Ignore cancellation errors on timer reset.
		}
		finally
		{
			cts.Dispose();
		}
	}

	private async void OnLoaded(object? sender, EventArgs e)
	{
		if (_loadedInitialized || Volatile.Read(ref _disposed) != 0)
		{
			return;
		}

		_loadedInitialized = true;
		try
		{
			ModePicker.SelectedIndex = 1;
			OnSizeChanged(sender, e);
			await RefreshAllAsync();
			InitializeFirstRunState();
			_statusPoller.Start();
			StartEventStreamLoop();
		}
		catch (Exception ex)
		{
			_daemonReachable = false;
			ApplyDisconnectedStatusUi("Failed to connect to daemon", $"Daemon connection error: {ex.Message}");
		}
	}

	private void OnSizeChanged(object? sender, EventArgs e)
	{
		BodyGrid.ColumnDefinitions.Clear();
		BodyGrid.RowDefinitions.Clear();

		if (Width > 0 && Width < 1080)
		{
			BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
			BodyGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
			BodyGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
			Grid.SetRow(ChecklistPanel, 0);
			Grid.SetColumn(ChecklistPanel, 0);
			ChecklistPanel.MaximumHeightRequest = 240;
			Grid.SetRow(ControlScroll, 1);
			Grid.SetColumn(ControlScroll, 0);
		}
		else
		{
			BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(320));
			BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
			BodyGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
			Grid.SetRow(ChecklistPanel, 0);
			Grid.SetColumn(ChecklistPanel, 0);
			ChecklistPanel.MaximumHeightRequest = double.PositiveInfinity;
			Grid.SetRow(ControlScroll, 0);
			Grid.SetColumn(ControlScroll, 1);
		}

		ReflowThreeCardGrid(FirstRunGoalGrid, FirstRunQuietCard, FirstRunBalancedCard, FirstRunPerformanceCard, Width > 0 && Width < 720);
		ReflowThreeCardGrid(LiveMetricsGrid, LiveMetricActiveCard, LiveMetricQueuedCard, LiveMetricEffectiveCard, Width > 0 && Width < 540);
	}

	private static void ReflowThreeCardGrid(Grid grid, Border first, Border second, Border third, bool stackVertically)
	{
		grid.ColumnDefinitions.Clear();
		grid.RowDefinitions.Clear();

		if (stackVertically)
		{
			grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
			grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
			grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
			grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
			Grid.SetRow(first, 0);
			Grid.SetColumn(first, 0);
			Grid.SetRow(second, 1);
			Grid.SetColumn(second, 0);
			Grid.SetRow(third, 2);
			Grid.SetColumn(third, 0);
		}
		else
		{
			grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
			grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
			grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
			grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
			Grid.SetRow(first, 0);
			Grid.SetColumn(first, 0);
			Grid.SetRow(second, 0);
			Grid.SetColumn(second, 1);
			Grid.SetRow(third, 0);
			Grid.SetColumn(third, 2);
		}
	}

	private async Task RefreshAllAsync()
	{
		try
		{
			var status = await _daemonApiClient.GetStatusAsync(CancellationToken.None);
			if (status is null)
			{
				_daemonReachable = false;
				ApplyDisconnectedStatusUi("Daemon not running", "Start the daemon to enable settings and monitoring.");
				return;
			}

			_latestStatus = status;
			_daemonReachable = true;
			UpdateStatusUi(status);

			var eventsTask = SafeFetchAsync(() => _daemonApiClient.GetEventsAsync(200, CancellationToken.None));
			var configTask = SafeFetchAsync(() => _daemonApiClient.GetConfigAsync(CancellationToken.None));
			var autostartTask = SafeFetchAsync(() => _daemonApiClient.GetAutostartStatusAsync(CancellationToken.None));
			var notificationsTask = SafeFetchAsync(() => _daemonApiClient.GetNotificationsSettingsAsync(CancellationToken.None));
			var profilesTask = SafeFetchAsync(() => _daemonApiClient.GetProfilesAsync(CancellationToken.None));

			await Task.WhenAll(eventsTask, configTask, autostartTask, notificationsTask, profilesTask);

			var eventTail = await eventsTask;
			if (eventTail is not null)
			{
				_eventBuffer.Clear();
				_eventBuffer.AddRange(eventTail.Events);
				AdvanceLastEventId(_eventBuffer.LastOrDefault()?.Id ?? 0);
				RenderEventBuffer();
			}

			var config = await configTask;
			if (config is not null)
			{
				ApplyLoadedConfig(config);
			}
			else
			{
				ConfigStatusLabel.Text = "Cannot load config: daemon not running";
			}

			var autostart = await autostartTask;
			if (autostart is not null)
			{
				ApplyAutostartStatus(autostart);
			}
			else
			{
				StartOnLoginStatusLabel.Text = "Autostart unavailable.";
			}

			var notifications = await notificationsTask;
			if (notifications is not null)
			{
				ApplyNotificationsSettings(notifications);
			}
			else
			{
				NotificationsStatusLabel.Text = "notifications unavailable";
			}

			var profiles = await profilesTask;
			if (profiles is not null)
			{
				ApplyProfilesSnapshot(profiles);
			}
		}
		catch (HttpRequestException)
		{
			_daemonReachable = false;
			ApplyDisconnectedStatusUi("Daemon not running", "Start the daemon to enable settings and monitoring.");
		}
		catch (TaskCanceledException)
		{
			_daemonReachable = false;
			ApplyDisconnectedStatusUi("Daemon timeout", "Daemon did not respond in time.");
		}
	}

	private static async Task<T?> SafeFetchAsync<T>(Func<Task<T?>> fetch)
	{
		try
		{
			return await fetch().ConfigureAwait(false);
		}
		catch
		{
			return default;
		}
	}

	private async Task<bool> PollStatusOnceAsync(CancellationToken cancellationToken)
	{
		try
		{
			var status = await _daemonApiClient.GetStatusAsync(cancellationToken).ConfigureAwait(false);
			if (status is null)
			{
				return false;
			}

			EventTailResponse? eventTail = null;
			if (_eventBuffer.Count == 0)
			{
				eventTail = await _daemonApiClient.GetEventsAsync(200, cancellationToken).ConfigureAwait(false);
			}

			await MainThread.InvokeOnMainThreadAsync(() =>
			{
				if (Volatile.Read(ref _disposed) != 0)
				{
					return;
				}

				_latestStatus = status;
				_daemonReachable = true;
				UpdateStatusUi(status);

				if (eventTail is not null)
				{
					_eventBuffer.Clear();
					_eventBuffer.AddRange(eventTail.Events);
					AdvanceLastEventId(_eventBuffer.LastOrDefault()?.Id ?? 0);
					RenderEventBuffer();
				}
			});

			return true;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			return false;
		}
		catch
		{
			await MainThread.InvokeOnMainThreadAsync(() =>
			{
				if (Volatile.Read(ref _disposed) != 0)
				{
					return;
				}

				_daemonReachable = false;
				ApplyDisconnectedStatusUi("Disconnected", "Daemon unreachable. Showing last known status.");
			});

			return false;
		}
	}

	private async Task RefreshStatusAndEventsAsync()
	{
		await _statusPoller.TriggerImmediateAsync(CancellationToken.None);
	}

	private async Task RunEventStreamLoopAsync(CancellationToken cancellationToken)
	{
		while (!cancellationToken.IsCancellationRequested)
		{
			try
			{
				if (_pauseEvents)
				{
					await Task.Delay(500, cancellationToken);
					continue;
				}

				var sinceId = Interlocked.Read(ref _lastEventId);
				var sw = Stopwatch.StartNew();
				var stream = await _daemonApiClient.GetEventsStreamAsync(sinceId, 2500, cancellationToken);
				sw.Stop();

				if (stream is not null && stream.Events.Count > 0)
				{
					// Advance cursor synchronously before marshaling UI updates to prevent duplicate re-fetches.
					var maxEntryId = stream.Events.Max(entry => entry.Id);
					AdvanceLastEventId(Math.Max(stream.LastEventId, maxEntryId));

					var receivedEvents = stream.Events;
					MainThread.BeginInvokeOnMainThread(() =>
					{
						foreach (var entry in receivedEvents)
						{
							_eventBuffer.Add(entry);
						}

						if (_eventBuffer.Count > 1200)
						{
							_eventBuffer.RemoveRange(0, _eventBuffer.Count - 1200);
						}

						RenderEventBuffer();
					});
				}
				else if (sw.ElapsedMilliseconds < 100)
				{
					// Guard against unexpectedly fast empty responses causing a CPU spin against older daemons.
					await Task.Delay(250, cancellationToken);
				}

				_eventReconnectDelayMs = 500;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				break;
			}
			catch
			{
				_daemonReachable = false;
				try
				{
					await Task.Delay(_eventReconnectDelayMs, cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					break;
				}

				_eventReconnectDelayMs = Math.Min(8000, _eventReconnectDelayMs * 2);
			}
		}
	}

	private void UpdateStatusUi(StatusSnapshot status)
	{
		var connectionText = !_daemonReachable ? "Daemon unreachable" : status.Connected ? "Connected" : "Disconnected";
		ConnectionStateLabel.Text = connectionText;
		AnnounceIfChanged(ref _lastConnectionAnnouncement, $"Daemon {connectionText}");
		EndpointLabel.Text = status.Endpoint;
		VersionUptimeLabel.Text = $"Version: {status.DaemonVersion}    Uptime: {status.Uptime:hh\\:mm\\:ss}";
		HeatStateLabel.Text = status.HeatState.ToString();
		var clampText = status.AdaptiveClampActive ? "Adaptive clamp active" : "Clamp inactive";
		ClampStateLabel.Text = clampText;
		AnnounceIfChanged(ref _lastClampAnnouncement, clampText);
		LiveNumbersLabel.Text = $"Active: {status.ActiveCalls}   Queue: {status.InteractiveQueueDepth}/{status.BackgroundQueueDepth}   Effective concurrency: {status.EffectiveConcurrency}";
		PrimaryActiveLabel.Text = status.ActiveCalls.ToString(CultureInfo.InvariantCulture);
		PrimaryQueuedLabel.Text = (status.InteractiveQueueDepth + status.BackgroundQueueDepth).ToString(CultureInfo.InvariantCulture);
		PrimaryEffectiveLabel.Text = status.EffectiveConcurrency.ToString(CultureInfo.InvariantCulture);
		PressureLabel.Text = $"CPU: {status.CpuPercent}%   Available RAM: {status.AvailableRamPercent}%";
		LastReasonLabel.Text = BuildFriendlyThrottleSentence(status.LastThrottleReason);
		ThrottleReasonsLabel.Text = status.RecentThrottleReasons.Count == 0
			? "No recent throttle reasons."
			: string.Join(Environment.NewLine, status.RecentThrottleReasons
				.TakeLast(3)
				.Reverse()
				.Select(r => $"{r.TimestampUtc:HH:mm:ss} — {BuildFriendlyThrottleSentence(r.Reason)}"));
		EffectiveConcurrencyPreviewLabel.Text = $"Effective concurrency right now: {status.EffectiveConcurrency}";
		UpdateDecisionFeed(status);
		UpdateControlLabels();

		var canApply = _daemonReachable && status.DaemonRunning;
		HeaderApplyButton.IsEnabled = canApply;
		HeaderRevertButton.IsEnabled = canApply;
		if (!canApply)
		{
			ConfigStatusLabel.Text = "Daemon not running. Start daemon to apply or revert settings.";
		}

		var (heatText, nextColor) = !_daemonReachable || !status.Connected
			? ("Disconnected", GetThemeColor("StatusDisconnectedLight", "StatusDisconnectedDark", "#6E6E6E", "#B0B0B0"))
			: status.HeatState switch
			{
				HeatState.Calm => ("Calm", GetThemeColor("StatusCalmLight", "StatusCalmDark", "#1E7E4A", "#3CB371")),
				HeatState.Warm => ("Warm", GetThemeColor("StatusWarmLight", "StatusWarmDark", "#9A6700", "#E8B100")),
				_ => ("Hot", GetThemeColor("StatusHotLight", "StatusHotDark", "#C9302C", "#F07167"))
			};

		StatusHeatLabel.Text = heatText;
		SemanticProperties.SetDescription(StatusDot, $"Heat state: {heatText}");
		AnnounceIfChanged(ref _lastHeatAnnouncement, $"Heat state: {heatText}");

		if (_animationsEnabled && StatusDot.Color != nextColor)
		{
			_ = AnimateHeatBadgeAsync(nextColor);
		}
		else
		{
			StatusDot.Color = nextColor;
		}
	}

	private async Task AnimateHeatBadgeAsync(Color nextColor)
	{
		try
		{
			await StatusDot.ScaleToAsync(0.85, 90, Easing.CubicInOut);
			StatusDot.Color = nextColor;
			await StatusDot.ScaleToAsync(1.0, 120, Easing.CubicOut);
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"Heat badge animation skipped: {ex.Message}");
			StatusDot.Color = nextColor;
		}
	}

	private void UpdateDecisionFeed(StatusSnapshot status)
	{
		var items = status.RecentThrottleReasons
			.TakeLast(3)
			.Reverse()
			.Select(item =>
			{
				var target = GetControlTargetForReason(item.Reason);
				var text = $"{item.TimestampUtc:HH:mm:ss} — {BuildFriendlyThrottleSentence(item.Reason)} Recommended action: {GetRecommendedAction(item.Reason)}";
				return (text, target);
			})
			.ToList();

		ApplyDecisionRow(Decision1Label, Decision1Button, items.ElementAtOrDefault(0));
		ApplyDecisionRow(Decision2Label, Decision2Button, items.ElementAtOrDefault(1));
		ApplyDecisionRow(Decision3Label, Decision3Button, items.ElementAtOrDefault(2));
	}

	private static void ApplyDecisionRow(Label label, Button button, (string text, string target) item)
	{
		if (string.IsNullOrWhiteSpace(item.text))
		{
			label.Text = "—";
			button.IsEnabled = false;
			button.CommandParameter = null;
			SemanticProperties.SetDescription(button, "No decision available");
			return;
		}

		label.Text = item.text;
		button.IsEnabled = true;
		button.CommandParameter = item.target;
		SemanticProperties.SetDescription(button, $"Open {item.target} controls for decision: {item.text}");
	}

	private static string BuildFriendlyThrottleSentence(ThrottleReason reason)
	{
		return reason switch
		{
			ThrottleReason.CpuPressure => "CPU is busy, so I'm running fewer AI calls to keep things smooth.",
			ThrottleReason.MemoryPressure => "Memory is tight, so I'm queueing background work.",
			ThrottleReason.Cooldown => "Pressure stayed high, so I entered cooldown to help your system recover.",
			ThrottleReason.RateLimit => "Rate limits are active to avoid bursts that can cause stutter.",
			ThrottleReason.ManualClamp => "A manual safety limit is active for predictable behavior.",
			_ => "System is steady and no throttle action is currently needed."
		};
	}

	private static string GetControlTargetForReason(ThrottleReason reason)
	{
		return reason switch
		{
			ThrottleReason.CpuPressure => "Adaptive",
			ThrottleReason.MemoryPressure => "Adaptive",
			ThrottleReason.Cooldown => "Concurrency",
			ThrottleReason.RateLimit => "RateLimits",
			ThrottleReason.ManualClamp => "Concurrency",
			_ => "LiveStatus"
		};
	}

	private static string GetRecommendedAction(ThrottleReason reason)
	{
		return reason switch
		{
			ThrottleReason.CpuPressure => "Lower max concurrency or switch to Quiet.",
			ThrottleReason.MemoryPressure => "Lower output cap or increase queue-only behavior.",
			ThrottleReason.Cooldown => "Use a lower hard threshold or stronger cooldown.",
			ThrottleReason.RateLimit => "Increase request/token limits if your system stays cool.",
			ThrottleReason.ManualClamp => "Review manual pause/clamp settings.",
			_ => "No action needed right now."
		};
	}
}
