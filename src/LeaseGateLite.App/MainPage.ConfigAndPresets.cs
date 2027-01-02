using System.Diagnostics;
using System.Text.Json;
using LeaseGateLite.Contracts;

namespace LeaseGateLite.App;

public sealed partial class MainPage
{
	private void ApplyNotificationsSettings(NotificationsSettingsResponse settings)
	{
		try
		{
			_ignoreNotificationsToggle = true;
			NotificationsSwitch.IsToggled = settings.Enabled;
			NotificationsStatusLabel.Text = settings.Message;
		}
		finally
		{
			_ignoreNotificationsToggle = false;
		}
	}

	private void ApplyProfilesSnapshot(ProfilesSnapshotResponse profiles)
	{
		try
		{
			_profiles = profiles;
			_recentProfileApps.Clear();
			_recentProfileApps.AddRange(profiles.RecentlySeenApps);

			_ignoreProfileEvents = true;
			RecentAppsPicker.ItemsSource = _recentProfileApps
				.Select(app => string.IsNullOrWhiteSpace(app.ProcessName) ? app.ClientAppId : $"{app.ClientAppId} ({app.ProcessName})")
				.ToList();

			if (_recentProfileApps.Count > 0)
			{
				RecentAppsPicker.SelectedIndex = 0;
				LoadProfileOverride(_recentProfileApps[0].ClientAppId);
			}
			else
			{
				ProfilesStatusLabel.Text = "No client apps observed yet.";
			}
		}
		finally
		{
			_ignoreProfileEvents = false;
			UpdateProfileLabels();
		}
	}

	private void ApplyAutostartStatus(AutostartStatusResponse status)
	{
		try
		{
			_ignoreAutostartToggle = true;
			StartOnLoginSwitch.IsEnabled = status.Supported;
			StartOnLoginSwitch.IsToggled = status.Enabled;
			StartOnLoginStatusLabel.Text = status.Message;
			_firstRunStartOnLogin = status.Enabled;
			FirstRunStartOnLoginSwitch.IsToggled = status.Enabled;
		}
		finally
		{
			_ignoreAutostartToggle = false;
		}
	}

	private void ApplyLoadedConfig(LiteConfig config)
	{
		try
		{
			_currentConfig = config.Clone();
			_draftConfig = config.Clone();
			ApplyConfigToControls(_draftConfig);
			UpdateControlLabels();
			SetPending(false);
			ConfigStatusLabel.Text = "Config synced with daemon.";
		}
		finally
		{
			_ignoreConfigEvents = false;
		}
	}

	private async Task RefreshProfilesAsync()
	{
		try
		{
			var profiles = await _daemonApiClient.GetProfilesAsync(CancellationToken.None);
			if (profiles is null)
			{
				return;
			}

			ApplyProfilesSnapshot(profiles);
		}
		catch
		{
			ProfilesStatusLabel.Text = "Profiles unavailable.";
		}
	}

	private async Task RefreshAutostartAsync()
	{
		try
		{
			var status = await _daemonApiClient.GetAutostartStatusAsync(CancellationToken.None);
			if (status is null)
			{
				return;
			}

			ApplyAutostartStatus(status);
		}
		catch
		{
			StartOnLoginStatusLabel.Text = "Autostart unavailable.";
		}
	}

