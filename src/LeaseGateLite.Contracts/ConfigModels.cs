using System.Globalization;

namespace LeaseGateLite.Contracts;

public sealed class LiteConfig
{
    public int ConfigVersion { get; set; } = 1;
    public int MaxConcurrency { get; set; } = 8;
    public int InteractiveReserve { get; set; } = 2;
    public int BackgroundCap { get; set; } = 6;
    public CooldownBehavior CooldownBehavior { get; set; } = CooldownBehavior.Mild;
    public int SoftThresholdPercent { get; set; } = 70;
    public int HardThresholdPercent { get; set; } = 90;
    public int RecoveryRatePercent { get; set; } = 20;
    public int SmoothingPercent { get; set; } = 40;
    public int MaxOutputTokensClamp { get; set; } = 1024;
    public int MaxPromptTokensClamp { get; set; } = 4096;
    public OverflowBehavior OverflowBehavior { get; set; } = OverflowBehavior.TrimOldest;
    public int MaxRetries { get; set; } = 2;
    public int RetryBackoffMs { get; set; } = 500;
    public int RequestsPerMinute { get; set; } = 120;
    public int TokensPerMinute { get; set; } = 120_000;
    public int BurstAllowance { get; set; } = 12;

    public LiteConfig Clone()
    {
        return new LiteConfig
        {
            ConfigVersion = ConfigVersion,
            MaxConcurrency = MaxConcurrency,
            InteractiveReserve = InteractiveReserve,
            BackgroundCap = BackgroundCap,
            CooldownBehavior = CooldownBehavior,
            SoftThresholdPercent = SoftThresholdPercent,
            HardThresholdPercent = HardThresholdPercent,
            RecoveryRatePercent = RecoveryRatePercent,
            SmoothingPercent = SmoothingPercent,
            MaxOutputTokensClamp = MaxOutputTokensClamp,
            MaxPromptTokensClamp = MaxPromptTokensClamp,
            OverflowBehavior = OverflowBehavior,
            MaxRetries = MaxRetries,
            RetryBackoffMs = RetryBackoffMs,
            RequestsPerMinute = RequestsPerMinute,
            TokensPerMinute = TokensPerMinute,
            BurstAllowance = BurstAllowance
        };
    }

    public bool ValueEquals(LiteConfig? other)
    {
        if (other is null)
        {
            return false;
        }

        return ConfigVersion == other.ConfigVersion
            && MaxConcurrency == other.MaxConcurrency
            && InteractiveReserve == other.InteractiveReserve
            && BackgroundCap == other.BackgroundCap
            && CooldownBehavior == other.CooldownBehavior
            && SoftThresholdPercent == other.SoftThresholdPercent
            && HardThresholdPercent == other.HardThresholdPercent
            && RecoveryRatePercent == other.RecoveryRatePercent
            && SmoothingPercent == other.SmoothingPercent
            && MaxOutputTokensClamp == other.MaxOutputTokensClamp
            && MaxPromptTokensClamp == other.MaxPromptTokensClamp
            && OverflowBehavior == other.OverflowBehavior
            && MaxRetries == other.MaxRetries
            && RetryBackoffMs == other.RetryBackoffMs
            && RequestsPerMinute == other.RequestsPerMinute
            && TokensPerMinute == other.TokensPerMinute
            && BurstAllowance == other.BurstAllowance;
    }

    public int CountDifferences(LiteConfig other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var count = 0;
        if (MaxConcurrency != other.MaxConcurrency) count++;
        if (InteractiveReserve != other.InteractiveReserve) count++;
        if (BackgroundCap != other.BackgroundCap) count++;
        if (CooldownBehavior != other.CooldownBehavior) count++;
        if (SoftThresholdPercent != other.SoftThresholdPercent) count++;
        if (HardThresholdPercent != other.HardThresholdPercent) count++;
        if (RecoveryRatePercent != other.RecoveryRatePercent) count++;
        if (SmoothingPercent != other.SmoothingPercent) count++;
        if (MaxOutputTokensClamp != other.MaxOutputTokensClamp) count++;
        if (MaxPromptTokensClamp != other.MaxPromptTokensClamp) count++;
        if (OverflowBehavior != other.OverflowBehavior) count++;
        if (MaxRetries != other.MaxRetries) count++;
        if (RetryBackoffMs != other.RetryBackoffMs) count++;
        if (RequestsPerMinute != other.RequestsPerMinute) count++;
        if (TokensPerMinute != other.TokensPerMinute) count++;
        if (BurstAllowance != other.BurstAllowance) count++;
        return count;
    }

