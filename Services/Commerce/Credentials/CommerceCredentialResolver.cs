// SPDX-License-Identifier: UNLICENSED
// The resolver (§8.0, I17): binding row -> state gate -> pin -> key -> prefix -> account check; see Services/Commerce/Credentials/AGENTS.md §resolve.

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>Default <see cref="ICommerceCredentialResolver"/>; one instance serves every binding of every mode.</summary>
public sealed class CommerceCredentialResolver : ICommerceCredentialResolver
{
    private readonly ICommerceBindingReader _bindings;
    private readonly IReadOnlyDictionary<string, ICommerceKeySource> _keySources;
    private readonly ICommerceBrokerAccountSource _brokerAccounts;
    private readonly ICommerceStripeAccountProbe _probe;
    private readonly CommerceAccountCheckCache _accountChecks;
    private readonly CommerceNodeKeyBreaker _breaker;
    private readonly CommerceStripeConfiguration _configuration;

    public CommerceCredentialResolver(
        ICommerceBindingReader bindings,
        IEnumerable<ICommerceKeySource> keySources,
        ICommerceBrokerAccountSource brokerAccounts,
        ICommerceStripeAccountProbe probe,
        CommerceAccountCheckCache accountChecks,
        CommerceNodeKeyBreaker breaker,
        CommerceStripeConfiguration configuration)
    {
        var sources = keySources.ToList();
        var duplicated = sources.GroupBy(source => source.Mode).Where(group => group.Count() > 1).Select(group => group.Key).ToList();
        if (duplicated.Count > 0)
            throw new InvalidOperationException($"Two commerce key sources claim mode(s) {string.Join(", ", duplicated)}; use UseCommerceKeySource to replace one.");
        _keySources = sources.ToDictionary(source => source.Mode, StringComparer.Ordinal);
        _bindings = bindings;
        _brokerAccounts = brokerAccounts;
        _probe = probe;
        _accountChecks = accountChecks;
        _breaker = breaker;
        _configuration = configuration;
    }

    private sealed record Shape(CommerceCredentialPurpose Purpose, CommerceTailKind? Kind = null, CommerceParentRow? Parent = null);