	private void UpdateControlLabels()
	{
		var maxConcurrency = (int)MaxConcurrencySlider.Value;
		var interactiveReserve = (int)InteractiveReserveSlider.Value;
		var backgroundCap = (int)BackgroundCapSlider.Value;
		var softThreshold = (int)SoftThresholdSlider.Value;
		var hardThreshold = (int)HardThresholdSlider.Value;

		MaxConcurrencyLabel.Text = $"Max concurrency (base): {maxConcurrency}   |   Effective now: {_latestStatus?.EffectiveConcurrency ?? 0}";
		InteractiveReserveLabel.Text = $"Interactive reserve: {interactiveReserve} (reserved for active desktop work)";
		BackgroundCapLabel.Text = $"Background cap: {backgroundCap} (limits non-interactive jobs)";
		SoftThresholdLabel.Text = $"Soft threshold: {(int)SoftThresholdSlider.Value}%";
		HardThresholdLabel.Text = $"Hard threshold: {(int)HardThresholdSlider.Value}%";
		RecoveryRateLabel.Text = $"Recovery rate: {(int)RecoveryRateSlider.Value}%";
		SmoothingLabel.Text = $"Smoothing: {(int)SmoothingSlider.Value}%";
		MaxOutputTokensLabel.Text = $"Max output tokens clamp: {(int)MaxOutputTokensSlider.Value}";
		MaxPromptTokensLabel.Text = $"Max prompt/context tokens clamp: {(int)MaxPromptTokensSlider.Value}";
		MaxRetriesLabel.Text = $"Max retries: {(int)MaxRetriesSlider.Value}";
		RetryBackoffLabel.Text = $"Retry backoff: {(int)RetryBackoffSlider.Value} ms";
		RequestsPerMinuteLabel.Text = $"Requests/min: {(int)RequestsPerMinuteSlider.Value}";
		TokensPerMinuteLabel.Text = $"Tokens/min: {(int)TokensPerMinuteSlider.Value}";
		BurstAllowanceLabel.Text = $"Burst allowance: {(int)BurstAllowanceSlider.Value}";

		var previewAt85 = PredictConcurrencyAtCpu(maxConcurrency, softThreshold, hardThreshold, 85);
		var nowEffective = _latestStatus?.EffectiveConcurrency ?? maxConcurrency;
		ConcurrencyImpactPreviewLabel.Text = $"Impact preview: Right now you'll run up to {nowEffective} calls at once. If CPU hits 85%, you'll drop to ~{previewAt85}.";

		var previewAt95 = PredictConcurrencyAtCpu(maxConcurrency, softThreshold, hardThreshold, 95);
		AdaptiveImpactPreviewLabel.Text = $"Adaptive preview: At ~85% CPU expect ~{previewAt85} active slots; at ~95% CPU expect ~{previewAt95}.";
	}

	private static int PredictConcurrencyAtCpu(int maxConcurrency, int softThreshold, int hardThreshold, int cpuPercent)
	{
		if (cpuPercent <= softThreshold)
		{
			return Math.Max(1, maxConcurrency);
		}

		if (cpuPercent >= hardThreshold)
		{
			return Math.Max(1, maxConcurrency / 2);
		}

		var ratio = (cpuPercent - softThreshold) / (double)Math.Max(1, hardThreshold - softThreshold);
		var reduced = maxConcurrency - (int)Math.Round((maxConcurrency - 1) * ratio);
		return Math.Max(1, reduced);
	}

	private void UpdateProfileLabels()
	{
		ProfileMaxConcurrencyLabel.Text = $"App max concurrency: {(int)ProfileMaxConcurrencySlider.Value}";
		ProfileBackgroundCapLabel.Text = $"App background cap: {(int)ProfileBackgroundCapSlider.Value}";
		ProfileMaxOutputLabel.Text = $"App max output tokens: {(int)ProfileMaxOutputSlider.Value}";
		ProfileMaxPromptLabel.Text = $"App max prompt/context tokens: {(int)ProfileMaxPromptSlider.Value}";
		ProfileRequestsPerMinuteLabel.Text = $"App requests/min: {(int)ProfileRequestsPerMinuteSlider.Value}";
		ProfileTokensPerMinuteLabel.Text = $"App tokens/min: {(int)ProfileTokensPerMinuteSlider.Value}";
	}

	private void LoadProfileOverride(string appId)
	{
		if (_profiles is null)
		{
			return;
		}

		var baseline = _profiles.DefaultProfile.Clone();
		var overrideProfile = _profiles.Overrides.FirstOrDefault(v => string.Equals(v.ClientAppId, appId, StringComparison.OrdinalIgnoreCase));

		ProfileMaxConcurrencySlider.Value = overrideProfile?.MaxConcurrency ?? baseline.MaxConcurrency;
		ProfileBackgroundCapSlider.Value = overrideProfile?.BackgroundCap ?? baseline.BackgroundCap;
		ProfileMaxOutputSlider.Value = overrideProfile?.MaxOutputTokensClamp ?? baseline.MaxOutputTokensClamp;
		ProfileMaxPromptSlider.Value = overrideProfile?.MaxPromptTokensClamp ?? baseline.MaxPromptTokensClamp;
		ProfileRequestsPerMinuteSlider.Value = overrideProfile?.RequestsPerMinute ?? baseline.RequestsPerMinute;
		ProfileTokensPerMinuteSlider.Value = overrideProfile?.TokensPerMinute ?? baseline.TokensPerMinute;
		UpdateProfileLabels();
	}

