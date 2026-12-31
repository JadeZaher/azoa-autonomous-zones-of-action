// SPDX-License-Identifier: UNLICENSED

using System.Text.Json;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Holons;

namespace AZOA.WebAPI.Services.Commerce.Payees;

/// <summary>Request body for inviting a seller, affiliate, or partner payee on a sub-product.</summary>
public sealed record CommercePayeeInviteRequest(string Subject, string Kind, string Environment);

/// <summary>
/// Partner-safe payee projection (O37): exposes status and readiness only, never an onboarding link URL,
/// connected account id, Stripe account id, or raw provider requirements.
/// </summary>
public sealed record CommercePayeePartnerView(
    string PayeeId,
    string SubProductId,
    string Environment,
    string Subject,
    string Kind,
    string Status,
    bool ReadyToReceive,
    string ReadinessReason,
    string? ClaimToken = null);

/// <summary>Optional request body for accepting a payee invitation with a signed claim token.</summary>
public sealed record AcceptCommercePayeeRequest(string? ClaimToken = null);

/// <summary>Response returned to the account holder after accepting a payee invitation.</summary>
public sealed record CommercePayeeAcceptView(
    string PayeeId,
    string Status,
    bool ReadyToReceive,
    string ReadinessReason);

/// <summary>Request body for generating a first-party hosted onboarding link.</summary>
public sealed record CommercePayeeOnboardingLinkRequest(string RefreshUrl, string ReturnUrl);

/// <summary>One-time hosted onboarding link returned exclusively to the first-party account holder.</summary>
public sealed record CommercePayeeOnboardingLinkView(string Url, DateTimeOffset? ExpiresAt);

