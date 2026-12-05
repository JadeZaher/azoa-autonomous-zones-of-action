using System.Security.Claims;
using System.Security.Cryptography;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.Consent;

namespace AZOA.WebAPI.Services.Oidc;

/// <summary>Memberships: the sites a person has joined, sharing, leave-site and tenant exit (design §2.7).</summary>
public interface IOidcMembershipService
{
    Task<IReadOnlyList<MembershipView>> ListAsync(Guid userId, CancellationToken ct);

    /// <summary>Toggles <c>shareAzoaId</c>; false when there is no active membership.</summary>
    Task<bool> SetSharingAsync(Guid userId, string tenantId, bool share, CancellationToken ct);

    /// <summary>Leave site: membership left, consent grants and client consent revoked, issued access tokens revoked.</summary>
    Task<bool> LeaveAsync(ClaimsPrincipal principal, Guid userId, string tenantId, CancellationToken ct);

    /// <summary>Tenant exit: ends every membership, retires its clients, records ids and redirect hosts as never reusable.</summary>
    Task RetireTenantAsync(string tenantId, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class OidcMembershipService(
    IOidcStore store, IConsentManager consents, ConsentLifecycleService consentLifecycle, TimeProvider clock) : IOidcMembershipService
{
    private static readonly string[] AlwaysVisible = ["pairwise id"];

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MembershipView>> ListAsync(Guid userId, CancellationToken ct)
    {
        var views = new List<MembershipView>();
        foreach (var membership in await store.ListMembershipsByUserAsync(userId.ToString("N"), ct))
        {
            var clients = await store.ListClientsByTenantAsync(membership.TenantId, ct);
            var profile = await store.GetProfileAsync(membership.TenantId, ct);
            var name = profile?.DisplayName ?? clients.FirstOrDefault()?.DisplayName ?? membership.TenantId;
            var canSee = new List<string>(AlwaysVisible);
            if (membership.ShareAzoaId) canSee.Add("AZOA id");
            views.Add(new MembershipView(membership.TenantId, name, profile?.VerifiedDomain ?? clients.FirstOrDefault()?.VerifiedDomain,
                membership.Status, membership.ShareAzoaId, clients.Any(c => c.FirstParty), membership.JoinedAt, canSee));
        }
        return views;
    }

    /// <inheritdoc/>
    public async Task<bool> SetSharingAsync(Guid userId, string tenantId, bool share, CancellationToken ct)
    {
        var userIdN = userId.ToString("N");
        if (await store.GetMembershipAsync(tenantId, userIdN, ct) is not { Status: "active" } membership) return false;
        membership.ShareAzoaId = share;
        await store.UpsertMembershipAsync(membership, ct);
        foreach (var client in await store.ListClientsByTenantAsync(tenantId, ct))
            if (await store.GetConsentAsync(userIdN, client.Id, ct) is { RevokedAt: null } consent)
            {
                consent.ShareAzoaId = share;
                await store.UpsertConsentAsync(consent, ct);
            }
        return true;
    }

    /// <inheritdoc/>
    public async Task<bool> LeaveAsync(ClaimsPrincipal principal, Guid userId, string tenantId, CancellationToken ct)
    {
        var userIdN = userId.ToString("N");
        if (await store.GetMembershipAsync(tenantId, userIdN, ct) is not { Status: "active" } membership) return false;
        var now = clock.GetUtcNow();

        membership.Status = "left";
        membership.EndedAt = now;
        membership.Roles = []; // authority ends with the membership; a rejoin must not resurrect owner/finance_approver
        await store.UpsertMembershipAsync(membership, ct);

        // Same lifecycle path as ConsentController.Revoke, so receipts and audit stay identical.
        if (Guid.TryParseExact(tenantId, "N", out var tenantGuid))
        {
            var grants = await consents.ListForUserAsync(userId, ct);
            foreach (var grant in (grants.Result ?? []).Where(g => g.TenantId == tenantGuid && g.RevokedAt is null))
                await consentLifecycle.RevokeAsync(principal, grant.Id, ct);
        }

        foreach (var client in await store.ListClientsByTenantAsync(tenantId, ct))
        {
            await store.RevokeConsentAsync(userIdN, client.Id, now, ct);
            await store.RevokeAccessForUserClientAsync(userIdN, client.Id, now, ct);
        }
        return true;
    }

    /// <inheritdoc/>
    public async Task RetireTenantAsync(string tenantId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var membership in await store.ListMembershipsByTenantAsync(tenantId, ct))
        {
            if (membership.Status != "active") continue;
            membership.Status = "ended_by_site";
            membership.EndedAt = now;
            membership.Roles = [];
            await store.UpsertMembershipAsync(membership, ct);
        }

        foreach (var client in await store.ListClientsByTenantAsync(tenantId, ct))
        {
            await store.RetireClientAsync(client.Id, now, ct);
            await store.AddRetiredAsync(client.Id, now, ct);
            foreach (var host in client.RedirectUris.Select(HostOf).OfType<string>().Distinct())
                await store.AddRetiredAsync(host, now, ct);
        }
    }

    /// <summary>Lowercase host of an absolute URI, or null.</summary>
    internal static string? HostOf(string uri)
        => Uri.TryCreate(uri, UriKind.Absolute, out var parsed) ? parsed.Host.ToLowerInvariant() : null;
}

/// <summary>Operator client registry (design §2.1 admin routes).</summary>
public interface IOidcClientRegistry
{
    Task<AZOAResult<RegisterClientResponse>> RegisterAsync(RegisterClientRequest request, CancellationToken ct);
    Task<bool> RetireAsync(string clientId, CancellationToken ct);
    Task<IReadOnlyList<ClientView>> ListAsync(CancellationToken ct);
}

/// <inheritdoc/>
public sealed class OidcClientRegistry(IOidcStore store, IUserStore users, IHostEnvironment environment, TimeProvider clock) : IOidcClientRegistry
{
    /// <inheritdoc/>
    public async Task<AZOAResult<RegisterClientResponse>> RegisterAsync(RegisterClientRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName) || string.IsNullOrWhiteSpace(request.VerifiedDomain))
            return AZOAResult<RegisterClientResponse>.Failure("displayName and verifiedDomain are required.");
        if (request.RedirectUris.Count == 0 || request.RedirectUris.Any(uri => !IsValidRedirect(uri)))
            return AZOAResult<RegisterClientResponse>.Failure("Every redirect URI must be an absolute https URL without fragment or wildcard.");
        if (request.PostLogoutRedirectUris.Any(uri => !IsValidRedirect(uri)))
            return AZOAResult<RegisterClientResponse>.Failure("Every post-logout redirect URI must be an absolute https URL without fragment or wildcard.");
        if (request.StepUpWebhookUrl is { } webhook && !(Uri.TryCreate(webhook, UriKind.Absolute, out var hook) && hook.Scheme == Uri.UriSchemeHttps))
            return AZOAResult<RegisterClientResponse>.Failure("stepUpWebhookUrl must be an https URL.");

