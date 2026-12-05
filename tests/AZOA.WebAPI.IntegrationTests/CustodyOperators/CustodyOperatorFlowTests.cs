using System.Net;
using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.IntegrationTests.NodeAdmin;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.Custody;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.IntegrationTests.CustodyOperators;

/// <summary>Real-auth host with node custody on (Platform, live chain mode) and the KYC/wallet tables the flows touch.</summary>
public class CustodyEnabledFactory : NodeAdminWebApplicationFactory
{
    protected virtual string CustodyMode => "Platform";

    protected override IEnumerable<string> ExtraTables =>
    [
        "wallet", "system_custodial_wallet", "fiat_reversal", "kyc_submission", "kyc_provider_profile", "tenant_kyc_provider_selection",
        "kyc_screening_result", "operator_verification_attestation", "operator_verification_attestation_audit",
        "platform_invitation", "platform_invite_attestation",
    ];

    protected override IEnumerable<KeyValuePair<string, string>> ExtraSettings =>
    [
        new("CustodialAccounts:CustodyMode", CustodyMode),
        new("Kyc:OperatorAttestation:Enabled", "true"),
        new("NodeOperator:Username", LegacyOperatorUsername),
        new("NodeOperator:Password", LegacyOperatorPassword),
        new("NodeOperator:CredentialRevision", "1"),
    ];

    public const string LegacyOperatorUsername = "node-operator";
    public static readonly string LegacyOperatorPassword = "Op-" + Convert.ToHexString(Guid.NewGuid().ToByteArray()) + "x9";
}

/// <summary>The shipped posture: custody Disabled.</summary>
public sealed class CustodyDisabledFactory : CustodyEnabledFactory
{
    protected override string CustodyMode => "Disabled";
}

/// <summary>Shared HTTP helpers for custody flows.</summary>
public abstract class CustodyFlowTestBase(NodeAdminWebApplicationFactory factory) : NodeAdminHttpTestBase(factory)
{
    protected const string Wallets = "/api/operator/custody/wallets";

    /// <summary>Asserts no response body names key material.</summary>
    protected static void AssertNoKeyMaterial(Call call)
    {
        var text = call.Body.ValueKind == JsonValueKind.Undefined ? string.Empty : call.Body.GetRawText().ToLowerInvariant();
        foreach (var forbidden in new[] { "privatekey", "encrypted", "seed", "mnemonic", "secret" })
            text.Should().NotContain(forbidden, "a custody response never carries key material");
    }
}