/// <summary>Application service for partner payee invitations and first-party payee acceptance/onboarding.</summary>
public sealed class CommercePayeeService(
    ICommercePayeeStore store,
    ICommerceCredentialResolver resolver,
    ICommerceStripeClient stripeClient,
    CommercePayeeReadiness readiness,
    CommercePayeeClaimToken claimTokens,
    TimeProvider? clock = null,
    ICommerceHolonProjector? holonProjector = null,
    ILogger<CommercePayeeService>? logger = null)
{
    public const string AccountHolderRequiredCode = "account_holder_required";

    private const int MaxRedirectUrlLength = 2048;
    private static readonly TimeSpan ClaimTokenLifetime = TimeSpan.FromMinutes(30);
    private static readonly HashSet<string> AllowedKinds = new(StringComparer.Ordinal) { "seller", "affiliate", "partner" };
    private static readonly HashSet<string> AllowedEnvironments = new(StringComparer.Ordinal) { "test", "live" };

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public Task<SubProductState?> GetSubProductStateAsync(string subProductId, CancellationToken ct = default)
        => store.GetSubProductStateAsync(subProductId, ct);

    public async Task<AZOAResult<CommercePayeePartnerView>> InviteAsync(
        string subProductId, CommercePayeeInviteRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("A sub-product id is required.", AzoaErrorCodes.InvalidRequest);

        if (request is null || string.IsNullOrWhiteSpace(request.Subject))
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("A payee subject is required.", AzoaErrorCodes.InvalidRequest);

        var normalizedSubProductId = subProductId.Trim();
        var subject = request.Subject.Trim();
        var kind = request.Kind?.Trim().ToLowerInvariant() ?? string.Empty;
        var environment = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;

        if (!AllowedKinds.Contains(kind))
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("Payee kind must be seller, affiliate, or partner.", AzoaErrorCodes.InvalidRequest);

        if (!AllowedEnvironments.Contains(environment))
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("Environment must be test or live.", AzoaErrorCodes.InvalidRequest);

        var (_, lifecycleRefusal) = await CheckSubProductLifecycleAsync<CommercePayeePartnerView>(normalizedSubProductId, ct);
        if (lifecycleRefusal is not null)
            return lifecycleRefusal;

        var resolution = await resolver.ResolveForNewWorkAsync(normalizedSubProductId, environment, ct);
        if (!resolution.Resolved)
            return MapRefusal<CommercePayeePartnerView>(resolution.Refusal!);

        var bindingKey = CommerceBindingId.KeyOf(resolution.Context!.BindingId) ?? resolution.Context.BindingId;
        var canonicalBindingId = CommerceBindingId.Canonical(bindingKey);
        var payeeKey = CommercePayeeId.DeterministicPayeeKey(bindingKey, subject, kind);

        // O37 & rev 5.1: partner invites always start invited with no connected account attached,
        // even when the subject already has a connected account on the broker platform account.
        var candidate = new CommercePayee
        {
            Id = payeeKey,
            SubProductId = normalizedSubProductId,
            Environment = environment,
            BindingId = canonicalBindingId,
            Subject = subject,
            Kind = kind,
            ConnectedAccountId = null,
            Status = "invited",
            AcceptedAt = null,
            Version = 0,
            CreatedAt = _clock.GetUtcNow(),
        };

        var created = await store.TryCreatePayeeAsync(candidate, ct);
        var payee = created
            ? candidate
            : await store.FindPayeeByBindingSubjectKindAsync(canonicalBindingId, subject, kind, ct);

        if (payee is null)
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("Payee could not be persisted or reloaded.", AzoaErrorCodes.Conflict);

        var eligibility = await readiness.IsEligibleForPayoutAsync(payee.Id, ct);
        await TryProjectPayeeAsync(
            payee,
            resolution.Context!.StripeAccountId,
            payee.Status,
            payee.ConnectedAccountId,
            hangUnderSubProduct: string.Equals(resolution.Context.Mode, CommerceModes.OwnKeys, StringComparison.Ordinal),
            ct);

        string? claimToken = null;
        if (string.Equals(payee.Status, "invited", StringComparison.Ordinal))
        {
            claimToken = claimTokens.Issue(
                payee.Id,
                payee.SubProductId,
                payee.BindingId,
                payee.Subject,
                _clock.GetUtcNow().Add(ClaimTokenLifetime));
        }

        return AZOAResult<CommercePayeePartnerView>.Success(ToPartnerView(payee, eligibility, claimToken), "Success");
    }

    public async Task<AZOAResult<CommercePayeePartnerView>> GetPartnerViewBySubjectAsync(
        string subProductId, string subject, string kind, string environment, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("A sub-product id is required.", AzoaErrorCodes.InvalidRequest);

        if (string.IsNullOrWhiteSpace(subject))
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("A payee subject is required.", AzoaErrorCodes.InvalidRequest);

        var normalizedSubProductId = subProductId.Trim();
        var normalizedSubject = subject.Trim();
        var normalizedKind = kind?.Trim().ToLowerInvariant() ?? string.Empty;
        var normalizedEnvironment = environment?.Trim().ToLowerInvariant() ?? string.Empty;

        if (!AllowedKinds.Contains(normalizedKind))
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("Payee kind must be seller, affiliate, or partner.", AzoaErrorCodes.InvalidRequest);

        if (!AllowedEnvironments.Contains(normalizedEnvironment))
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("Environment must be test or live.", AzoaErrorCodes.InvalidRequest);

        var resolution = await resolver.ResolveForNewWorkAsync(normalizedSubProductId, normalizedEnvironment, ct);
        if (!resolution.Resolved)
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("Payee not found.", AzoaErrorCodes.NotFound);

        var bindingKey = CommerceBindingId.KeyOf(resolution.Context!.BindingId) ?? resolution.Context.BindingId;
        var canonicalBindingId = CommerceBindingId.Canonical(bindingKey);

        var payee = await store.FindPayeeByBindingSubjectKindAsync(canonicalBindingId, normalizedSubject, normalizedKind, ct);
        if (payee is null || !string.Equals(payee.SubProductId, normalizedSubProductId, StringComparison.Ordinal))
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("Payee not found.", AzoaErrorCodes.NotFound);

        var eligibility = await readiness.IsEligibleForPayoutAsync(payee.Id, ct);
        return AZOAResult<CommercePayeePartnerView>.Success(ToPartnerView(payee, eligibility), "Success");
    }

    public async Task<AZOAResult<CommercePayeePartnerView>> GetPartnerViewAsync(
        string subProductId, string payeeId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subProductId) || string.IsNullOrWhiteSpace(payeeId))
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("Payee not found.", AzoaErrorCodes.NotFound);

        var payee = await store.GetPayeeAsync(payeeId, ct);
        if (payee is null || !string.Equals(payee.SubProductId, subProductId.Trim(), StringComparison.Ordinal))
            return AZOAResult<CommercePayeePartnerView>.FailureWithCode("Payee not found.", AzoaErrorCodes.NotFound);

        var eligibility = await readiness.IsEligibleForPayoutAsync(payee.Id, ct);
        string? claimToken = null;
        if (string.Equals(payee.Status, "invited", StringComparison.Ordinal))
        {
            claimToken = claimTokens.Issue(
                payee.Id,
                payee.SubProductId,
                payee.BindingId,
                payee.Subject,
                _clock.GetUtcNow().Add(ClaimTokenLifetime));
        }

        return AZOAResult<CommercePayeePartnerView>.Success(ToPartnerView(payee, eligibility, claimToken), "Success");
    }

    public async Task<AZOAResult<CommercePayeeAcceptView>> AcceptAsync(
        string payeeId,
        string callerUserId,
        bool isApiKey,
        bool isDelegated,
        CancellationToken ct = default,
        string? claimToken = null)
    {
        if (isApiKey || isDelegated)
            return AZOAResult<CommercePayeeAcceptView>.FailureWithCode(
                "Only the account holder may accept a payee invitation.", AccountHolderRequiredCode);

        var payee = await store.GetPayeeAsync(payeeId, ct);
        if (payee is null)
            return AZOAResult<CommercePayeeAcceptView>.FailureWithCode("Payee not found.", AzoaErrorCodes.NotFound);

        var now = _clock.GetUtcNow();
        var authorizedBySubject = SubjectMatches(callerUserId, payee.Subject);
        if (string.Equals(payee.Status, "active", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(payee.ConnectedAccountId))
        {
            var existingAccount = await store.GetConnectedAccountAsync(payee.ConnectedAccountId, ct);
            var authorizedByExistingAccount = existingAccount is not null
                && SubjectMatches(callerUserId, existingAccount.Subject);
            if (!authorizedBySubject && !authorizedByExistingAccount)
                return AZOAResult<CommercePayeeAcceptView>.FailureWithCode(
                    "Only the account holder may accept a payee invitation.", AccountHolderRequiredCode);

            var (_, activeLifecycleRefusal) = await CheckSubProductLifecycleAsync<CommercePayeeAcceptView>(payee.SubProductId, ct);
            if (activeLifecycleRefusal is not null)
                return activeLifecycleRefusal;

            var existingEligibility = await readiness.IsEligibleForPayoutAsync(payee.Id, ct);
            return AZOAResult<CommercePayeeAcceptView>.Success(
                new CommercePayeeAcceptView(
                    CommercePayeeId.PayeeKeyOf(payee.Id) ?? payee.Id,
                    payee.Status,
                    existingEligibility.ReadyToReceive,
                    existingEligibility.Reason),
                "Success");
        }

        var authorizedByClaim = !string.IsNullOrWhiteSpace(claimToken)
            && claimTokens.Validate(claimToken, payee.Id, payee.SubProductId, payee.BindingId, payee.Subject, now);
        if (!authorizedBySubject && !authorizedByClaim)
            return AZOAResult<CommercePayeeAcceptView>.FailureWithCode(
                "Only the account holder may accept a payee invitation.", AccountHolderRequiredCode);

        var (_, lifecycleRefusal) = await CheckSubProductLifecycleAsync<CommercePayeeAcceptView>(payee.SubProductId, ct);
        if (lifecycleRefusal is not null)
            return lifecycleRefusal;

        if (!string.Equals(payee.Status, "invited", StringComparison.Ordinal))
            return AZOAResult<CommercePayeeAcceptView>.FailureWithCode(
                $"Payee in status '{payee.Status}' cannot be accepted.", AzoaErrorCodes.Conflict);

        var rowResolution = await resolver.ResolveForRowAsync(
            new CommerceBindingRow(payee.BindingId, payee.SubProductId, payee.Environment), ct);
        if (!rowResolution.Resolved)
            return MapRefusal<CommercePayeeAcceptView>(rowResolution.Refusal!);

        var rowContext = rowResolution.Context!;
        var platformAccountId = rowContext.StripeAccountId;
        var accountSubject = NormalizeAccountSubject(callerUserId);

        var account = await store.FindConnectedAccountBySubjectAsync(payee.Environment, platformAccountId, accountSubject, ct);
        if (account is null)
        {
            var createContext = rowContext;
            if (!createContext.Permits(CommerceStripeOperation.CreateConnectedAccount))
            {
                var newWorkResolution = await resolver.ResolveForNewWorkAsync(payee.SubProductId, payee.Environment, ct);
                if (!newWorkResolution.Resolved)
                    return MapRefusal<CommercePayeeAcceptView>(newWorkResolution.Refusal!);

                var expectedBindingKey = CommerceBindingId.KeyOf(payee.BindingId);
                var actualBindingKey = CommerceBindingId.KeyOf(newWorkResolution.Context!.BindingId);
                if (!string.Equals(expectedBindingKey, actualBindingKey, StringComparison.Ordinal)
                    || !string.Equals(platformAccountId, newWorkResolution.Context.StripeAccountId, StringComparison.Ordinal))
                {
                    return AZOAResult<CommercePayeeAcceptView>.FailureWithCode(
                        "The active binding no longer matches this payee's binding.", AzoaErrorCodes.Conflict);
                }

                createContext = newWorkResolution.Context;
            }

            var accountKey = CommercePayeeId.DeterministicConnectedAccountKey(payee.Environment, platformAccountId, accountSubject);
            var claimId = accountKey[..Math.Min(24, accountKey.Length)];
            var idempotencyKey = $"azoa-cx-acct-v2-{claimId}";

            var createdCall = await stripeClient.CreateConnectedAccountAsync(
                createContext,
                new CommerceAccountRequest(claimId, accountSubject, "US", idempotencyKey),
                ct);
            if (!createdCall.Succeeded || createdCall.Outcome?.Value is null)
            {
                var message = createdCall.Refusal?.Message ?? "Failed to create connected payout account.";
                return AZOAResult<CommercePayeeAcceptView>.FailureWithCode(message, AzoaErrorCodes.DependencyUnavailable);
            }

            var newAccount = new CommerceConnectedAccount
            {
                Id = accountKey,
                Environment = payee.Environment,
                PlatformAccountId = platformAccountId,
                StripeAccountId = createdCall.Outcome.Value.AccountId,
                Subject = accountSubject,
                IdentityStatus = "pending",
                CapabilityStatus = createdCall.Outcome.Value.TransfersActive
                    ? CommercePayeeReadiness.CapabilityActive
                    : CommercePayeeReadiness.CapabilityInactive,
                Hold = false,
                Version = 0,
                CreatedAt = now,
            };

            var inserted = await store.TryCreateConnectedAccountAsync(newAccount, ct);
            account = inserted
                ? newAccount
                : await store.FindConnectedAccountBySubjectAsync(payee.Environment, platformAccountId, accountSubject, ct);

            if (account is null)
                return AZOAResult<CommercePayeeAcceptView>.FailureWithCode(
                    "Connected account could not be persisted or reloaded.", AzoaErrorCodes.Conflict);
        }

        var canonicalAccountId = CommercePayeeId.CanonicalConnectedAccount(
            CommercePayeeId.ConnectedAccountKeyOf(account.Id) ?? account.Id);
        var activated = await store.ActivatePayeeAsync(payee.Id, canonicalAccountId, now, ct);

        if (!activated)
        {
            var latest = await store.GetPayeeAsync(payee.Id, ct);
            if (latest is null
                || !string.Equals(latest.Status, "active", StringComparison.Ordinal)
                || !string.Equals(latest.ConnectedAccountId, canonicalAccountId, StringComparison.Ordinal))
            {
                return AZOAResult<CommercePayeeAcceptView>.FailureWithCode(
                    "Payee could not be activated.", AzoaErrorCodes.Conflict);
            }
        }

        var eligibility = await readiness.IsEligibleForPayoutAsync(payee.Id, ct);
        await TryProjectPayeeAsync(
            payee,
            rowContext.StripeAccountId,
            eligibility.Status,
            canonicalAccountId,
            hangUnderSubProduct: string.Equals(rowContext.Mode, CommerceModes.OwnKeys, StringComparison.Ordinal),
            ct);

        return AZOAResult<CommercePayeeAcceptView>.Success(
            new CommercePayeeAcceptView(
                CommercePayeeId.PayeeKeyOf(payee.Id) ?? payee.Id,
                eligibility.Status,
                eligibility.ReadyToReceive,
                eligibility.Reason),
            "Success");
    }

    public async Task<AZOAResult<CommercePayeeOnboardingLinkView>> CreateOnboardingLinkAsync(
        string payeeId,
        string callerUserId,
        bool isApiKey,
        bool isDelegated,
        CommercePayeeOnboardingLinkRequest request,
        CancellationToken ct = default)
    {
        if (isApiKey || isDelegated)
            return AZOAResult<CommercePayeeOnboardingLinkView>.FailureWithCode(
                "Only the account holder may request an onboarding link.", AccountHolderRequiredCode);

        if (request is null || !IsAllowedRedirectUrl(request.RefreshUrl) || !IsAllowedRedirectUrl(request.ReturnUrl))
            return AZOAResult<CommercePayeeOnboardingLinkView>.FailureWithCode(
                "RefreshUrl and ReturnUrl must be valid HTTPS URLs (or HTTP loopback URLs for local development).",
                AzoaErrorCodes.InvalidRequest);

        var payee = await store.GetPayeeAsync(payeeId, ct);
        if (payee is null)
            return AZOAResult<CommercePayeeOnboardingLinkView>.FailureWithCode("Payee not found.", AzoaErrorCodes.NotFound);

        var account = !string.IsNullOrWhiteSpace(payee.ConnectedAccountId)
            ? await store.GetConnectedAccountAsync(payee.ConnectedAccountId, ct)
            : null;

        var authorized = SubjectMatches(callerUserId, payee.Subject)
            || (account is not null && SubjectMatches(callerUserId, account.Subject));
        if (!authorized)
            return AZOAResult<CommercePayeeOnboardingLinkView>.FailureWithCode(
                "Only the account holder may request an onboarding link.", AccountHolderRequiredCode);

        var (subProduct, lifecycleRefusal) = await CheckSubProductLifecycleAsync<CommercePayeeOnboardingLinkView>(payee.SubProductId, ct);
        if (lifecycleRefusal is not null)
            return lifecycleRefusal;

        if (!string.Equals(payee.Status, "active", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(payee.ConnectedAccountId))
            return AZOAResult<CommercePayeeOnboardingLinkView>.FailureWithCode(
                "Payee must be accepted and active before creating an onboarding link.", AzoaErrorCodes.Conflict);

        if (account is null)
            return AZOAResult<CommercePayeeOnboardingLinkView>.FailureWithCode("Connected account not found.", AzoaErrorCodes.NotFound);

        var allowedOrigins = ReadAllowedReturnOrigins(subProduct?.Capabilities);
        if (allowedOrigins.Count > 0
            && (!MatchesAllowedOrigin(request.RefreshUrl, allowedOrigins)
                || !MatchesAllowedOrigin(request.ReturnUrl, allowedOrigins)))
        {
            return AZOAResult<CommercePayeeOnboardingLinkView>.FailureWithCode(
                "RefreshUrl and ReturnUrl origins are not allowed for this sub-product.",
                AzoaErrorCodes.InvalidRequest);
        }

        var resolution = await resolver.ResolveForRowAsync(
            new CommerceBindingRow(payee.BindingId, payee.SubProductId, payee.Environment), ct);
        if (!resolution.Resolved)
            return MapRefusal<CommercePayeeOnboardingLinkView>(resolution.Refusal!);

        var linkCall = await stripeClient.CreateAccountLinkAsync(
            resolution.Context!, account.StripeAccountId, request.RefreshUrl.Trim(), request.ReturnUrl.Trim(), ct);
        if (!linkCall.Succeeded || linkCall.Outcome?.Value is null)
        {
            var message = linkCall.Refusal?.Message ?? "Failed to create hosted onboarding link.";
            return AZOAResult<CommercePayeeOnboardingLinkView>.FailureWithCode(message, AzoaErrorCodes.DependencyUnavailable);
        }

        return AZOAResult<CommercePayeeOnboardingLinkView>.Success(
            new CommercePayeeOnboardingLinkView(linkCall.Outcome.Value.Url, linkCall.Outcome.Value.ExpiresAt),
            "Success");
    }

    public static bool SubjectMatches(string? callerUserId, string? payeeSubject)
    {
        if (string.IsNullOrWhiteSpace(callerUserId) || string.IsNullOrWhiteSpace(payeeSubject))
            return false;

        var left = callerUserId.Trim();
        var right = payeeSubject.Trim();
        if (string.Equals(left, right, StringComparison.Ordinal))
            return true;

        return Guid.TryParse(left, out var leftGuid)
            && Guid.TryParse(right, out var rightGuid)
            && leftGuid != Guid.Empty
            && leftGuid == rightGuid;
    }

    public static bool IsAllowedRedirectUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        var trimmed = url.Trim();
        if (trimmed.Length > MaxRedirectUrlLength)
            return false;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Fragment)
            || trimmed.Contains('#', StringComparison.Ordinal))
            return false;

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return true;

        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback;
    }

    private async Task<(SubProductState? State, AZOAResult<T>? Refusal)> CheckSubProductLifecycleAsync<T>(
        string subProductId, CancellationToken ct)
    {
        var subProduct = await store.GetSubProductStateAsync(subProductId, ct);
        if (subProduct is null || string.Equals(subProduct.State, "offboarded", StringComparison.OrdinalIgnoreCase))
            return (null, AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));

        if (string.Equals(subProduct.State, "frozen", StringComparison.OrdinalIgnoreCase)
            || string.Equals(subProduct.State, "offboarding", StringComparison.OrdinalIgnoreCase)
            || string.Equals(subProduct.Circuit, "open", StringComparison.OrdinalIgnoreCase))
        {
            return (subProduct, AZOAResult<T>.FailureWithCode(
                "Sub-product is frozen, offboarding, or circuit-open; payee mutations are refused.",
                AzoaErrorCodes.DependencyUnavailable));
        }

        return (subProduct, null);
    }

    private static string NormalizeAccountSubject(string callerUserId)
    {
        var trimmed = callerUserId.Trim();
        return Guid.TryParse(trimmed, out var guid) && guid != Guid.Empty
            ? guid.ToString("D")
            : trimmed;
    }

    private static List<string> ReadAllowedReturnOrigins(JsonElement? capabilities)
    {
        var origins = new List<string>();
        if (capabilities is not { ValueKind: JsonValueKind.Object } obj)
            return origins;

        if (!obj.TryGetProperty("allowedReturnOrigins", out var prop) || prop.ValueKind != JsonValueKind.Array)
            return origins;

        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    origins.Add(value.Trim());
            }
        }

        return origins;
    }

    private static bool MatchesAllowedOrigin(string url, IReadOnlyCollection<string> allowedOrigins)
    {
        var trimmed = url.Trim();
        if (trimmed.Length > MaxRedirectUrlLength || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Fragment)
            || trimmed.Contains('#', StringComparison.Ordinal))
            return false;

        foreach (var entry in allowedOrigins)
        {
            if (!Uri.TryCreate(entry, UriKind.Absolute, out var allowed))
                continue;

            if (string.Equals(allowed.Scheme, uri.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(allowed.Host, uri.Host, StringComparison.OrdinalIgnoreCase)
                && allowed.Port == uri.Port)
            {
                return true;
            }
        }

        return false;
    }

    private static CommercePayeePartnerView ToPartnerView(
        CommercePayee payee, CommercePayeeEligibility eligibility, string? claimToken = null) =>
        new(
            CommercePayeeId.PayeeKeyOf(payee.Id) ?? payee.Id,
            payee.SubProductId,
            payee.Environment,
            payee.Subject,
            payee.Kind,
            payee.Status,
            eligibility.ReadyToReceive,
            eligibility.Reason,
            claimToken);

    private async Task TryProjectPayeeAsync(
        CommercePayee payee,
        string brokerId,
        string status,
        string? connectedAccountId,
        bool hangUnderSubProduct,
        CancellationToken ct)
    {
        if (holonProjector is null)
            return;

        try
        {
            var payeeKey = CommercePayeeId.PayeeKeyOf(payee.Id) ?? payee.Id;
            await holonProjector.ProjectPayeeAsync(new CommercePayeeProjection(
                BrokerId: brokerId,
                PayeeId: payeeKey,
                Environment: payee.Environment,
                SubProductId: payee.SubProductId,
                Subject: payee.Subject,
                Kind: payee.Kind,
                Status: status,
                ConnectedAccountId: connectedAccountId,
                HangUnderSubProduct: hangUnderSubProduct), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Failed to project CommercePayee holon for {PayeeId}: {ErrorType}", payee.Id, ex.GetType().Name);
        }
    }

    private static AZOAResult<T> MapRefusal<T>(CommerceCredentialRefusal refusal)
    {
        var code = refusal.Code == CommerceCredentialRefusalCode.BindingNotFound
            ? AzoaErrorCodes.NotFound
            : AzoaErrorCodes.DependencyUnavailable;
        return AZOAResult<T>.FailureWithCode(refusal.Message, code);
    }
}
