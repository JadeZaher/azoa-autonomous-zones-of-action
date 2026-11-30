// SPDX-License-Identifier: UNLICENSED
// Node config slots Commerce:Stripe:{test|live}:* and the boot check; see Services/Commerce/Credentials/AGENTS.md §node-config.

using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>The broker (Escherbridge) account's commerce slots. Read only by this directory.</summary>
public sealed class CommerceStripeNodeOptions
{
    public const string SectionName = "Commerce:Stripe";

    public string ApiBaseUrl { get; set; } = "https://api.stripe.com";

    public int RequestTimeoutSeconds { get; set; } = 30;

    /// <summary>How long a successful account check is trusted before the key is probed again.</summary>
    public int AccountCheckCacheSeconds { get; set; } = 600;

    /// <summary>Signature failures within <see cref="SignatureBurstWindowSeconds"/> that open the node circuit.</summary>
    public int SignatureBurstThreshold { get; set; } = 20;

    public int SignatureBurstWindowSeconds { get; set; } = 300;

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

/// <summary>Environment-prefix guard, used at boot and on every resolve.</summary>
public static class CommerceKeyPrefix
{
    /// <summary>True only for <c>rk_{environment}_</c>; <c>sk_</c>, the other environment and anything else are false.</summary>
    public static bool Matches(string? key, string environment) =>
        key is not null
        && environment is CommerceEnvironments.Test or CommerceEnvironments.Live
        && key.StartsWith("rk_" + environment + "_", StringComparison.Ordinal)
        && key.Length > ("rk_" + environment + "_").Length;
}

/// <summary>Boot check (fail closed): a configured key or secret with the wrong shape stops the host. Messages carry paths only.</summary>
public sealed class CommerceStripeNodeOptionsValidator : IValidateOptions<CommerceStripeNodeOptions>
{
    public ValidateOptionsResult Validate(string? name, CommerceStripeNodeOptions options)
    {
        var failures = new List<string>();
        Check(CommerceEnvironments.Test, options.Test, failures);
        Check(CommerceEnvironments.Live, options.Live, failures);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void Check(string environment, CommerceStripeEnvironmentSlots slots, List<string> failures)
    {
        var path = $"{CommerceStripeNodeOptions.SectionName}:{environment}";
        foreach (var (slot, value) in new[] { ("RestrictedKey", slots.RestrictedKey), ("RestrictedKeyNext", slots.RestrictedKeyNext) })
        {
            if (string.IsNullOrEmpty(value)) continue;
            if (value.StartsWith("sk_", StringComparison.Ordinal))
                failures.Add($"{path}:{slot} holds a secret key (sk_); commerce accepts only a restricted key (rk_{environment}_).");
            else if (!CommerceKeyPrefix.Matches(value, environment))
                failures.Add($"{path}:{slot} must be a restricted key for this environment (prefix rk_{environment}_).");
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
