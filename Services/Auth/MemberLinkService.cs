using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.Signing;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Providers.Blockchain.Base;
using AZOA.WebAPI.Providers.Stores.Surreal;
using AZOA.WebAPI.Services.Consent;
using SurrealForge.Client;
using Handoff = AZOA.WebAPI.Persistence.SurrealDb.Models.MemberHandoff;

namespace AZOA.WebAPI.Services.Auth;

/// <summary>Links a person who already has a node account to a tenant's member in two phases; see AGENTS.md §member-link.</summary>
public sealed class MemberLinkService(SurrealMemberHandoffStore handoffs, SurrealTenantMemberLinkStore links, IUserStore users,
    IUserManager userManager, ConsentLifecycleService lifecycle, IWalletAuthClaimTokenStore claimTokens, IWalletStore wallets,
    IBlockchainProviderFactory chains, IConfiguration configuration)
{
    private readonly BlockchainConfigurationManager chainConfiguration = new(configuration);

    /// <summary>A link sign-in must be this recent; the page asks for the password again rather than trusting an ambient session.</summary>
    public static readonly TimeSpan FreshLogin = TimeSpan.FromMinutes(5);
    /// <summary>A handoff used through the link path must have been issued this recently (the claim path keeps its own lifetime).</summary>
    public static readonly TimeSpan LinkWindow = TimeSpan.FromMinutes(30);
    /// <summary>The confirmation code lives this long after approval.</summary>
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
    /// <summary>Sign-in attempts one handoff tolerates; the node has no per-account lockout, so the cap rides the handoff.</summary>
    public const int MaxAttemptsPerHandoff = 5;
    /// <summary>Sign-in attempts one submitted identifier tolerates across all handoffs per window.</summary>
    public const int MaxAttemptsPerIdentifier = 10;
    public static readonly TimeSpan IdentifierWindow = TimeSpan.FromMinutes(15);

    public const string CustodialStatePresent = "CUSTODIAL_STATE_PRESENT";
    public const string OperatorNotLinkable = "OPERATOR_NOT_LINKABLE";
    public const string SubjectAlreadyLinked = "SUBJECT_ALREADY_LINKED";
    public const string AccountAlreadyLinked = "ACCOUNT_ALREADY_LINKED";
    public const string NotLinkable = "ACCOUNT_NOT_LINKABLE";
    public const string HandoffNotPending = "HANDOFF_NOT_PENDING";
    public const string HandoffExpired = "HANDOFF_EXPIRED";
    public const string HandoffTooOld = "HANDOFF_TOO_OLD";
    public const string AttemptsExceeded = "HANDOFF_ATTEMPTS_EXCEEDED";
    public const string InvalidCredentials = "INVALID_CREDENTIALS";
    public const string ReauthRequired = "REAUTH_REQUIRED";
    public const string LinkConflict = "LINK_CONFLICT";
    public const string LinkCodeInvalid = "LINK_CODE_INVALID";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string Link(Guid id) => TenantMemberLinkReads.UserLink(id);

    /// <summary>Throttle keys are an HMAC of the identifier under a key derived from the node's signing secret, so a leaked table reveals no address.</summary>
    private byte[] ThrottleKey()
        => HMACSHA256.HashData(Encoding.UTF8.GetBytes(configuration["Jwt:Key"] ?? throw new InvalidOperationException("JWT Key missing.")),
            Encoding.UTF8.GetBytes("azoa:member-link:identifier-throttle:v1"));

    /// <summary>Fresh credential entry for the handoff; returns a login token only for an account that may be linked.</summary>
    public async Task<AZOAResult<string>> SignInAsync(MemberLinkSignIn request, CancellationToken ct)
    {
        if (await ProveAsync(request.RequestId, request.ClaimToken, ct) is not { } proof)
            return Failure<string>("This invitation is invalid or expired.", AzoaErrorCodes.NotFound);
        var (row, descriptor) = proof;
        if (Usable(row) is { } notUsable)
        {
            await RefuseAsync(row, descriptor, null, notUsable, ct);
            return Failure<string>(notUsable.Message, notUsable.Code);
        }
        // Counted before the credential check, by compare-and-set, so parallel guesses cannot overshoot either cap.
        var email = (request.Email ?? string.Empty).Trim().ToLowerInvariant();
        var identifier = Convert.ToHexString(HMACSHA256.HashData(ThrottleKey(), Encoding.UTF8.GetBytes(email))).ToLowerInvariant();
        if (!await links.TryConsumeAttemptAsync("h" + request.RequestId.ToString("N"), MaxAttemptsPerHandoff, LinkWindow, ct)
            || !await links.TryConsumeAttemptAsync("i" + identifier, MaxAttemptsPerIdentifier, IdentifierWindow, ct))
            return Failure<string>("Too many sign-in attempts. Wait a while, or ask your platform for a fresh invitation.", AttemptsExceeded);
        var login = await userManager.LoginAsync(new UserLoginModel { Email = email, Password = request.Password ?? string.Empty });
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

    /// <summary>
    /// Phase one: the person approves. Writes a PENDING link and returns the one-time confirmation code; nothing resolves,
    /// no grant exists and the provisioned child is untouched until the tenant confirms.
    /// </summary>
    public async Task<AZOAResult<MemberLinkApproved>> ApproveAsync(ClaimsPrincipal principal, Guid requestId, string claimToken, CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(principal, out var userId))
            return Failure<MemberLinkApproved>("Sign in to continue.", AzoaErrorCodes.Forbidden);
        if (!IsFresh(principal))
            return Failure<MemberLinkApproved>("Enter your password again to continue.", ReauthRequired);
        if (await ProveAsync(requestId, claimToken, ct) is not { } proof)
            return Failure<MemberLinkApproved>("This invitation is invalid or expired.", AzoaErrorCodes.NotFound);
        var (row, descriptor) = proof;
        if (Usable(row) is { } notUsable)
        {
            await RefuseAsync(row, descriptor, userId, notUsable, ct);
            return Failure<MemberLinkApproved>(notUsable.Message, notUsable.Code);
        }
        if (await EvaluateAsync(row, descriptor, userId, ct) is { } refusal)
        {
            await RefuseAsync(row, descriptor, userId, refusal, ct);
            return Failure<MemberLinkApproved>(refusal.Message, refusal.Code);
        }
        var invite = await claimTokens.GetByTokenHashAsync(row.TokenDigest!, ct);
        if (invite.Result is not { } live || !live.IsLiveAt(DateTime.UtcNow))
            return Failure<MemberLinkApproved>("This invitation is invalid or expired.", AzoaErrorCodes.NotFound);
        if (await lifecycle.CaptureOwnerLoginAsync(principal, ct) is not { } credential)
            return Failure<MemberLinkApproved>("Enter your password again to continue.", ReauthRequired);
        var code = Crypto.GenerateNonce();
        var now = DateTimeOffset.UtcNow;
        var expires = now.Add(CodeLifetime);
        try
        {
            if (!await links.ApprovePendingAsync(credential, row, descriptor, row.ExternalSubject, Guid.NewGuid(),
                    OpaqueTokenDigest.Compute(code), expires, JsonSerializer.Serialize(credential, Json), now, ct))
                return Failure<MemberLinkApproved>("The invitation or account changed. Retry from your platform.", LinkConflict);
        }
        catch (SurrealStatementException exception) when (IsRaceLoss(exception))
        {
            return Failure<MemberLinkApproved>("The invitation or account changed. Retry from your platform.", LinkConflict);
        }
        var approved = (await handoffs.GetAsync(requestId, ct))!;
        return AZOAResult<MemberLinkApproved>.Success(new(View(approved, descriptor), code, expires));
    }

    /// <summary>Declining spends the handoff and writes nothing else; the platform must begin a fresh one.</summary>
    public async Task<AZOAResult<MemberHandoffView>> DeclineAsync(ClaimsPrincipal principal, Guid requestId, string claimToken, CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(principal, out var userId))
            return Failure<MemberHandoffView>("Sign in to continue.", AzoaErrorCodes.Forbidden);
        if (await ProveAsync(requestId, claimToken, ct) is not { } proof)
            return Failure<MemberHandoffView>("This invitation is invalid or expired.", AzoaErrorCodes.NotFound);
        var (row, descriptor) = proof;
        if (row.Status != "pending" || !await handoffs.TransitionAsync(row, "pending", "declined", ct))
            return Failure<MemberHandoffView>("This invitation has already been used or closed.", HandoffNotPending);
        await links.AuditAsync("declined", descriptor.TenantId, row.ExternalSubject, userId, Link(userId), requestId, null, ct);
        return AZOAResult<MemberHandoffView>.Success(View((await handoffs.GetAsync(requestId, ct))!, descriptor));
    }

    /// <summary>
    /// Phase two, from the tenant: the code must match a pending link of exactly this tenant and subject. Every approval guard is
    /// re-run, then one transaction makes the link live, retires the empty child and writes the grant.
    /// </summary>
    public async Task<AZOAResult<bool>> ConfirmAsync(ClaimsPrincipal principal, string externalSubject, string? code, CancellationToken ct)
    {
        var tenant = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? principal.FindFirst("sub")?.Value;
        var subject = externalSubject?.Trim() ?? string.Empty;
        if (!Guid.TryParse(tenant, out var tenantId) || subject.Length is 0 or > 128 || subject.Any(char.IsControl))
            return Failure<bool>("A tenant and a subject are required.", AzoaErrorCodes.InvalidRequest);
        var now = DateTimeOffset.UtcNow;
        var candidates = (await links.PendingAsync(tenantId, subject, ct)).Where(link => link.CodeExpiresAt > now && link.CodeDigest.Length > 0).ToList();
        var match = string.IsNullOrWhiteSpace(code) ? null
            : candidates.FirstOrDefault(link => OpaqueTokenDigest.Matches(link.CodeDigest, code));
        if (match is null)
        {
            await links.RecordWrongCodeAsync(candidates, ct);
            await links.AuditAsync("refused", tenantId, subject, null, Link(tenantId), null, LinkCodeInvalid, ct);
            return Failure<bool>("That confirmation code is not valid.", LinkCodeInvalid);
        }
        var handoffId = Guid.ParseExact(match.CreatedByHandoffId, "N");
        var userId = Guid.ParseExact(match.UserId["user:".Length..], "N");
        var row = await handoffs.GetAsync(handoffId, ct);
        var descriptor = row is null ? null : JsonSerializer.Deserialize<MemberHandoffDescriptor>(row.Descriptor, Json);
        if (row is null || descriptor is null || descriptor.TenantId != tenantId || row.ExternalSubject != subject
            || JsonSerializer.Deserialize<SigningCredentialWitness>(match.ApprovalAuthorityJson ?? "null", Json) is not { } authority)
            return Failure<bool>("That confirmation code is not valid.", LinkCodeInvalid);
        if (await EvaluateAsync(row, descriptor, userId, ct) is { } refusal)
        {
            await links.AuditAsync("refused", tenantId, subject, userId, Link(tenantId), handoffId, refusal.Code, ct);
            return Failure<bool>(refusal.Message, refusal.Code);
        }
        var command = new ConsentLifecycleCommand(descriptor.RequestId, descriptor.TenantId, descriptor.Scopes,
            GrantOrigin.UserExplicit, null, descriptor.GrantExpiresAt);
        try
        {
            var granted = await lifecycle.GrantLinkedHandoffAsync(authority, command, row,
                SurrealTenantMemberLinkStore.ConfirmStatements(match, descriptor, userId, subject, authority.AuthNotBefore, now), ct);
            if (!granted.IsError) return AZOAResult<bool>.Success(true);
        }
        catch (SurrealStatementException exception) when (IsRaceLoss(exception))
        {
            // A guard or a unique index inside the transaction failed (a competing confirm won); nothing changed.
        }
        if (await EvaluateAsync(row, descriptor, userId, ct) is { } raced)
        {
            await links.AuditAsync("refused", tenantId, subject, userId, Link(tenantId), handoffId, raced.Code, ct);
            return Failure<bool>(raced.Message, raced.Code);
        }
        return Failure<bool>("The account or invitation changed. Begin a fresh handoff.", LinkConflict);
    }

    /// <summary>The rules a person, a subject and its provisioned child must satisfy; null when linking may proceed.</summary>
    private async Task<LinkRefusal?> EvaluateAsync(Handoff row, MemberHandoffDescriptor descriptor, Guid userId, CancellationToken ct)
    {
        var person = await users.GetByIdAsync(userId, ct);
        if (person.IsError || person.Result is not { IsActive: true } account || account.OwnerTenantId is not null)
            return new(NotLinkable, "This account cannot be linked.");
        if (userId == descriptor.TargetUserId || userId == descriptor.TenantId)
            return new(NotLinkable, "This account cannot be linked.");
        // An account that came from a tenant (a claimed child) is already that tenant's member under its own subject.
        if (!string.IsNullOrEmpty(account.ExternalUserId))
            return TenantChildCorrelation.DeterministicUserId(descriptor.TenantId, account.ExternalUserId) == userId
                || (account.ExternalRef ?? string.Empty).StartsWith($"tenant:{descriptor.TenantId:N}:", StringComparison.Ordinal)
                ? new(AccountAlreadyLinked, "This account already belongs to a member of this platform.")
                : new(NotLinkable, "An account created by another platform cannot be linked here.");
        if (!await links.IsEligiblePersonAsync(userId, ct))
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
                if (native.IsError || !IsZeroAmount(native.Result)) return false;
                var tokens = await provider.GetTokensByOwnerAsync(wallet.Address);
                if (tokens.IsError || tokens.Result is null
                    || tokens.Result.Any(token => token.TryGetValue("amount", out var held) && !IsZeroAmount(held?.ToString()))) return false;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// True only for a string that is plainly zero in every provider format: integer base units ("0", Ethereum/simulated) or a fixed-point
    /// decimal ("0.000000" Algorand, "0.000000000" Solana). Anything unparseable is not zero, so an unreadable amount fails closed.
    /// </summary>
    public static bool IsZeroAmount(string? amount)
    {
        var text = amount?.Trim();
        if (string.IsNullOrEmpty(text) || text.Count(character => character == '.') > 1) return false;
        return text.Any(char.IsAsciiDigit) && text.All(character => character is '0' or '.');
    }

    private Task RefuseAsync(Handoff row, MemberHandoffDescriptor descriptor, Guid? userId, LinkRefusal refusal, CancellationToken ct)
        => links.AuditAsync("refused", descriptor.TenantId, row.ExternalSubject, userId, userId is { } actor ? Link(actor) : "anonymous",
            descriptor.RequestId, refusal.Code, ct);

    /// <summary>Pending, unexpired and within the link window (the claim path keeps its own, longer lifetime).</summary>
    private static LinkRefusal? Usable(Handoff row)
        => row.ExpiresAt <= DateTimeOffset.UtcNow ? new(HandoffExpired, "This invitation expired. Ask your platform for a fresh one.")
            : row.Status != "pending" ? new(HandoffNotPending, "This invitation has already been used or closed.")
            : DateTimeOffset.UtcNow - row.UpdatedAt > LinkWindow ? new(HandoffTooOld, "This invitation is too old to link an existing account. Ask your platform for a fresh one.")
            : null;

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
        => new(d.RequestId, d.TenantId, d.TenantName, d.TargetUserId, d.Ownership, d.Scopes, d.GrantExpiresAt, d.ReturnUrl, d.ExpiresAt, row.Status, d.MemberLabel);

    private static AZOAResult<T> Failure<T>(string message, string code) => AZOAResult<T>.FailureWithCode(message, code);

    /// <summary>A lost race: a handoff guard marker or a unique-index violation raised inside the link transaction.</summary>
    public static bool IsRaceLoss(SurrealStatementException exception)
        => exception.Message.Contains("HANDOFF_", StringComparison.Ordinal)
            || SurrealForge.Client.Idempotency.SurrealIdempotencyLedger.IsUniqueViolation(exception.Message);

    private sealed record LinkRefusal(string Code, string Message);
}
