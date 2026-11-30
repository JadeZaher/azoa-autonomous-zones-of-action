// SPDX-License-Identifier: UNLICENSED
// The resolver (§8.0, I17): binding row -> state gate -> pin -> key -> prefix -> account check; see Services/Commerce/Credentials/AGENTS.md §resolve.

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Fiat;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>Default <see cref="ICommerceCredentialResolver"/>; one instance serves every binding of every mode.</summary>
public sealed class CommerceCredentialResolver(
    ICommerceBindingReader bindings,
    IEnumerable<ICommerceKeySource> keySources,
    ICommerceBrokerAccountSource brokerAccounts,
    ICommerceStripeAccountProbe probe,
    CommerceAccountCheckCache accountChecks,
    CommerceNodeKeyBreaker breaker,
    IOptionsMonitor<CommerceStripeNodeOptions> options) : ICommerceCredentialResolver
{
    private readonly IReadOnlyDictionary<string, ICommerceKeySource> _keySources =
        keySources.GroupBy(source => source.Mode).ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);

    private enum Purpose { NewWork, Row, Tail }

    public async Task<CommerceCredentialResolution> ResolveForNewWorkAsync(string subProductId, string environment, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subProductId) || !IsEnvironment(environment))
            return Refused(CommerceCredentialRefusalCode.InvalidRequest, "A sub-product and an environment (test|live) are required.");
        var active = await bindings.FindActiveAsync(subProductId, environment, ct);
        if (active.Count != 1)
            return Refused(CommerceCredentialRefusalCode.BindingNotFound, "The sub-product has no active credential binding in this environment.");
        var binding = active[0];
        var key = CommerceBindingId.KeyOf(binding.Id);
        return key is null
            ? Refused(CommerceCredentialRefusalCode.BindingNotFound, "The active binding row has no usable id.")
            : await ResolveBindingAsync(binding, key, new CommerceBindingRow(binding.Id, subProductId, environment), Purpose.NewWork, ct);
    }

    public Task<CommerceCredentialResolution> ResolveForRowAsync(CommerceBindingRow row, CancellationToken ct = default) =>
        LoadAndResolveAsync(row, Purpose.Row, ct);

    public Task<CommerceCredentialResolution> ResolveForTailAsync(CommerceBindingRow tail, string? parentBindingId, CommerceTailKind kind, CancellationToken ct = default)
    {
        // A tail row inherits its parent's binding; a missing parent is quarantined by the caller, never resolved.
        var parentKey = CommerceBindingId.KeyOf(parentBindingId);
        if (parentKey is null)
            return Task.FromResult(Refused(CommerceCredentialRefusalCode.TailParentMissing, "The tail row's parent binding is unknown; quarantine it."));
        if (parentKey != CommerceBindingId.KeyOf(tail.BindingId))
            return Task.FromResult(Refused(CommerceCredentialRefusalCode.TailParentMismatch, "A tail row must carry its parent's binding."));
        return LoadAndResolveAsync(tail, Purpose.Tail, ct);
    }

    public async Task<CommerceCredentialResolution> ResolveNodeAsync(string environment, CommerceNodeCommand command, CancellationToken ct = default)
    {
        if (!IsEnvironment(environment) || !Enum.IsDefined(command))
            return Refused(CommerceCredentialRefusalCode.InvalidRequest, "A known node command and an environment (test|live) are required.");
        var account = brokerAccounts.BrokerAccountId(environment);
        if (account is null)
            return Refused(CommerceCredentialRefusalCode.BrokerAccountUnknown, "The broker account is not configured for this environment.");
        var slots = options.CurrentValue.For(environment)!;
        if (string.IsNullOrEmpty(slots.RestrictedKey))
            return Refused(CommerceCredentialRefusalCode.KeyNotConfigured, $"{CommerceStripeNodeOptions.SectionName}:{environment}:RestrictedKey is not configured.");
        // The health probe must still run while the circuit is open; it is how the circuit closes.
        if (command != CommerceNodeCommand.KeyHealthProbe && breaker.IsOpen(environment))
            return Refused(CommerceCredentialRefusalCode.CircuitOpen, "The commerce node circuit is open.");
        return await VerifiedContextAsync(CommerceStripeContext.NodeBindingId, CommerceModes.Broker, account, environment, slots.RestrictedKey, ct);
    }

    public IReadOnlyList<string> BrokerWebhookSecrets(string environment, CommerceBrokerEndpoint endpoint)
    {
        if (options.CurrentValue.For(environment) is not { } slots) return [];
        var (current, previous) = endpoint switch
        {
            CommerceBrokerEndpoint.Account => (slots.AccountWebhookSecret, slots.AccountWebhookSecretPrevious),
            CommerceBrokerEndpoint.Connect => (slots.ConnectWebhookSecret, slots.ConnectWebhookSecretPrevious),
            _ => (string.Empty, string.Empty),
        };
        return new[] { current, previous }.Where(secret => secret.StartsWith("whsec_", StringComparison.Ordinal)).ToArray();
    }

    private async Task<CommerceCredentialResolution> LoadAndResolveAsync(CommerceBindingRow row, Purpose purpose, CancellationToken ct)
    {
        var key = CommerceBindingId.KeyOf(row.BindingId);
        if (key is null || string.IsNullOrWhiteSpace(row.SubProductId) || !IsEnvironment(row.Environment))
            return Refused(CommerceCredentialRefusalCode.InvalidRequest, "The row must name its binding, sub-product and environment (test|live).");
        var binding = await bindings.GetAsync(key, ct);
        return binding is null
            ? Refused(CommerceCredentialRefusalCode.BindingNotFound, "The row's credential binding does not exist.")
            : await ResolveBindingAsync(binding, key, row, purpose, ct);
    }

    private async Task<CommerceCredentialResolution> ResolveBindingAsync(
        CommerceCredentialBinding binding, string key, CommerceBindingRow row, Purpose purpose, CancellationToken ct)
    {
        if (binding.SubProductId != row.SubProductId || binding.Environment != row.Environment)
            return Refused(CommerceCredentialRefusalCode.BindingMismatch, "The binding does not belong to the row's sub-product and environment.");
        if (StateGate(binding.State, purpose) is { } stateRefusal) return CommerceCredentialResolution.Refused(stateRefusal);
        if (binding.Compromised)
            return Refused(CommerceCredentialRefusalCode.KeyCompromised, "The binding's key is marked compromised; refunds wait for new keys (O35a).");

        var brokerAccount = brokerAccounts.BrokerAccountId(binding.Environment);
        if (brokerAccount is null)
            return Refused(CommerceCredentialRefusalCode.BrokerAccountUnknown, "The broker account is not configured for this environment.");
        switch (binding.Mode)
        {
            case CommerceModes.Broker when binding.StripeAccountId != brokerAccount:
                return Refused(CommerceCredentialRefusalCode.BrokerPinMismatch, "A broker binding must pin the node's broker account.");
            case CommerceModes.OwnKeys when binding.StripeAccountId == brokerAccount:
                return Refused(CommerceCredentialRefusalCode.OwnKeysPinsBrokerAccount, "An own-keys binding may not pin the broker account.");
            case CommerceModes.Broker or CommerceModes.OwnKeys:
                break;
            default:
                return Refused(CommerceCredentialRefusalCode.InvalidRequest, "Unknown binding mode.");
        }

        if (!_keySources.TryGetValue(binding.Mode, out var source))
            return Refused(CommerceCredentialRefusalCode.OwnKeysUnavailable, "No key source is registered for this mode.");
        var lookup = source.MoneyKeyFor(binding);
        if (lookup.Refusal is { } keyRefusal) return CommerceCredentialResolution.Refused(keyRefusal);
        if (binding.Mode == CommerceModes.Broker && breaker.IsOpen(binding.Environment))
            return Refused(CommerceCredentialRefusalCode.CircuitOpen, "The commerce node circuit is open.");

        return await VerifiedContextAsync(CommerceBindingId.Canonical(key), binding.Mode, binding.StripeAccountId, binding.Environment, lookup.Key!, ct);
    }

    private async Task<CommerceCredentialResolution> VerifiedContextAsync(
        string bindingId, string mode, string pinnedAccount, string environment, string key, CancellationToken ct)
    {
        // Environment-prefix guard, on every resolve: a test key never serves a live binding, and sk_ never serves anything.
        if (!CommerceKeyPrefix.Matches(key, environment))
            return Refused(CommerceCredentialRefusalCode.KeyEnvironmentMismatch, $"The key for this binding is not a restricted key for {environment} (rk_{environment}_).");

        var settings = options.CurrentValue;
        var credentials = new StripeCredentials(settings.ApiBaseUrl, key, settings.EffectiveTimeout);
        if (!accountChecks.IsVerified(bindingId, environment, pinnedAccount, key))
        {
            var probed = await probe.AccountOfAsync(credentials, ct);
            switch (probed.Outcome)
            {
                case CommerceAccountProbeOutcome.Rejected:
                    if (mode == CommerceModes.Broker) breaker.ReportBrokerAuthFailure(environment);
                    return Refused(CommerceCredentialRefusalCode.CredentialsRejected, "Stripe rejected the binding's key.");
                case CommerceAccountProbeOutcome.Unavailable:
                    return Refused(CommerceCredentialRefusalCode.StripeUnavailable, "Stripe could not confirm the key's account; retry later.");
            }

            // The account check: the key must belong to the account the binding pins.
            if (!string.Equals(probed.AccountId, pinnedAccount, StringComparison.Ordinal))
                return Refused(CommerceCredentialRefusalCode.AccountMismatch, "The key belongs to a different Stripe account than the binding pins.");
            accountChecks.MarkVerified(bindingId, environment, pinnedAccount, key);
        }

        return CommerceCredentialResolution.Of(new CommerceStripeContext(bindingId, mode, pinnedAccount, environment, credentials));
    }

    // State gating (§8.0, §8.9): active serves everything; draining/retiring serve tail rows only; the rest refuse.
    private static CommerceCredentialRefusal? StateGate(string state, Purpose purpose) => (state, purpose) switch
    {
        ("active", _) => null,
        ("draining" or "retiring", Purpose.Tail) => null,
        ("draining" or "retiring", _) => new(CommerceCredentialRefusalCode.BindingNotActive,
            "The binding is draining; it takes no new orders, sessions, lots or payees."),
        ("revoked", _) => new(CommerceCredentialRefusalCode.BindingRevoked, "The binding is revoked."),
        _ => new(CommerceCredentialRefusalCode.BindingNotActive, "The binding is not active."),
    };

    private static bool IsEnvironment(string? environment) => environment is CommerceEnvironments.Test or CommerceEnvironments.Live;

    private static CommerceCredentialResolution Refused(CommerceCredentialRefusalCode code, string message) =>
        CommerceCredentialResolution.Refused(code, message);
}
