// SPDX-License-Identifier: UNLICENSED
// Node config slots Commerce:Stripe:{test|live}:* and their shape rules; see Services/Commerce/Credentials/AGENTS.md §node-config.

using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>The broker (Escherbridge) account's commerce slots. Read only by this directory, through <see cref="CommerceStripeConfiguration"/>.</summary>
public sealed class CommerceStripeNodeOptions
{
    public const string SectionName = "Commerce:Stripe";

    public string ApiBaseUrl { get; set; } = CommerceStripeNodeOptionsRules.StripeApiBaseUrl;

    public int RequestTimeoutSeconds { get; set; } = 30;

    /// <summary>How long a successful account check is trusted before the key is probed again.</summary>
    public int AccountCheckCacheSeconds { get; set; } = 600;

    /// <summary>Signature failures within <see cref="SignatureBurstWindowSeconds"/> that raise an alert. They never open the circuit.</summary>
    public int SignatureBurstThreshold { get; set; } = 20;

    public int SignatureBurstWindowSeconds { get; set; } = 300;

    /// <summary>First wait before an open circuit may re-probe the key; doubles per failed probe up to <see cref="CircuitProbeMaxBackoffSeconds"/>.</summary>
    public int CircuitProbeCooldownSeconds { get; set; } = 60;

    public int CircuitProbeMaxBackoffSeconds { get; set; } = 900;

    public CommerceStripeEnvironmentSlots Test { get; set; } = new();

    public CommerceStripeEnvironmentSlots Live { get; set; } = new();

    public TimeSpan EffectiveTimeout => TimeSpan.FromSeconds(RequestTimeoutSeconds is > 0 and <= 120 ? RequestTimeoutSeconds : 30);

    /// <summary>The slots of one environment; null for anything but <c>test</c> / <c>live</c>.</summary>
    public CommerceStripeEnvironmentSlots? For(string environment) => environment switch
    {
        CommerceEnvironments.Test => Test,
        CommerceEnvironments.Live => Live,
        _ => null,
    };
}

/// <summary>One environment's slots. Blank = commerce is not configured for that environment (resolve refuses).</summary>
public sealed class CommerceStripeEnvironmentSlots
{
    public string RestrictedKey { get; set; } = string.Empty;

    /// <summary>Rotation: the next key, set beside the current one until promoted (RUNBOOK §commerce-keys).</summary>
    public string RestrictedKeyNext { get; set; } = string.Empty;

    /// <summary>0a-i stand-in for the broker holon's claim row (<c>commerce_claim(kind=broker)</c>, Phase 0a-ii).</summary>
    public string BrokerAccountId { get; set; } = string.Empty;

    public string AccountWebhookSecret { get; set; } = string.Empty;

    public string AccountWebhookSecretPrevious { get; set; } = string.Empty;

    public string ConnectWebhookSecret { get; set; } = string.Empty;

    public string ConnectWebhookSecretPrevious { get; set; } = string.Empty;

    public override string ToString() => "CommerceStripeEnvironmentSlots([redacted])";
}

public static class CommerceEnvironments
{
    public const string Test = "test";
    public const string Live = "live";
}

/// <summary>Environment-prefix guard, used on config load and on every resolve.</summary>
public static class CommerceKeyPrefix
{
    /// <summary>True for <c>rk_{environment}_</c> or <c>sk_{environment}_</c>; the other environment and anything else are false.</summary>
    public static bool Matches(string? key, string environment)
    {
        if (key is null || environment is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return false;

        var restrictedPrefix = "rk_" + environment + "_";
        if (key.StartsWith(restrictedPrefix, StringComparison.Ordinal) && key.Length > restrictedPrefix.Length)
            return true;

        var secretPrefix = "sk_" + environment + "_";
        return key.StartsWith(secretPrefix, StringComparison.Ordinal) && key.Length > secretPrefix.Length;
    }
}

/// <summary>
/// Test-only switches. Not part of <see cref="CommerceStripeNodeOptions"/>, so no configuration key can reach them; only a
/// test registering an instance before <c>AddCommerceCredentials</c> can (AGENTS.md §node-config).
/// </summary>
public sealed class CommerceStripeTestOverrides
{
    /// <summary>Permits a non-Stripe <see cref="CommerceStripeNodeOptions.ApiBaseUrl"/> (the fake Stripe).</summary>
    public bool AllowNonStripeApiBaseUrl { get; init; }
}

/// <summary>Shape rules for the slots. Messages carry config paths only, never values.</summary>
public static class CommerceStripeNodeOptionsRules
{
    public const string StripeApiBaseUrl = "https://api.stripe.com";

