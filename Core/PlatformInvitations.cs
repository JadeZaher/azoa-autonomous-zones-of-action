namespace AZOA.WebAPI.Core;

/// <summary>Platform invitation kinds; see <c>Services/PlatformInvitations/AGENTS.md</c>.</summary>
public static class PlatformInvitationKinds
{
    public const string DappBuilder = "dapp-builder";
    public const string NodeAdmin = "node-admin";

    public static bool IsKnown(string? kind) => kind is DappBuilder or NodeAdmin;
}

/// <summary>Wire status of a platform invitation; <c>expired</c> is derived at read time from a pending row.</summary>
public static class PlatformInvitationStatuses
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Revoked = "revoked";
    public const string Expired = "expired";

    public static bool IsKnown(string? status) => status is Pending or Accepted or Revoked or Expired;
}

/// <summary>Stable refusal codes of the invitation-gated onboarding paths.</summary>
public static class PlatformInvitationErrorCodes
{
    /// <summary>The node is invite-only and no token was presented.</summary>
    public const string Required = "INVITATION_REQUIRED";

    /// <summary>One code for unknown, expired, used, revoked, wrong-kind or wrong-email tokens.</summary>
    public const string Invalid = "INVITATION_INVALID";

    public static bool IsInvitationRefusal(string? code) => code is Required or Invalid;
}