/// <summary>
/// Custody operators (built-in <c>custody-operator</c> role) create, list, relabel, transfer and archive system wallets; every
/// action is chained in node_admin_audit and the chain still verifies. Requires the local SurrealDB test server.
/// </summary>
public sealed class CustodyOperatorFlowTests(CustodyEnabledFactory factory)
    : CustodyFlowTestBase(factory), IClassFixture<CustodyEnabledFactory>
{
    [Fact]
    public async Task Custody_operator_creates_and_manages_a_system_wallet_and_every_action_is_chained()
    {
        var root = await RootLoginAsync();
        var holder = await CreateActiveAdminAsync(root, root, "custody-one", NodeAdminPermissions.CustodyOperatorRoleId);
        var successor = await CreateActiveAdminAsync(root, root, "custody-two", NodeAdminPermissions.CustodyOperatorRoleId);
        var compliance = await CreateActiveAdminAsync(root, root, "no-custody", "compliance");

        var status = await SendToAsync(HttpMethod.Get, "/api/operator/custody/status", token: holder.Token);
        status.Status.Should().Be(HttpStatusCode.OK, status.Body.ToString());
        status.Result.GetProperty("available").GetBoolean().Should().BeTrue();
        status.Result.GetProperty("custodyMode").GetString().Should().Be("Platform");

        var created = await SendToAsync(HttpMethod.Post, Wallets, new { chain = "algorand", label = "Fee float", purpose = "network fees" }, holder.Token);
        created.Status.Should().Be(HttpStatusCode.Created, created.Body.ToString());
        AssertNoKeyMaterial(created);
        var wallet = created.Result;
        var id = wallet.GetProperty("id").GetString()!;
        wallet.GetProperty("chain").GetString().Should().Be("Algorand");
        wallet.GetProperty("address").GetString().Should().NotBeNullOrWhiteSpace();
        wallet.GetProperty("status").GetString().Should().Be("active");
        wallet.GetProperty("custodianAdminId").GetString().Should().Be(holder.Id);

        // The key is held exactly like other custodial keys: an encrypted wallet row no user owns.
        using (var scope = Factory.Services.CreateScope())
        {
            var row = (await scope.ServiceProvider.GetRequiredService<IWalletStore>().GetByIdAsync(Guid.Parse(id))).Result!;
            row.EncryptedPrivateKey.Should().NotBeNullOrWhiteSpace();
            row.UserId.Should().Be(SystemCustodialWalletService.PlatformOwnerUserId);
            row.Address.Should().Be(wallet.GetProperty("address").GetString());
        }

        var listed = await SendToAsync(HttpMethod.Get, Wallets + "?status=active", token: holder.Token);
        listed.Status.Should().Be(HttpStatusCode.OK);
        AssertNoKeyMaterial(listed);
        listed.Result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()).Should().Contain(id);

        var relabelled = await SendToAsync(HttpMethod.Patch, $"{Wallets}/{id}", new { label = "Network fee float" }, holder.Token);
        relabelled.Status.Should().Be(HttpStatusCode.OK, relabelled.Body.ToString());
        relabelled.Result.GetProperty("label").GetString().Should().Be("Network fee float");
        relabelled.Result.GetProperty("purpose").GetString().Should().Be("network fees", "an omitted purpose is unchanged");

        var ineligible = await SendToAsync(HttpMethod.Post, $"{Wallets}/{id}/transfer-custodian", new { toAdminId = compliance.Id }, holder.Token);
        ineligible.Status.Should().Be(HttpStatusCode.BadRequest, "the new custodian must hold custody.wallets.manage");
        var transferred = await SendToAsync(HttpMethod.Post, $"{Wallets}/{id}/transfer-custodian", new { toAdminId = successor.Id }, holder.Token);
        transferred.Status.Should().Be(HttpStatusCode.OK, transferred.Body.ToString());
        transferred.Result.GetProperty("custodianAdminId").GetString().Should().Be(successor.Id);

        var archived = await SendToAsync(HttpMethod.Post, $"{Wallets}/{id}/archive", token: successor.Token);
        archived.Status.Should().Be(HttpStatusCode.OK, archived.Body.ToString());
        archived.Result.GetProperty("status").GetString().Should().Be("archived");
        (await SendToAsync(HttpMethod.Patch, $"{Wallets}/{id}", new { label = "late" }, holder.Token)).Status.Should().Be(HttpStatusCode.Conflict);
        (await SendToAsync(HttpMethod.Get, Wallets + "?status=archived", token: holder.Token))
            .Result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()).Should().Contain(id);

        // Every custody action is a chained ok row naming the acting admin and the wallet; the chain verifies.
        var rows = await AuditRowsAsync(holder.Token);
        var target = $"system_wallet:{id}";
        string ActorOf(string action) => rows.Single(row => row.GetProperty("action").GetString() == action
            && row.GetProperty("target").GetString() == target && row.GetProperty("outcome").GetString() == "ok").GetProperty("actor").GetString()!;
        ActorOf(SystemCustodialWalletService.ActionCreate).Should().Be("admin:" + holder.Id);
        ActorOf(SystemCustodialWalletService.ActionRelabel).Should().Be("admin:" + holder.Id);
        ActorOf(SystemCustodialWalletService.ActionTransferCustodian).Should().Be("admin:" + holder.Id);
        ActorOf(SystemCustodialWalletService.ActionArchive).Should().Be("admin:" + successor.Id);
        rows.Select(row => row.GetProperty("detail").GetString()!.ToLowerInvariant())
            .Should().NotContain(detail => detail.Contains("privatekey") || detail.Contains("encrypted"));
        var verified = await SendAsync(HttpMethod.Get, "/audit/verify", token: holder.Token);
        verified.Result.GetProperty("ok").GetBoolean().Should().BeTrue(verified.Body.ToString());
    }

    [Fact]
    public async Task Admins_without_custody_permissions_are_refused_and_custody_operators_cannot_grant_node_owner()
    {
        var root = await RootLoginAsync();
        var compliance = await CreateActiveAdminAsync(root, root, "kyc-only-custody", "compliance");
        var holder = await CreateActiveAdminAsync(root, root, "custody-three", NodeAdminPermissions.CustodyOperatorRoleId);

        foreach (var (method, path) in new[] { (HttpMethod.Get, "/api/operator/custody/status"), (HttpMethod.Get, Wallets), (HttpMethod.Post, Wallets) })
        {
            var denied = await SendToAsync(method, path, method == HttpMethod.Post ? new { chain = "Algorand", label = "x" } : null, compliance.Token);
            denied.Status.Should().Be(HttpStatusCode.Forbidden, $"{method} {path}");
            denied.Code.Should().Be(NodeAdminErrorCodes.PermissionDenied);
        }
        (await SendToAsync(HttpMethod.Post, Wallets, new { chain = "Algorand", label = "root" }, root))
            .Code.Should().Be(NodeAdminErrorCodes.PermissionDenied, "break-glass root never holds custody (M3)");

        // The role reaches custody only: it cannot create admins, let alone a node-owner.
        var escalation = await SendAsync(HttpMethod.Post, "/admins", new { username = "sneaky-owner", displayName = "x", roleIds = new[] { "node-owner" } }, holder.Token);
        escalation.Status.Should().Be(HttpStatusCode.Forbidden);
        var role = (await SendAsync(HttpMethod.Get, "/roles", token: root)).Result.EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == NodeAdminPermissions.CustodyOperatorRoleId);
        Strings(role.GetProperty("permissions")).Should().BeEquivalentTo(
            [NodeAdminPermissions.AuditRead, NodeAdminPermissions.CustodyWalletsRead, NodeAdminPermissions.CustodyWalletsCreate, NodeAdminPermissions.CustodyWalletsManage]);
    }

    [Fact]
    public async Task Read_only_roles_do_not_inherit_wallet_read_and_only_the_custodian_or_a_node_owner_can_reassign()
    {
        var root = await RootLoginAsync();
        var auditor = await CreateActiveAdminAsync(root, root, "auditor-no-custody", "auditor");
        var operatorA = await CreateActiveAdminAsync(root, root, "custody-a", NodeAdminPermissions.CustodyOperatorRoleId);
        var operatorB = await CreateActiveAdminAsync(root, root, "custody-b", NodeAdminPermissions.CustodyOperatorRoleId);
        var owner = await CreateActiveAdminAsync(root, root, "owner-breakglass", NodeAdminPermissions.NodeOwnerRoleId);

        foreach (var role in new[] { "auditor", "governance", "operations" })
            NodeAdminPermissions.BuiltInRoles.Single(r => r.Id == role).Permissions.Should().NotContain(NodeAdminPermissions.CustodyWalletsRead);
        NodeAdminPermissions.BuiltInRoles.Single(r => r.Id == NodeAdminPermissions.NodeOwnerRoleId).Permissions.Should().Contain(NodeAdminPermissions.CustodyWalletsRead);
        (await SendToAsync(HttpMethod.Get, Wallets, token: auditor.Token)).Status.Should().Be(HttpStatusCode.Forbidden);

        var created = await SendToAsync(HttpMethod.Post, Wallets, new { chain = "Algorand", label = "Owned by B" }, operatorB.Token);
        created.Status.Should().Be(HttpStatusCode.Created, created.Body.ToString());
        var id = created.Result.GetProperty("id").GetString()!;

        var taken = await SendToAsync(HttpMethod.Post, $"{Wallets}/{id}/transfer-custodian", new { toAdminId = operatorA.Id }, operatorA.Token);
        taken.Status.Should().Be(HttpStatusCode.Forbidden, "operator A is not the custodian");
        taken.Code.Should().Be(NodeAdminErrorCodes.PermissionDenied);

        var handed = await SendToAsync(HttpMethod.Post, $"{Wallets}/{id}/transfer-custodian", new { toAdminId = operatorA.Id }, operatorB.Token);
        handed.Status.Should().Be(HttpStatusCode.OK, handed.Body.ToString());
        var reassigned = await SendToAsync(HttpMethod.Post, $"{Wallets}/{id}/transfer-custodian", new { toAdminId = operatorB.Id }, owner.Token);
        reassigned.Status.Should().Be(HttpStatusCode.OK, reassigned.Body.ToString());
    }

    [Fact]
    public async Task Wallet_generate_mints_only_for_a_verified_member()
    {
        var root = await RootLoginAsync();
        var compliance = await CreateActiveAdminAsync(root, root, "attester", "compliance");
        var (userId, token) = await RegisterAndLoginAsync();

        var refused = await SendToAsync(HttpMethod.Post, "/api/wallet/generate", new { chainType = "Algorand" }, token);
        refused.Status.Should().Be(HttpStatusCode.Forbidden, refused.Body.ToString());
        refused.Body.GetProperty("message").GetString().Should().StartWith("KYC_FORBIDDEN");

        (await SendToAsync(HttpMethod.Post, $"/api/operator/users/{userId}/kyc-attestation", new { reason = "pilot member verified in person" }, compliance.Token))
            .Status.Should().Be(HttpStatusCode.OK);
        var allowed = await SendToAsync(HttpMethod.Post, "/api/wallet/generate", new { chainType = "Algorand" }, token);
        allowed.Status.Should().Be(HttpStatusCode.OK, allowed.Body.ToString());
        allowed.Result.GetProperty("address").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Wallet_generate_honours_a_verified_invite_and_refuses_an_unverified_one()
    {
        var root = await RootLoginAsync();
        var inviter = await CreateActiveAdminAsync(root, root, "inviter", "node-owner");

        var verifiedMember = await RegisterWithInviteAsync(inviter.Token, verified: true);
        var allowed = await SendToAsync(HttpMethod.Post, "/api/wallet/generate", new { chainType = "Algorand" }, verifiedMember);
        allowed.Status.Should().Be(HttpStatusCode.OK, allowed.Body.ToString());

        var unverifiedMember = await RegisterWithInviteAsync(inviter.Token, verified: false);
        var refused = await SendToAsync(HttpMethod.Post, "/api/wallet/generate", new { chainType = "Algorand" }, unverifiedMember);
        refused.Status.Should().Be(HttpStatusCode.Forbidden, refused.Body.ToString());
        refused.Body.GetProperty("message").GetString().Should().StartWith("KYC_FORBIDDEN");
    }

    [Fact]
    public async Task Wallet_generate_treats_chain_case_as_one_chain_and_refuses_an_unknown_chain()
    {
        var root = await RootLoginAsync();
        var compliance = await CreateActiveAdminAsync(root, root, "attester-chain", "compliance");
        var (userId, token) = await RegisterAndLoginAsync();
        (await SendToAsync(HttpMethod.Post, $"/api/operator/users/{userId}/kyc-attestation", new { reason = "pilot member verified in person" }, compliance.Token))
            .Status.Should().Be(HttpStatusCode.OK);

        var first = await SendToAsync(HttpMethod.Post, "/api/wallet/generate", new { chainType = "Algorand" }, token);
        var second = await SendToAsync(HttpMethod.Post, "/api/wallet/generate", new { chainType = "algorand" }, token);
        first.Status.Should().Be(HttpStatusCode.OK, first.Body.ToString());
        second.Status.Should().Be(HttpStatusCode.OK, second.Body.ToString());
        second.Result.GetProperty("id").GetString().Should().Be(first.Result.GetProperty("id").GetString(), "the second call returns the existing wallet");
        second.Result.GetProperty("address").GetString().Should().Be(first.Result.GetProperty("address").GetString());
        first.Result.GetProperty("chainType").GetString().Should().Be("Algorand", "the canonical chain name is stored");

        using (var scope = Factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IWalletStore>().GetByUserAsync(userId)).Result!
                .Should().ContainSingle(wallet => wallet.ChainType == "Algorand");

        var unknown = await SendToAsync(HttpMethod.Post, "/api/wallet/generate", new { chainType = "Dogecoin" }, token);
        unknown.Status.Should().Be(HttpStatusCode.BadRequest, unknown.Body.ToString());
    }

    [Fact]
    public async Task The_legacy_operator_reads_custody_actions_in_the_node_audit_and_the_chain_verifies()
    {
        var login = await SendToAsync(HttpMethod.Post, "/api/operator/session",
            new { username = CustodyEnabledFactory.LegacyOperatorUsername, password = CustodyEnabledFactory.LegacyOperatorPassword });
        login.Status.Should().Be(HttpStatusCode.OK, login.Body.ToString());
        var legacy = login.Result.GetProperty("accessToken").GetString()!;
        (await SendAsync(HttpMethod.Get, "/audit", token: legacy)).Status.Should().Be(HttpStatusCode.Unauthorized, "the node-admin audit route stays closed to the legacy operator");

        var created = await SendToAsync(HttpMethod.Post, Wallets, new { chain = "Algorand", label = "Audit trail probe" }, legacy);
        created.Status.Should().Be(HttpStatusCode.Created, created.Body.ToString());
        var id = created.Result.GetProperty("id").GetString()!;

        var audit = await SendToAsync(HttpMethod.Get, "/api/operator/node-audit?category=custody&limit=20", token: legacy);
        audit.Status.Should().Be(HttpStatusCode.OK, audit.Body.ToString());
        var row = audit.Result.GetProperty("rows").EnumerateArray()
            .First(item => item.GetProperty("target").GetString() == $"system_wallet:{id}" && item.GetProperty("outcome").GetString() == "ok");
        row.GetProperty("action").GetString().Should().Be(SystemCustodialWalletService.ActionCreate);
        row.GetProperty("actor").GetString().Should().Be(OperatorActor.LegacyAuditActor);
        audit.Result.GetProperty("rows").EnumerateArray().Should().OnlyContain(item => item.GetProperty("action").GetString()!.StartsWith("custody."));
        audit.Body.GetRawText().Should().NotContain("hash", "rows carry no chain hashes or detail");

        var verified = await SendToAsync(HttpMethod.Get, "/api/operator/node-audit/verify", token: legacy);
        verified.Result.GetProperty("ok").GetBoolean().Should().BeTrue(verified.Body.ToString());
        (await SendToAsync(HttpMethod.Get, "/api/operator/node-audit?category=kyc", token: legacy)).Status.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<string> RegisterWithInviteAsync(string operatorToken, bool verified)
    {
        var invite = await SendToAsync(HttpMethod.Post, "/api/operator/invitations", new { kind = "dapp-builder", verified }, operatorToken);
        invite.Status.Should().Be(HttpStatusCode.Created, invite.Body.ToString());
        var inviteToken = invite.Body.GetProperty("token").GetString()!;
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var email = $"invitee-{suffix}@example.test";
        const string password = "Correct-Horse-Battery-9!";
        var registered = await SendToAsync(HttpMethod.Post, "/api/user/register", new { username = $"invitee{suffix}", email, password, inviteToken });
        registered.Status.Should().Be(HttpStatusCode.OK, registered.Body.ToString());
        var login = await SendToAsync(HttpMethod.Post, "/api/user/login", new { email, password });
        login.Status.Should().Be(HttpStatusCode.OK, login.Body.ToString());
        return login.Result.GetString()!;
    }

    private async Task<(Guid Id, string Token)> RegisterAndLoginAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var email = $"member-{suffix}@example.test";
        const string password = "Correct-Horse-Battery-9!";
        var registered = await SendToAsync(HttpMethod.Post, "/api/user/register", new { username = $"member{suffix}", email, password });
        registered.Status.Should().Be(HttpStatusCode.OK, registered.Body.ToString());
        var login = await SendToAsync(HttpMethod.Post, "/api/user/login", new { email, password });
        login.Status.Should().Be(HttpStatusCode.OK, login.Body.ToString());
        return (Guid.Parse(registered.Result.GetProperty("id").GetString()!), login.Result.GetString()!);
    }
}

