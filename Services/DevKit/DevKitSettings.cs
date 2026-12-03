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

    /// <summary>Settings that may name the public frontend origin, first valid one wins; see <c>Services/DevKit/AGENTS.md</c> §settings.</summary>
    public static readonly string[] OriginSettingKeys =
    [
        $"{Section}:VerificationBaseUrl", "Auth:FrontendBaseUrl", "Oidc:FrontendBaseUrl", "Tenant:ClaimInvites:HostedBaseUrl",
    ];

    /// <summary>Absolute URL of the member approval page, or null when no setting names a usable origin (never a relative link).</summary>
    public string? VerificationUrl
        => OriginSettingKeys.Select(key => AbsoluteOrigin(configuration[key])).FirstOrDefault(origin => origin is not null) is { } found
            ? found + "/devkit-pair"
            : null;

    /// <summary>The value as a bare origin when it is a single absolute https origin (http only on loopback); otherwise null.</summary>
    internal static string? AbsoluteOrigin(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || uri.AbsolutePath != "/")
            return null;
        var secure = uri.Scheme == Uri.UriSchemeHttps;
        return secure || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) ? uri.GetLeftPart(UriPartial.Authority) : null;
    }
}
