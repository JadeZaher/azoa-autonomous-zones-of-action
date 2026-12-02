namespace AZOA.WebAPI.Models;

public sealed record MemberHandoffRequest(string DeliveryEmail, string ReturnUrl, string? MemberLabel = null);
public sealed record MemberHandoffPreview(Guid RequestId, string ClaimToken);
public sealed record MemberHandoffDescriptor(Guid RequestId, Guid TenantId, string TenantName,
    Guid TargetUserId, string Ownership, string[] Scopes, DateTimeOffset GrantExpiresAt,
    string ReturnUrl, DateTimeOffset ExpiresAt, string? MemberLabel = null);
public sealed record MemberHandoffView(Guid RequestId, Guid TenantId, string TenantName,
    Guid TargetUserId, string Ownership, string[] Scopes, DateTimeOffset GrantExpiresAt,
    string ReturnUrl, DateTimeOffset ExpiresAt, string Status, string? MemberLabel = null);
public sealed record MemberHandoffReceipt(Guid RequestId, Guid TargetUserId, string Ownership,
    string Status, DateTimeOffset ExpiresAt, string Delivery = "operator_stub");
public sealed record MemberHandoffDelivery(string To, string Subject, string Text);

/// <summary>A live tenant subject to existing-user link; <see cref="RetiredChildUserId"/> is the empty provisioned child the link replaced.</summary>
public sealed record TenantMemberLinkInfo(Guid LinkId, Guid TenantId, string ExternalSubject, Guid UserId,
    Guid? RetiredChildUserId, Guid CreatedByHandoffId, DateTimeOffset CreatedAt);

/// <summary>Sign-in for the link branch of a member handoff; the claim token proves the handoff, the credentials prove the account.</summary>
public sealed record MemberLinkSignIn(Guid RequestId, string ClaimToken, string Email, string Password);

/// <summary>Approve or decline the link; the claim token is re-presented because the handoff id alone proves nothing.</summary>
public sealed record MemberLinkDecision(string ClaimToken);

/// <summary>Phase one result: the one-time code travels back only in the person's own browser; the node stores its digest.</summary>
public sealed record MemberLinkApproved(MemberHandoffView Handoff, string LinkCode, DateTimeOffset LinkCodeExpiresAt);

/// <summary>Phase two, sent by the tenant from the member's own signed-in session.</summary>
public sealed record MemberLinkConfirm(string Code);
