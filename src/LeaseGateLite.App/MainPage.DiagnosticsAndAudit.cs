using System.Diagnostics;
using System.Globalization;
using LeaseGateLite.Contracts;

namespace LeaseGateLite.App;

public sealed partial class MainPage
{
	private void RenderEventBuffer()
	{
		var includeLease = FilterLeaseSwitch.IsToggled;
		var includePressure = FilterPressureSwitch.IsToggled;
		var includeConfig = FilterConfigSwitch.IsToggled;

		var visible = _eventBuffer.Where(e =>
		{
			return e.Category switch
			{
				EventCategory.Lease => includeLease,
				EventCategory.Pressure => includePressure,
				EventCategory.Config => includeConfig,
				_ => true
			};
		}).TakeLast(200).ToList();

		EventsEditor.Text = string.Join(Environment.NewLine,
			visible.Select(e => $"{e.TimestampUtc:HH:mm:ss} [{e.Category}] [{e.Level}] {e.Message} {e.Detail}"));
	}

	private void OnToggleThrottleReasonsClicked(object? sender, EventArgs e)
	{
		ThrottleReasonsLabel.IsVisible = !ThrottleReasonsLabel.IsVisible;
		WhyThrottledButton.Text = ThrottleReasonsLabel.IsVisible ? "Hide throttle details" : "Why am I throttled?";
	}

	private void OnToggleTechnicalDetailsClicked(object? sender, EventArgs e)
	{
		TechnicalDetailsPanel.IsVisible = !TechnicalDetailsPanel.IsVisible;
		ToggleTechnicalDetailsButton.Text = TechnicalDetailsPanel.IsVisible ? "Hide technical details" : "Show technical details";
	}

	private static View? FindFirstInteractiveControl(IView? root)
	{
		if (root is null)
		{
			return null;
		}

		if (root is View view && (!view.IsVisible || !view.IsEnabled))
		{
			return null;
		}

		if (root is Button or Slider or Microsoft.Maui.Controls.Switch or Picker or Entry or Editor or RadioButton or CheckBox)
		{
			return (View)root;
		}

		if (root is Border border)
		{
			return FindFirstInteractiveControl(border.Content);
		}

		if (root is Layout layout)
		{
			foreach (var child in layout.Children)
			{
				var match = FindFirstInteractiveControl(child);
				if (match is not null)
				{
					return match;
				}
			}
		}

		return null;
	}

	private async Task JumpToCardAsync(Border card)
	{
		await ControlScroll.ScrollToAsync(card, ScrollToPosition.Start, _animationsEnabled);
		if (_animationsEnabled)
		{
			var original = card.BackgroundColor;
			card.BackgroundColor = GetThemeColor("CardHighlightLight", "CardHighlightDark", "#E8F0FE", "#1E3A5F");
			await Task.Delay(550);
			card.BackgroundColor = original;
		}

		FindFirstInteractiveControl(card)?.Focus();
	}