    public List<PresetDiffItem> DiffTo(LiteConfig target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var diffs = new List<PresetDiffItem>();
        AddDiffIfChanged(diffs, nameof(ConfigVersion), ConfigVersion, target.ConfigVersion);
        AddDiffIfChanged(diffs, nameof(MaxConcurrency), MaxConcurrency, target.MaxConcurrency);
        AddDiffIfChanged(diffs, nameof(InteractiveReserve), InteractiveReserve, target.InteractiveReserve);
        AddDiffIfChanged(diffs, nameof(BackgroundCap), BackgroundCap, target.BackgroundCap);
        AddEnumDiffIfChanged(diffs, nameof(CooldownBehavior), CooldownBehavior, target.CooldownBehavior);
        AddDiffIfChanged(diffs, nameof(SoftThresholdPercent), SoftThresholdPercent, target.SoftThresholdPercent);
        AddDiffIfChanged(diffs, nameof(HardThresholdPercent), HardThresholdPercent, target.HardThresholdPercent);
        AddDiffIfChanged(diffs, nameof(RecoveryRatePercent), RecoveryRatePercent, target.RecoveryRatePercent);
        AddDiffIfChanged(diffs, nameof(SmoothingPercent), SmoothingPercent, target.SmoothingPercent);
        AddDiffIfChanged(diffs, nameof(MaxOutputTokensClamp), MaxOutputTokensClamp, target.MaxOutputTokensClamp);
        AddDiffIfChanged(diffs, nameof(MaxPromptTokensClamp), MaxPromptTokensClamp, target.MaxPromptTokensClamp);
        AddEnumDiffIfChanged(diffs, nameof(OverflowBehavior), OverflowBehavior, target.OverflowBehavior);
        AddDiffIfChanged(diffs, nameof(MaxRetries), MaxRetries, target.MaxRetries);
        AddDiffIfChanged(diffs, nameof(RetryBackoffMs), RetryBackoffMs, target.RetryBackoffMs);
        AddDiffIfChanged(diffs, nameof(RequestsPerMinute), RequestsPerMinute, target.RequestsPerMinute);
        AddDiffIfChanged(diffs, nameof(TokensPerMinute), TokensPerMinute, target.TokensPerMinute);
        AddDiffIfChanged(diffs, nameof(BurstAllowance), BurstAllowance, target.BurstAllowance);
        return diffs;
    }

    public List<ValidationError> Validate()
    {
        var errors = new List<ValidationError>();

        if (ConfigVersion != 1)
        {
            errors.Add(new ValidationError { Field = nameof(ConfigVersion), Message = "unsupported configVersion; expected 1" });
        }

        ValidateRange(errors, nameof(MaxConcurrency), MaxConcurrency, 1, 32);
        ValidateRange(errors, nameof(InteractiveReserve), InteractiveReserve, 0, 16);
        ValidateRange(errors, nameof(BackgroundCap), BackgroundCap, 0, 32);
        ValidateRange(errors, nameof(SoftThresholdPercent), SoftThresholdPercent, 40, 95);
        ValidateRange(errors, nameof(HardThresholdPercent), HardThresholdPercent, 50, 99);
        ValidateRange(errors, nameof(RecoveryRatePercent), RecoveryRatePercent, 5, 100);
        ValidateRange(errors, nameof(SmoothingPercent), SmoothingPercent, 5, 95);
        ValidateRange(errors, nameof(MaxOutputTokensClamp), MaxOutputTokensClamp, 64, 4096);
        ValidateRange(errors, nameof(MaxPromptTokensClamp), MaxPromptTokensClamp, 256, 32000);
        ValidateRange(errors, nameof(MaxRetries), MaxRetries, 0, 8);
        ValidateRange(errors, nameof(RetryBackoffMs), RetryBackoffMs, 100, 5000);
        ValidateRange(errors, nameof(RequestsPerMinute), RequestsPerMinute, 10, 1000);
        ValidateRange(errors, nameof(TokensPerMinute), TokensPerMinute, 1000, 500000);
        ValidateRange(errors, nameof(BurstAllowance), BurstAllowance, 1, 100);

        if (!Enum.IsDefined(CooldownBehavior))
        {
            errors.Add(new ValidationError
            {
                Field = nameof(CooldownBehavior),
                Message = "unsupported cooldown behavior"
            });
        }

        if (!Enum.IsDefined(OverflowBehavior))
        {
            errors.Add(new ValidationError
            {
                Field = nameof(OverflowBehavior),
                Message = "unsupported overflow behavior"
            });
        }

        if (HardThresholdPercent <= SoftThresholdPercent)
        {
            errors.Add(new ValidationError
            {
                Field = nameof(HardThresholdPercent),
                Message = "hard threshold must be greater than soft threshold"
            });
        }

        if (InteractiveReserve > MaxConcurrency)
        {
            errors.Add(new ValidationError
            {
                Field = nameof(InteractiveReserve),
                Message = "interactive reserve cannot exceed max concurrency"
            });
        }

        if (BackgroundCap > MaxConcurrency)
        {
            errors.Add(new ValidationError
            {
                Field = nameof(BackgroundCap),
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

    private static void AddDiffIfChanged(List<PresetDiffItem> diffs, string field, int before, int after)
    {
        if (before != after)
        {
            diffs.Add(new PresetDiffItem
            {
                Field = field,
                Before = before.ToString(CultureInfo.InvariantCulture),
                After = after.ToString(CultureInfo.InvariantCulture)
            });
        }
    }

    private static void AddEnumDiffIfChanged<TEnum>(List<PresetDiffItem> diffs, string field, TEnum before, TEnum after)
        where TEnum : struct, Enum
    {
        if (!EqualityComparer<TEnum>.Default.Equals(before, after))
        {
            diffs.Add(new PresetDiffItem
            {
                Field = field,
                Before = before.ToString(),
                After = after.ToString()
            });
        }
    }
}

public sealed class ValidationError
{
    public string Field { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class ConfigApplyResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public LiteConfig AppliedConfig { get; set; } = new();
    public List<ValidationError> Errors { get; set; } = new();
}

public sealed class ServiceCommandResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class SimulatePressureRequest
{
    public PressureMode Mode { get; set; } = PressureMode.Normal;
}

public sealed class SimulateFloodRequest
{
    public int InteractiveRequests { get; set; } = 20;
    public int BackgroundRequests { get; set; } = 20;
    public string ClientAppId { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
}