	private LiteConfig BuildConfigFromControls()
	{
		return new LiteConfig
		{
			ConfigVersion = 1,
			MaxConcurrency = (int)Math.Round(MaxConcurrencySlider.Value),
			InteractiveReserve = (int)Math.Round(InteractiveReserveSlider.Value),
			BackgroundCap = (int)Math.Round(BackgroundCapSlider.Value),
			CooldownBehavior = Enum.TryParse<CooldownBehavior>(CooldownBehaviorPicker.SelectedItem?.ToString(), true, out var cooldown) ? cooldown : CooldownBehavior.Mild,
			SoftThresholdPercent = (int)Math.Round(SoftThresholdSlider.Value),
			HardThresholdPercent = (int)Math.Round(HardThresholdSlider.Value),
			RecoveryRatePercent = (int)Math.Round(RecoveryRateSlider.Value),
			SmoothingPercent = (int)Math.Round(SmoothingSlider.Value),
			MaxOutputTokensClamp = (int)Math.Round(MaxOutputTokensSlider.Value),
			MaxPromptTokensClamp = (int)Math.Round(MaxPromptTokensSlider.Value),
			OverflowBehavior = Enum.TryParse<OverflowBehavior>(OverflowBehaviorPicker.SelectedItem?.ToString(), true, out var overflowBehavior) ? overflowBehavior : OverflowBehavior.TrimOldest,
			MaxRetries = (int)Math.Round(MaxRetriesSlider.Value),
			RetryBackoffMs = (int)Math.Round(RetryBackoffSlider.Value),
			RequestsPerMinute = (int)Math.Round(RequestsPerMinuteSlider.Value),
			TokensPerMinute = (int)Math.Round(TokensPerMinuteSlider.Value),
			BurstAllowance = (int)Math.Round(BurstAllowanceSlider.Value)
		};
	}

	private void SetPending(bool pending)
	{
		_hasPendingChanges = pending;
		var changedFieldCount = pending ? _draftConfig.CountDifferences(_currentConfig) : 0;
		PendingPill.IsVisible = pending;
		StickyPendingPill.IsVisible = pending;
		PendingPillLabel.Text = pending ? $"Unsaved draft ({changedFieldCount})" : "Unsaved draft";
		StickyPendingPillLabel.Text = pending ? $"Pending changes ({changedFieldCount})" : "Pending changes";
		var statusText = pending ? $"{changedFieldCount} field(s) changed. Apply or revert anytime." : "No pending changes.";
		StickyPendingStatusLabel.Text = statusText;
		AnnounceIfChanged(ref _lastPendingAnnouncement, statusText);
	}

	private void ApplyConfigToControls(LiteConfig config)
	{
		_ignoreConfigEvents = true;
		MaxConcurrencySlider.Value = config.MaxConcurrency;
		InteractiveReserveSlider.Value = config.InteractiveReserve;
		BackgroundCapSlider.Value = config.BackgroundCap;
		CooldownBehaviorPicker.SelectedItem = config.CooldownBehavior.ToString();
		SoftThresholdSlider.Value = config.SoftThresholdPercent;
		HardThresholdSlider.Value = config.HardThresholdPercent;
		RecoveryRateSlider.Value = config.RecoveryRatePercent;
		SmoothingSlider.Value = config.SmoothingPercent;
		MaxOutputTokensSlider.Value = config.MaxOutputTokensClamp;
		MaxPromptTokensSlider.Value = config.MaxPromptTokensClamp;
		OverflowBehaviorPicker.SelectedItem = config.OverflowBehavior.ToString();
		MaxRetriesSlider.Value = config.MaxRetries;
		RetryBackoffSlider.Value = config.RetryBackoffMs;
		RequestsPerMinuteSlider.Value = config.RequestsPerMinute;
		TokensPerMinuteSlider.Value = config.TokensPerMinute;
		BurstAllowanceSlider.Value = config.BurstAllowance;
		_ignoreConfigEvents = false;
	}

	private async Task ExecuteServiceCommandAsync(string command)
	{
		await SafeDaemonCallAsync($"{command} daemon", async () =>
		{
			await _daemonApiClient.ServiceCommandAsync(command, CancellationToken.None);
			await RefreshStatusAndEventsAsync();
		});
	}

	private async void OnReconnectClicked(object? sender, EventArgs e)
	{
		await SafeDaemonCallAsync("reconnect", RefreshAllAsync);
	}