        string? tenantId = null;
        if (request.TenantId is not null)
        {
            if (!Guid.TryParse(request.TenantId, out var tenantGuid) || (await users.GetByIdAsync(tenantGuid, ct)).Result is null)
                return AZOAResult<RegisterClientResponse>.Failure("tenantId does not name a tenant.");
            tenantId = tenantGuid.ToString("N");
        }

        // Retired hosts are refused forever (design §6.6).
        foreach (var uri in request.RedirectUris.Concat(request.PostLogoutRedirectUris))
            if (OidcMembershipService.HostOf(uri) is { } host && await store.IsRetiredAsync(host, ct))
                return AZOAResult<RegisterClientResponse>.Failure("A redirect host belongs to a retired client and cannot be registered.");

        var clientId = "azoa_" + OidcIds.RandomToken(16);
        var secret = request.Confidential ? OidcIds.RandomToken() : null;
        var created = await store.CreateClientAsync(new OidcClient
        {
            Id = clientId,
            DisplayName = request.DisplayName.Trim(),
            VerifiedDomain = request.VerifiedDomain.Trim().ToLowerInvariant(),
            TenantId = tenantId,
            FirstParty = request.FirstParty,
            AllowSignup = request.AllowSignup,
            McpConnector = request.McpConnector,
            TokenEndpointAuthMethod = secret is null ? "none" : "client_secret_basic",
            SecretDigest = secret is null ? null : OpaqueTokenDigest.Compute(secret),
            RedirectUris = request.RedirectUris.ToList(),
            PostLogoutRedirectUris = request.PostLogoutRedirectUris.ToList(),
            StepUpWebhookUrl = request.StepUpWebhookUrl,
            DnsVerifiedAt = request.DnsVerifiedAt,
            CreatedAt = clock.GetUtcNow(),
        }, ct);
        return created
            ? AZOAResult<RegisterClientResponse>.Success(new RegisterClientResponse(clientId, secret), "Registered.")
            : AZOAResult<RegisterClientResponse>.Failure("Client id collision; retry.");
    }

    /// <inheritdoc/>
    public async Task<bool> RetireAsync(string clientId, CancellationToken ct)
    {
        var client = await store.GetClientAsync(clientId, ct);
        if (client is null || !await store.RetireClientAsync(clientId, clock.GetUtcNow(), ct)) return false;
        await store.AddRetiredAsync(clientId, clock.GetUtcNow(), ct);
        foreach (var host in client.RedirectUris.Select(OidcMembershipService.HostOf).OfType<string>().Distinct())
            await store.AddRetiredAsync(host, clock.GetUtcNow(), ct);
        return true;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ClientView>> ListAsync(CancellationToken ct)
        => (await store.ListClientsAsync(ct))
            .Select(c => new ClientView(c.Id, c.DisplayName, c.VerifiedDomain, c.TenantId, c.FirstParty, c.AllowSignup, c.Status, c.RedirectUris))
            .ToList();

    private bool IsValidRedirect(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Fragment.Length > 0 || value.Contains('*')) return false;
        return uri.Scheme == Uri.UriSchemeHttps || (environment.IsDevelopment() && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
    }
}

