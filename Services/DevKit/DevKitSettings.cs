namespace AZOA.WebAPI.Services.DevKit;

/// <summary>DevKit settings read live from configuration with safe clamps; see <c>Services/DevKit/AGENTS.md</c> §settings.</summary>
public sealed class DevKitSettings(IConfiguration configuration)
{
    public const string Section = "DevKit";
    public const int MaxKeyLifetimeDays = 30;

    /// <summary>Key-name prefix only the DevKit mint path may use; members creating keys by hand cannot.</summary>
    public const string ReservedKeyNamePrefix = "AZOA DevKit";

    /// <summary>True when a member-chosen key name would pass for a DevKit key (case-insensitive, after trim and NFKC).</summary>
    public static bool IsReservedKeyName(string? name)
        => name?.Normalize(System.Text.NormalizationForm.FormKC).Trim().StartsWith(ReservedKeyNamePrefix, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Off switch; the routes also refuse outside a test posture whatever this says.</summary>
    public bool Enabled => !bool.TryParse(configuration[$"{Section}:Enabled"], out var enabled) || enabled;

    public TimeSpan PairingLifetime => TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue($"{Section}:PairingTtlSeconds", 600), 30, 900));

    /// <summary>Minimum gap between token polls; 0 turns the throttle off (tests only).</summary>
    public int PollIntervalSeconds => Math.Clamp(configuration.GetValue($"{Section}:PollIntervalSeconds", 5), 0, 60);

    public int KeyLifetimeDays => Math.Clamp(configuration.GetValue($"{Section}:KeyLifetimeDays", 14), 1, MaxKeyLifetimeDays);

    /// <summary>Wrong code entries one member may make inside <see cref="AttemptWindow"/>.</summary>
    public int WrongCodeCeiling => Math.Clamp(configuration.GetValue($"{Section}:WrongCodeCeiling", 5), 1, 20);

    public TimeSpan AttemptWindow => TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue($"{Section}:AttemptWindowMinutes", 10), 1, 120));

    public int PairingsPerHour => Math.Clamp(configuration.GetValue($"{Section}:PairingsPerHour", 30), 1, 1000);

    /// <summary>Absolute or relative URL of the member approval page.</summary>
    public string VerificationUrl
    {
        get
        {
            var baseUrl = configuration[$"{Section}:VerificationBaseUrl"];
            if (string.IsNullOrWhiteSpace(baseUrl))
                baseUrl = configuration["Auth:FrontendBaseUrl"];
            return (baseUrl?.Trim().TrimEnd('/') ?? string.Empty) + "/devkit-pair";
        }
    }
}
