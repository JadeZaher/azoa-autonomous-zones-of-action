using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.IntegrationTests.NodeAdmin;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.NodeAdmin;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SurrealForge.Client;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.IntegrationTests.PlatformInvitations;

/// <summary>Invite-driven onboarding through the real host, HTTP surface and SurrealDB; see Services/PlatformInvitations/AGENTS.md.</summary>
public class PlatformInvitationFlowTests : IntegrationTestBase
{
    private readonly AZOATestWebApplicationFactory _factory;

    public PlatformInvitationFlowTests(AZOATestWebApplicationFactory factory) : base(factory) => _factory = factory;

    /// <summary>An invite-only node in a real-value posture with node-admin sign-in configured.</summary>
    private WebApplicationFactory<Program> InviteOnlyRealValueNode()
        => _factory.WithWebHostBuilder(host =>
        {
            host.UseSetting("Registration:Mode", "InviteOnly");
            host.UseSetting("Blockchain:Bridge:RealValueEnabled", "true");
            host.UseSetting("NodeAdmin:Audience", "https://node.invites.test");
            host.UseSetting("Auth:FrontendBaseUrl", "https://app.invites.test");
        });

    private static HttpClient OperatorOn(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.OperatorHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, NodeOperatorIdentity.UserId.ToString());
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<JsonElement> Invite(HttpClient op, object body)
    {
        var response = await op.PostAsJsonAsync("api/operator/invitations", body);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await Json(response);
    }

    private static Task<HttpResponseMessage> Register(HttpClient anonymous, string email, string? inviteToken)
    {
        var handle = "inv" + Guid.NewGuid().ToString("N")[..12];
        return anonymous.PostAsJsonAsync("api/user/register", new { username = handle, email, password = "Correct-Horse-9!", inviteToken });
    }

    private static Task<HttpResponseMessage> Preview(HttpClient anonymous, string token)
        => anonymous.PostAsJsonAsync("api/invitations/preview", new { token });

    private static string NewEmail() => $"builder-{Guid.NewGuid():N}@example.test";

    private static async Task<string?> Code(HttpResponseMessage response) => (await Json(response)).GetProperty("code").GetString();

    private static async Task<bool> MoneyPathGatePasses(WebApplicationFactory<Program> host, Guid userId)
    {
        using var scope = host.Services.CreateScope();
        // The risk-hold-wrapped gate every value path resolves (Program.cs KYC-gate registration).
        var gate = scope.ServiceProvider.GetRequiredService<IRealValueKycGate>();
        return !(await gate.RequireCurrentApprovalAsync(userId)).IsError;
    }

    [Fact]
    public async Task Verified_builder_invite_creates_a_developer_who_passes_the_real_value_gate_until_the_attestation_is_revoked()
    {
        using var host = InviteOnlyRealValueNode();
        using var op = OperatorOn(host);
        using var anonymous = host.CreateClient();

        var created = await Invite(op, new { kind = "dapp-builder", displayName = "Ada", verified = true });
        var token = created.GetProperty("token").GetString()!;
        created.GetProperty("status").GetString().Should().Be("pending");
        created.GetProperty("verified").GetBoolean().Should().BeTrue("the request opted in explicitly");
        created.GetProperty("inviteUrl").GetString().Should().Be($"https://app.invites.test/invite#{token}", "the token rides the URL fragment, never a server-visible path");
        created.GetProperty("createdBy").GetString().Should().Be(OperatorActor.LegacyAuditActor);

        var preview = await Preview(anonymous, token);
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        var previewBody = await Json(preview);
        previewBody.GetProperty("kind").GetString().Should().Be("dapp-builder");
        previewBody.TryGetProperty("token", out _).Should().BeFalse("the token is shown only at creation");

        var registered = await Register(anonymous, NewEmail(), token);
        registered.StatusCode.Should().Be(HttpStatusCode.OK, await registered.Content.ReadAsStringAsync());
        var userId = (await Json(registered)).GetProperty("result").GetProperty("id").GetGuid();

        using (var scope = host.Services.CreateScope())
        {
            var user = await scope.ServiceProvider.GetRequiredService<IUserStore>().GetByIdAsync(userId);
            user.Result!.DappRole.Should().Be(AzoaDappRoles.Developer);
            user.Result.IsVerified.Should().BeFalse("verification is the invite attestation, never the legacy flag");
        }
        (await MoneyPathGatePasses(host, userId)).Should().BeTrue("a verified invite is honoured in a real-value posture");
        using var asUser = host.CreateClient();
        asUser.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        asUser.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, userId.ToString());
        var summary = (await Json(await asUser.GetAsync("api/kyc/status/summary"))).GetProperty("result");
        summary.GetProperty("isVerified").GetBoolean().Should().BeTrue();
        summary.GetProperty("source").GetString().Should().Be("invitation");

