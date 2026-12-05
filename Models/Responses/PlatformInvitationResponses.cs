namespace AZOA.WebAPI.Models.Responses;

/// <summary>One invitation as the operator sees it; never carries the token.</summary>
public sealed record PlatformInvitationView(
    string Id, string Kind, string? Email, string? DisplayName, string? NodeAdminRole, bool Verified, string Status,
    DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string CreatedBy, DateTimeOffset? AcceptedAt, string? AcceptedByUserId);

/// <summary>Create response: the only place <c>token</c> and <c>inviteUrl</c> ever appear.</summary>
public sealed record PlatformInvitationCreatedView(
    string Id, string Kind, string? Email, string? DisplayName, string? NodeAdminRole, bool Verified, string Status,
    DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string CreatedBy, string Token, string InviteUrl,
    bool? ActivationAvailable = null, bool EmailSent = false, string? EmailStatus = null);

/// <summary><paramref name="ActivationAvailable"/>: whether anything can activate a node-admin enrolment on this node right now.</summary>
public sealed record PlatformInvitationListView(IReadOnlyList<PlatformInvitationView> Items, bool ActivationAvailable = true);

public sealed record PlatformInvitationRevokedView(string Id, string Status);

/// <summary>Anonymous preview of a live invitation.</summary>
public sealed record PlatformInvitationPreview(
    string Kind, bool EmailBound, string? EmailHint, string? DisplayName, string? NodeAdminRole, bool Verified, DateTimeOffset ExpiresAt);

/// <summary>Result of revoking an invite attestation.</summary>
public sealed record PlatformInviteAttestationRevokedView(string UserId, DateTimeOffset RevokedAt, string RevokedBy);
