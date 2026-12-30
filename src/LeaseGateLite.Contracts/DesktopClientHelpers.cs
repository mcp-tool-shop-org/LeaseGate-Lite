using System.Text.Json;

namespace LeaseGateLite.Contracts;

/// <summary>
/// Safe deserialization and basic validation for locally saved custom presets.
/// </summary>
public static class CustomPresetCodec
{
    public static bool TryDeserialize(string? json, out LiteConfig? config, out string? errorMessage)
    {
        config = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(json))
        {
            errorMessage = "No custom preset found.";
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<LiteConfig>(json);
            if (parsed is null)
            {
                errorMessage = "Custom preset is invalid.";
                return false;
            }

            if (parsed.ConfigVersion != 1
                || parsed.MaxConcurrency is < 1 or > 32
                || parsed.InteractiveReserve is < 0 or > 16
                || parsed.BackgroundCap is < 0 or > 32
                || parsed.SoftThresholdPercent is < 40 or > 95
                || parsed.HardThresholdPercent is < 50 or > 99
                || parsed.HardThresholdPercent <= parsed.SoftThresholdPercent
                || parsed.RecoveryRatePercent is < 5 or > 100
                || parsed.SmoothingPercent is < 5 or > 95
                || parsed.MaxOutputTokensClamp is < 64 or > 4096
                || parsed.MaxPromptTokensClamp is < 256 or > 32000
                || parsed.MaxRetries is < 0 or > 8
                || parsed.RetryBackoffMs is < 100 or > 5000
                || parsed.RequestsPerMinute is < 10 or > 1000
                || parsed.TokensPerMinute is < 1000 or > 500000
                || parsed.BurstAllowance is < 1 or > 100
                || !Enum.IsDefined(parsed.CooldownBehavior)
                || !Enum.IsDefined(parsed.OverflowBehavior))
            {
                errorMessage = "Custom preset values are out of range.";
                return false;
            }

            config = parsed;
            return true;
        }
        catch (JsonException)
        {
            errorMessage = "Custom preset JSON is corrupted.";
            return false;
        }
    }
}

/// <summary>
/// Shared verification helpers for the built-in desktop audit harness.
/// </summary>
public static class AuditHarnessHelpers
{
    public const string ConfigAppliedMarker = "configuration applied";
    public const string AdaptiveClampMarker = "adaptive clamp";
    public const string DiagnosticsExportedMarker = "support bundle exported";

    public static bool HasExpectedEventMarkers(IEnumerable<EventEntry>? events)
    {
        if (events is null)
        {
            return false;
        }

        var hasConfig = false;
        var hasClamp = false;
        var hasDiagnostics = false;

        foreach (var entry in events)
        {
            if (entry?.Message is null)
            {
                continue;
            }

            if (!hasConfig && entry.Message.Contains(ConfigAppliedMarker, StringComparison.OrdinalIgnoreCase))
            {
                hasConfig = true;
            }

            if (!hasClamp && entry.Message.Contains(AdaptiveClampMarker, StringComparison.OrdinalIgnoreCase))
            {
                hasClamp = true;
            }

            if (!hasDiagnostics && entry.Message.Contains(DiagnosticsExportedMarker, StringComparison.OrdinalIgnoreCase))
            {
                hasDiagnostics = true;
            }

            if (hasConfig && hasClamp && hasDiagnostics)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Bounds Windows system tray tooltip strings to the 63-character NotifyIcon limit.
/// </summary>
public static class TrayTextFormatter
{
    public const int MaxNotifyIconTextLength = 63;

    public static string FormatTooltip(string? text, int maxLength = MaxNotifyIconTextLength)
    {
        var limit = Math.Max(4, maxLength);
        if (string.IsNullOrWhiteSpace(text))
        {
            return "LeaseGate Lite";
        }

        var trimmed = text.Trim();
        if (trimmed.Length <= limit)
        {
            return trimmed;
        }

        return string.Concat(trimmed.AsSpan(0, limit - 3), "...");
    }
}