/// <summary>AZOA-run mailbox proof (design §2.5); the only source of the <c>email</c> claim.</summary>
public interface IOidcEmailProofService
{
    /// <summary>Issues a 15-minute code for the user's current address.</summary>
    Task<bool> StartAsync(Guid userId, CancellationToken ct);

    /// <summary>Checks the code (5 attempts) and records the proof for the current address.</summary>
    Task<bool> ConfirmAsync(Guid userId, string code, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class OidcEmailProofService(
    IOidcStore store, IUserStore users, IOutboundEmailSender sender, AZOA.WebAPI.Services.Auth.OutboundMailService mail, IHostEnvironment environment,
    ILogger<OidcEmailProofService> logger, TimeProvider clock) : IOidcEmailProofService
{
    private const int MaxAttempts = 5;
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ResendCooldown = TimeSpan.FromMinutes(1);

    /// <inheritdoc/>
    public async Task<bool> StartAsync(Guid userId, CancellationToken ct)
    {
        var user = (await users.GetByIdAsync(userId, ct)).Result;
        if (user is null || !user.IsActive || user.OwnerTenantId is not null || string.IsNullOrWhiteSpace(user.Email)) return false;

        var userIdN = userId.ToString("N");
        var proof = await store.GetEmailProofAsync(userIdN, ct) ?? new OidcEmailProof { Id = userIdN };
        var now = clock.GetUtcNow();
        if (proof.PendingExpiresAt is { } pendingUntil && pendingUntil > now)
        {
            // A live code is never replaced early: one issue per cooldown, and a locked-out code stays locked until it expires.
            if (proof.PendingAttempts >= MaxAttempts || pendingUntil - CodeLifetime + ResendCooldown > now) return false;
        }

        var code = RandomNumberGenerator.GetInt32(0, 100_000_000).ToString("D8", System.Globalization.CultureInfo.InvariantCulture);
        proof.PendingEmailDigest = OidcClaimsBuilder.EmailDigest(user.Email);
        proof.PendingCodeDigest = OpaqueTokenDigest.Compute($"{userIdN}:{code}");
        proof.PendingExpiresAt = now + CodeLifetime;
        proof.PendingAttempts = 0;
        await store.UpsertEmailProofAsync(proof, ct);

        // The stub sender sends nothing (Services/Auth/AGENTS.md §Member handoff); Development logs the code for local flows.
        _ = sender.Prepare(new MemberHandoffDelivery(user.Email, "Your AZOA verification code", $"Your AZOA verification code is {code}. It expires in 15 minutes."));
        if (mail.SendsMail)
        {
            // A fresh message id per issued code: its idempotency key never collides with the previous code's.
            var (message, audited) = AZOA.WebAPI.Services.Auth.EmailTemplates.EmailProof(Guid.NewGuid(), user.Email, code);
            if ((await mail.SendAsync(message, audited, ct)).Status != AZOA.WebAPI.Services.Auth.EmailDispatchStatus.Sent) return false;
        }
        if (environment.IsDevelopment()) logger.LogInformation("OIDC email proof code for user {UserId}: {Code}", userIdN, code);
        return true;
    }

    /// <inheritdoc/>
    public async Task<bool> ConfirmAsync(Guid userId, string code, CancellationToken ct)
    {
        var userIdN = userId.ToString("N");
        var user = (await users.GetByIdAsync(userId, ct)).Result;
        if (user is null || user.OwnerTenantId is not null || await store.GetEmailProofAsync(userIdN, ct) is not { } proof) return false;
        if (proof.PendingCodeDigest is null || proof.PendingExpiresAt is not { } expires || expires <= clock.GetUtcNow() || proof.PendingAttempts >= MaxAttempts)
            return false;

        // Spend the attempt atomically BEFORE comparing: parallel guesses each need their own CAS win, so at most MaxAttempts compares ever happen.
        if (!await store.TryClaimEmailProofAttemptAsync(userIdN, proof.PendingAttempts, ct)) return false;
        proof.PendingAttempts++;
        var matches = OpaqueTokenDigest.Matches(proof.PendingCodeDigest, $"{userIdN}:{code}")
                      && proof.PendingEmailDigest == OidcClaimsBuilder.EmailDigest(user.Email);
        if (matches)
        {
            proof.EmailDigest = proof.PendingEmailDigest;
            proof.Method = "azoa-mailbox";
            proof.VerifiedAt = clock.GetUtcNow();
            proof.PendingCodeDigest = null;
            proof.PendingEmailDigest = null;
            proof.PendingExpiresAt = null;
        }
        if (matches) await store.UpsertEmailProofAsync(proof, ct);
        return matches;
    }
}