	private void InitializeFirstRunState()
	{
		var completed = Preferences.Default.Get(FirstRunCompletedKey, false);
		FirstRunBanner.IsVisible = !completed;
		FirstRunCompleteChip.IsVisible = completed;

		if (completed)
		{
			return;
		}

		_firstRunGoal = "Balanced";
		_firstRunKeepUiResponsive = true;
		FirstRunBalancedRadio.IsChecked = true;
		FirstRunResponsiveSwitch.IsToggled = true;
		FirstRunStartOnLoginSwitch.IsToggled = StartOnLoginSwitch.IsToggled;
		FirstRunSuggestionLabel.Text = DetectLaptopLikeDevice()
			? "This device looks laptop-like, so Quiet may keep fan noise and heat lower."
			: "Balanced is the default and usually works well without extra tuning.";
		FirstRunStatusLabel.Text = "";
	}

	private static bool DetectLaptopLikeDevice()
	{
		if (DeviceInfo.Current.Platform == DevicePlatform.WinUI || DeviceInfo.Current.Platform == DevicePlatform.MacCatalyst)
		{
			return Environment.ProcessorCount <= 8;
		}

		return false;
	}

	private void OnFirstRunGoalChanged(object? sender, CheckedChangedEventArgs e)
	{
		if (!e.Value || sender is not RadioButton radioButton)
		{
			return;
		}

		_firstRunGoal = radioButton.Content?.ToString() ?? "Balanced";
	}

	private void OnFirstRunToggleChanged(object? sender, ToggledEventArgs e)
	{
		_firstRunKeepUiResponsive = FirstRunResponsiveSwitch.IsToggled;
		_firstRunStartOnLogin = FirstRunStartOnLoginSwitch.IsToggled;
	}

	private async void OnCompleteFirstRunClicked(object? sender, EventArgs e)
	{
		await SafeDaemonCallAsync("complete first-run setup", async () =>
		{
			await ApplyDaemonPresetAsync(_firstRunGoal);

			if (_firstRunKeepUiResponsive)
			{
				var adjusted = _currentConfig.Clone();
				adjusted.InteractiveReserve = Math.Max(2, adjusted.InteractiveReserve);
				adjusted.BackgroundCap = Math.Max(0, Math.Min(adjusted.BackgroundCap, Math.Max(1, adjusted.MaxConcurrency - adjusted.InteractiveReserve)));
				var applyResult = await _daemonApiClient.ApplyConfigAsync(adjusted, CancellationToken.None);
				if (applyResult is not null && applyResult.Success)
				{
					_currentConfig = applyResult.AppliedConfig.Clone();
					_draftConfig = applyResult.AppliedConfig.Clone();
					ApplyConfigToControls(_currentConfig);
					UpdateControlLabels();
				}
			}

			if (_firstRunStartOnLogin != StartOnLoginSwitch.IsToggled)
			{
				await _daemonApiClient.SetAutostartAsync(_firstRunStartOnLogin, CancellationToken.None);
				await RefreshAutostartAsync();
			}

			Preferences.Default.Set(FirstRunCompletedKey, true);
			FirstRunCompleteChip.IsVisible = true;
			var nextFocusTarget = FindFirstInteractiveControl(CardService)
				?? (HeaderApplyButton.IsVisible && HeaderApplyButton.IsEnabled ? HeaderApplyButton : (View)ModePicker);
			nextFocusTarget.Focus();
			FirstRunBanner.IsVisible = false;
			FirstRunStatusLabel.Text = "Setup complete.";
			SetStatusAndAnnounce(ConfigStatusLabel, "First-run setup complete. You can leave defaults as-is.");
		});
	}

	private async void OnNotificationsToggled(object? sender, ToggledEventArgs e)
	{
		if (_ignoreNotificationsToggle)
		{
			return;
		}

		await SafeDaemonCallAsync("update notification settings", async () =>
		{
			var result = await _daemonApiClient.SetNotificationsSettingsAsync(e.Value, CancellationToken.None);
			SetStatusAndAnnounce(NotificationsStatusLabel, result?.Message ?? "notifications update failed");
		});
	}