    public async Task<CommerceCredentialResolution> ResolveForNewWorkAsync(string subProductId, string environment, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subProductId) || !IsEnvironment(environment))
            return Refused(CommerceCredentialRefusalCode.InvalidRequest, "A sub-product and an environment (test|live) are required.");
        var active = await _bindings.FindActiveAsync(subProductId, environment, ct);
        if (active.Count != 1)
            return Refused(CommerceCredentialRefusalCode.BindingNotFound, "The sub-product has no active credential binding in this environment.");
        var binding = active[0];
        var key = CommerceBindingId.KeyOf(binding.Id);
        return key is null
            ? Refused(CommerceCredentialRefusalCode.BindingNotFound, "The active binding row has no usable id.")
            : await ResolveBindingAsync(binding, key, new CommerceBindingRow(binding.Id, subProductId, environment), new Shape(CommerceCredentialPurpose.NewWork), ct);
    }

    public Task<CommerceCredentialResolution> ResolveForRowAsync(CommerceBindingRow row, CancellationToken ct = default) =>
        LoadAndResolveAsync(row, new Shape(CommerceCredentialPurpose.Row), ct);

    public async Task<CommerceCredentialResolution> ResolveForTailAsync(CommerceBindingRow tail, CommerceParentRow parent, CommerceTailKind kind, CancellationToken ct = default)
    {
        // The parent is re-read, never trusted: a caller cannot turn new work into a "tail" by naming its own binding.
        if (parent is null || !CommerceTailParents.Allowed.TryGetValue(kind, out var tables))
            return Refused(CommerceCredentialRefusalCode.InvalidRequest, "A tail needs a known kind and its parent row.");
        if (!tables.Contains(parent.Table))
            return Refused(CommerceCredentialRefusalCode.TailKindNotAllowed, $"A {kind} tail cannot hang from a {parent.Table} row.");
        var parentKey = RecordKey(parent.Table, parent.RecordId);
        var stored = parentKey is null ? null : await _bindings.GetParentAsync(parent.Table, parentKey, ct);
        if (stored is null)
            return Refused(CommerceCredentialRefusalCode.TailParentMissing, "The tail row's parent does not exist; quarantine it.");
        if (CommerceBindingId.KeyOf(stored.BindingId) is not { } parentBinding || parentBinding != CommerceBindingId.KeyOf(tail.BindingId)
            || stored.SubProductId != tail.SubProductId || stored.Environment != tail.Environment)
            return Refused(CommerceCredentialRefusalCode.TailParentMismatch, "A tail row must carry its parent's binding, sub-product and environment.");
        if (!string.IsNullOrWhiteSpace(parent.ExpectedStripeId)
            && !string.Equals(parent.ExpectedStripeId.Trim(), stored.StripeObjectId?.Trim(), StringComparison.Ordinal))
            return Refused(CommerceCredentialRefusalCode.TailParentMismatch, "The caller's expected Stripe object id does not match the tail parent row.");
        var confinedParent = parent with { ExpectedStripeId = stored.StripeObjectId };
        return await LoadAndResolveAsync(tail, new Shape(CommerceCredentialPurpose.Tail, kind, confinedParent), ct);
    }

    public Task<CommerceCredentialResolution> ResolveNodeAsync(string environment, CommerceNodeCommand command, CancellationToken ct = default) =>
        Enum.IsDefined(command)
            ? NodeAsync(environment, forceProbe: false, ct)
            : Task.FromResult(Refused(CommerceCredentialRefusalCode.InvalidRequest, "A known node command is required."));

    /// <summary>Health probe only (<see cref="CommerceNodeKeyHealthProbe"/>): a fresh account check that bypasses the cache and the circuit gate.</summary>
    internal Task<CommerceCredentialResolution> ResolveNodeForHealthProbeAsync(string environment, CancellationToken ct) =>
        NodeAsync(environment, forceProbe: true, ct);

    private async Task<CommerceCredentialResolution> NodeAsync(string environment, bool forceProbe, CancellationToken ct)
    {
        if (!IsEnvironment(environment))
            return Refused(CommerceCredentialRefusalCode.InvalidRequest, "An environment (test|live) is required.");
        if (_configuration.Current is not { } options)
            return Refused(CommerceCredentialRefusalCode.Misconfigured, "Commerce node configuration is invalid; commerce is disabled.");
        var account = _brokerAccounts.BrokerAccountId(environment);
        if (account is null)
            return Refused(CommerceCredentialRefusalCode.BrokerAccountUnknown, "The broker account is not configured for this environment.");
        var slots = options.For(environment)!;
        if (string.IsNullOrEmpty(slots.RestrictedKey))
            return Refused(CommerceCredentialRefusalCode.KeyNotConfigured, $"{CommerceStripeNodeOptions.SectionName}:{environment}:RestrictedKey is not configured.");
        return await VerifiedContextAsync(options, CommerceStripeContext.NodeBindingId, CommerceModes.Broker, account, environment, slots.RestrictedKey,
            new Shape(CommerceCredentialPurpose.Node), forceProbe, ct);
    }

    public IReadOnlyList<string> BrokerWebhookSecrets(string environment, CommerceBrokerEndpoint endpoint)
    {
        if (_configuration.Current?.For(environment) is not { } slots) return [];
        var (current, previous) = endpoint switch
        {
            CommerceBrokerEndpoint.Account => (slots.AccountWebhookSecret, slots.AccountWebhookSecretPrevious),
            CommerceBrokerEndpoint.Connect => (slots.ConnectWebhookSecret, slots.ConnectWebhookSecretPrevious),
            _ => (string.Empty, string.Empty),
        };
        return new[] { current, previous }.Where(secret => secret.StartsWith("whsec_", StringComparison.Ordinal)).ToArray();
    }

    private async Task<CommerceCredentialResolution> LoadAndResolveAsync(CommerceBindingRow row, Shape shape, CancellationToken ct)
    {
        var key = CommerceBindingId.KeyOf(row.BindingId);
        if (key is null || string.IsNullOrWhiteSpace(row.SubProductId) || !IsEnvironment(row.Environment))
            return Refused(CommerceCredentialRefusalCode.InvalidRequest, "The row must name its binding, sub-product and environment (test|live).");
        var binding = await _bindings.GetAsync(key, ct);
        return binding is null
            ? Refused(CommerceCredentialRefusalCode.BindingNotFound, "The row's credential binding does not exist.")
            : await ResolveBindingAsync(binding, key, row, shape, ct);
    }

    private async Task<CommerceCredentialResolution> ResolveBindingAsync(
        CommerceCredentialBinding binding, string key, CommerceBindingRow row, Shape shape, CancellationToken ct)
    {
        if (binding.SubProductId != row.SubProductId || binding.Environment != row.Environment)
            return Refused(CommerceCredentialRefusalCode.BindingMismatch, "The binding does not belong to the row's sub-product and environment.");
        if (StateGate(binding.State, shape.Purpose) is { } stateRefusal) return CommerceCredentialResolution.Refused(stateRefusal);
        if (binding.Compromised)
            return Refused(CommerceCredentialRefusalCode.KeyCompromised, "The binding's key is marked compromised; refunds wait for new keys (O35a).");
        if (_configuration.Current is not { } options)
            return Refused(CommerceCredentialRefusalCode.Misconfigured, "Commerce node configuration is invalid; commerce is disabled.");

        var brokerAccount = _brokerAccounts.BrokerAccountId(binding.Environment);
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

        return await VerifiedContextAsync(options, CommerceBindingId.Canonical(key), binding.Mode, binding.StripeAccountId, binding.Environment, lookup.Key!,
            shape, forceProbe: false, ct);
    }

    private async Task<CommerceCredentialResolution> VerifiedContextAsync(CommerceStripeNodeOptions settings,
        string bindingId, string mode, string pinnedAccount, string environment, string key, Shape shape, bool forceProbe, CancellationToken ct)
    {
        // Environment-prefix guard, on every resolve: a test key never serves a live binding, and vice versa.
        if (!CommerceKeyPrefix.Matches(key, environment))
            return Refused(CommerceCredentialRefusalCode.KeyEnvironmentMismatch, $"The key for this binding is not a Stripe secret or restricted key for {environment} (sk_{environment}_ or rk_{environment}_).");

        // Open circuit: refuse, except one bounded recovery probe per cooldown (H1) or the health probe.
        var recovering = false;
        if (mode == CommerceModes.Broker && _breaker.IsOpen(environment))
        {
            if (!forceProbe && !_breaker.TryClaimRecoveryProbe(environment))
                return Refused(CommerceCredentialRefusalCode.CircuitOpen, "The commerce node circuit is open.");
            recovering = true;
        }

        var credentials = new StripeCredentials(settings.ApiBaseUrl, key, settings.EffectiveTimeout);
        if (recovering || forceProbe || !_accountChecks.IsVerified(bindingId, environment, pinnedAccount, key))
        {
            var probed = await _probe.AccountOfAsync(credentials, ct);
            switch (probed.Outcome)
            {
                case CommerceAccountProbeOutcome.Rejected:
                    if (mode == CommerceModes.Broker)
                    {
                        if (recovering) _breaker.RecordRecoveryFailure(environment);
                        else _breaker.ReportBrokerAuthFailure(environment);
                    }

                    return Refused(CommerceCredentialRefusalCode.CredentialsRejected, "Stripe rejected the binding's key.");
                case CommerceAccountProbeOutcome.PermissionDenied:
                    return Refused(CommerceCredentialRefusalCode.KeyLacksPermission, "The key lacks Account: read, needed for the account check (RUNBOOK §commerce-keys).");
                case CommerceAccountProbeOutcome.Unavailable:
                    return Refused(CommerceCredentialRefusalCode.StripeUnavailable, "Stripe could not confirm the key's account; retry later.");
            }

            // The account check: the key must belong to the account the binding pins.
            if (!string.Equals(probed.AccountId, pinnedAccount, StringComparison.Ordinal))
                return Refused(CommerceCredentialRefusalCode.AccountMismatch, "The key belongs to a different Stripe account than the binding pins.");
            _accountChecks.MarkVerified(bindingId, environment, pinnedAccount, key);
            if (mode == CommerceModes.Broker) _breaker.Close(environment);
        }

        return CommerceCredentialResolution.Of(new CommerceStripeContext(bindingId, mode, pinnedAccount, environment, credentials,
            shape.Purpose, shape.Kind, shape.Parent, _breaker, _accountChecks));
    }

    // State gating (§8.0, §8.9): active serves everything; draining/retiring serve tail rows only; the rest refuse.
    private static CommerceCredentialRefusal? StateGate(string state, CommerceCredentialPurpose purpose) => (state, purpose) switch
    {
        ("active", _) => null,
        ("draining" or "retiring", CommerceCredentialPurpose.Tail) => null,
        ("draining" or "retiring", _) => new(CommerceCredentialRefusalCode.BindingNotActive,
            "The binding is draining; it takes no new orders, sessions, lots or payees."),
        ("revoked", _) => new(CommerceCredentialRefusalCode.BindingRevoked, "The binding is revoked."),
        _ => new(CommerceCredentialRefusalCode.BindingNotActive, "The binding is not active."),
    };

    private static string? RecordKey(string table, string? recordId)
    {
        if (string.IsNullOrWhiteSpace(recordId)) return null;
        var key = recordId.StartsWith(table + ":", StringComparison.Ordinal) ? recordId[(table.Length + 1)..] : recordId;
        key = key.Trim('⟨', '⟩', '`');
        return key.Length == 0 || key.Contains(':') ? null : key;
    }

    private static bool IsEnvironment(string? environment) => environment is CommerceEnvironments.Test or CommerceEnvironments.Live;

    private static CommerceCredentialResolution Refused(CommerceCredentialRefusalCode code, string message) =>
        CommerceCredentialResolution.Refused(code, message);
}