/// <summary>The shipped Disabled posture refuses creation with CUSTODY_DISABLED and writes nothing.</summary>
public sealed class CustodyDisabledFlowTests(CustodyDisabledFactory factory)
    : CustodyFlowTestBase(factory), IClassFixture<CustodyDisabledFactory>
{
    [Fact]
    public async Task Disabled_custody_refuses_creation_and_leaves_no_row()
    {
        var root = await RootLoginAsync();
        var holder = await CreateActiveAdminAsync(root, root, "custody-off", NodeAdminPermissions.CustodyOperatorRoleId);

        var status = await SendToAsync(HttpMethod.Get, "/api/operator/custody/status", token: holder.Token);
        status.Result.GetProperty("available").GetBoolean().Should().BeFalse();
        status.Result.GetProperty("reason").GetString().Should().Be(CustodyModeResolver.CustodyDisabledReason);

        var refused = await SendToAsync(HttpMethod.Post, Wallets, new { chain = "Algorand", label = "Fee float" }, holder.Token);
        refused.Status.Should().Be(HttpStatusCode.Conflict, refused.Body.ToString());
        refused.Code.Should().Be(NodeAdminErrorCodes.CustodyDisabled);

        (await SendToAsync(HttpMethod.Get, Wallets, token: holder.Token)).Result.GetProperty("items").GetArrayLength().Should().Be(0);
        using var scope = Factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IWalletStore>().GetAllAsync()).Result.Should().BeEmpty("no key was minted");
    }
}
