namespace AZOA.WebAPI.Models.Requests;

/// <summary><c>POST /api/operator/invitations</c>.</summary>
public sealed class CreatePlatformInvitationRequest
{
    public string? Kind { get; set; }
    public string? Email { get; set; }
    public string? DisplayName { get; set; }
    public string? NodeAdminRole { get; set; }
    /// <summary>dapp-builder only; verification is an explicit opt-in (absent means false) and needs kyc.decide for named admins.</summary>
    public bool? Verified { get; set; }
    public int? ExpiresInHours { get; set; }
    public string? Note { get; set; }
    /// <summary>Email the invite link to <see cref="Email"/>; absent means yes when an address is bound and a real mail provider is configured.</summary>
    public bool? SendEmail { get; set; }
}

/// <summary><c>POST /api/invitations/preview</c>: the token travels in the body so it never reaches access logs.</summary>
public sealed class PreviewPlatformInvitationRequest
{
    public string? Token { get; set; }
}

/// <summary><c>POST /api/invitations/node-admin/accept</c>.</summary>
public sealed class AcceptNodeAdminInvitationRequest
{
    public string? Token { get; set; }
    /// <summary>base64url raw Ed25519 public key, the CLI enrolment encoding.</summary>
    public string? PublicKey { get; set; }
    public string? DisplayName { get; set; }
}