    public static IReadOnlyList<string> Failures(CommerceStripeNodeOptions options, bool allowNonStripeApiBaseUrl)
    {
        var failures = new List<string>();
        if (!allowNonStripeApiBaseUrl && !string.Equals(options.ApiBaseUrl?.TrimEnd('/'), StripeApiBaseUrl, StringComparison.Ordinal))
            failures.Add($"{CommerceStripeNodeOptions.SectionName}:ApiBaseUrl must be {StripeApiBaseUrl} (no configuration key overrides this).");
        Check(CommerceEnvironments.Test, options.Test, failures);
        Check(CommerceEnvironments.Live, options.Live, failures);
        return failures;
    }

    private static void Check(string environment, CommerceStripeEnvironmentSlots slots, List<string> failures)
    {
        var path = $"{CommerceStripeNodeOptions.SectionName}:{environment}";
        foreach (var (slot, value) in new[] { ("RestrictedKey", slots.RestrictedKey), ("RestrictedKeyNext", slots.RestrictedKeyNext) })
        {
            if (string.IsNullOrEmpty(value)) continue;
            if (!CommerceKeyPrefix.Matches(value, environment))
                failures.Add($"{path}:{slot} must be a Stripe secret or restricted key for this environment (prefix sk_{environment}_ or rk_{environment}_).");
        }

        foreach (var (slot, value) in new[]
                 {
                     ("AccountWebhookSecret", slots.AccountWebhookSecret), ("AccountWebhookSecretPrevious", slots.AccountWebhookSecretPrevious),
                     ("ConnectWebhookSecret", slots.ConnectWebhookSecret), ("ConnectWebhookSecretPrevious", slots.ConnectWebhookSecretPrevious),
                 })
        {
            if (!string.IsNullOrEmpty(value) && !value.StartsWith("whsec_", StringComparison.Ordinal))
                failures.Add($"{path}:{slot} must be a webhook signing secret (prefix whsec_).");
        }

        if (!string.IsNullOrEmpty(slots.BrokerAccountId) && !slots.BrokerAccountId.StartsWith("acct_", StringComparison.Ordinal))
            failures.Add($"{path}:BrokerAccountId must be a Stripe account id (prefix acct_).");
        if (!string.IsNullOrEmpty(slots.RestrictedKey) && string.IsNullOrEmpty(slots.BrokerAccountId))
            failures.Add($"{path}:BrokerAccountId is required when {path}:RestrictedKey is set (the key's account pin).");
    }
}

/// <summary>
/// The validated node config. A malformed slot disables commerce (reads return null, resolves refuse <c>Misconfigured</c>)
/// and logs one critical line per distinct failure set; it never stops the host (AGENTS.md §node-config).
/// </summary>
public sealed class CommerceStripeConfiguration
{
    private readonly IOptionsMonitor<CommerceStripeNodeOptions> _monitor;
    private readonly ILogger<CommerceStripeConfiguration> _logger;
    private readonly bool _allowNonStripeApiBaseUrl;
    private readonly Lock _gate = new();
    private string _lastLogged = string.Empty;

    public CommerceStripeConfiguration(IOptionsMonitor<CommerceStripeNodeOptions> monitor, ILogger<CommerceStripeConfiguration> logger,
        CommerceStripeTestOverrides overrides)
    {
        _allowNonStripeApiBaseUrl = overrides.AllowNonStripeApiBaseUrl;
        _monitor = monitor;
        _logger = logger;
        _ = Current;
    }

    /// <summary>Valid options, or null when commerce is disabled by misconfiguration. Never throws.</summary>
    public CommerceStripeNodeOptions? Current
    {
        get
        {
            var (options, failures) = Evaluate();
            if (failures.Count == 0) return options;
            var summary = string.Join(" ", failures);
            lock (_gate)
            {
                if (summary == _lastLogged) return null;
                _lastLogged = summary;
            }

            _logger.LogCritical("Commerce is DISABLED: misconfigured node slots. {Failures}", summary);
            return null;
        }
    }

    /// <summary>Failures of the current config (paths only); empty when valid.</summary>
    public IReadOnlyList<string> Failures() => Evaluate().Failures;

    private (CommerceStripeNodeOptions? Options, IReadOnlyList<string> Failures) Evaluate()
    {
        try
        {
            var options = _monitor.CurrentValue;
            return (options, CommerceStripeNodeOptionsRules.Failures(options, _allowNonStripeApiBaseUrl));
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException or OptionsValidationException)
        {
            return (null, [$"{CommerceStripeNodeOptions.SectionName} could not be bound ({exception.GetType().Name})."]);
        }
    }
}
