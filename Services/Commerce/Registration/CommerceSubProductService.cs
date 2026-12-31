// SPDX-License-Identifier: UNLICENSED

using System.Text.Json;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Funds;
using AZOA.WebAPI.Services.Commerce.Holons;
using AZOA.WebAPI.Services.Commerce.Ledger;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;

namespace AZOA.WebAPI.Services.Commerce.Registration;

public sealed record RegisterBrokerSubProductRequest(
    string SubProductId,
    string Environment,
    string? IdentityTenantId = null,
    string? PlatformId = null,
    IReadOnlyList<string>? EnabledRails = null,
    string? StatementDescriptorSuffix = null,
    int SellerFeeBps = 800,
    int AffiliateCommissionBps = 0,
    string? WebhookUrl = null,
    IReadOnlyList<string>? AllowedReturnOrigins = null);

public sealed record RegisterBrokerSubProductResponse(
    string SubProductId,
    string Environment,
    string State,
    string BindingId,
    string StripeAccountId,
    long PolicyVersion,
    string? PlatformId,
    IReadOnlyList<string> EnabledRails,
    string? StatementDescriptorSuffix,
    int SellerFeeBps,
    int AffiliateCommissionBps,
    string? WebhookUrl = null,
    IReadOnlyList<string>? AllowedReturnOrigins = null);

public sealed record SubProductCapabilitiesInfo(
    string? PlatformId,
    IReadOnlyList<string> EnabledRails,
    string? StatementDescriptorSuffix,
    string? WebhookUrl = null,
    IReadOnlyList<string>? AllowedReturnOrigins = null);

public sealed record CommercePolicyRulesInfo(
    int SellerFeeBps,
    int AffiliateCommissionBps);

