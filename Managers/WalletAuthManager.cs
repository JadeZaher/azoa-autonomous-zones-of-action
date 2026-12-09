using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.Oidc;

namespace AZOA.WebAPI.Managers;

/// <inheritdoc/>
public sealed class WalletAuthManager : IWalletAuthManager
{
    private const string DomainPrefix = "AZOA-AUTH-v1";

    private const string OwnershipPrefix = "AZOA-WALLET-OWNERSHIP-v1";

    /// <summary>Domain separator for request-bound zero-PII OIDC keypair signup (<c>AZOA-OIDC-WALLET-v1|{requestId}|{clientId}</c>).</summary>
    public const string OidcWalletPrefix = "AZOA-OIDC-WALLET-v1";

    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);

    private const int MaxLiveChallengesPerAddress = 5;

    private readonly IWalletAuthChallengeStore _challenges;
    private readonly IWalletAuthClaimTokenStore _claimTokens;
    private readonly IUserStore _userStore;
    private readonly IWalletSignatureVerifier _signatureVerifier;
    private readonly IConfiguration _config;
    private readonly IHostEnvironment? _environment;
    private readonly ClaimInviteOptions _claimInvites;
    private readonly AZOA.WebAPI.Services.PlatformInvitations.PlatformInvitationService? _invitations;
    private readonly IOidcStore? _oidcStore;
    private readonly TimeProvider _clock;

    public WalletAuthManager(
        IWalletAuthChallengeStore challenges,
        IWalletAuthClaimTokenStore claimTokens,
        IUserStore userStore,
        IWalletSignatureVerifier signatureVerifier,
        IConfiguration config,
        IHostEnvironment? environment = null,
        ClaimInviteOptions? claimInvites = null,
        AZOA.WebAPI.Services.PlatformInvitations.PlatformInvitationService? invitations = null,
        IOidcStore? oidcStore = null,
        TimeProvider? clock = null)
    {
        _invitations = invitations;
        _oidcStore = oidcStore;
        _clock = clock ?? TimeProvider.System;
        _challenges = challenges ?? throw new ArgumentNullException(nameof(challenges));
        _claimTokens = claimTokens ?? throw new ArgumentNullException(nameof(claimTokens));
        _userStore = userStore ?? throw new ArgumentNullException(nameof(userStore));
        _signatureVerifier = signatureVerifier ?? throw new ArgumentNullException(nameof(signatureVerifier));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _environment = environment;
        _claimInvites = claimInvites ?? ClaimInviteOptions.FromConfiguration(config);
    }


    /// <inheritdoc/>
    public Task<AZOAResult<WalletChallengeResponse>> CreateChallengeAsync(
        string address, string chainType, CancellationToken ct = default)
        => IssueChallengeAsync(address, chainType, BuildDomainMessage, ct);

    /// <inheritdoc/>
    public Task<AZOAResult<WalletChallengeResponse>> CreateOwnershipChallengeAsync(
        Guid userId, Guid walletId, string address, string chainType, CancellationToken ct = default)
        => userId == Guid.Empty || walletId == Guid.Empty
            ? Task.FromResult(AZOAResult<WalletChallengeResponse>.Failure("An owner and wallet are required."))
            : IssueChallengeAsync(address, chainType,
                (chain, addr, nonce, expiresAt) => BuildOwnershipMessage(userId, walletId, chain, addr, nonce, expiresAt), ct);

    /// <inheritdoc/>
    public async Task<AZOAResult<(string Address, string ChainType)>> VerifyOwnershipProofAsync(
        Guid userId, Guid walletId, string address, string chainType, string signature, string? message, CancellationToken ct = default)
    {
        if (userId == Guid.Empty || walletId == Guid.Empty) return AZOAResult<(string, string)>.Failure("An owner and wallet are required.");
        var proof = await ConsumeAndVerifyAsync(address, chainType, signature, message,
            challenge => BuildOwnershipMessage(userId, walletId, challenge.ChainType, challenge.Address, challenge.Nonce, challenge.ExpiresAt), ct);
        return proof.IsError || proof.Result is null
            ? new AZOAResult<(string, string)> { IsError = true, Message = proof.Message, Exception = proof.Exception }
            : AZOAResult<(string, string)>.Success((proof.Result.Address, proof.Result.ChainType));
    }

    private async Task<AZOAResult<WalletChallengeResponse>> IssueChallengeAsync(
        string address, string chainType, Func<string, string, string, DateTime, string> buildMessage, CancellationToken ct)
    {
        var result = new AZOAResult<WalletChallengeResponse>();

        if (!AZOA.WebAPI.Helpers.WalletAuthIdentity.TryCreate(address, chainType, out var addr, out var chain))
        {
            result.IsError = true;
            result.Message = "address and chainType are required.";
            return result;
        }

        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).UtcDateTime;

        var liveCount = await _challenges.CountLiveByAddressAsync(addr, chain, now, ct);
        if (liveCount.IsError) return AZOAResult<WalletChallengeResponse>.Failure(liveCount.Message);
        if (liveCount.Result >= MaxLiveChallengesPerAddress)
        {
            result.IsError = true;
            result.Message = "Too many active challenges for this wallet. Try again shortly.";
            return result;
        }

        var nonce = Crypto.GenerateNonce();
        var expiresAt = now.Add(ChallengeLifetime);
        var domainMessage = buildMessage(chain, addr, nonce, expiresAt);

        var challenge = new WalletAuthChallenge
        {
            Id = Guid.NewGuid(),
            Address = addr,
            ChainType = chain,
            Nonce = nonce,
            DomainMessage = domainMessage,
            ExpiresAt = expiresAt,
            ConsumedAt = null,
            CreatedAt = now,
        };

        var created = await _challenges.CreateAsync(challenge, ct);
        if (created.IsError || created.Result is null)
        {
            result.IsError = true;
            result.Message = created.IsError ? created.Message : "Failed to create challenge.";
            result.Exception = created.Exception;
            return result;
        }

        result.Result = new WalletChallengeResponse
        {
            Address = addr,
            ChainType = chain,
            Nonce = nonce,
            Message = domainMessage,
            ExpiresAt = expiresAt,
        };
        result.Message = "Challenge issued.";
        return result;
    }


    /// <inheritdoc/>
    public async Task<AZOAResult<WalletAuthTokenResponse>> VerifyAsync(
        string address, string chainType, string signature, string? message, string? inviteToken = null, CancellationToken ct = default)
    {
        var result = new AZOAResult<WalletAuthTokenResponse>();

        var proof = await ConsumeAndVerifyAsync(address, chainType, signature, message, ct);
        if (proof.IsError || proof.Result is null)
        {
            result.IsError = true;
            result.Message = proof.Message;
            result.Exception = proof.Exception;
            return result;
        }

        var addr = proof.Result.Address;
        var chain = proof.Result.ChainType;

        var bound = await _userStore.GetByAuthWalletAsync(addr, chain, ct);
        if (bound.IsError)
        {
            result.IsError = true;
            result.Message = bound.Message;
            result.Exception = bound.Exception;
            return result;
        }

        IUser user;
        if (bound.Result is not null)
        {
            if (bound.Result.Id == NodeOperatorIdentity.UserId || !bound.Result.IsActive)
            {
                result.IsError = true;
                result.Message = "Wallet authentication is not available for this identity.";
                return result;
            }
            user = bound.Result;
        }
        else
        {
            // H-A: a first wallet sign-in IS account creation, so it asks the node's
            // self-registration switch; an already-bound wallet above always signs in.
            var mode = SelfRegistrationPolicy.ModeOf(_config, _environment);
            if (mode == RegistrationMode.Closed)
                return AZOAResult<WalletAuthTokenResponse>.FailureWithCode(
                    SelfRegistrationPolicy.DisabledMessage, SelfRegistrationPolicy.DisabledCode);
            var invited = !string.IsNullOrWhiteSpace(inviteToken);
            if (!invited && mode == RegistrationMode.InviteOnly)
                return AZOAResult<WalletAuthTokenResponse>.FailureWithCode(
                    UserManager.InvitationRequiredMessage, PlatformInvitationErrorCodes.Required);

            var createdUser = await CreateSelfOwnedWalletUserAsync(addr, chain, invited ? inviteToken : null, ct);
            if (createdUser.IsError && PlatformInvitationErrorCodes.IsInvitationRefusal(createdUser.Code))
                return AZOAResult<WalletAuthTokenResponse>.FailureWithCode(createdUser.Message, createdUser.Code!);
            if (createdUser.IsError || createdUser.Result is null)
            {
                result.IsError = true;
                result.Message = createdUser.IsError ? createdUser.Message : "Failed to create user.";
                result.Exception = createdUser.Exception;
                return result;
            }
            user = createdUser.Result;
        }

        result.Result = new WalletAuthTokenResponse
        {
            Token = GenerateLoginJwt(user),
            UserId = user.Id,
        };
        result.Message = bound.Result is not null ? "Login successful." : "User created and logged in.";
        return result;
    }


    /// <inheritdoc/>
    public async Task<AZOAResult<bool>> LinkWalletAsync(
        Guid authedUserId, string address, string chainType, string signature, string? message,
        CancellationToken ct = default)
    {
        var result = new AZOAResult<bool>();

        if (authedUserId == NodeOperatorIdentity.UserId)
        {
            result.IsError = true;
            result.Message = "Wallet authentication is not available for this identity.";
            return result;
        }

        var proof = await ConsumeAndVerifyAsync(address, chainType, signature, message, ct);
        if (proof.IsError || proof.Result is null)
        {
            result.IsError = true;
            result.Message = proof.Message;
            result.Exception = proof.Exception;
            return result;
        }

        var addr = proof.Result.Address;
        var chain = proof.Result.ChainType;

        var existingBinding = await _userStore.GetByAuthWalletAsync(addr, chain, ct);
        if (existingBinding.IsError)
        {
            result.IsError = true;
            result.Message = existingBinding.Message;
            result.Exception = existingBinding.Exception;
            return result;
        }
        if (existingBinding.Result is not null && existingBinding.Result.Id != authedUserId)
        {
            result.IsError = true;
            result.Message = "This wallet is already linked to another account.";
            return result;
        }

        var loaded = await _userStore.GetByIdAsync(authedUserId, ct);
        if (loaded.IsError || loaded.Result is null)
        {
            result.IsError = true;
            result.Message = "Authenticated user not found.";
            result.Exception = loaded.Exception;
            return result;
        }

        var user = loaded.Result;
        var expectedAddress = user.AuthWalletAddress;
        var expectedChain = user.AuthWalletChainType;
        var expectedTenant = user.OwnerTenantId;
        var expectedAuthNotBefore = user.AuthNotBefore;
        user.AuthWalletAddress = addr;
        user.AuthWalletChainType = chain;

        var saved = await _userStore.TryUpdateAuthenticationAsync(user, expectedAddress, expectedChain, expectedTenant, expectedAuthNotBefore, ct);
        if (saved.IsError || saved.Result is null)
        {
            result.IsError = true;
            result.Message = saved.IsError ? saved.Message : "Failed to link wallet.";
            result.Exception = saved.Exception;
            return result;
        }

        result.Result = true;
        result.Message = "Wallet linked.";
        return result;
    }


    /// <inheritdoc/>
    public async Task<AZOAResult<ClaimInviteResponse>> CreateClaimInviteAsync(
        Guid tenantId, Guid childUserId, CancellationToken ct = default)
    {
        var result = new AZOAResult<ClaimInviteResponse>();

        var loaded = await _userStore.GetByIdAsync(childUserId, ct);
        if (loaded.IsError || loaded.Result is null
            || loaded.Result.OwnerTenantId is null
            || loaded.Result.OwnerTenantId.Value != tenantId)
        {
            result.IsError = true;
            result.Message = TenantAuthorizationError.NotFound + "No such child user for this tenant.";
            return result;
        }

        var now = DateTime.UtcNow;
        var expiresAt = now.Add(_claimInvites.Lifetime);
        // The raw token lives only here and in the member's delivered link; storage holds its digest.
        var rawToken = Crypto.GenerateNonce();
        var invite = new WalletAuthClaimToken
        {
            Id = Guid.NewGuid(),
            TokenHash = OpaqueTokenDigest.Compute(rawToken),
            TargetUserId = childUserId,
            TenantId = tenantId,
            ExpiresAt = expiresAt,
            ConsumedAt = null,
            CreatedAt = now,
        };

        var created = await _claimTokens.CreateAsync(invite, ct);
        if (created.IsError || created.Result is null)
        {
            result.IsError = true;
            result.Message = created.IsError ? created.Message : "Failed to create claim invite.";
            result.Exception = created.Exception;
            return result;
        }

        result.Result = new ClaimInviteResponse
        {
            // A tenant holding the token could claim the member's account with a password it chose.
            ClaimToken = _claimInvites.ReturnTokenToTenant ? rawToken : null,
            TargetUserId = childUserId,
            ExpiresAt = expiresAt,
        };
        result.Message = "Claim invite issued.";
        return result;
    }


    /// <inheritdoc/>
    public async Task<AZOAResult<WalletAuthTokenResponse>> ClaimAsync(
        Guid expectedUserId,
        string? claimToken,
        string? newPassword,
        string? address,
        string? chainType,
        string? signature,
        string? message,
        CancellationToken ct = default)
    {
        var result = new AZOAResult<WalletAuthTokenResponse>();
        var now = DateTime.UtcNow;

        if (string.IsNullOrWhiteSpace(claimToken))
            return AZOAResult<WalletAuthTokenResponse>.Failure("A live claim invite is required.");
        var presentedToken = claimToken.Trim();
        var tokenRow = await _claimTokens.GetByTokenHashAsync(OpaqueTokenDigest.Compute(presentedToken), ct);
        if (tokenRow.IsError) return AZOAResult<WalletAuthTokenResponse>.Failure(tokenRow.Message);
        // Matches is the authority, not the lookup: it refuses legacy plaintext rows and compares in constant time.
        if (tokenRow.Result is not { } invite || !OpaqueTokenDigest.Matches(invite.TokenHash, presentedToken) || !invite.IsLiveAt(now))
            return AZOAResult<WalletAuthTokenResponse>.Failure(TenantAuthorizationError.NotFound + "Invalid or expired claim token.");
        if (expectedUserId == Guid.Empty || invite.TargetUserId != expectedUserId)
            return AZOAResult<WalletAuthTokenResponse>.Failure(TenantAuthorizationError.NotFound + "Invalid or expired claim token.");
        var targetUserId = invite.TargetUserId;
        var invitedTenant = invite.TenantId;

        if (targetUserId == NodeOperatorIdentity.UserId)
        {
            result.IsError = true;
            result.Message = TenantAuthorizationError.NotFound + "No such user to claim.";
            return result;
        }

        var loaded = await _userStore.GetByIdAsync(targetUserId, ct);
        if (loaded.IsError || loaded.Result is null)
        {
            result.IsError = true;
            result.Message = TenantAuthorizationError.NotFound + "No such user to claim.";
            result.Exception = loaded.Exception;
            return result;
        }
        var user = loaded.Result;
        var expectedAddress = user.AuthWalletAddress;
        var expectedChain = user.AuthWalletChainType;
        var expectedTenant = user.OwnerTenantId;
        var expectedAuthNotBefore = user.AuthNotBefore;

        if (!expectedTenant.HasValue || invitedTenant != expectedTenant || !user.IsActive)
            return AZOAResult<WalletAuthTokenResponse>.FailureWithCode("The user is no longer claimable.", AzoaErrorCodes.Conflict);
        var hasPassword = !string.IsNullOrWhiteSpace(newPassword);
        var hasWallet = !string.IsNullOrWhiteSpace(address)
                        || !string.IsNullOrWhiteSpace(chainType)
                        || !string.IsNullOrWhiteSpace(signature);

        if (hasPassword == hasWallet)
        {
            result.IsError = true;
            result.Message = "Provide exactly one user-side credential: a new password OR a wallet-challenge signature.";
            return result;
        }

        if (hasPassword)
        {
            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
            user.AuthWalletAddress = null;
            user.AuthWalletChainType = null;
        }
        else
        {
            var proof = await ConsumeAndVerifyAsync(address ?? string.Empty, chainType ?? string.Empty, signature ?? string.Empty, message, ct);
            if (proof.IsError || proof.Result is null)
            {
                result.IsError = true;
                result.Message = proof.Message;
                result.Exception = proof.Exception;
                return result;
            }

            var addr = proof.Result.Address;
            var chain = proof.Result.ChainType;

            var existingBinding = await _userStore.GetByAuthWalletAsync(addr, chain, ct);
            if (existingBinding.IsError)
            {
                result.IsError = true;
                result.Message = existingBinding.Message;
                result.Exception = existingBinding.Exception;
                return result;
            }
            if (existingBinding.Result is not null && existingBinding.Result.Id != user.Id)
            {
                result.IsError = true;
                result.Message = "This wallet is already linked to another account.";
                return result;
            }

            user.AuthWalletAddress = addr;
            user.AuthWalletChainType = chain;
            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)));
        }

        user.OwnerTenantId = null;          // IDOR-safe sever (AC3)
        user.AuthNotBefore = expectedAuthNotBefore > now ? expectedAuthNotBefore : now;
        user.IsActive = true;

        var saved = await _userStore.TryClaimAuthenticationAsync(user, expectedAddress, expectedChain, expectedTenant.Value, expectedAuthNotBefore, invite, ct);
        if (saved.IsError || saved.Result is null)
        {
            result.IsError = true;
            result.Message = saved.IsError ? saved.Message : "Failed to claim user.";
            result.Exception = saved.Exception;
            return result;
        }


        result.Result = new WalletAuthTokenResponse
        {
            Token = GenerateLoginJwt(saved.Result),
            UserId = saved.Result.Id,
        };
        result.Message = "User claimed.";
        return result;
    }

    /// <summary>Builds the exact UTF-8 string a client keypair signs for <c>POST /connect/authorize/{requestId}/wallet-signup</c>.</summary>
    public static string BuildOidcWalletMessage(string requestId, string clientId) => $"{OidcWalletPrefix}|{requestId}|{clientId}";

    /// <inheritdoc/>
    public async Task<AZOAResult<OidcWalletSignupSession>> AuthenticateForOidcClientAsync(
        string address, string chainType, string signature, ClientSignupAuthorization authorization, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        var effectiveChain = string.IsNullOrWhiteSpace(chainType) && address?.Trim().StartsWith("did:key:z", StringComparison.Ordinal) == true
            ? "did:key"
            : chainType;
        if (!AZOA.WebAPI.Helpers.WalletAuthIdentity.TryCreate(address, effectiveChain, out var addr, out var chain)
            || string.IsNullOrWhiteSpace(signature)
            || !AZOA.WebAPI.Helpers.ByteEncoding.TryDecodeSignature(signature, out var signatureBytes))
        {
            return AZOAResult<OidcWalletSignupSession>.FailureWithCode(
                "address, chainType and a valid signature are required.", AzoaErrorCodes.InvalidRequest);
        }

        if (_oidcStore is null || await LoadLiveOidcSignupPendingAsync(authorization.RequestId, ct) is not { } pending)
            return AZOAResult<OidcWalletSignupSession>.FailureWithCode(
                "The sign-up request is not available.", ClientSignupAuthorization.RequestInvalidCode);

        var messageBytes = Encoding.UTF8.GetBytes(BuildOidcWalletMessage(authorization.RequestId, pending.ClientId));
        bool verified;
        try
        {
            verified = _signatureVerifier.Verify(chain, addr, messageBytes, signatureBytes);
        }
        catch (NotSupportedException)
        {
            verified = false;
        }
        if (!verified)
            return AZOAResult<OidcWalletSignupSession>.FailureWithCode("Signature verification failed.", OidcErrors.InvalidGrant);

        // Single-use CAS per pending authorize request; deliberate operator AllowSignup + live cryptographic key proof
        // permits Tier 1 pseudonymous OIDC onboarding even when public Registration:Enabled=false.
        if (!await _oidcStore.TryClaimSignupAsync(authorization.RequestId, ct))
            return AZOAResult<OidcWalletSignupSession>.FailureWithCode(
                "The sign-up request was already used.", ClientSignupAuthorization.RequestClaimedCode);

        var bound = await _userStore.GetByAuthWalletAsync(addr, chain, ct);
        if (bound.IsError)
            return AZOAResult<OidcWalletSignupSession>.Failure(bound.Message);

        IUser user;
        bool created;
        if (bound.Result is not null)
        {
            if (bound.Result.Id == NodeOperatorIdentity.UserId || !bound.Result.IsActive || bound.Result.OwnerTenantId is not null)
                return AZOAResult<OidcWalletSignupSession>.FailureWithCode(
                    "Wallet authentication is not available for this identity.", OidcErrors.AccessDenied);
            user = bound.Result;
            created = false;
        }
        else
        {
            var createdUser = await CreateSelfOwnedWalletUserAsync(addr, chain, inviteToken: null, ct);
            if (createdUser.IsError || createdUser.Result is null)
                return AZOAResult<OidcWalletSignupSession>.Failure(
                    createdUser.IsError ? createdUser.Message : "Failed to create wallet account.");
            user = createdUser.Result;
            created = true;
        }

        return AZOAResult<OidcWalletSignupSession>.Success(
            new OidcWalletSignupSession(GenerateLoginJwt(user), user.Id, created),
            created ? "Wallet user created and logged in." : "Wallet user logged in.");
    }

    private async Task<AZOA.WebAPI.Models.Oidc.OidcPendingRequest?> LoadLiveOidcSignupPendingAsync(string requestId, CancellationToken ct)
    {
        var pending = await _oidcStore!.GetPendingAsync(requestId, ct);
        return pending is { Kind: "authorize" }
            && pending.ExpiresAt > _clock.GetUtcNow()
            && (pending.Prompt ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("create")
            && await _oidcStore.GetClientAsync(pending.ClientId, ct) is { Status: "active", AllowSignup: true }
                ? pending
                : null;
    }


    private Task<AZOAResult<WalletAuthChallenge>> ConsumeAndVerifyAsync(
        string address, string chainType, string signature, string? clientMessage, CancellationToken ct)
        => ConsumeAndVerifyAsync(address, chainType, signature, clientMessage,
            challenge => BuildDomainMessage(challenge.ChainType, challenge.Address, challenge.Nonce, challenge.ExpiresAt), ct);

    /// <summary>Consumes the addressed live challenge (the one the signed message names, else the latest) after checking it was
    /// issued for exactly <paramref name="expectedMessage"/>'s purpose, then verifies the signature.</summary>
    private async Task<AZOAResult<WalletAuthChallenge>> ConsumeAndVerifyAsync(
        string address, string chainType, string signature, string? clientMessage,
        Func<WalletAuthChallenge, string> expectedMessage, CancellationToken ct)
    {
        var result = new AZOAResult<WalletAuthChallenge>();

        if (!AZOA.WebAPI.Helpers.WalletAuthIdentity.TryCreate(address, chainType, out var addr, out var chain) || string.IsNullOrWhiteSpace(signature))
        {
            result.IsError = true;
            result.Message = "address, chainType and signature are required.";
            return result;
        }

        var now = DateTime.UtcNow;

        var lookup = MessageNonce(clientMessage) is { } namedNonce
            ? await _challenges.GetByNonceAsync(namedNonce, ct)
            : await _challenges.GetLatestLiveByAddressAsync(addr, chain, now, ct);
        if (lookup.IsError)
        {
            result.IsError = true;
            result.Message = lookup.Message;
            result.Exception = lookup.Exception;
            return result;
        }
        var challenge = lookup.Result;
        if (challenge is null)
        {
            result.IsError = true;
            result.Message = "No active challenge for this wallet. Request a new challenge.";
            return result;
        }

        var boundChain = string.Equals(challenge.ChainType, chain, StringComparison.Ordinal);
        var boundAddress = string.Equals(challenge.Address, addr, StringComparison.Ordinal);
        var msg = challenge.DomainMessage;
        var wellFormed = string.Equals(msg, expectedMessage(challenge), StringComparison.Ordinal);
        if (!boundChain || !boundAddress || !wellFormed)
        {
            result.IsError = true;
            result.Message = "Challenge validation failed.";
            return result;
        }
        if (clientMessage is not null && !string.Equals(clientMessage, challenge.DomainMessage, StringComparison.Ordinal))
        {
            result.IsError = true;
            result.Message = "Signed message does not match the issued challenge.";
            return result;
        }

        var consumed = await _challenges.TryConsumeAsync(challenge.Nonce, now, ct);
        if (consumed.IsError || !consumed.Result)
        {
            result.IsError = true;
            result.Message = "Challenge already used or expired. Request a new challenge.";
            result.Exception = consumed.Exception;
            return result;
        }

        if (!AZOA.WebAPI.Helpers.ByteEncoding.TryDecodeSignature(signature, out var signatureBytes))
        {
            result.IsError = true;
            result.Message = "Signature is not valid base64 or hex.";
            return result;
        }

        var messageBytes = System.Text.Encoding.UTF8.GetBytes(challenge.DomainMessage);

        bool ok;
        try
        {
            ok = _signatureVerifier.Verify(chain, addr, messageBytes, signatureBytes);
        }
        catch (NotSupportedException ex)
        {
            result.IsError = true;
            result.Message = $"Wallet auth is not supported for chain '{chain}'.";
            result.Exception = ex;
            return result;
        }

        if (!ok)
        {
            result.IsError = true;
            result.Message = "Signature verification failed.";
            return result;
        }

        result.Result = challenge;
        result.Message = "Verified.";
        return result;
    }


    private async Task<AZOAResult<IUser>> CreateSelfOwnedWalletUserAsync(
        string address, string chainType, string? inviteToken, CancellationToken ct)
    {
        var prefix = address.Length <= 12 ? address : address[..12];
        var digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"azoa-auth-wallet:v1:{chainType}:{address}"));
        var userId = new Guid(digest.AsSpan(0, 16));
        var unique = userId.ToString("N")[..8];
        var handle = $"wallet-{chainType}-{prefix}-{unique}".ToLowerInvariant();

        var user = new User
        {
            Id = userId,
            Username = handle,
            Email = $"{handle}@wallet.azoa.local",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString("N")),
            IsActive = true,
            IsVerified = false,
            OwnerTenantId = null,
            AuthWalletAddress = address,
            AuthWalletChainType = chainType,
        };

        if (inviteToken is not null)
        {
            // Email-bound invitations cannot be satisfied: a wallet proves no address (email = null).
            if (_invitations is null)
                return AZOAResult<IUser>.FailureWithCode("This invitation is not valid.", PlatformInvitationErrorCodes.Invalid);
            var invited = await _invitations.CreateInvitedAccountAsync(inviteToken, user, null, ct);
            if (!invited.IsError || PlatformInvitationErrorCodes.IsInvitationRefusal(invited.Code)) return invited;
            var raced = await _userStore.GetByAuthWalletAsync(address, chainType, ct);
            return !raced.IsError && raced.Result is { IsActive: true } ? raced : invited;
        }
        var created = await _userStore.CreateIfAbsentAsync(user, ct);
        if (!created.IsError)
            return created.Result is { IsActive: true } existing && existing.AuthWalletAddress == address && existing.AuthWalletChainType == chainType
                ? created : AZOAResult<IUser>.Failure("The wallet identity admission conflicts with an existing account.");
        var winner = await _userStore.GetByAuthWalletAsync(address, chainType, ct);
        return !winner.IsError && winner.Result is { IsActive: true } ? winner : created;
    }


    private string BuildDomainMessage(string chainType, string address, string nonce, DateTime expiresAtUtc)
    {
        var issuer = _config["Jwt:Issuer"] ?? string.Empty;
        var audience = _config["Jwt:Audience"] ?? string.Empty;
        var expiryIso = expiresAtUtc.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        var sb = new StringBuilder();
        sb.Append(DomainPrefix).Append('\n');
        sb.Append("issuer:").Append(issuer).Append('\n');
        sb.Append("audience:").Append(audience).Append('\n');
        sb.Append("chain:").Append(chainType).Append('\n');
        sb.Append("address:").Append(address).Append('\n');
        sb.Append("nonce:").Append(nonce).Append('\n');
        sb.Append("expires:").Append(expiryIso);
        return sb.ToString();
    }


    /// <summary>Purpose-bound ownership-proof text naming the AZOA user and wallet, so a login signature cannot be relayed (RV-L4-03).</summary>
    private string BuildOwnershipMessage(Guid userId, Guid walletId, string chainType, string address, string nonce, DateTime expiresAtUtc)
    {
        var expiryIso = expiresAtUtc.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        return new StringBuilder()
            .Append(OwnershipPrefix).Append('\n')
            .Append("purpose:wallet-ownership-proof").Append('\n')
            .Append("issuer:").Append(_config["Jwt:Issuer"] ?? string.Empty).Append('\n')
            .Append("audience:").Append(_config["Jwt:Audience"] ?? string.Empty).Append('\n')
            .Append("user:").Append(userId.ToString("D")).Append('\n')
            .Append("wallet:").Append(walletId.ToString("D")).Append('\n')
            .Append("chain:").Append(chainType).Append('\n')
            .Append("address:").Append(address).Append('\n')
            .Append("nonce:").Append(nonce).Append('\n')
            .Append("expires:").Append(expiryIso)
            .ToString();
    }

    /// <summary>The <c>nonce:</c> line of a client-echoed challenge message, or null.</summary>
    private static string? MessageNonce(string? message)
        => message?.Split('\n').Select(line => line.TrimEnd('\r'))
            .FirstOrDefault(line => line.StartsWith("nonce:", StringComparison.Ordinal)) is { Length: > 6 } line ? line[6..] : null;

    private string GenerateLoginJwt(IUser user)
        => AZOA.WebAPI.Services.Auth.UserLoginTokenIssuer.BuildLoginToken(_config, user);
}