        var listed = (await Json(await op.GetAsync("api/operator/invitations?status=accepted"))).GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == created.GetProperty("id").GetString());
        listed.GetProperty("acceptedByUserId").GetGuid().Should().Be(userId);
        listed.TryGetProperty("token", out _).Should().BeFalse();

        (await Register(anonymous, NewEmail(), token)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a token is single-use");
        (await Preview(anonymous, token)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var revoked = await op.PostAsync($"api/operator/users/{userId}/invite-attestation/revoke", null);
        revoked.StatusCode.Should().Be(HttpStatusCode.OK, await revoked.Content.ReadAsStringAsync());
        (await MoneyPathGatePasses(host, userId)).Should().BeFalse("revoking the attestation returns the user to vendor KYC, which is none");

        using var audit = host.Services.CreateScope();
        var executor = audit.ServiceProvider.GetRequiredService<ISurrealExecutor>();
        var rows = await executor.QueryAsync<NodeAdminAudit>(SurrealQuery<NodeAdminAudit>.From()
            .Where(row => row.Action == "invite.attestation_granted" || row.Action == "invite.attestation_revoked"));
        rows.Where(row => row.Detail.Contains(userId.ToString("D"), StringComparison.Ordinal) || row.Target.Contains(userId.ToString("D"), StringComparison.Ordinal))
            .Select(row => (row.Action, row.Actor)).Should().BeEquivalentTo(new[]
            {
                ("invite.attestation_granted", OperatorActor.LegacyAuditActor),
                ("invite.attestation_revoked", OperatorActor.LegacyAuditActor),
            });
    }

    [Fact]
    public async Task Invite_only_node_refuses_missing_bad_and_wrong_email_invitations()
    {
        using var host = InviteOnlyRealValueNode();
        using var op = OperatorOn(host);
        using var anonymous = host.CreateClient();

        var missing = await Register(anonymous, NewEmail(), null);
        missing.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Code(missing)).Should().Be(PlatformInvitationErrorCodes.Required);

        var bogus = await Register(anonymous, NewEmail(), "not-a-real-invitation-token");
        bogus.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Code(bogus)).Should().Be(PlatformInvitationErrorCodes.Invalid);


        var revokedInvite = await Invite(op, new { kind = "dapp-builder" });
        var revoke = await op.PostAsync($"api/operator/invitations/{revokedInvite.GetProperty("id").GetString()}/revoke", null);
        (await Json(revoke)).GetProperty("status").GetString().Should().Be("revoked");
        (await Code(await Register(anonymous, NewEmail(), revokedInvite.GetProperty("token").GetString()))).Should().Be(PlatformInvitationErrorCodes.Invalid);
    }

    [Fact]
    public async Task Email_bound_invite_hides_the_address_and_withholds_role_and_verification_until_the_mailbox_is_proven()
    {
        using var host = InviteOnlyRealValueNode();
        using var op = OperatorOn(host);
        using var anonymous = host.CreateClient();
        var bound = $"ada.lovelace-{Guid.NewGuid():N}@example.test";
        var created = await Invite(op, new { kind = "dapp-builder", email = bound, verified = true });
        created.GetProperty("email").GetString().Should().Be(bound, "the authenticated operator still sees the full address");
        var token = created.GetProperty("token").GetString()!;

        var preview = await Json(await Preview(anonymous, token));
        preview.TryGetProperty("email", out _).Should().BeFalse("the anonymous preview never returns the bound address");
        preview.GetProperty("emailBound").GetBoolean().Should().BeTrue();
        preview.GetProperty("emailHint").GetString().Should().Be("a***@e******.test");

        (await Code(await Register(anonymous, NewEmail(), token))).Should().Be(PlatformInvitationErrorCodes.Invalid);
        var registered = await Register(anonymous, "  " + bound.ToUpperInvariant() + " ", token);
        registered.StatusCode.Should().Be(HttpStatusCode.OK, "the refused attempt did not spend the token; matching is trimmed and case-insensitive");
        var userId = (await Json(registered)).GetProperty("result").GetProperty("id").GetGuid();

        using (var scope = host.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IUserStore>().GetByIdAsync(userId)).Result!.DappRole
                .Should().Be(AzoaDappRoles.User, "a typed address proves nothing; the role waits for the mailbox proof");
        (await MoneyPathGatePasses(host, userId)).Should().BeFalse("verification also waits for the mailbox proof");

        // The app routes to /confirm-email from account state, whichever door (register page, invite page, OAuth) the member came through.
        using var asUser = host.CreateClient();
        asUser.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        asUser.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, userId.ToString());
        (await Json(await asUser.GetAsync("api/kyc/status/summary"))).GetProperty("result").GetProperty("awaitingEmailProof").GetBoolean()
            .Should().BeTrue("the attestation is still awaiting the mailbox proof");

        // The confirm route (POST connect/account/email-proof/confirm) calls this after its code check; the code is only mailed.
        using (var scope = host.Services.CreateScope())
        {
            var invitations = scope.ServiceProvider.GetRequiredService<AZOA.WebAPI.Services.PlatformInvitations.PlatformInvitationService>();
            await invitations.ApplyEmailProofAsync(userId, NewEmail(), CancellationToken.None);
            (await MoneyPathGatePasses(host, userId)).Should().BeFalse("a proof of a different address releases nothing");
            await invitations.ApplyEmailProofAsync(userId, bound, CancellationToken.None);
            (await scope.ServiceProvider.GetRequiredService<IUserStore>().GetByIdAsync(userId)).Result!.DappRole.Should().Be(AzoaDappRoles.Developer);
        }
        (await MoneyPathGatePasses(host, userId)).Should().BeTrue();
        (await Json(await asUser.GetAsync("api/kyc/status/summary"))).GetProperty("result").GetProperty("awaitingEmailProof").GetBoolean()
            .Should().BeFalse("once the proof lands there is nothing left to confirm");
    }

    [Fact]
    public async Task Registration_policy_is_anonymous_cacheable_and_follows_the_node_mode()
    {
        using var inviteOnly = InviteOnlyRealValueNode();
        using var anonymous = inviteOnly.CreateClient();
        var response = await anonymous.GetAsync("api/registration/policy");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.Public.Should().BeTrue();
        (await Json(response)).GetProperty("mode").GetString().Should().Be("InviteOnly");

        using var closed = _factory.WithWebHostBuilder(host => host.UseSetting("Registration:Mode", "Closed"));
        (await Json(await closed.CreateClient().GetAsync("api/registration/policy"))).GetProperty("mode").GetString().Should().Be("Closed");
    }

    [Fact]
    public async Task A_node_admin_invite_says_when_nothing_can_activate_the_enrolment()
    {
        using var host = InviteOnlyRealValueNode();
        using var op = OperatorOn(host);
        var created = await Invite(op, new { kind = "node-admin", nodeAdminRole = "compliance" });
        created.GetProperty("activationAvailable").GetBoolean().Should().BeFalse("no NodeAdmin:RootPublicKeys and no active admin exist on this node");
        (await Json(await op.GetAsync("api/operator/invitations"))).GetProperty("activationAvailable").GetBoolean().Should().BeFalse();

        var builder = await Invite(op, new { kind = "dapp-builder" });
        builder.TryGetProperty("activationAvailable", out var value).Should().BeTrue();
        value.ValueKind.Should().Be(JsonValueKind.Null, "the flag only concerns node-admin enrolment");
    }

    [Fact]
    public async Task An_AML_hold_still_blocks_an_invite_verified_user()
    {
        using var host = InviteOnlyRealValueNode();
        using var op = OperatorOn(host);
        using var anonymous = host.CreateClient();
        var token = (await Invite(op, new { kind = "dapp-builder", verified = true })).GetProperty("token").GetString()!;
        var userId = (await Json(await Register(anonymous, NewEmail(), token))).GetProperty("result").GetProperty("id").GetGuid();
        (await MoneyPathGatePasses(host, userId)).Should().BeTrue();

        using (var scope = host.Services.CreateScope())
        {
            var saved = await scope.ServiceProvider.GetRequiredService<IKycScreeningStore>().SaveResultAsync(new KycScreeningResult
            {
                Id = Guid.NewGuid().ToString("N"),
                LineageKey = "invite-aml-hold-" + userId.ToString("N"),
                SubjectUserId = userId.ToString("N"),
                QueryFullName = "Invited Builder",
                QueryBirthdayTimeFrom = "1990-01-01",
                Decision = KycScreeningDecision.MANUAL_REVIEW,
                PolicyVersion = "invite-test",
                ScreenedAt = DateTimeOffset.UtcNow,
                CreatedDate = DateTimeOffset.UtcNow,
            }, CancellationToken.None);
            saved.IsError.Should().BeFalse(saved.Message);
        }
        (await MoneyPathGatePasses(host, userId)).Should().BeFalse("an invite attestation never masks an AML hold");
    }

    [Fact]
    public async Task Two_concurrent_registrations_with_one_token_create_exactly_one_account()
    {
        using var host = InviteOnlyRealValueNode();
        using var op = OperatorOn(host);
        var token = (await Invite(op, new { kind = "dapp-builder" })).GetProperty("token").GetString()!;
        using var first = host.CreateClient();
        using var second = host.CreateClient();

        var outcomes = await Task.WhenAll(Register(first, NewEmail(), token), Register(second, NewEmail(), token));

        outcomes.Count(response => response.StatusCode == HttpStatusCode.OK).Should().Be(1);
        outcomes.Count(response => response.StatusCode == HttpStatusCode.Forbidden).Should().Be(1);
    }

    [Fact]
    public async Task Node_admin_invite_enrols_a_pending_admin_with_the_chosen_role_and_never_node_owner()
    {
        using var host = InviteOnlyRealValueNode();
        using var op = OperatorOn(host);
        using var anonymous = host.CreateClient();

        var owner = await op.PostAsJsonAsync("api/operator/invitations", new { kind = "node-admin", nodeAdminRole = NodeAdminPermissions.NodeOwnerRoleId });
        owner.StatusCode.Should().Be(HttpStatusCode.BadRequest, "node-owner can never be granted by invitation");

        var created = await Invite(op, new { kind = "node-admin", nodeAdminRole = "compliance", email = "ops.lead@example.test", displayName = "Ops Lead" });
        var token = created.GetProperty("token").GetString()!;
        created.GetProperty("verified").GetBoolean().Should().BeFalse("verification applies to builder invites only");

        var key = NodeAdminTestKey.Generate();
        var accepted = await anonymous.PostAsJsonAsync("api/invitations/node-admin/accept", new { token, publicKey = key.PublicKey });
        accepted.StatusCode.Should().Be(HttpStatusCode.Created, await accepted.Content.ReadAsStringAsync());
        var enrolment = (await Json(accepted)).GetProperty("result");
        enrolment.GetProperty("otpauthUri").GetString().Should().StartWith("otpauth://");
        enrolment.GetProperty("fingerprint").GetString().Should().Be(key.Fingerprint);

        var adminId = (await Json(await op.GetAsync("api/operator/invitations?status=accepted"))).GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == created.GetProperty("id").GetString())
            .GetProperty("acceptedByUserId").GetGuid();
        using (var scope = host.Services.CreateScope())
        {
            var admin = await scope.ServiceProvider.GetRequiredService<SurrealNodeAdminStore>().GetAdminAsync(adminId.ToString("N"), CancellationToken.None);
            admin!.RoleIds.Should().Equal("compliance");
            admin.Status.Should().Be(NodeAdminAccount.StatusPendingEnrollment);
            admin.CreatedBy.Should().Be(OperatorActor.LegacyAuditActor);
        }

        var replay = await anonymous.PostAsJsonAsync("api/invitations/node-admin/accept", new { token, publicKey = NodeAdminTestKey.Generate().PublicKey });
        replay.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Code(replay)).Should().Be(PlatformInvitationErrorCodes.Invalid);
    }

    [Fact]
    public async Task Verified_is_an_explicit_opt_in_and_the_preview_token_only_travels_in_a_body()
    {
        using var host = InviteOnlyRealValueNode();
        using var op = OperatorOn(host);
        using var anonymous = host.CreateClient();

        var implicitInvite = await Invite(op, new { kind = "dapp-builder" });
        implicitInvite.GetProperty("verified").GetBoolean().Should().BeFalse("omitting verified grants nothing");
        var token = implicitInvite.GetProperty("token").GetString()!;
        var userId = (await Json(await Register(anonymous, NewEmail(), token))).GetProperty("result").GetProperty("id").GetGuid();
        (await MoneyPathGatePasses(host, userId)).Should().BeFalse("an unverified invite grants the developer role, not verification");

        (await anonymous.GetAsync($"api/invitations/preview?token={Uri.EscapeDataString(token)}")).StatusCode
            .Should().NotBe(HttpStatusCode.OK, "the query-string preview was removed so tokens stay out of access logs");
    }

    [Fact]
    public async Task A_vendor_rejection_keeps_blocking_the_invite_attestation_through_new_attempts_and_expiry_until_a_later_approval()
    {
        using var host = InviteOnlyRealValueNode();
        using var op = OperatorOn(host);
        using var anonymous = host.CreateClient();
        var token = (await Invite(op, new { kind = "dapp-builder", verified = true })).GetProperty("token").GetString()!;
        var userId = (await Json(await Register(anonymous, NewEmail(), token))).GetProperty("result").GetProperty("id").GetGuid();
        using var asUser = host.CreateClient();
        asUser.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        asUser.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, userId.ToString());
        async Task<string?> SummarySource() => (await Json(await asUser.GetAsync("api/kyc/status/summary"))).GetProperty("result").GetProperty("source").GetString();
        (await MoneyPathGatePasses(host, userId)).Should().BeTrue();
        (await SummarySource()).Should().Be("invitation");

        async Task Seed(KycStatus status, TimeSpan age, TimeSpan expiresIn)
        {
            using var scope = host.Services.CreateScope();
            var id = Guid.NewGuid().ToString("N");
            var submitted = DateTimeOffset.UtcNow - age;
            (await scope.ServiceProvider.GetRequiredService<IKycStore>().UpsertSubmissionAsync(new KycSubmission
            {
                Id = id, UserId = userId.ToString("N"), Provider = KycProvider.MANUAL, ProviderKey = "manual", ProviderSessionId = id,
                Status = status, SubmittedAt = submitted, CreatedDate = submitted, ModifiedDate = submitted, ExpiresAt = DateTimeOffset.UtcNow + expiresIn,
            })).IsError.Should().BeFalse();
        }

        await Seed(KycStatus.REJECTED, TimeSpan.FromMinutes(30), TimeSpan.FromDays(30));
        (await MoneyPathGatePasses(host, userId)).Should().BeFalse("a vendor rejection outranks the invite attestation");
        (await SummarySource()).Should().NotBe("invitation");

        await Seed(KycStatus.PENDING, TimeSpan.FromMinutes(20), TimeSpan.FromHours(1));
        (await MoneyPathGatePasses(host, userId)).Should().BeFalse("starting a new session does not lift the rejection");
        (await SummarySource()).Should().NotBe("invitation");

        await Seed(KycStatus.EXPIRED, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(-5));
        (await MoneyPathGatePasses(host, userId)).Should().BeFalse("an abandoned or expired attempt does not lift the rejection");
        (await SummarySource()).Should().NotBe("invitation");

        await Seed(KycStatus.APPROVED, TimeSpan.FromMinutes(5), TimeSpan.FromDays(-1));
        (await MoneyPathGatePasses(host, userId)).Should().BeTrue("a later vendor decision that is not a rejection restores the invite attestation");
    }

    [Fact]
    public async Task A_rejected_key_leaves_the_node_admin_invite_pending()
    {
        using var host = InviteOnlyRealValueNode();
        using var op = OperatorOn(host);
        using var anonymous = host.CreateClient();
        var created = await Invite(op, new { kind = "node-admin", nodeAdminRole = "compliance" });
        var secondToken = created.GetProperty("token").GetString()!;
        var key = NodeAdminTestKey.Generate();
        using (var scope = host.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<ISurrealExecutor>().ExecuteAsync(SurrealWriter.Create(new NodeAdminCredential
            {
                Id = key.Fingerprint, AdminId = Guid.NewGuid().ToString("N"), PublicKey = key.PublicKey, Fingerprint = key.Fingerprint,
                Label = "other admin", CreatedAt = DateTimeOffset.UtcNow,
            }))).EnsureAllOk();

        var reused = await anonymous.PostAsJsonAsync("api/invitations/node-admin/accept", new { token = secondToken, publicKey = key.PublicKey });
        reused.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a key already registered to another admin is refused before the invitation is spent");
        var malformed = await anonymous.PostAsJsonAsync("api/invitations/node-admin/accept", new { token = secondToken, publicKey = "not-a-key" });
        malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var pending = (await Json(await op.GetAsync("api/operator/invitations?status=pending"))).GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString());
        pending.Should().Contain(created.GetProperty("id").GetString(), "neither refusal may spend the invitation");
        (await anonymous.PostAsJsonAsync("api/invitations/node-admin/accept", new { token = secondToken, publicKey = NodeAdminTestKey.Generate().PublicKey }))
            .StatusCode.Should().Be(HttpStatusCode.Created, "the same invitation still works with a good key");
    }

    [Fact]
    public async Task A_duplicate_email_registration_rolls_back_the_invitation_spend()
    {
        using var host = InviteOnlyRealValueNode();
        using var op = OperatorOn(host);
        using var anonymous = host.CreateClient();
        var email = NewEmail();
        (await Register(anonymous, email, (await Invite(op, new { kind = "dapp-builder" })).GetProperty("token").GetString())).StatusCode.Should().Be(HttpStatusCode.OK);
        var second = await Invite(op, new { kind = "dapp-builder" });
        var token = second.GetProperty("token").GetString()!;

        (await Register(anonymous, email, token)).StatusCode.Should().NotBe(HttpStatusCode.OK, "the email already belongs to an account");

        (await Preview(anonymous, token)).StatusCode.Should().Be(HttpStatusCode.OK, "the refused registration must not burn the token");
        (await Register(anonymous, NewEmail(), token)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
