using System.IdentityModel.Tokens.Jwt;
using System.Numerics;
using System.Security.Claims;
using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Providers.Blockchain.Base;
using AZOA.WebAPI.Providers.Stores.Surreal;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.Consent;
using Handoff = AZOA.WebAPI.Persistence.SurrealDb.Models.MemberHandoff;

namespace AZOA.WebAPI.Services.Auth;

/// <summary>Links a person who already has a node account to a tenant's member through the handoff; see AGENTS.md §member-link.</summary>
public sealed class MemberLinkService(SurrealMemberHandoffStore handoffs, SurrealTenantMemberLinkStore links, IUserStore users,
    IUserManager userManager, ConsentLifecycleService lifecycle, IWalletAuthClaimTokenStore claimTokens, IWalletStore wallets,
    IBlockchainProviderFactory chains, IConfiguration configuration)
{
    private readonly BlockchainConfigurationManager chainConfiguration = new(configuration);

    /// <summary>A link sign-in must be this recent; the page asks for the password again rather than trusting an ambient session.</summary>
    public static readonly TimeSpan FreshLogin = TimeSpan.FromMinutes(5);
    /// <summary>Failed sign-ins one handoff tolerates; the node has no per-account lockout, so the cap rides the handoff.</summary>
    public const int MaxFailedSignIns = 5;

    public const string CustodialStatePresent = "CUSTODIAL_STATE_PRESENT";
    public const string OperatorNotLinkable = "OPERATOR_NOT_LINKABLE";
    public const string SubjectAlreadyLinked = "SUBJECT_ALREADY_LINKED";
    public const string AccountAlreadyLinked = "ACCOUNT_ALREADY_LINKED";
    public const string NotLinkable = "ACCOUNT_NOT_LINKABLE";
    public const string HandoffNotPending = "HANDOFF_NOT_PENDING";
    public const string HandoffExpired = "HANDOFF_EXPIRED";
    public const string AttemptsExceeded = "HANDOFF_ATTEMPTS_EXCEEDED";
    public const string InvalidCredentials = "INVALID_CREDENTIALS";
    public const string ReauthRequired = "REAUTH_REQUIRED";
    public const string LinkConflict = "LINK_CONFLICT";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string Link(Guid id) => TenantMemberLinkReads.UserLink(id);

    /// <summary>Fresh credential entry for the handoff; returns a login token only for an account that may be linked.</summary>
    public async Task<AZOAResult<string>> SignInAsync(MemberLinkSignIn request, CancellationToken ct)
    {
        if (await ProveAsync(request.RequestId, request.ClaimToken, ct) is not { } proof)
            return Failure<string>("This invitation is invalid or expired.", AzoaErrorCodes.NotFound);
        var (row, descriptor) = proof;
        if (Pending(row) is { } notPending)
        {
            await RefuseAsync(row, descriptor, null, notPending, ct);
            return Failure<string>(notPending.Message, notPending.Code);
        }
        if (await links.FailedSignInsAsync(request.RequestId, ct) >= MaxFailedSignIns)
            return Failure<string>("Too many sign-in attempts for this invitation. Ask your platform for a fresh one.", AttemptsExceeded);
        var login = await userManager.LoginAsync(new UserLoginModel { Email = request.Email ?? string.Empty, Password = request.Password ?? string.Empty });
        if (login.IsError || string.IsNullOrEmpty(login.Result) || SubjectOf(login.Result) is not { } userId)
        {
            await links.AuditAsync("sign_in_failed", descriptor.TenantId, row.ExternalSubject, null, "anonymous", request.RequestId, InvalidCredentials, ct);
            return Failure<string>("The email or password is not right.", InvalidCredentials);
        }
        if (await EvaluateAsync(row, descriptor, userId, ct) is { } refusal)
        {
            await RefuseAsync(row, descriptor, userId, refusal, ct);
            return Failure<string>(refusal.Message, refusal.Code);
        }
        return AZOAResult<string>.Success(login.Result);
    }

    /// <summary>Writes the link and the grant, and consumes the handoff, in one transaction.</summary>
    public async Task<AZOAResult<MemberHandoffView>> ApproveAsync(ClaimsPrincipal principal, Guid requestId, string claimToken, CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(principal, out var userId))
            return Failure<MemberHandoffView>("Sign in to continue.", AzoaErrorCodes.Forbidden);
        if (!IsFresh(principal))
            return Failure<MemberHandoffView>("Enter your password again to continue.", ReauthRequired);
        if (await ProveAsync(requestId, claimToken, ct) is not { } proof)
            return Failure<MemberHandoffView>("This invitation is invalid or expired.", AzoaErrorCodes.NotFound);
        var (row, descriptor) = proof;
        var existing = await links.GetLiveBySubjectAsync(descriptor.TenantId, row.ExternalSubject, ct);
        if (row.Status == "approved" && existing is { } done && done.UserId == userId && done.CreatedByHandoffId == requestId)
            return AZOAResult<MemberHandoffView>.Success(View(row, descriptor));
        if (Pending(row) is { } notPending)
        {
            await RefuseAsync(row, descriptor, userId, notPending, ct);
            return Failure<MemberHandoffView>(notPending.Message, notPending.Code);
        }
        if (await EvaluateAsync(row, descriptor, userId, ct) is { } refusal)
        {
            await RefuseAsync(row, descriptor, userId, refusal, ct);
            return Failure<MemberHandoffView>(refusal.Message, refusal.Code);
        }
        var invite = await claimTokens.GetByTokenHashAsync(row.TokenDigest!, ct);
        if (invite.Result is not { } live || !live.IsLiveAt(DateTime.UtcNow))
            return Failure<MemberHandoffView>("This invitation is invalid or expired.", AzoaErrorCodes.NotFound);
        var command = new ConsentLifecycleCommand(descriptor.RequestId, descriptor.TenantId, descriptor.Scopes,
            GrantOrigin.UserExplicit, null, descriptor.GrantExpiresAt);
        var now = DateTimeOffset.UtcNow;
        var linkId = Guid.NewGuid();
        var granted = await lifecycle.GrantLinkedHandoffAsync(principal, command, row, credential =>
            SurrealTenantMemberLinkStore.ApprovalStatements(row, descriptor, userId, row.ExternalSubject,
                credential.AuthNotBefore, linkId, now), ct);
        if (granted.IsError || granted.Result is null)
        {
            // A race lost on the unique indexes surfaces here; answer with the real reason when one now applies.
            if (await EvaluateAsync(row, descriptor, userId, ct) is { } raced)
            {
                await RefuseAsync(row, descriptor, userId, raced, ct);
                return Failure<MemberHandoffView>(raced.Message, raced.Code);
            }
            return Failure<MemberHandoffView>("The invitation or account changed. Retry from your platform.", LinkConflict);
        }
        return AZOAResult<MemberHandoffView>.Success(View((await handoffs.GetAsync(requestId, ct))!, descriptor));
    }

    /// <summary>Declining writes nothing but an audit row: the invitation stays usable and no account is changed.</summary>
    public async Task<AZOAResult<MemberHandoffView>> DeclineAsync(ClaimsPrincipal principal, Guid requestId, string claimToken, CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(principal, out var userId))
            return Failure<MemberHandoffView>("Sign in to continue.", AzoaErrorCodes.Forbidden);
        if (await ProveAsync(requestId, claimToken, ct) is not { } proof)
            return Failure<MemberHandoffView>("This invitation is invalid or expired.", AzoaErrorCodes.NotFound);
        var (row, descriptor) = proof;
        await links.AuditAsync("declined", descriptor.TenantId, row.ExternalSubject, userId, Link(userId), requestId, null, ct);
        return AZOAResult<MemberHandoffView>.Success(View(row, descriptor));
    }

    /// <summary>The rules a person, a subject and its provisioned child must satisfy before a link; null when linking may proceed.</summary>
    private async Task<LinkRefusal?> EvaluateAsync(Handoff row, MemberHandoffDescriptor descriptor, Guid userId, CancellationToken ct)
    {
        var person = await users.GetByIdAsync(userId, ct);
        if (person.IsError || person.Result is not { IsActive: true } account || account.OwnerTenantId is not null)
            return new(NotLinkable, "This account cannot be linked.");
        if (userId == descriptor.TargetUserId || userId == descriptor.TenantId)
            return new(NotLinkable, "This account cannot be linked.");
        if (userId == NodeOperatorIdentity.UserId || account.DappRole != SurrealTenantMemberLinkStore.RoleUser
            || await links.IsTenantOwnerAsync(userId, ct))
            return new(OperatorNotLinkable, "An operator or platform account cannot be linked as a member.");
        var bySubject = await links.GetLiveBySubjectAsync(descriptor.TenantId, row.ExternalSubject, ct);
        if (bySubject is not null && bySubject.UserId != userId)
            return new(SubjectAlreadyLinked, "This member is already linked to another account.");
        var byUser = await links.GetLiveByUserAsync(descriptor.TenantId, userId, ct);
        if (byUser is not null && byUser.ExternalSubject != row.ExternalSubject)
            return new(AccountAlreadyLinked, "This account is already linked to another member of this platform.");
        if (bySubject is not null) return null;
        if (descriptor.Ownership != "custodial")
            return new(CustodialStatePresent, "This member already controls an account here, so it cannot be linked.");
        var child = await users.GetByIdAsync(descriptor.TargetUserId, ct);
        if (child.IsError || child.Result is not { IsActive: true, AuthNotBefore: null } provisioned
            || provisioned.OwnerTenantId != descriptor.TenantId || provisioned.ExternalUserId != row.ExternalSubject
            || await links.ChildHasRecordedStateAsync(descriptor.TargetUserId, ct)
            || !await HoldsNothingOnChainAsync(descriptor.TargetUserId, ct))
            return new(CustodialStatePresent, "The platform's account for this member holds funds or activity, so it cannot be replaced.");
        return null;
    }

    /// <summary>Empty means no live chain balance: every wallet of the child reads zero native and zero token holdings; an unreadable wallet counts as holding.</summary>
    private async Task<bool> HoldsNothingOnChainAsync(Guid childId, CancellationToken ct)
    {
        var owned = await wallets.GetByUserAsync(childId, ct);
        if (owned.IsError) return false;
        foreach (var wallet in owned.Result ?? [])
        {
            try
            {
                var provider = chains.GetProvider(wallet.ChainType, chainConfiguration.GetDefaultNetwork(wallet.ChainType));
                var native = await provider.GetBalanceAsync(wallet.Address);
                if (native.IsError || !BigInteger.TryParse(native.Result, out var amount) || !amount.IsZero) return false;
                var tokens = await provider.GetTokensByOwnerAsync(wallet.Address);
                if (tokens.IsError || tokens.Result is null || tokens.Result.Any(token => token.TryGetValue("amount", out var held)
                    && !(BigInteger.TryParse(held?.ToString(), out var quantity) && quantity.IsZero))) return false;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return false;
            }
        }
        return true;
    }

    private Task RefuseAsync(Handoff row, MemberHandoffDescriptor descriptor, Guid? userId, LinkRefusal refusal, CancellationToken ct)
        => links.AuditAsync("refused", descriptor.TenantId, row.ExternalSubject, userId, userId is { } actor ? Link(actor) : "anonymous",
            descriptor.RequestId, refusal.Code, ct);

    private static LinkRefusal? Pending(Handoff row)
        => row.ExpiresAt <= DateTimeOffset.UtcNow ? new(HandoffExpired, "This invitation expired. Ask your platform for a fresh one.")
            : row.Status != "pending" ? new(HandoffNotPending, "This invitation has already been used or closed.") : null;

    /// <summary>The handoff the partner began for this exact member, proven by the emailed token in constant time.</summary>
    private async Task<(Handoff Row, MemberHandoffDescriptor Descriptor)?> ProveAsync(Guid requestId, string? token, CancellationToken ct)
    {
        var row = await handoffs.GetAsync(requestId, ct);
        if (row?.TokenDigest is null || string.IsNullOrWhiteSpace(token) || !OpaqueTokenDigest.Matches(row.TokenDigest, token)) return null;
        var descriptor = JsonSerializer.Deserialize<MemberHandoffDescriptor>(row.Descriptor, Json);
        return descriptor is null || descriptor.RequestId != requestId || Link(descriptor.TenantId) != row.TenantId
            || Link(descriptor.TargetUserId) != row.TargetUserId ? null : (row, descriptor);
    }

    private static bool IsFresh(ClaimsPrincipal principal)
        => long.TryParse(principal.FindFirst(AzoaClaims.AuthTime)?.Value, System.Globalization.NumberStyles.None,
               System.Globalization.CultureInfo.InvariantCulture, out var authTime)
           && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(authTime) is var age
           && age >= TimeSpan.FromMinutes(-1) && age <= FreshLogin;

    private static Guid? SubjectOf(string token)
    {
        var subject = new JwtSecurityTokenHandler().ReadJwtToken(token).Claims
            .FirstOrDefault(claim => claim.Type is "sub" or ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(subject, out var id) ? id : null;
    }

    private static MemberHandoffView View(Handoff row, MemberHandoffDescriptor d)
        => new(d.RequestId, d.TenantId, d.TenantName, d.TargetUserId, d.Ownership, d.Scopes, d.GrantExpiresAt, d.ReturnUrl, d.ExpiresAt, row.Status);

    private static AZOAResult<T> Failure<T>(string message, string code) => AZOAResult<T>.FailureWithCode(message, code);

    private sealed record LinkRefusal(string Code, string Message);
}
