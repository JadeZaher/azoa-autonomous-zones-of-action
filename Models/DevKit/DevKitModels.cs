namespace AZOA.WebAPI.Models.DevKit;

/// <summary>Stable codes of the DevKit pairing routes; the token codes follow the OAuth device-grant names so tools can reuse their handling.</summary>
public static class DevKitCodes
{
    public const string AuthorizationPending = "authorization_pending";
    public const string SlowDown = "slow_down";
    public const string ExpiredToken = "expired_token";
    public const string AccessDenied = "access_denied";
    public const string InvalidGrant = "invalid_grant";
    public const string InvalidRequest = "invalid_request";
    public const string CodeNotFound = "DEVKIT_CODE_NOT_FOUND";
    public const string TooManyAttempts = "DEVKIT_TOO_MANY_ATTEMPTS";
    public const string Unavailable = "DEVKIT_UNAVAILABLE";
    public const string NotConfigured = "DEVKIT_NOT_CONFIGURED";
    public const string TemporarilyUnavailable = "DEVKIT_TEMPORARILY_UNAVAILABLE";
}

/// <summary>Fixed server-side vocabulary of the DevKit login.</summary>
public static class DevKitPresets
{
    public const string Author = "author";

    /// <summary>Scopes the author preset mints; never taken from a request.</summary>
    public const string AuthorScopes = "dapp:develop,action:execute";

    /// <summary>What the member is told the author preset allows, in plain words.</summary>
    public static readonly IReadOnlyList<string> AuthorScopeDescriptions =
    [
        "Create, edit and publish workflows as you",
        "Run workflows in test mode as you",
    ];
}

/// <summary>Body of <c>POST /api/devkit/pairings</c>.</summary>
public sealed class DevKitPairingStartBody
{
    public string? ClientName { get; set; }

    /// <summary>Only <c>author</c>.</summary>
    public string? Preset { get; set; }

    /// <summary>S256 PKCE challenge: base64url(SHA-256(verifier)), 43 characters.</summary>
    public string? CodeChallenge { get; set; }
}

/// <summary>What the starting tool shows and polls with.</summary>
public sealed record DevKitPairingStarted(string PairingId, string UserCode, string VerificationUrl, int IntervalSeconds, int ExpiresInSeconds);

/// <summary>Body of lookup, approve and deny: the code the member typed.</summary>
public sealed class DevKitCodeBody
{
    public string? Code { get; set; }
}

/// <summary>What the member sees before deciding.</summary>
public sealed record DevKitPairingView(string ClientName, IReadOnlyList<string> Permissions, string? RequestedFrom, DateTimeOffset ExpiresAt, int KeyLifetimeDays);

/// <summary>Result of an approve or deny.</summary>
public sealed record DevKitDecisionView(string ClientName, string Outcome);

/// <summary>Body of <c>POST /api/devkit/pairings/{id}/token</c>.</summary>
public sealed class DevKitTokenBody
{
    public string? CodeVerifier { get; set; }
}

/// <summary>The one-time reveal of the minted key.</summary>
public sealed record DevKitTokenView(string Key, Guid KeyId, string Scopes, DateTime ExpiresAt);

/// <summary>Who the calling DevKit key is.</summary>
public sealed record DevKitWhoAmIView(Guid MemberId, string? DisplayName, string KeyName, IReadOnlyList<string> Scopes, DateTime? ExpiresAt, bool IsTestEnvironment);