	private void OnRecentAppChanged(object? sender, EventArgs e)
	{
		if (_ignoreProfileEvents)
		{
			return;
		}

		if (RecentAppsPicker.SelectedIndex < 0 || RecentAppsPicker.SelectedIndex >= _recentProfileApps.Count)
		{
			return;
		}

		LoadProfileOverride(_recentProfileApps[RecentAppsPicker.SelectedIndex].ClientAppId);
		ProfilesStatusLabel.Text = $"Selected app: {_recentProfileApps[RecentAppsPicker.SelectedIndex].ClientAppId}";
	}

	private void OnProfileOverrideChanged(object? sender, EventArgs e)
	{
		if (_ignoreProfileEvents)
		{
			return;
		}

		UpdateProfileLabels();
	}

	private async Task ApplySelectedProfilePresetAsync(string presetName)
	{
		await SafeDaemonCallAsync($"apply {presetName} app preset", async () =>
		{
			if (RecentAppsPicker.SelectedIndex < 0 || RecentAppsPicker.SelectedIndex >= _recentProfileApps.Count)
			{
				SetStatusAndAnnounce(ProfilesStatusLabel, "Select a recent app first.");
				return;
			}

			var selected = _recentProfileApps[RecentAppsPicker.SelectedIndex];
			var result = await _daemonApiClient.SetAppProfileAsync(new SetAppProfileRequest
			{
				ClientAppId = selected.ClientAppId,
				ProcessName = selected.ProcessName,
				Signature = selected.Signature,
				PresetName = presetName
			}, CancellationToken.None);

			SetStatusAndAnnounce(ProfilesStatusLabel, result?.Message ?? "Failed to apply app preset.");
			await RefreshProfilesAsync();
		});
	}

	private async void OnProfileQuietClicked(object? sender, EventArgs e)
	{
		await ApplySelectedProfilePresetAsync("Quiet");
	}

	private async void OnProfileBalancedClicked(object? sender, EventArgs e)
	{
		await ApplySelectedProfilePresetAsync("Balanced");
	}

	private async void OnProfilePerformanceClicked(object? sender, EventArgs e)
	{
		await ApplySelectedProfilePresetAsync("Performance");
	}

	private async void OnApplyAppProfileClicked(object? sender, EventArgs e)
	{
		await SafeDaemonCallAsync("apply app profile", async () =>
		{
			if (RecentAppsPicker.SelectedIndex < 0 || RecentAppsPicker.SelectedIndex >= _recentProfileApps.Count)
			{
				SetStatusAndAnnounce(ProfilesStatusLabel, "Select a recent app first.");
				return;
			}

			var selected = _recentProfileApps[RecentAppsPicker.SelectedIndex];
			var request = new SetAppProfileRequest
			{
				ClientAppId = selected.ClientAppId,
				ProcessName = selected.ProcessName,
				Signature = selected.Signature,
				MaxConcurrency = (int)Math.Round(ProfileMaxConcurrencySlider.Value),
				BackgroundCap = (int)Math.Round(ProfileBackgroundCapSlider.Value),
				MaxOutputTokensClamp = (int)Math.Round(ProfileMaxOutputSlider.Value),
				MaxPromptTokensClamp = (int)Math.Round(ProfileMaxPromptSlider.Value),
				RequestsPerMinute = (int)Math.Round(ProfileRequestsPerMinuteSlider.Value),
				TokensPerMinute = (int)Math.Round(ProfileTokensPerMinuteSlider.Value)
			};

			var result = await _daemonApiClient.SetAppProfileAsync(request, CancellationToken.None);
			SetStatusAndAnnounce(ProfilesStatusLabel, result?.Message ?? "Failed to apply app override.");
			await RefreshProfilesAsync();
		});
	}

	private async void OnStartOnLoginToggled(object? sender, ToggledEventArgs e)
	{
		if (_ignoreAutostartToggle)
		{
			return;
		}

		await SafeDaemonCallAsync("update autostart setting", async () =>
		{
			var result = await _daemonApiClient.SetAutostartAsync(e.Value, CancellationToken.None);
			SetStatusAndAnnounce(StartOnLoginStatusLabel, result?.Message ?? "Autostart update failed.");
			await RefreshAutostartAsync();
		});
	}

	private async void OnStartClicked(object? sender, EventArgs e)
	{
		await ExecuteServiceCommandAsync("start");
	}

