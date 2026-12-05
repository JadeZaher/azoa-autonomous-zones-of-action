using System.Net;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.NodeAdmin;
using FluentAssertions;

namespace AZOA.WebAPI.IntegrationTests.PlatformInvitations;

/// <summary>Real node-admin auth host with the invitation tables.</summary>
public sealed class PlatformInvitationNodeAdminFactory : NodeAdminWebApplicationFactory
{
    protected override IEnumerable<string> ExtraTables => ["platform_invitation", "platform_invite_attestation"];
}

/// <summary>invites.manage alone never grants verification or creates admins (security review, HIGH); see Services/PlatformInvitations/AGENTS.md §routes.</summary>
public sealed class PlatformInvitationPermissionFlowTests(PlatformInvitationNodeAdminFactory factory)
    : NodeAdminHttpTestBase(factory), IClassFixture<PlatformInvitationNodeAdminFactory>
{
    private const string Invitations = "/api/operator/invitations";

    [Fact]
    public async Task Operations_admin_may_invite_unverified_builders_but_not_grant_verification_or_create_admins()
    {
        var root = await RootLoginAsync();
        var operations = await CreateActiveAdminAsync(root, root, "ops-inviter", "operations");

        var verified = await SendToAsync(HttpMethod.Post, Invitations, new { kind = "dapp-builder", verified = true }, operations.Token);
        verified.Status.Should().Be(HttpStatusCode.Forbidden, "verified=true is a KYC decision and operations lacks kyc.decide");
        verified.Code.Should().Be(NodeAdminErrorCodes.EscalationRefused);

        var unverified = await SendToAsync(HttpMethod.Post, Invitations, new { kind = "dapp-builder", verified = false }, operations.Token);
        unverified.Status.Should().Be(HttpStatusCode.Created, unverified.Body.ToString());

        var admin = await SendToAsync(HttpMethod.Post, Invitations, new { kind = "node-admin", nodeAdminRole = "auditor" }, operations.Token);
        admin.Status.Should().Be(HttpStatusCode.Forbidden, "creating an admin needs admins.manage, which invites.manage does not imply");
        admin.Code.Should().Be(NodeAdminErrorCodes.EscalationRefused);

        var revoke = await SendToAsync(HttpMethod.Post, $"/api/operator/users/{Guid.NewGuid()}/invite-attestation/revoke", null, operations.Token);
        revoke.Status.Should().Be(HttpStatusCode.Forbidden, "revoking verification is also a KYC decision");
        revoke.Code.Should().Be(NodeAdminErrorCodes.EscalationRefused);
    }
}