/// <summary>Registers broker-mode commerce sub-products with state, binding, policy v1, and tenant funds.</summary>
public sealed class CommerceSubProductService(
    ICommerceMoneyStore store,
    ICommerceCredentialResolver resolver,
    TenantFundsService fundsService,
    TimeProvider? clock = null,
    ICommerceHolonProjector? holonProjector = null,
    ILogger<CommerceSubProductService>? logger = null)
{
    private const int MaxStateCasAttempts = 5;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<AZOAResult<RegisterBrokerSubProductResponse>> RegisterBrokerSubProductAsync(
        RegisterBrokerSubProductRequest request,
        string operatorActor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SubProductId))
            return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode("SubProductId is required.", AzoaErrorCodes.InvalidRequest);

        var subProductId = request.SubProductId.Trim();
        var env = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        var suffix = string.IsNullOrWhiteSpace(request.StatementDescriptorSuffix)
            ? null
            : request.StatementDescriptorSuffix.Trim();
        if (suffix is not null && suffix.Length > 10)
            return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode("StatementDescriptorSuffix must be 10 characters or fewer.", AzoaErrorCodes.InvalidRequest);

        if (request.SellerFeeBps is < 0 or > 10_000)
            return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode("SellerFeeBps must be between 0 and 10000.", AzoaErrorCodes.InvalidRequest);
        if (request.AffiliateCommissionBps is < 0 or > 10_000)
            return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode("AffiliateCommissionBps must be between 0 and 10000.", AzoaErrorCodes.InvalidRequest);

        string? normalizedWebhookUrl = null;
        if (request.WebhookUrl is not null)
        {
            var trimmedUrl = request.WebhookUrl.Trim();
            if (trimmedUrl.Length > 0)
            {
                if (!IsValidHttpsWebhookUrl(trimmedUrl))
                {
                    return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode(
                        "WebhookUrl must be a valid HTTPS absolute URL without credentials or fragments (max 2048 chars).",
                        AzoaErrorCodes.InvalidRequest);
                }
                normalizedWebhookUrl = trimmedUrl;
            }
        }

        string[]? normalizedAllowedOrigins = null;
        if (request.AllowedReturnOrigins is not null)
        {
            var origins = new List<string>(request.AllowedReturnOrigins.Count);
            foreach (var rawOrigin in request.AllowedReturnOrigins)
            {
                if (string.IsNullOrWhiteSpace(rawOrigin))
                    continue;
                if (!TryNormalizeOrigin(rawOrigin.Trim(), out var origin))
                {
                    return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode(
                        $"AllowedReturnOrigins entry '{rawOrigin}' is not a valid HTTPS (or loopback HTTP) origin.",
                        AzoaErrorCodes.InvalidRequest);
                }
                if (!origins.Contains(origin, StringComparer.OrdinalIgnoreCase))
                    origins.Add(origin);
            }
            normalizedAllowedOrigins = origins.ToArray();
        }

        // Refuse registration early if the sub-product is frozen, offboarding, or offboarded.
        var precheckState = await store.GetSubProductAsync(subProductId, ct);
        if (precheckState is not null && IsDisallowedRegistrationState(precheckState.State))
        {
            return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode(
                $"Sub-product '{subProductId}' cannot be registered while in state '{precheckState.State}'.",
                AzoaErrorCodes.Conflict);
        }

        // Fail closed if the node broker account is not configured for this environment.
        var nodeResolution = await resolver.ResolveNodeAsync(env, CommerceNodeCommand.BalanceCheck, ct);
        if (!nodeResolution.Resolved)
        {
            return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode(
                $"Broker node account is not available for '{env}': {nodeResolution.Refusal?.Message}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var brokerAccountId = nodeResolution.Context!.StripeAccountId;
        var enabledRails = request.EnabledRails is { Count: > 0 }
            ? request.EnabledRails.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).Distinct(StringComparer.Ordinal).ToArray()
            : ["fiat_commerce"];
        var platformId = string.IsNullOrWhiteSpace(request.PlatformId) ? null : request.PlatformId.Trim();
        var now = _clock.GetUtcNow();

        var existingBindings = await store.ListBindingsBySubProductAsync(subProductId, ct);
        var activeBinding = existingBindings.FirstOrDefault(b =>
            string.Equals(b.Environment, env, StringComparison.Ordinal)
            && string.Equals(b.State, "active", StringComparison.Ordinal));

        CommerceCredentialBinding binding;
        if (activeBinding is not null)
        {
            if (!string.Equals(activeBinding.Mode, CommerceModes.Broker, StringComparison.Ordinal))
            {
                return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode(
                    "Sub-product already has a non-broker active binding in this environment.",
                    AzoaErrorCodes.Conflict);
            }
            binding = activeBinding;
        }
        else
        {
            var prevBindingHash = existingBindings
                .Where(b => string.Equals(b.Environment, env, StringComparison.Ordinal))
                .OrderByDescending(b => b.CreatedAt)
                .FirstOrDefault()?.Hash;
            var bindingKey = CommerceHashChain.NewKey();
            var payload = $"{subProductId}|{env}|{CommerceModes.Broker}|{brokerAccountId}|active|{operatorActor}|{now:O}";
            binding = new CommerceCredentialBinding
            {
                Id = bindingKey,
                SubProductId = subProductId,
                Environment = env,
                Mode = CommerceModes.Broker,
                StripeAccountId = brokerAccountId,
                State = "active",
                Compromised = false,
                Version = 0,
                PrevHash = prevBindingHash,
                Hash = CommerceHashChain.Compute(prevBindingHash, payload),
                CreatedAt = now,
                UpdatedAt = now,
            };
            try
            {
                await store.CreateBindingAsync(binding, ct);
            }
            catch (SurrealStatementException ex) when (SurrealIdempotencyLedger.IsUniqueViolation(ex.Message))
            {
                var reloadedBindings = await store.ListBindingsBySubProductAsync(subProductId, ct);
                var winner = reloadedBindings.FirstOrDefault(b =>
                    string.Equals(b.Environment, env, StringComparison.Ordinal)
                    && string.Equals(b.State, "active", StringComparison.Ordinal));
                if (winner is null)
                    throw;
                if (!string.Equals(winner.Mode, CommerceModes.Broker, StringComparison.Ordinal))
                {
                    return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode(
                        "Sub-product already has a non-broker active binding in this environment.",
                        AzoaErrorCodes.Conflict);
                }
                binding = winner;
            }
        }

        var existingPolicy = await store.GetPolicyVersionAsync(subProductId, 1, ct);
        if (existingPolicy is null)
        {
            var rulesElement = JsonSerializer.SerializeToElement(new
            {
                sellerFeeBps = request.SellerFeeBps,
                affiliateCommissionBps = request.AffiliateCommissionBps,
            });
            var policyPayload = $"{subProductId}|1|{rulesElement.GetRawText()}";
            try
            {
                await store.CreatePolicyAsync(new CommercePolicy
                {
                    Id = CommerceHashChain.NewKey(),
                    SubProductId = subProductId,
                    PolicyVersion = 1,
                    Body = rulesElement,
                    PrevHash = null,
                    Hash = CommerceHashChain.Compute(null, policyPayload),
                    CreatedAt = now,
                }, ct);
            }
            catch (SurrealStatementException ex) when (SurrealIdempotencyLedger.IsUniqueViolation(ex.Message))
            {
                existingPolicy = await store.GetPolicyVersionAsync(subProductId, 1, ct);
                if (existingPolicy is null)
                    throw;
            }
        }

        var deterministicStateKey = CommerceHashChain.HashPayload($"sub_product:{subProductId}");
        SubProductState? savedState = null;
        string? effectiveWebhookUrl = null;
        IReadOnlyList<string>? effectiveAllowedOrigins = null;

        for (var attempt = 1; attempt <= MaxStateCasAttempts; attempt++)
        {
            var existingState = await store.GetSubProductAsync(subProductId, ct);
            if (existingState is not null && IsDisallowedRegistrationState(existingState.State))
            {
                return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode(
                    $"Sub-product '{subProductId}' cannot be registered while in state '{existingState.State}'.",
                    AzoaErrorCodes.Conflict);
            }

            var existingCaps = ReadCapabilities(existingState);
            effectiveWebhookUrl = request.WebhookUrl is not null ? normalizedWebhookUrl : existingCaps.WebhookUrl;
            effectiveAllowedOrigins = request.AllowedReturnOrigins is not null
                ? normalizedAllowedOrigins
                : existingCaps.AllowedReturnOrigins;

            var capabilitiesElement = JsonSerializer.SerializeToElement(new
            {
                platformId = platformId ?? existingCaps.PlatformId,
                enabledRails,
                statementDescriptorSuffix = suffix ?? existingCaps.StatementDescriptorSuffix,
                webhookUrl = effectiveWebhookUrl,
                allowedReturnOrigins = effectiveAllowedOrigins,
            });

            if (existingState is null)
            {
                var createdRow = new SubProductState
                {
                    Id = deterministicStateKey,
                    SubProductId = subProductId,
                    State = env,
                    ActivePolicyVersion = 1,
                    IdentityTenantId = string.IsNullOrWhiteSpace(request.IdentityTenantId)
                        ? null
                        : request.IdentityTenantId.Trim(),
                    Capabilities = capabilitiesElement,
                    Circuit = "closed",
                    Version = 0,
                    UpdatedAt = now,
                };
                if (await store.TryCreateSubProductAsync(createdRow, ct))
                {
                    savedState = createdRow;
                    break;
                }
            }
            else
            {
                // Never downgrade a live sub-product back to test.
                var nextState = string.Equals(existingState.State, CommerceEnvironments.Live, StringComparison.Ordinal)
                    && string.Equals(env, CommerceEnvironments.Test, StringComparison.Ordinal)
                    ? CommerceEnvironments.Live
                    : env;

                var updatedRow = new SubProductState
                {
                    Id = existingState.Id,
                    SubProductId = subProductId,
                    State = nextState,
                    ActivePolicyVersion = existingState.ActivePolicyVersion ?? 1,
                    IdentityTenantId = string.IsNullOrWhiteSpace(request.IdentityTenantId)
                        ? existingState.IdentityTenantId
                        : request.IdentityTenantId.Trim(),
                    Capabilities = capabilitiesElement,
                    Switches = existingState.Switches,
                    Circuit = existingState.Circuit,
                    Version = existingState.Version + 1,
                    UpdatedAt = now,
                };
                if (await store.TryUpdateSubProductAsync(updatedRow, existingState.Version, ct))
                {
                    savedState = updatedRow;
                    break;
                }
            }
        }

        if (savedState is null)
        {
            return AZOAResult<RegisterBrokerSubProductResponse>.FailureWithCode(
                $"Concurrent update prevented registration of sub-product '{subProductId}'; retry.",
                AzoaErrorCodes.Conflict);
        }

        var canonicalBindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, binding.Id);
        await fundsService.EnsureInitializedAsync(subProductId, env, canonicalBindingId, ct);

        var finalCaps = ReadCapabilities(savedState);
        await TryProjectBrokerAndSubProductAsync(
            brokerAccountId, subProductId, env, savedState, finalCaps.StatementDescriptorSuffix, ct);

        var policyRules = ReadPolicyRules(existingPolicy ?? await store.GetPolicyVersionAsync(subProductId, 1, ct));
        return AZOAResult<RegisterBrokerSubProductResponse>.Success(new RegisterBrokerSubProductResponse(
            subProductId,
            env,
            savedState.State,
            canonicalBindingId,
            brokerAccountId,
            savedState.ActivePolicyVersion ?? 1,
            finalCaps.PlatformId,
            enabledRails,
            finalCaps.StatementDescriptorSuffix,
            policyRules.SellerFeeBps,
            policyRules.AffiliateCommissionBps,
            effectiveWebhookUrl,
            effectiveAllowedOrigins));
    }

    public static SubProductCapabilitiesInfo ReadCapabilities(SubProductState? state)
    {
        if (state?.Capabilities is not { ValueKind: JsonValueKind.Object } caps)
            return new SubProductCapabilitiesInfo(null, [], null);

        string? platformId = caps.TryGetProperty("platformId", out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;
        string? suffix = caps.TryGetProperty("statementDescriptorSuffix", out var s) && s.ValueKind == JsonValueKind.String
            ? s.GetString()
            : null;
        string? webhookUrl = caps.TryGetProperty("webhookUrl", out var w) && w.ValueKind == JsonValueKind.String
            ? w.GetString()
            : null;
        var rails = new List<string>();
        if (caps.TryGetProperty("enabledRails", out var r) && r.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in r.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } rail)
                    rails.Add(rail);
            }
        }
        IReadOnlyList<string>? allowedOrigins = null;
        if (caps.TryGetProperty("allowedReturnOrigins", out var o) && o.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var item in o.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } origin)
                    list.Add(origin);
            }
            allowedOrigins = list;
        }
        return new SubProductCapabilitiesInfo(platformId, rails, suffix, webhookUrl, allowedOrigins);
    }

    public static CommercePolicyRulesInfo ReadPolicyRules(CommercePolicy? policy)
    {
        if (policy?.Body is not { ValueKind: JsonValueKind.Object } body)
            return new CommercePolicyRulesInfo(800, 0);

        var sellerFeeBps = body.TryGetProperty("sellerFeeBps", out var sf) && sf.TryGetInt32(out var sfVal) ? sfVal : 800;
        var affiliateBps = body.TryGetProperty("affiliateCommissionBps", out var af) && af.TryGetInt32(out var afVal) ? afVal : 0;
        return new CommercePolicyRulesInfo(sellerFeeBps, affiliateBps);
    }

    private async Task TryProjectBrokerAndSubProductAsync(
        string brokerAccountId,
        string subProductId,
        string env,
        SubProductState savedState,
        string? descriptorSuffix,
        CancellationToken ct)
    {
        if (holonProjector is null)
            return;

        try
        {
            await holonProjector.ProjectBrokerAsync(new CommerceBrokerProjection(
                BrokerId: brokerAccountId,
                Environment: env,
                StripeAccountId: brokerAccountId), ct);

            await holonProjector.ProjectSubProductAsync(new CommerceSubProductProjection(
                BrokerId: brokerAccountId,
                SubProductId: subProductId,
                Environment: env,
                LifecycleState: savedState.State,
                IdentityTenantId: savedState.IdentityTenantId,
                StatementDescriptorSuffix: descriptorSuffix), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Failed to project broker/sub-product holon for {SubProductId}: {ErrorType}", subProductId, ex.GetType().Name);
        }
    }

    private static bool IsDisallowedRegistrationState(string state)
        => state is "frozen" or "offboarding" or "offboarded";

    private static bool IsValidHttpsWebhookUrl(string url)
    {
        if (url.Length > 2048 || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Fragment);
    }

    public static bool TryNormalizeOrigin(string urlOrOrigin, out string origin)
    {
        origin = string.Empty;
        if (!Uri.TryCreate(urlOrOrigin, UriKind.Absolute, out var uri))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isLoopbackHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback;
        if (!isHttps && !isLoopbackHttp)
            return false;
        origin = uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        return origin.Length > 0;
    }
}
