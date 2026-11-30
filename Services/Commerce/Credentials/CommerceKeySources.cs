// SPDX-License-Identifier: UNLICENSED
// Where key material comes from, per mode; see Services/Commerce/Credentials/AGENTS.md §key-material.

using System.Text.Json;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>Supplies the money key for one binding of its mode. Plugged into the resolver; never called by other code.</summary>
public interface ICommerceKeySource
{
    string Mode { get; }

    /// <summary>The key, or a refusal. The returned string must not be logged, wrapped in an exception or stored.</summary>
    CommerceKeyLookup MoneyKeyFor(CommerceCredentialBinding binding);
}

/// <summary>A key or a refusal. ToString never prints the key.</summary>
public readonly struct CommerceKeyLookup
{
    private CommerceKeyLookup(string? key, CommerceCredentialRefusal? refusal)
    {
        Key = key;
        Refusal = refusal;
    }

    public string? Key { get; }

    public CommerceCredentialRefusal? Refusal { get; }

    public static CommerceKeyLookup Of(string key) => new(key, null);

    public static CommerceKeyLookup Refused(CommerceCredentialRefusalCode code, string message) => new(null, new(code, message));

    public override string ToString() => Refusal?.ToString() ?? "CommerceKeyLookup([redacted])";
}

/// <summary>The broker account's node-config key. The slot path is built from the binding's environment, never taken from the row.</summary>
public sealed class BrokerNodeConfigKeySource(CommerceStripeConfiguration configuration) : ICommerceKeySource
{
    /// <summary>The only <c>key_refs.money</c> value a broker binding may carry.</summary>
    public const string MoneySlot = "RestrictedKey";

    public string Mode => CommerceModes.Broker;

    public CommerceKeyLookup MoneyKeyFor(CommerceCredentialBinding binding)
    {
        if (!KeyRefsNameOnlyTheMoneySlot(binding.KeyRefs))
            return CommerceKeyLookup.Refused(CommerceCredentialRefusalCode.KeyRefInvalid,
                $"A broker binding's key_refs may name only the {MoneySlot} slot.");
        if (configuration.Current is not { } options)
            return CommerceKeyLookup.Refused(CommerceCredentialRefusalCode.Misconfigured, "Commerce node configuration is invalid; commerce is disabled.");
        var slots = options.For(binding.Environment);
        if (slots is null || string.IsNullOrEmpty(slots.RestrictedKey))
            return CommerceKeyLookup.Refused(CommerceCredentialRefusalCode.KeyNotConfigured,
                $"{CommerceStripeNodeOptions.SectionName}:{binding.Environment}:{MoneySlot} is not configured.");
        return CommerceKeyLookup.Of(slots.RestrictedKey);
    }

    private static bool KeyRefsNameOnlyTheMoneySlot(JsonElement? keyRefs)
    {
        if (keyRefs is not { ValueKind: JsonValueKind.Object } refs) return keyRefs is null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined };
        foreach (var property in refs.EnumerateObject())
        {
            if (property.Name != "money" || property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() != MoneySlot)
                return false;
        }

        return true;
    }
}

/// <summary>Own-keys mode in Phase 0a-i: the mode exists on the row but has no key store yet (§8.5, Phase 3b).</summary>
public sealed class OwnKeysUnavailableKeySource : ICommerceKeySource
{
    public string Mode => CommerceModes.OwnKeys;

    public CommerceKeyLookup MoneyKeyFor(CommerceCredentialBinding binding) =>
        CommerceKeyLookup.Refused(CommerceCredentialRefusalCode.OwnKeysUnavailable, "Own-keys mode is not available on this node yet.");
}

public static class CommerceModes
{
    public const string Broker = "broker";
    public const string OwnKeys = "own_keys";
}

/// <summary>The broker holon's account per environment (§8.0 node account context).</summary>
public interface ICommerceBrokerAccountSource
{
    /// <summary>The Escherbridge account id for the environment, or null when unknown (callers fail closed).</summary>
    string? BrokerAccountId(string environment);
}

/// <summary>0a-i: <c>Commerce:Stripe:{env}:BrokerAccountId</c>. Replaced by the <c>commerce_claim(kind=broker)</c> reader in 0a-ii.</summary>
public sealed class NodeConfigBrokerAccountSource(CommerceStripeConfiguration configuration) : ICommerceBrokerAccountSource
{
    public string? BrokerAccountId(string environment) =>
        configuration.Current?.For(environment)?.BrokerAccountId is { Length: > 0 } id ? id : null;
}