	private async void OnDecisionJumpClicked(object? sender, EventArgs e)
	{
		try
		{
			if (sender is not Button button || button.CommandParameter is not string key)
			{
				return;
			}

			if (!_sectionCards.TryGetValue(key, out var card))
			{
				return;
			}

			await JumpToCardAsync(card);
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"Decision jump failed: {ex.Message}");
		}
	}

	private async void OnInlineHelpClicked(object? sender, EventArgs e)
	{
		try
		{
			if (sender is not Button button || button.CommandParameter is not string key)
			{
				return;
			}

			var (title, message) = key switch
			{
				"MaxConcurrency" => ("Max concurrency", "Sets your top parallel AI calls. Lower means steadier performance; higher means more throughput and heat."),
				"InteractiveReserve" => ("Interactive reserve", "Keeps slots free for foreground work so the UI stays responsive while background jobs run."),
				"SoftThreshold" => ("Soft threshold", "Where gentle throttling starts. Lower values smooth earlier; higher values push harder before clamping."),
				"HardThreshold" => ("Hard threshold", "Where strong protection kicks in. If this hits often, reduce concurrency or use Quiet preset."),
				"OutputCap" => ("Output cap", "Caps response size to reduce memory pressure and keep latency predictable."),
				"Presets" => ("Presets", "Quiet favors thermals, Balanced is the safe default, and Performance prioritizes throughput."),
				_ => ("Help", "No contextual help is available for this control.")
			};

			await DisplayAlertAsync(title, message, "Got it");
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"Inline help dialog failed: {ex.Message}");
		}
	}

	private async void OnExportDiagnosticsClicked(object? sender, EventArgs e)
	{
		await SafeDaemonCallAsync("export diagnostics", async () =>
		{
			var response = await _daemonApiClient.ExportDiagnosticsAsync(IncludePathsSwitch.IsToggled, IncludeVerboseSwitch.IsToggled, CancellationToken.None);
			DiagnosticsPathLabel.Text = response is null ? "Diagnostics export failed." : $"Exported: {response.OutputPath} ({response.BytesWritten} bytes)";
			await RefreshStatusAndEventsAsync();
		});
	}

	private async void OnPreviewDiagnosticsClicked(object? sender, EventArgs e)
	{
		await SafeDaemonCallAsync("preview diagnostics", async () =>
		{
			var preview = await _daemonApiClient.GetDiagnosticsPreviewAsync(IncludePathsSwitch.IsToggled, IncludeVerboseSwitch.IsToggled, CancellationToken.None);
			if (preview is null)
			{
				DiagnosticsPreviewLabel.Text = "Could not load diagnostics preview.";
				return;
			}

			var sections = string.Join(", ", preview.IncludedSections);
			var rules = string.Join(" ", preview.RedactionRules);
			DiagnosticsPreviewLabel.Text = $"Includes: {sections}. {rules} {preview.Summary}";
		});
	}

	private async void OnCopySummaryClicked(object? sender, EventArgs e)
	{
		try
		{
			if (_latestStatus is null)
			{
				return;
			}

			var nowText = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
			var summary = $"Time={nowText}; Heat={_latestStatus.HeatState}; Active={_latestStatus.ActiveCalls}; Queue={_latestStatus.InteractiveQueueDepth}/{_latestStatus.BackgroundQueueDepth}; EffectiveConcurrency={_latestStatus.EffectiveConcurrency}; CPU={_latestStatus.CpuPercent}%; RAM={_latestStatus.AvailableRamPercent}%; Reason={_latestStatus.LastThrottleReason}; Degraded={_latestStatus.DegradedMode}";
			await Clipboard.Default.SetTextAsync(summary);
			DiagnosticsPathLabel.Text = "Status summary copied to clipboard.";
		}
		catch (Exception ex)
		{
			DiagnosticsPathLabel.Text = $"Could not copy summary: {ex.Message}";
		}
	}

	private void OnPauseEventsClicked(object? sender, EventArgs e)
	{
		_pauseEvents = !_pauseEvents;
		PauseEventsButton.Text = _pauseEvents ? "Resume" : "Pause";
		DiagnosticsPathLabel.Text = _pauseEvents ? "Live event tail paused." : "Live event tail resumed.";
	}

	private async void OnCopyLast50Clicked(object? sender, EventArgs e)
	{
		try
		{
			var includeLease = FilterLeaseSwitch.IsToggled;
			var includePressure = FilterPressureSwitch.IsToggled;
			var includeConfig = FilterConfigSwitch.IsToggled;

			var text = string.Join(Environment.NewLine,
				_eventBuffer.Where(e =>
				{
					return e.Category switch
					{
						EventCategory.Lease => includeLease,
						EventCategory.Pressure => includePressure,
						EventCategory.Config => includeConfig,
						_ => true
					};
				}).TakeLast(50).Select(e => $"{e.TimestampUtc:HH:mm:ss} [{e.Category}] [{e.Level}] {e.Message} {e.Detail}"));

			await Clipboard.Default.SetTextAsync(text);
			DiagnosticsPathLabel.Text = "Copied last 50 events.";
		}
		catch (Exception ex)
		{
			DiagnosticsPathLabel.Text = $"Could not copy events: {ex.Message}";
		}
	}

	private void OnEventFilterToggled(object? sender, ToggledEventArgs e)
	{
		RenderEventBuffer();
	}

	private async void OnChecklistJumpClicked(object? sender, EventArgs e)
	{
		try
		{
			if (sender is not Button button || button.CommandParameter is not string key)
			{
				return;
			}

			if (!_sectionCards.TryGetValue(key, out var card))
			{
				return;
			}

			await JumpToCardAsync(card);
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"Checklist jump failed: {ex.Message}");
		}
	}

	private async void OnRunAuditHarnessClicked(object? sender, EventArgs e)
	{
		await SafeDaemonCallAsync("run audit harness", async () =>
		{
			var lines = new List<string>();
			void Record(string name, bool pass, string evidence)
			{
				lines.Add($"{(pass ? "✅" : "❌")} {name} -- {evidence}");
			}

			await RefreshAllAsync();
			Record("connect/reconnect", _latestStatus?.Connected == true, _latestStatus?.Connected == true ? "status connected" : "status disconnected");

			await _daemonApiClient.ServiceCommandAsync("restart", CancellationToken.None);
			await RefreshStatusAndEventsAsync();
			Record("start/stop/restart", _latestStatus?.DaemonRunning == true, _latestStatus?.DaemonRunning == true ? "daemon running after restart" : "daemon not running");

			var original = await _daemonApiClient.GetConfigAsync(CancellationToken.None) ?? new LiteConfig();
			var mutated = original.Clone();
			mutated.MaxConcurrency = Math.Clamp(original.MaxConcurrency == 1 ? 2 : original.MaxConcurrency - 1, 1, 32);
			var applied = await _daemonApiClient.ApplyConfigAsync(mutated, CancellationToken.None);
			var reverted = await _daemonApiClient.ApplyConfigAsync(original, CancellationToken.None);
			Record("apply config + revert", (applied?.Success ?? false) && (reverted?.Success ?? false), "apply and revert roundtrip succeeded");

			var floodConfig = original.Clone();
			floodConfig.MaxConcurrency = 1;
			floodConfig.InteractiveReserve = 1;
			floodConfig.BackgroundCap = 0;
			await _daemonApiClient.ApplyConfigAsync(floodConfig, CancellationToken.None);
			await _daemonApiClient.SimulateFloodAsync(25, 25, CancellationToken.None);
			await Task.Delay(1500);
			await RefreshStatusAndEventsAsync();
			var queued = (_latestStatus?.InteractiveQueueDepth ?? 0) + (_latestStatus?.BackgroundQueueDepth ?? 0) > 0;
			Record("trigger queueing", queued, queued ? "queue depth > 0" : "queue depth did not increase");

			await _daemonApiClient.SetPressureModeAsync(PressureMode.Spiky, CancellationToken.None);
			await Task.Delay(2200);
			await RefreshStatusAndEventsAsync();
			var clamp = _latestStatus?.AdaptiveClampActive == true;
			Record("trigger adaptive clamp", clamp, clamp ? "adaptive clamp active" : "clamp not active");

			await _daemonApiClient.SetPressureModeAsync(PressureMode.Normal, CancellationToken.None);
			await _daemonApiClient.ApplyConfigAsync(original, CancellationToken.None);

			var diag = await _daemonApiClient.ExportDiagnosticsAsync(false, false, CancellationToken.None);
			Record("export diagnostics", diag?.Exported == true, diag?.OutputPath ?? "no output path");

			await RefreshStatusAndEventsAsync();
			var hasMarkers = AuditHarnessHelpers.HasExpectedEventMarkers(_eventBuffer);
			Record("verify event markers", hasMarkers, hasMarkers ? "config/clamp/diagnostics markers present" : "missing expected markers");

			AuditResultsEditor.Text = string.Join(Environment.NewLine, lines);
		});
	}
}