	private async void OnStopClicked(object? sender, EventArgs e)
	{
		try
		{
			var confirm = await DisplayAlertAsync(
				"Stop daemon?",
				"Stopping the daemon will pause throttling for all apps until you start it again.",
				"Stop daemon",
				"Cancel");

			if (!confirm)
			{
				return;
			}

			await ExecuteServiceCommandAsync("stop");
		}
		catch (Exception ex)
		{
			SetStatusAndAnnounce(ConfigStatusLabel, $"Stop daemon failed: {ex.Message}");
		}
	}

	private async void OnRestartClicked(object? sender, EventArgs e)
	{
		await ExecuteServiceCommandAsync("restart");
	}

	private async void OnApplyClicked(object? sender, EventArgs e)
	{
		await SafeDaemonCallAsync("apply configuration", async () =>
		{
			_draftConfig = BuildConfigFromControls();
			var response = await _daemonApiClient.ApplyConfigAsync(_draftConfig, CancellationToken.None);
			if (response is null)
			{
				SetStatusAndAnnounce(ConfigStatusLabel, "Apply failed: no response");
				return;
			}

			if (!response.Success)
			{
				var first = response.Errors.FirstOrDefault();
				var errorText = first is null ? "Apply failed." : $"Apply failed: {first.Field} - {first.Message}";
				SetStatusAndAnnounce(ConfigStatusLabel, errorText);
				return;
			}

			_currentConfig = response.AppliedConfig.Clone();
			_draftConfig = response.AppliedConfig.Clone();
			ApplyConfigToControls(_currentConfig);
			SetPending(false);
			ConfigStatusLabel.Text = "Config applied atomically.";
			_ = ShowApplyToastAsync(sender as View);
			await RefreshStatusAndEventsAsync();
		});
	}

	private void RestoreFocusBeforeHidingApplyToast()
	{
		if (!ApplyToastDismissButton.IsFocused)
		{
			return;
		}

		var target = _applyToastReturnFocusTarget is { IsVisible: true, IsEnabled: true }
			? _applyToastReturnFocusTarget
			: (HeaderApplyButton.IsVisible && HeaderApplyButton.IsEnabled ? HeaderApplyButton : (View)ModePicker);
		target.Focus();
	}

