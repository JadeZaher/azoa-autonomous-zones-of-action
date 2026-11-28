using System.Text.Json.Serialization;

namespace AZOA.WebAPI.Models.Oidc;

/// <summary>Public subset of a parked authorize request, for the login page.</summary>
public sealed record PublicAuthorizeRequest(string ClientName, string ClientDomain, bool FirstParty, IReadOnlyList<string> Prompt, bool CanCreateAccount);

/// <summary>Per-user view of a parked authorize request; <c>EmailProven</c> means a mailbox proof matches the current address.</summary>
public sealed record AuthorizeContextResponse(
    bool MembershipExists, bool ConsentRequired, bool AzoaScopeOffered, bool EmailOffered, bool EmailProven, string TenantName);

/// <summary>Body of <c>POST connect/authorize/{id}/complete</c>; consent can be required but never waived by the body.</summary>
public sealed class CompleteAuthorizeRequest
{
    public bool? ShareAzoaId { get; set; }
    public bool? Consent { get; set; }
}

/// <summary>Where the frontend sends the browser next.</summary>
public sealed record RedirectResponse(string RedirectUri);

public sealed class SharingRequest
{
    public bool ShareAzoaId { get; set; }
}

public sealed record MembershipView(string TenantId, string Name, string? Domain, string Status, bool ShareAzoaId, bool FirstParty, DateTimeOffset JoinedAt, IReadOnlyList<string> CanSee);

public sealed class EmailProofConfirmRequest
{
    public string Code { get; set; } = string.Empty;
}

public sealed class RegisterClientRequest
{
    public string DisplayName { get; set; } = string.Empty;
    public string VerifiedDomain { get; set; } = string.Empty;
    public string? TenantId { get; set; }
    public bool FirstParty { get; set; }
    public bool AllowSignup { get; set; }
    public bool Confidential { get; set; }
    public List<string> RedirectUris { get; set; } = new();
    public List<string> PostLogoutRedirectUris { get; set; } = new();
    public string? StepUpWebhookUrl { get; set; }
    public DateTimeOffset? DnsVerifiedAt { get; set; }
}

/// <summary>Registration result; <see cref="ClientSecret"/> is shown exactly once.</summary>
public sealed record RegisterClientResponse(string ClientId, string? ClientSecret);

/// <summary>Allowlist projection of a client for operators.</summary>
public sealed record ClientView(string ClientId, string DisplayName, string VerifiedDomain, string? TenantId, bool FirstParty, bool AllowSignup, string Status, IReadOnlyList<string> RedirectUris);

/// <summary>Body of <c>POST connect/authorize/{id}/signup</c>.</summary>
public sealed class ClientSignupRequest
{
    public string Username { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public sealed record RotateKeysResponse(string OidcKid, string WebhookKid);

/// <summary>OAuth token endpoint response.</summary>
public sealed class OidcTokenResponse
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = string.Empty;
    [JsonPropertyName("id_token")] public string IdToken { get; set; } = string.Empty;
    [JsonPropertyName("token_type")] public string TokenType { get; set; } = "Bearer";
    [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
}

/// <summary>OAuth error body (RFC 6749 §5.2).</summary>
public sealed class OidcErrorResponse
{
    [JsonPropertyName("error")] public string Error { get; set; } = string.Empty;
    [JsonPropertyName("error_description")] public string? ErrorDescription { get; set; }
}
