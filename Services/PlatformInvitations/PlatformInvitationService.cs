using System.Text;
using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Managers;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.NodeAdmin;

namespace AZOA.WebAPI.Services.PlatformInvitations;

/// <summary>Operator-issued onboarding invitations and the verification they grant; see <c>Services/PlatformInvitations/AGENTS.md</c>.</summary>
public sealed class PlatformInvitationService(
    SurrealPlatformInvitationStore store,
    AZOA.WebAPI.Interfaces.Stores.IKycStore kycStore,
    AZOA.WebAPI.Interfaces.Stores.IUserStore users,
    NodeAdminManager nodeAdmins,
    NodeAdminAuthManager nodeAdminAuth,
    NodeAdminRuntime nodeAdminRuntime,
    NodeAdminAuditLog audit,
    AZOA.WebAPI.Services.Auth.OutboundMailService mail,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<PlatformInvitationService> logger) : IPlatformInviteAttestationReader
{
    public const string DefaultLifetimeHoursKey = "Registration:Invitations:DefaultLifetimeHours";
    public const string MaxLifetimeHoursKey = "Registration:Invitations:MaxLifetimeHours";
    public const string InviteBaseUrlKey = "Registration:Invitations:BaseUrl";
    private const int DefaultLifetimeHours = 168;
    private const int MaxLifetimeHours = 720;
    private const int MaxNoteLength = 500;
    private const string InvalidMessage = "This invitation is not valid. It may be unknown, expired, already used or revoked.";

    /// <inheritdoc/>
    public async Task<bool> IsUsableAsync(Guid userId, Guid? tenantId, CancellationToken ct = default)
    {
        if (await store.GetAttestationAsync(userId, ct) is not { RevokedAt: null, AwaitingEmailProof: false, GrantsVerification: true })
            return false;
        // A later PENDING/abandoned/expired-mapped attempt never lifts a REJECTED verdict: only the newest decisive row counts.
        var decisive = await kycStore.GetLatestDecisiveSubmissionAsync(userId, tenantId, ct);
        if (decisive.IsError) throw decisive.Exception ?? new InvalidOperationException(decisive.Message);
        return decisive.Result?.Status != AZOA.WebAPI.Models.Kyc.KycStatus.REJECTED;
    }

    /// <inheritdoc/>
    public async Task<bool> IsAwaitingEmailProofAsync(Guid userId, CancellationToken ct = default)
        => await store.GetAttestationAsync(userId, ct) is { RevokedAt: null, AwaitingEmailProof: true };

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Guid>> ListVerifiedInviteeIdsAsync(CancellationToken ct = default)
        => (await store.ListAsync(ct)).Where(row => row.Verified && row.Status == AZOA.WebAPI.Persistence.SurrealDb.Models.PlatformInvitation.StatusAccepted)
            .Select(row => Guid.TryParse(row.AcceptedByUserId, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToList();

    public async Task<AZOAResult<PlatformInvitationCreatedView>> CreateAsync(CreatePlatformInvitationRequest request, OperatorActor actor,
        NodeAdminCaller? caller, NodeAdminRequestInfo info, CancellationToken ct)
    {
        var kind = request.Kind?.Trim();
        if (!PlatformInvitationKinds.IsKnown(kind))
            return Invalid<PlatformInvitationCreatedView>("kind must be dapp-builder or node-admin.");
        var email = NormalizeEmail(request.Email);
        if (email is not null && (email.Length > 254 || !email.Contains('@') || email.Any(char.IsWhiteSpace)
            || string.Equals(email, NodeOperatorIdentity.ReservedEmail, StringComparison.OrdinalIgnoreCase)))
            return Invalid<PlatformInvitationCreatedView>("email must be a single valid address.");
        var displayName = Clean(request.DisplayName, 128);
        var note = Clean(request.Note, MaxNoteLength + 1);
        if (note?.Length > MaxNoteLength) return Invalid<PlatformInvitationCreatedView>($"note is at most {MaxNoteLength} characters.");

        var defaultHours = Math.Clamp(configuration.GetValue<int?>(DefaultLifetimeHoursKey) ?? DefaultLifetimeHours, 1, MaxLifetimeHours);
        var hours = request.ExpiresInHours ?? defaultHours;
        if (hours is < 1 or > MaxLifetimeHours)
            return Invalid<PlatformInvitationCreatedView>($"expiresInHours must be between 1 and {MaxLifetimeHours}.");

        string? roleId = null;
        if (kind == PlatformInvitationKinds.NodeAdmin)
        {
            roleId = request.NodeAdminRole?.Trim();
            if (await nodeAdmins.InvitableRoleAsync(roleId, ct) is not { } role)
                return Invalid<PlatformInvitationCreatedView>("nodeAdminRole must be a built-in node-admin role other than node-owner.");
            // Same rules as POST /api/node-admin/admins: admins.manage, and no escalation (the legacy operator holds all).
            if (caller is not null && (!caller.Permissions.Contains(NodeAdminPermissions.AdminsManage)
                || NodeAdminInvariants.Escalates(caller.Permissions, role.Permissions)))
                return Escalation<PlatformInvitationCreatedView>("Inviting a node admin needs admins.manage and every permission of the role.");
        }
        else if (request.NodeAdminRole is not null)
        {
            return Invalid<PlatformInvitationCreatedView>("nodeAdminRole applies only to node-admin invitations.");
        }

        // Granting verification is a KYC decision: a named admin needs kyc.decide for a verified builder invite.
        var verified = kind == PlatformInvitationKinds.DappBuilder && (request.Verified ?? false);
        if (verified && caller is not null && !caller.Permissions.Contains(NodeAdminPermissions.KycDecide))
            return Escalation<PlatformInvitationCreatedView>("A verified invitation needs kyc.decide; ask a compliance admin or omit verified.");

        var now = clock.GetUtcNow();
        var token = Crypto.GenerateNonce();
        var invitation = new PlatformInvitation
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = kind!,
            TokenHash = OpaqueTokenDigest.Compute(token),
            Email = email,
            DisplayName = displayName,
            NodeAdminRole = roleId,
            Verified = verified,
            Note = note,
            Status = PlatformInvitation.StatusPending,
            CreatedBy = actor.AuditActor,
            CreatedAt = now,
            ExpiresAt = now.AddHours(hours),
        };
        await store.CreateAsync(invitation, ct);
        await AuditAsync(actor.AuditActor, "invite.created", invitation, new { kind, verified = invitation.Verified, role = roleId }, info, ct);
        var view = View(invitation, now);
        var inviteUrl = InviteUrl(token);
        var emailStatus = await EmailInviteAsync(invitation, request.SendEmail, inviteUrl, actor, info, ct);
        return AZOAResult<PlatformInvitationCreatedView>.Success(new PlatformInvitationCreatedView(
            view.Id, view.Kind, view.Email, view.DisplayName, view.NodeAdminRole, view.Verified, view.Status,
            view.CreatedAt, view.ExpiresAt, view.CreatedBy, token, inviteUrl,
            kind == PlatformInvitationKinds.NodeAdmin ? await nodeAdmins.ActivationAvailableAsync(ct) : null,
            emailStatus == AZOA.WebAPI.Services.Auth.EmailDispatchStatus.Sent, emailStatus?.ToString().ToLowerInvariant()));
    }

    /// <summary>
    /// Emails the link to the bound address (default when an address is bound and a real provider is configured). The message id is
    /// the invitation id, so a retried create can never double-send; the outbox row and the audit entry hold no token.
    /// </summary>
    private async Task<AZOA.WebAPI.Services.Auth.EmailDispatchStatus?> EmailInviteAsync(PlatformInvitation invitation, bool? sendEmail,
        string inviteUrl, OperatorActor actor, NodeAdminRequestInfo info, CancellationToken ct)
    {
        if (invitation.Email is null || !mail.SendsMail || sendEmail == false) return null;
        var redactedUrl = inviteUrl[..inviteUrl.LastIndexOf('#')] + "#" + AZOA.WebAPI.Services.Auth.EmailTemplates.Redacted;
        var (message, audited) = AZOA.WebAPI.Services.Auth.EmailTemplates.Invitation(Guid.ParseExact(invitation.Id, "N"), invitation.Email,
            invitation.DisplayName, inviteUrl, redactedUrl, invitation.ExpiresAt);
        var result = await mail.SendAsync(message, audited, ct);
        await AuditAsync(actor.AuditActor, "invite.emailed", invitation,
            new { status = result.Status.ToString().ToLowerInvariant(), provider = result.Provider, providerMessageId = result.ProviderMessageId, to = MaskEmail(invitation.Email) }, info, ct);
        return result.Status;
    }

    public async Task<AZOAResult<PlatformInvitationListView>> ListAsync(string? status, CancellationToken ct)
    {
        if (status is not null && !PlatformInvitationStatuses.IsKnown(status))
            return Invalid<PlatformInvitationListView>("status must be pending, accepted, revoked or expired.");
        var now = clock.GetUtcNow();
        var items = (await store.ListAsync(ct)).Select(row => View(row, now))
            .Where(view => status is null || view.Status == status).ToArray();
        return AZOAResult<PlatformInvitationListView>.Success(new PlatformInvitationListView(items, await nodeAdmins.ActivationAvailableAsync(ct)));
    }

    public async Task<AZOAResult<PlatformInvitationRevokedView>> RevokeAsync(Guid id, OperatorActor actor, NodeAdminRequestInfo info, CancellationToken ct)
    {
        var recordId = id.ToString("N");
        var existing = await store.GetAsync(recordId, ct);
        if (existing is null)
            return AZOAResult<PlatformInvitationRevokedView>.FailureWithCode("Invitation not found.", AzoaErrorCodes.NotFound);
        if (existing.Status != PlatformInvitation.StatusRevoked
            && await store.TryRevokeAsync(recordId, actor.AuditActor, clock.GetUtcNow(), ct) is { } revoked)
            await AuditAsync(actor.AuditActor, "invite.revoked", revoked, new { previous = existing.Status }, info, ct);
        return AZOAResult<PlatformInvitationRevokedView>.Success(new PlatformInvitationRevokedView(id.ToString("D"), PlatformInvitationStatuses.Revoked));
    }

    public async Task<AZOAResult<PlatformInvitationPreview>> PreviewAsync(string? token, CancellationToken ct)
    {
        var invitation = await LiveAsync(token, ct);
        return invitation is null
            ? AZOAResult<PlatformInvitationPreview>.FailureWithCode(InvalidMessage, PlatformInvitationErrorCodes.Invalid)
            : AZOAResult<PlatformInvitationPreview>.Success(new PlatformInvitationPreview(
                invitation.Kind, invitation.Email is not null, MaskEmail(invitation.Email), invitation.DisplayName, invitation.NodeAdminRole,
                invitation.Verified, invitation.ExpiresAt));
    }

    /// <summary>
    /// Creates <paramref name="user"/> by spending a dapp-builder invitation: the invitee becomes <c>dapp:developer</c> and, for a
    /// verified invitation, gains an invite attestation. Spend, account and attestation commit in one transaction.
    /// </summary>
    /// <param name="email">The address the account proves (null for wallet sign-up, which cannot satisfy an email-bound invitation).</param>
    public async Task<AZOAResult<IUser>> CreateInvitedAccountAsync(string token, IUser user, string? email, CancellationToken ct)
    {
        var invitation = await LiveAsync(token, ct);
        if (invitation is null || invitation.Kind != PlatformInvitationKinds.DappBuilder
            || (invitation.Email is not null && !string.Equals(invitation.Email, NormalizeEmail(email), StringComparison.Ordinal)))
            return AZOAResult<IUser>.FailureWithCode(InvalidMessage, PlatformInvitationErrorCodes.Invalid);

        var now = clock.GetUtcNow();
        if (user.Id == Guid.Empty) user.Id = Guid.NewGuid();
        // An email binding is proved by the AZOA mailbox proof, not by a typed address: role and verification wait for it (§email-binding).
        var awaitingProof = invitation.Email is not null;
        if (!awaitingProof) user.DappRole = AzoaDappRoles.Developer;
        var attestation = invitation.Verified || awaitingProof
            ? new PlatformInviteAttestation
            {
                Id = user.Id.ToString("N"),
                InvitationId = invitation.Id,
                AttestedBy = invitation.CreatedBy,
                AttestedAt = now,
                GrantsVerification = invitation.Verified,
                AwaitingEmailProof = awaitingProof,
            }
            : null;
        switch (await store.CreateAccountAsync(invitation, user, attestation, now, ct))
        {
            case InvitationCommit.Spent:
                return AZOAResult<IUser>.FailureWithCode(InvalidMessage, PlatformInvitationErrorCodes.Invalid);
            case InvitationCommit.Duplicate:
                return AZOAResult<IUser>.FailureWithCode(UserManager.RegistrationRefusedMessage, AzoaErrorCodes.Conflict);
        }
        var info = new NodeAdminRequestInfo(string.Empty, string.Empty, string.Empty);
        await AuditAsync(invitation.CreatedBy, "invite.accepted", invitation, new { userId = user.Id.ToString("D") }, info, ct);
        if (attestation is { GrantsVerification: true, AwaitingEmailProof: false })
            await AuditAsync(invitation.CreatedBy, "invite.attestation_granted", invitation,
                new { userId = user.Id.ToString("D"), invitationId = WireId(invitation) }, info, ct);
        return AZOAResult<IUser>.Success(user, "Account created from invitation.");
    }

    /// <summary>Spends a node-admin invitation into a pending admin and binds the key through the normal <c>enroll/start</c>.</summary>
    public async Task<AZOAResult<NodeAdminEnrollStartView>> AcceptNodeAdminAsync(AcceptNodeAdminInvitationRequest request,
        NodeAdminRequestInfo info, CancellationToken ct)
    {
        var invitation = await LiveAsync(request.Token, ct);
        if (invitation is not { Kind: PlatformInvitationKinds.NodeAdmin }
            || await nodeAdmins.InvitableRoleAsync(invitation.NodeAdminRole, ct) is not { } role)
            return AZOAResult<NodeAdminEnrollStartView>.FailureWithCode(InvalidMessage, PlatformInvitationErrorCodes.Invalid);
        if (nodeAdminRuntime.Audience is null)
            return AZOAResult<NodeAdminEnrollStartView>.FailureWithCode("Node-admin sign-in is not configured on this node.", NodeAdminErrorCodes.Unavailable);
        if (!NodeAdminCrypto.TryDecodePublicKey(request.PublicKey, out var publicKey) || nodeAdminRuntime.IsRootKey(publicKey))
            return AZOAResult<NodeAdminEnrollStartView>.FailureWithCode("publicKey must be a base64url Ed25519 public key.", NodeAdminErrorCodes.ValidationFailed);

        // Everything enroll/start can refuse about the key is checked BEFORE the invitation is spent, so a rejected key leaves it pending.
        if (await nodeAdmins.IsPublicKeyRegisteredAsync(NodeAdminCrypto.Fingerprint(publicKey), ct))
            return AZOAResult<NodeAdminEnrollStartView>.FailureWithCode("That key is already registered.", NodeAdminErrorCodes.ValidationFailed);

        var adminId = Guid.NewGuid();
        var displayName = Clean(request.DisplayName, 128) ?? invitation.DisplayName ?? invitation.Email ?? "Invited admin";
        var username = Username(invitation.Email ?? displayName, adminId);
        var now = clock.GetUtcNow();
        var created = await nodeAdmins.CreateInvitedAdminAsync(invitation.CreatedBy, adminId.ToString("N"), username, displayName, role.Id,
            SurrealPlatformInvitationStore.ConsumeStatement(invitation, adminId.ToString("N"), now), ct);
        if (created.IsError || created.Result is null)
            return created.Code == NodeAdminErrorCodes.Conflict
                ? AZOAResult<NodeAdminEnrollStartView>.FailureWithCode(InvalidMessage, PlatformInvitationErrorCodes.Invalid)
                : AZOAResult<NodeAdminEnrollStartView>.FailureWithCode(created.Message, created.Code ?? NodeAdminErrorCodes.Conflict);
        await AuditAsync(invitation.CreatedBy, "invite.accepted", invitation,
            new { adminId = adminId.ToString("D"), role = role.Id, username }, info, ct);
        return await nodeAdminAuth.StartEnrollmentAsync(new NodeAdminEnrollStartRequest
        {
            EnrollmentToken = created.Result,
            PublicKey = request.PublicKey!,
            Label = "invitation",
        }, info, ct);
    }

    /// <summary>Removes invite-granted verification; the gates fall back to vendor KYC. Audited before the change (fail closed).</summary>
    public async Task<AZOAResult<PlatformInviteAttestationRevokedView>> RevokeAttestationAsync(Guid userId, OperatorActor actor,
        NodeAdminCaller? caller, NodeAdminRequestInfo info, CancellationToken ct)
    {
        if (caller is not null && !caller.Permissions.Contains(NodeAdminPermissions.KycDecide))
            return Escalation<PlatformInviteAttestationRevokedView>("Revoking verification needs kyc.decide.");
        if (await store.GetAttestationAsync(userId, ct) is not { RevokedAt: null } live)
            return AZOAResult<PlatformInviteAttestationRevokedView>.FailureWithCode("No live invite attestation for this user.", AzoaErrorCodes.NotFound);
        var entry = new NodeAdminAuditEntry(actor.AuditActor, [], "invite.attestation_revoked", "user=" + userId.ToString("D"),
            NodeAdminAuditLog.OutcomeOk, JsonSerializer.Serialize(new { invitationId = Guid.ParseExact(live.InvitationId, "N").ToString("D"), attestedBy = live.AttestedBy }),
            info.Ip, info.RequestId);
        try
        {
            await audit.AppendAsync(entry, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Invite attestation revoke refused: the node-admin audit is unavailable.");
            return AZOAResult<PlatformInviteAttestationRevokedView>.FailureWithCode("The audit log is unavailable; nothing was changed.", NodeAdminErrorCodes.AuditUnavailable);
        }
        var now = clock.GetUtcNow();
        var revoked = await store.TryRevokeAttestationAsync(userId, actor.AuditActor, now, ct);
        return AZOAResult<PlatformInviteAttestationRevokedView>.Success(new PlatformInviteAttestationRevokedView(
            userId.ToString("D"), revoked?.RevokedAt ?? now, revoked?.RevokedBy ?? actor.AuditActor));
    }

    /// <summary>
    /// After a successful mailbox proof: when the proven address is the invitation's bound email, grants the withheld
    /// <c>dapp:developer</c> role and (for a verified invitation) the attestation. No-op otherwise.
    /// </summary>
    public async Task ApplyEmailProofAsync(Guid userId, string provenEmail, CancellationToken ct)
    {
        if (await store.GetAttestationAsync(userId, ct) is not { AwaitingEmailProof: true, RevokedAt: null } pending
            || await store.GetAsync(pending.InvitationId, ct) is not { Email: { } bound } invitation
            || !string.Equals(bound, NormalizeEmail(provenEmail), StringComparison.Ordinal))
            return;
        if (!await store.TryCompleteEmailProofAsync(userId, ct)) return;
        await users.TryAssignDappRoleAsync(userId, AzoaDappRoles.User, AzoaDappRoles.Developer, ct);
        var info = new NodeAdminRequestInfo(string.Empty, string.Empty, string.Empty);
        if (pending.GrantsVerification)
            await AuditAsync(invitation.CreatedBy, "invite.attestation_granted", invitation,
                new { userId = userId.ToString("D"), invitationId = WireId(invitation), emailProven = true }, info, ct);
    }

    /// <summary><c>a***@e******.com</c>: first character of the local part and domain label, the TLD kept.</summary>
    public static string? MaskEmail(string? email)
    {
        if (email is null) return null;
        var at = email.IndexOf('@');
        if (at <= 0) return "***";
        var local = email[..at];
        var domain = email[(at + 1)..];
        var dot = domain.LastIndexOf('.');
        var label = dot > 0 ? domain[..dot] : domain;
        var tld = dot > 0 ? domain[dot..] : string.Empty;
        return $"{local[0]}***@{(label.Length > 0 ? label[0] + new string('*', Math.Max(label.Length - 1, 1)) : "*")}{tld}";
    }

    private async Task<PlatformInvitation?> LiveAsync(string? token, CancellationToken ct)
    {
        var presented = token?.Trim();
        if (string.IsNullOrEmpty(presented) || presented.Length > 128) return null;
        var row = await store.GetByTokenHashAsync(OpaqueTokenDigest.Compute(presented), ct);
        return row is not null && OpaqueTokenDigest.Matches(row.TokenHash, presented)
            && row.Status == PlatformInvitation.StatusPending && row.ExpiresAt > clock.GetUtcNow()
                ? row : null;
    }

    /// <summary>Grant/accept rows are appended after commit; an audit outage is logged Critical rather than undoing a created account.</summary>
    private async Task AuditAsync(string actor, string action, PlatformInvitation invitation, object detail, NodeAdminRequestInfo info, CancellationToken ct)
    {
        try
        {
            await audit.AppendAsync(new NodeAdminAuditEntry(actor, [], action, "invitation=" + WireId(invitation), NodeAdminAuditLog.OutcomeOk,
                JsonSerializer.Serialize(detail), info.Ip, info.RequestId), ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogCritical(exception, "PlatformInvitationAuditUnavailable: {Action} for invitation {InvitationId} by {Actor} was not chained.",
                action, WireId(invitation), actor);
        }
    }

    private static PlatformInvitationView View(PlatformInvitation row, DateTimeOffset now) => new(
        WireId(row), row.Kind, row.Email, row.DisplayName, row.NodeAdminRole, row.Verified,
        row.Status == PlatformInvitation.StatusPending && row.ExpiresAt <= now ? PlatformInvitationStatuses.Expired : row.Status,
        row.CreatedAt, row.ExpiresAt, row.CreatedBy, row.AcceptedAt,
        row.AcceptedByUserId is { } accepted && Guid.TryParseExact(accepted, "N", out var acceptedId) ? acceptedId.ToString("D") : null);

    private static string WireId(PlatformInvitation row) => Guid.ParseExact(row.Id, "N").ToString("D");

    private string InviteUrl(string token)
    {
        var baseUrl = configuration[InviteBaseUrlKey];
        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = configuration["Auth:FrontendBaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = configuration["Oidc:FrontendBaseUrl"];
        return $"{(baseUrl ?? string.Empty).TrimEnd('/')}/invite#{token}";
    }

    private static string? NormalizeEmail(string? email)
        => string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();

    private static string? Clean(string? value, int maxLength)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        var cleaned = new string(trimmed.Where(character => !char.IsControl(character)).ToArray());
        return cleaned.Length > maxLength ? cleaned[..maxLength] : cleaned;
    }

    /// <summary>Lowercase slug of the email local part (or name) plus 6 hex of the admin id; satisfies the node-admin username rule.</summary>
    private static string Username(string seed, Guid adminId)
    {
        var local = seed.Split('@')[0].ToLowerInvariant();
        var slug = new StringBuilder();
        foreach (var character in local)
            if (char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-') slug.Append(character);
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
        var text = slug.ToString().Trim('.', '_', '-');
        if (text.Length == 0) text = "admin";
        if (text.Length > 48) text = text[..48];
        return $"{text}-{adminId.ToString("N")[..6]}";
    }

    private static AZOAResult<T> Escalation<T>(string message) => AZOAResult<T>.FailureWithCode(message, NodeAdminErrorCodes.EscalationRefused);

    private static AZOAResult<T> Invalid<T>(string message) => AZOAResult<T>.FailureWithCode(message, AzoaErrorCodes.InvalidRequest);
}
