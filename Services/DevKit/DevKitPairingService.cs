using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.DeveloperAccess;
using AZOA.WebAPI.Models.DevKit;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.DeveloperAccess;
using AZOA.WebAPI.Services.OperatorAttestation;

using ApiKey = AZOA.WebAPI.Models.ApiKey;

namespace AZOA.WebAPI.Services.DevKit;

/// <summary>Device-style login pairing that mints a DevKit API key; see <c>Services/DevKit/AGENTS.md</c>.</summary>
public sealed class DevKitPairingService(
    IDevKitPairingStore store,
    IApiKeyStore apiKeys,
    IUserStore users,
    DeveloperAccessService developerAccess,
    DevKitSettings settings,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<DevKitPairingService> logger)
{
    private const int MaxClientNameLength = 40;
    private const string UnnamedClient = "Unnamed tool";
    private const int CodeCollisionRetries = 5;

    /// <summary>Whether the deployment is a test environment right now; an unreadable posture is not one.</summary>
    public bool IsTestEnvironment() => OperatorAttestationPosture.Evaluate(configuration).Allowed;

    private bool Available() => settings.Enabled && IsTestEnvironment();

    private static AZOAResult<T> Refuse<T>(string message, string code) => AZOAResult<T>.FailureWithCode(message, code);

    private static AZOAResult<T> Unavailable<T>()
        => Refuse<T>("The developer kit login is not available here.", DevKitCodes.Unavailable);

    /// <summary>Same character rules as a community display name (NFKC, ASCII letters, digits, space, hyphen, underscore), capped at 40.</summary>
    public static string SanitizeClientName(string? raw)
    {
        var trimmed = raw?.Normalize(System.Text.NormalizationForm.FormKC).Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxClientNameLength)
            return UnnamedClient;
        var shown = CommunityMetadataKeys.DisplayName(trimmed);
        return shown == CommunityMetadataKeys.AnonymousAuthor ? UnnamedClient : shown;
    }

    /// <summary>Anonymous: a tool starts a pairing and receives the code the member will type.</summary>
    public async Task<AZOAResult<DevKitPairingStarted>> StartAsync(DevKitPairingStartBody? body, string? requesterHint, CancellationToken ct)
    {
        if (!Available())
            return Unavailable<DevKitPairingStarted>();
        if (body is null || !string.Equals(body.Preset, DevKitPresets.Author, StringComparison.Ordinal) || !DevKitCrypto.IsChallenge(body.CodeChallenge))
            return Refuse<DevKitPairingStarted>("Send preset \"author\" and an S256 code challenge.", DevKitCodes.InvalidRequest);

        if (settings.VerificationUrl is not { } verificationUrl)
            return Refuse<DevKitPairingStarted>(
                "Developer tool sign-in is not set up on this server yet: the operator must configure the public site address. Nothing was started.",
                DevKitCodes.NotConfigured);

        var now = clock.GetUtcNow();
        for (var attempt = 0; attempt < CodeCollisionRetries; attempt++)
        {
            var code = DevKitCrypto.NewUserCode();
            var row = new DevkitPairing
            {
                Id = DevKitCrypto.NewPairingId(),
                ClientName = SanitizeClientName(body.ClientName),
                Preset = DevKitPresets.Author,
                UserCodeHash = DevKitCrypto.HashCode(code),
                ChallengeHash = DevKitCrypto.HashChallenge(body.CodeChallenge!),
                Status = "pending",
                CreatedAt = now,
                ExpiresAt = now + settings.PairingLifetime,
                RequesterHint = requesterHint,
            };
            if (await store.TryCreateAsync(row, ct))
                return AZOAResult<DevKitPairingStarted>.Success(new DevKitPairingStarted(
                    row.Id, code, verificationUrl, settings.PollIntervalSeconds, (int)settings.PairingLifetime.TotalSeconds));
        }
        return Refuse<DevKitPairingStarted>("Could not start a pairing; try again.", DevKitCodes.TemporarilyUnavailable);
    }

    /// <summary>Member: shows what a typed code would allow. Wrong codes spend the member's attempt budget.</summary>
    public async Task<AZOAResult<DevKitPairingView>> LookupAsync(Guid memberId, string? typedCode, CancellationToken ct)
    {
        if (!Available())
            return Unavailable<DevKitPairingView>();
        var found = await FindPendingAsync(memberId, typedCode, ct);
        return found.Failure is { } failure
            ? Refuse<DevKitPairingView>(failure.Message, failure.Code)
            : AZOAResult<DevKitPairingView>.Success(new DevKitPairingView(
                found.Row!.ClientName, DevKitPresets.AuthorScopeDescriptions, found.Row.RequesterHint, found.Row.ExpiresAt, settings.KeyLifetimeDays));
    }

    /// <summary>Member: approves a pairing. Needs developer access as stored right now, and a test environment.</summary>
    public async Task<AZOAResult<DevKitDecisionView>> ApproveAsync(Guid memberId, string? typedCode, CancellationToken ct)
    {
        if (!Available())
            return Unavailable<DevKitDecisionView>();
        if (!await developerAccess.HasDeveloperRoleAsync(memberId, ct))
            return Refuse<DevKitDecisionView>(
                "Signing in a developer tool needs developer access. Request it from the Developer access page.",
                DeveloperAccessCodes.Required);
        return await DecideAsync(memberId, typedCode, "approved", ct);
    }

    /// <summary>Member: refuses a pairing; any signed-in member may, so a phishing code can always be killed.</summary>
    public Task<AZOAResult<DevKitDecisionView>> DenyAsync(Guid memberId, string? typedCode, CancellationToken ct)
        => settings.Enabled ? DecideAsync(memberId, typedCode, "denied", ct) : Task.FromResult(Unavailable<DevKitDecisionView>());

    private async Task<AZOAResult<DevKitDecisionView>> DecideAsync(Guid memberId, string? typedCode, string status, CancellationToken ct)
    {
        var found = await FindPendingAsync(memberId, typedCode, ct);
        if (found.Failure is { } failure)
            return Refuse<DevKitDecisionView>(failure.Message, failure.Code);
        if (!await store.TryDecideAsync(found.Row!.Id, status, memberId.ToString("N"), clock.GetUtcNow(), ct))
            return Refuse<DevKitDecisionView>("That code is no longer waiting.", DevKitCodes.CodeNotFound);
        logger.LogInformation("DevKit pairing {Outcome} by member {MemberId}.", status, memberId);
        return AZOAResult<DevKitDecisionView>.Success(new DevKitDecisionView(found.Row.ClientName, status));
    }

    private sealed record Found(DevkitPairing? Row, (string Message, string Code)? Failure);

    /// <summary>Counts the attempt first, then resolves the code; found and not-found are the only answers a caller can tell apart.</summary>
    private async Task<Found> FindPendingAsync(Guid memberId, string? typedCode, CancellationToken ct)
    {
        var marker = await store.RecordAttemptAsync(memberId.ToString("N"), clock.GetUtcNow(), settings.AttemptWindow, settings.WrongCodeCeiling, ct);
        if (marker.CountInWindow > settings.WrongCodeCeiling)
            return new Found(null, ("Too many wrong codes. Try again in a few minutes.", DevKitCodes.TooManyAttempts));

        var normalized = DevKitCrypto.NormalizeCode(typedCode);
        var row = normalized is null ? null : await store.GetByCodeHashAsync(DevKitCrypto.HashCode(normalized), ct);
        if (row is not { Status: "pending" } || row.ExpiresAt <= clock.GetUtcNow())
            return new Found(null, ("No waiting sign-in matches that code.", DevKitCodes.CodeNotFound));

        await store.ClearAttemptAsync(memberId.ToString("N"), marker.Id, ct);
        return new Found(row, null);
    }

    /// <summary>Anonymous: the starting tool polls with its verifier; the key is revealed once, to the holder of the verifier only.</summary>
    public async Task<AZOAResult<DevKitTokenView>> RedeemAsync(string pairingId, string? verifier, CancellationToken ct)
    {
        if (!Available())
            return Unavailable<DevKitTokenView>();
        var invalid = Refuse<DevKitTokenView>("That sign-in cannot be completed.", DevKitCodes.InvalidGrant);
        if (!DevKitCrypto.IsVerifier(verifier) || !DevKitCrypto.IsPairingId(pairingId))
            return invalid;

        var row = await store.GetAsync(pairingId, ct);
        // The verifier is checked before any status is revealed: knowing a pairing id alone learns nothing.
        if (row is null || !DevKitCrypto.VerifierMatches(verifier!, row.ChallengeHash))
            return invalid;

        var now = clock.GetUtcNow();
        if (row.Status == "redeemed")
            return invalid;
        if (row.Status == "denied")
            return Refuse<DevKitTokenView>("The sign-in was refused.", DevKitCodes.AccessDenied);
        if (row.ExpiresAt <= now)
            return Refuse<DevKitTokenView>("The sign-in expired. Start again.", DevKitCodes.ExpiredToken);

        var interval = settings.PollIntervalSeconds;
        if (interval > 0 && !await store.TryClaimPollAsync(row.Id, now, TimeSpan.FromSeconds(interval), ct))
            return Refuse<DevKitTokenView>("Polling too fast.", DevKitCodes.SlowDown);
        if (row.Status != "approved")
            return Refuse<DevKitTokenView>("Waiting for the member to approve.", DevKitCodes.AuthorizationPending);

        var memberId = Guid.ParseExact(row.DecidedBy!, "N");
        // The role is read again here: an approval does not outlive a demotion that happened while the tool waited.
        if (!await developerAccess.HasDeveloperRoleAsync(memberId, ct))
            return Refuse<DevKitTokenView>("The member no longer has developer access.", DevKitCodes.AccessDenied);

        // Single use: only the caller whose compare-and-set moves approved to redeemed may mint.
        if (!await store.TryRedeemAsync(row.Id, now, ct))
            return invalid;

        var rawKey = ApiKeyAuthenticationHandler.GenerateRawKey();
        var apiKey = new ApiKey
        {
            UserId = memberId,
            Name = $"AZOA DevKit ({row.ClientName})",
            KeyHash = ApiKeyAuthenticationHandler.HashKey(rawKey),
            KeyPrefix = rawKey[..16],
            ExpiresAt = now.UtcDateTime.AddDays(settings.KeyLifetimeDays),
            Scopes = DevKitPresets.AuthorScopes,
        };
        try
        {
            await apiKeys.CreateAsync(apiKey, ct);
        }
        catch (InvalidOperationException exception)
        {
            // The pairing is already consumed, so the tool must start over. Fixed text and exception type only: store errors can echo values.
            logger.LogError("DevKit key mint failed for pairing {PairingId}: {ExceptionType}.", row.Id, exception.GetType().Name);
            await RemoveHalfCreatedKeyAsync(apiKey.Id, memberId, ct);
            return Refuse<DevKitTokenView>("Could not create the key. Start the sign-in again.", DevKitCodes.TemporarilyUnavailable);
        }
        logger.LogInformation("DevKit key {KeyId} minted for member {MemberId}.", apiKey.Id, memberId);
        return AZOAResult<DevKitTokenView>.Success(new DevKitTokenView(rawKey, apiKey.Id, apiKey.Scopes!, apiKey.ExpiresAt!.Value));
    }

    /// <summary>The key store creates the row and then writes its scopes; if the second step failed, no scopeless row may remain.</summary>
    private async Task RemoveHalfCreatedKeyAsync(Guid keyId, Guid memberId, CancellationToken ct)
    {
        try
        {
            await apiKeys.DeleteAsync(keyId, memberId, ct);
        }
        catch (InvalidOperationException exception)
        {
            logger.LogError("DevKit could not remove a half-created key {KeyId}: {ExceptionType}.", keyId, exception.GetType().Name);
        }
    }

    /// <summary>Key caller: who this key is.</summary>
    public async Task<AZOAResult<DevKitWhoAmIView>> WhoAmIAsync(Guid memberId, Guid keyId, CancellationToken ct)
    {
        var key = await apiKeys.GetByIdForUserAsync(keyId, memberId, ct);
        if (key is null)
            return Refuse<DevKitWhoAmIView>("Key not found.", AzoaErrorCodes.NotFound);
        var member = await users.GetByIdAsync(memberId, ct);
        var displayName = member is { IsError: false, Result: { } user } ? CommunityMetadataKeys.DisplayName(user.Username) : null;
        var scopes = (key.Scopes ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return AZOAResult<DevKitWhoAmIView>.Success(new DevKitWhoAmIView(memberId, displayName, key.Name, scopes, key.ExpiresAt, IsTestEnvironment()));
    }

    /// <summary>Key caller: revokes the key it is calling with.</summary>
    public async Task<AZOAResult<bool>> EndSessionAsync(Guid memberId, Guid keyId, CancellationToken ct)
        => await apiKeys.RevokeAsync(keyId, memberId, clock.GetUtcNow().UtcDateTime, ct)
            ? AZOAResult<bool>.Success(true, "Signed out.")
            : Refuse<bool>("Key not found.", AzoaErrorCodes.NotFound);
}