	private async Task ShowApplyToastAsync(View? triggerControl = null)
	{
		CancelToastDismissTimer();
		_applyToastReturnFocusTarget = triggerControl ?? HeaderApplyButton;
		ApplyToastLabel.Text = "Settings applied";
		ApplyToast.IsVisible = true;
		_announcer.Announce("Settings applied.");

		var durationMs = Preferences.Default.Get(ToastDurationPreferenceKey, DefaultToastDurationMs);
		if (durationMs <= 0)
		{
			return;
		}

		var cts = new CancellationTokenSource();
		_toastDismissCts = cts;
		try
		{
			await Task.Delay(Math.Max(DefaultToastDurationMs, durationMs), cts.Token);
			if (!cts.IsCancellationRequested)
			{
				RestoreFocusBeforeHidingApplyToast();
				ApplyToast.IsVisible = false;
			}
		}
		catch (OperationCanceledException)
		{
			// Dismissed manually or replaced by a newer apply confirmation.
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"Apply toast timer failed: {ex.Message}");
		}
		finally
		{
			if (ReferenceEquals(_toastDismissCts, cts))
			{
				_toastDismissCts = null;
			}

			cts.Dispose();
		}
	}

	private void OnDismissApplyToastClicked(object? sender, EventArgs e)
	{
		CancelToastDismissTimer();
		RestoreFocusBeforeHidingApplyToast();
		ApplyToast.IsVisible = false;
	}

	private void OnRevertClicked(object? sender, EventArgs e)
	{
		_draftConfig = _currentConfig.Clone();
		ApplyConfigToControls(_draftConfig);
		UpdateControlLabels();
		SetPending(false);
		ConfigStatusLabel.Text = "Draft reverted to last confirmed config.";
	}

	private async void OnOpenConfigClicked(object? sender, EventArgs e)
	{
		try
		{
			if (string.IsNullOrWhiteSpace(_latestStatus?.ConfigFilePath))
			{
				return;
			}

			await Launcher.Default.OpenAsync(new OpenFileRequest
			{
				File = new ReadOnlyFile(_latestStatus.ConfigFilePath)
			});
		}
		catch (Exception ex)
		{
			SetStatusAndAnnounce(ConfigStatusLabel, $"Could not open config file: {ex.Message}");
		}
	}

	private async void OnResetDefaultsClicked(object? sender, EventArgs e)
	{
		try
		{
			var confirm = await DisplayAlertAsync(
				"Reset draft to defaults?",
				"This replaces your current draft settings. It will not take effect until you click Apply.",
				"Reset draft",
				"Cancel");

			if (!confirm)
			{
				return;
			}

			await SafeDaemonCallAsync("reset to defaults", async () =>
			{
				var response = await _daemonApiClient.ResetConfigAsync(false, CancellationToken.None);
				if (response is null)
				{
					SetStatusAndAnnounce(ConfigStatusLabel, "Defaults request failed.");
					return;
				}

				_draftConfig = response.AppliedConfig.Clone();
				ApplyConfigToControls(_draftConfig);
				UpdateControlLabels();
				SetPending(true);
				ConfigStatusLabel.Text = "Defaults loaded into draft. Click Apply to commit.";
			});
		}
		catch (Exception ex)
		{
			SetStatusAndAnnounce(ConfigStatusLabel, $"Reset defaults failed: {ex.Message}");
		}
	}

	private void OnConfigChanged(object? sender, EventArgs e)
	{
		if (_ignoreConfigEvents)
		{
			return;
		}

		_draftConfig = BuildConfigFromControls();
		UpdateControlLabels();
		SetPending(!_draftConfig.ValueEquals(_currentConfig));
		if (_hasPendingChanges)
		{
			ConfigStatusLabel.Text = "Draft changed. Apply to commit or Revert to discard.";
		}
	}

	private async Task ApplyDaemonPresetAsync(string presetName)
	{
		try
		{
			var preview = await _daemonApiClient.PreviewPresetAsync(presetName, CancellationToken.None);
			if (preview is not null)
			{
				PresetDiffLabel.Text = preview.Diffs.Count == 0
					? "No config changes."
					: string.Join(Environment.NewLine, preview.Diffs.Select(d => $"{d.Field}: {d.Before} → {d.After}"));
			}

			var response = await _daemonApiClient.ApplyPresetAsync(presetName, CancellationToken.None);
			if (response is null || !response.Success)
			{
				PresetStatusLabel.Text = $"Preset apply failed: {presetName}";
				return;
			}

			_currentConfig = response.AppliedConfig.Clone();
			_draftConfig = response.AppliedConfig.Clone();
			ApplyConfigToControls(_currentConfig);
			UpdateControlLabels();
			SetPending(false);
			PresetStatusLabel.Text = $"Applied preset: {presetName}";
			await RefreshStatusAndEventsAsync();
		}
		catch (HttpRequestException)
		{
			PresetStatusLabel.Text = "Cannot apply preset - daemon not running";
		}
		catch (TaskCanceledException)
		{
			PresetStatusLabel.Text = $"Timeout while applying preset: {presetName}";
		}
		catch (JsonException ex)
		{
			PresetStatusLabel.Text = $"JSON error: {ex.Message}";
		}
		catch (Exception ex)
		{
			PresetStatusLabel.Text = $"Preset error: {ex.Message}";
		}
	}

	private async void OnQuietPresetClicked(object? sender, EventArgs e)
	{
		await ApplyDaemonPresetAsync("Quiet");
	}

	private async void OnBalancedPresetClicked(object? sender, EventArgs e)
	{
		await ApplyDaemonPresetAsync("Balanced");
	}

	private async void OnPerformancePresetClicked(object? sender, EventArgs e)
	{
		await ApplyDaemonPresetAsync("Performance");
	}

	private void OnSaveCustomPresetClicked(object? sender, EventArgs e)
	{
		var json = JsonSerializer.Serialize(BuildConfigFromControls());
		Preferences.Default.Set(CustomPresetKey, json);
		PresetStatusLabel.Text = "Custom preset saved.";
	}

	private void OnLoadCustomPresetClicked(object? sender, EventArgs e)
	{
		var json = Preferences.Default.Get(CustomPresetKey, string.Empty);
		if (!CustomPresetCodec.TryDeserialize(json, out var config, out var errorMessage) || config is null)
		{
			SetStatusAndAnnounce(PresetStatusLabel, errorMessage ?? "Custom preset is invalid.");
			return;
		}

		ApplyConfigToControls(config);
		_draftConfig = config.Clone();
		UpdateControlLabels();
		SetPending(true);
		SetStatusAndAnnounce(PresetStatusLabel, "Custom preset loaded. Click Apply to commit.");
	}
}
