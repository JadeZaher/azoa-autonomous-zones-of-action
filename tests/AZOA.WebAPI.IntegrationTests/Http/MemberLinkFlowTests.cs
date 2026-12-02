using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.Builders;
using AZOA.WebAPI.IntegrationTests.Http.Infrastructure;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using SurrealForge.Client.Query;
using Audit = AZOA.WebAPI.Persistence.SurrealDb.Models.TenantMemberLinkAudit;
using Grant = AZOA.WebAPI.Persistence.SurrealDb.Models.ConsentGrant;
using Handoff = AZOA.WebAPI.Persistence.SurrealDb.Models.MemberHandoff;
using Link = AZOA.WebAPI.Persistence.SurrealDb.Models.TenantMemberLink;
using Row = AZOA.WebAPI.Persistence.SurrealDb.Models;

namespace AZOA.WebAPI.IntegrationTests.Http;

/// <summary>
/// A person who already has a node account links it to a tenant's member in two phases: the person approves (pending, with a
/// one-time code that returns in their own browser), then the tenant confirms from that member's session.
/// See <c>Services/Auth/AGENTS.md</c> §member-link; every rule here is enforced server-side.
/// </summary>
public sealed class MemberLinkFlowTests(MemberHandoffWebApplicationFactory factory)
    : ClaimInviteFlowTestBase(factory), IClassFixture<MemberHandoffWebApplicationFactory>
{
    private static readonly MemberHandoffRequest Request = new("link-member@example.test", "https://app.example/portfolio/withdraw");
    private static readonly string[] FiveScopes = ["kyc:read", "kyc:submit", "units:issue", "swap:sign", "transfer:sign"];

    private sealed record Person(Guid Id, string Email, string Password);
    private sealed record Begun(FlowTenant Tenant, string Subject, Guid Child, Guid RequestId, string Token);

    [Fact]
    public async Task Approval_alone_links_nothing_and_the_tenants_confirm_makes_it_live()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant, label: "Member private-label-7c1");
        var person = await RegisterPersonAsync();
        var token = await LinkSignInAsync(begun, person);
        using var client = Bearer(token);
        var approved = await ReadOkAsync<MemberLinkApproved>(await ApproveAsync(client, begun));
        approved.Handoff.Status.Should().Be("approved");
        approved.Handoff.MemberLabel.Should().Be("Member private-label-7c1");
        approved.Handoff.ReturnUrl.Should().Be(Request.ReturnUrl);
        approved.Handoff.Scopes.Should().BeEquivalentTo(FiveScopes);
        approved.LinkCode.Should().NotBeNullOrWhiteSpace();
        approved.LinkCodeExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow).And.BeBefore(DateTimeOffset.UtcNow.AddMinutes(11));

        // Pending: the tenant still sees only its own child, which stays active, and no grant exists.
        var pending = (await RowsAsync(SurrealQuery<Link>.From())).Single(row => row.ExternalSubject == begun.Subject);
        pending.ConfirmedAt.Should().BeNull();
        pending.RetireKey.Should().Be(pending.Id);
        pending.CodeDigest.Should().NotBeEmpty().And.NotBe(approved.LinkCode);
        (await UserRowAsync(begun.Child)).IsActive.Should().BeTrue();
        (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id)))).Should().BeEmpty();
        (await ReadOkAsync<TenantCustodialAccountStatusResponse>(await tenant.Client.GetAsync(AccountRoute(begun.Subject))))
            .UserId.Should().Be(begun.Child.ToString("D"));
        (await InviteRowAsync(begun.Child)).ConsumedAt.Should().BeNull();

        await ReadOkAsync<bool>(await ConfirmAsync(tenant.Client, begun.Subject, approved.LinkCode));
        var link = (await RowsAsync(SurrealQuery<Link>.From())).Single(row => row.ExternalSubject == begun.Subject);
        link.UserId.Should().Be(UserLink(person.Id));
        link.TenantId.Should().Be(UserLink(tenant.TenantId));
        link.ConfirmedAt.Should().NotBeNull();
        link.RetiredAt.Should().BeNull();
        link.RetireKey.Should().BeEmpty();
        link.CodeDigest.Should().BeEmpty();
        link.ChildRetiredByLink.Should().BeTrue();
        (await UserRowAsync(begun.Child)).IsActive.Should().BeFalse("the empty provisioned child is retired by the confirmed link");
        var grant = (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id) && row.RevokedAt == null))).Single();
        grant.Origin.Should().Be("UserExplicit");
        grant.TenantId.Should().Be(UserLink(tenant.TenantId));
        grant.Scopes.Split(',').Should().BeEquivalentTo(FiveScopes);
        grant.ExpiresAt.Should().Be(approved.Handoff.GrantExpiresAt);
        (await InviteRowAsync(begun.Child)).ConsumedAt.Should().NotBeNull();
        var audit = await AuditFor(begun.Subject);
        audit.Should().ContainSingle(row => row.Action == "pending" && row.UserId == UserLink(person.Id));
        audit.Should().ContainSingle(row => row.Action == "created" && row.UserId == UserLink(person.Id) && row.TenantId == UserLink(tenant.TenantId));

        var status = await ReadOkAsync<TenantCustodialAccountStatusResponse>(await tenant.Client.GetAsync(AccountRoute(begun.Subject)));
        status.UserId.Should().Be(person.Id.ToString("D"));
        status.Ownership.Should().Be(TenantMemberOwnership.Claimed);
        status.ConsentScopes.Should().BeEquivalentTo(FiveScopes);
        using var ensured = await EnsureAsync(tenant, begun.Subject);
        (await ReadOkAsync<TenantCustodialAccountStatusResponse>(ensured)).UserId.Should().Be(person.Id.ToString("D"));
    }

    [Fact]
    public async Task A_confirm_that_does_not_match_this_tenant_subject_and_code_changes_nothing()
    {
        using var tenant = await OnboardLinkTenantAsync();
        using var other = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var decoy = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var client = Bearer(await LoginAsync(person));
        var code = (await ReadOkAsync<MemberLinkApproved>(await ApproveAsync(client, begun))).LinkCode;

        foreach (var attempt in new[] { (tenant.Client, decoy.Subject, code), (other.Client, begun.Subject, code), (tenant.Client, begun.Subject, "wrong-private-code-1") })
        {
            using var refused = await ConfirmAsync(attempt.Item1, attempt.Item2, attempt.Item3);
            await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
            (await Code(refused)).Should().Be("LINK_CODE_INVALID");
        }
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Single().ConfirmedAt.Should().BeNull();
        (await UserRowAsync(begun.Child)).IsActive.Should().BeTrue();
        (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id)))).Should().BeEmpty();
        await ReadOkAsync<bool>(await ConfirmAsync(tenant.Client, begun.Subject, code));
        using var replay = await ConfirmAsync(tenant.Client, begun.Subject, code);
        await ShouldReturnAsync(replay, HttpStatusCode.Conflict);
        (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id) && row.RevokedAt == null))).Should().ContainSingle();
    }

    [Fact]
    public async Task Five_wrong_codes_void_the_pending_link_even_for_the_right_code()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var client = Bearer(await LoginAsync(person));
        var code = (await ReadOkAsync<MemberLinkApproved>(await ApproveAsync(client, begun))).LinkCode;
        for (var attempt = 0; attempt < 5; attempt++)
            await ShouldReturnAsync(await ConfirmAsync(tenant.Client, begun.Subject, "wrong-private-code-" + attempt), HttpStatusCode.Conflict);
        var voided = (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Single();
        voided.RetiredAt.Should().NotBeNull();
        voided.FailedConfirms.Should().Be(5);
        using var late = await ConfirmAsync(tenant.Client, begun.Subject, code);
        await ShouldReturnAsync(late, HttpStatusCode.Conflict);
        (await UserRowAsync(begun.Child)).IsActive.Should().BeTrue();
        (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id)))).Should().BeEmpty();
    }

    [Fact]
    public async Task An_unconfirmed_link_lapses_leaving_the_subject_alone_and_a_fresh_handoff_supersedes_it()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var client = Bearer(await LoginAsync(person));
        var code = (await ReadOkAsync<MemberLinkApproved>(await ApproveAsync(client, begun))).LinkCode;
        var pending = (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Single();
        await WriteAsync(SurrealWriter.UpdateOnly<Link>(pending.Id).Where(row => row.ConfirmedAt == null)
            .Set(row => row.CodeExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)).Build());
        using var expired = await ConfirmAsync(tenant.Client, begun.Subject, code);
        await ShouldReturnAsync(expired, HttpStatusCode.Conflict);
        (await Code(expired)).Should().Be("LINK_CODE_INVALID");
        (await UserRowAsync(begun.Child)).IsActive.Should().BeTrue();
        (await ReadOkAsync<TenantCustodialAccountStatusResponse>(await tenant.Client.GetAsync(AccountRoute(begun.Subject))))
            .UserId.Should().Be(begun.Child.ToString("D"));

        var again = await BeginAsync(tenant, begun.Subject);
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Single().RetiredAt.Should().NotBeNull("the new handoff supersedes it");
        using var fresh = Bearer(await LoginAsync(person));
        var freshCode = (await ReadOkAsync<MemberLinkApproved>(await ApproveAsync(fresh, again))).LinkCode;
        await ShouldReturnAsync(await ConfirmAsync(tenant.Client, begun.Subject, code), HttpStatusCode.Conflict);
        await ReadOkAsync<bool>(await ConfirmAsync(tenant.Client, begun.Subject, freshCode));
        (await ReadOkAsync<TenantCustodialAccountStatusResponse>(await tenant.Client.GetAsync(AccountRoute(begun.Subject))))
            .UserId.Should().Be(person.Id.ToString("D"));
    }

    [Fact]
    public async Task Confirm_reruns_the_guards_so_a_child_that_gained_state_or_a_promoted_person_blocks_it()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var held = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var client = Bearer(await LoginAsync(person));
        var code = (await ReadOkAsync<MemberLinkApproved>(await ApproveAsync(client, held))).LinkCode;
        await WriteAsync(SurrealWriter.Create(new Row.FiatPayoutRequestFence
        {
            Id = Guid.NewGuid().ToString("N"), SubjectUserId = UserLink(held.Child), RequestKey = "cash-out-private-2b8e",
            Environment = "test", ChainNetwork = "simulated", Verdict = "admitted", CreatedAt = DateTimeOffset.UtcNow,
        }));
        using var blocked = await ConfirmAsync(tenant.Client, held.Subject, code);
        await ShouldReturnAsync(blocked, HttpStatusCode.Conflict);
        (await Code(blocked)).Should().Be("CUSTODIAL_STATE_PRESENT");
        (await UserRowAsync(held.Child)).IsActive.Should().BeTrue();
        (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id)))).Should().BeEmpty();

        var promoted = await BeginAsync(tenant);
        var second = await RegisterPersonAsync();
        using var secondClient = Bearer(await LoginAsync(second));
        var secondCode = (await ReadOkAsync<MemberLinkApproved>(await ApproveAsync(secondClient, promoted))).LinkCode;
        using (var issued = await Operator.PostAsJsonAsync("api/apikey/tenant",
                   new CreateTenantApiKeyRequest { TenantUserId = second.Id, Name = "promoted-after-approval" }, JsonOptions))
            await ReadOkAsync<CreateApiKeyResponse>(issued);
        using var refused = await ConfirmAsync(tenant.Client, promoted.Subject, secondCode);
        await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
        (await Code(refused)).Should().Be("OPERATOR_NOT_LINKABLE");
        (await UserRowAsync(promoted.Child)).IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task Replaying_the_handoff_changes_nothing_and_another_person_cannot_use_it()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var first = await RegisterPersonAsync();
        var second = await RegisterPersonAsync();
        using var firstClient = Bearer(await LoginAsync(first));
        await ReadOkAsync<MemberLinkApproved>(await ApproveAsync(firstClient, begun));

        foreach (var client in new[] { firstClient, Bearer(await LoginAsync(second)) })
        {
            using var refused = await ApproveAsync(client, begun);
            await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
            (await Code(refused)).Should().Be("HANDOFF_NOT_PENDING");
        }
        (await RowsAsync(SurrealQuery<Link>.From())).Count(row => row.ExternalSubject == begun.Subject).Should().Be(1);
        (await AuditFor(begun.Subject)).Should().ContainSingle(row => row.Action == "refused" && row.ReasonCode == "HANDOFF_NOT_PENDING"
            && row.UserId == UserLink(second.Id) && row.Actor == UserLink(second.Id));
    }

    [Fact]
    public async Task One_person_cannot_hold_two_subjects_of_one_tenant()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var person = await RegisterPersonAsync();
        var first = await BeginAsync(tenant);
        using var client = Bearer(await LoginAsync(person));
        await ConfirmedAsync(client, tenant, first);
        var second = await BeginAsync(tenant);

        using var refused = await ApproveAsync(client, second);
        await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
        (await Code(refused)).Should().Be("ACCOUNT_ALREADY_LINKED");
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.UserId == UserLink(person.Id)))).Should().ContainSingle();
        (await UserRowAsync(second.Child)).IsActive.Should().BeTrue("a refused link leaves the provisioned child alone");
        (await RowsAsync(SurrealQuery<Handoff>.Key(second.RequestId.ToString("N")))).Single().Status.Should().Be("pending");
    }

    [Fact]
    public async Task One_subject_cannot_resolve_to_two_people_and_a_linked_subject_takes_no_new_handoff()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var first = await RegisterPersonAsync();
        var second = await RegisterPersonAsync();
        using var firstClient = Bearer(await LoginAsync(first));
        await ConfirmedAsync(firstClient, tenant, begun);

        using var reissue = await tenant.Client.PostAsJsonAsync($"api/tenant/custodial-accounts/{begun.Subject}/handoff", Request, JsonOptions);
        await ShouldReturnAsync(reissue, HttpStatusCode.Conflict);
        (await Code(reissue)).Should().Be("SUBJECT_ALREADY_LINKED");

        var saved = (await RowsAsync(SurrealQuery<Handoff>.Key(begun.RequestId.ToString("N")))).Single();
        await WriteAsync(SurrealWriter.UpdateOnly<Handoff>(begun.RequestId.ToString("N"))
            .Where(row => row.Version == saved.Version).Set(row => row.Status, "pending").Set(row => row.Version, saved.Version + 1).Build());
        using var secondClient = Bearer(await LoginAsync(second));
        using var refused = await ApproveAsync(secondClient, begun);
        await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
        (await Code(refused)).Should().Be("SUBJECT_ALREADY_LINKED");
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Should().ContainSingle()
            .Which.UserId.Should().Be(UserLink(first.Id));
    }

    [Fact]
    public async Task Operators_and_tenant_owners_are_not_linkable()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var manager = await RegisterPersonAsync();
        await WriteAsync(SurrealWriter.UpdateOnly<Row.User>(manager.Id.ToString("N")).Where(row => row.IsActive).Set(row => row.DappRole, AzoaDappRoles.Manager).Build());
        var owner = await RegisterPersonAsync();
        using (var issued = await Operator.PostAsJsonAsync("api/apikey/tenant",
                   new CreateTenantApiKeyRequest { TenantUserId = owner.Id, Name = "second-tenant" }, JsonOptions))
            await ReadOkAsync<CreateApiKeyResponse>(issued);

        foreach (var person in new[] { manager, owner })
        {
            var begun = await BeginAsync(tenant);
            using var client = Bearer(await LoginAsync(person));
            using var refused = await ApproveAsync(client, begun);
            await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
            (await Code(refused)).Should().Be("OPERATOR_NOT_LINKABLE");
            (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Should().BeEmpty();
            (await UserRowAsync(begun.Child)).IsActive.Should().BeTrue();
            using var signIn = await SignInAsync(begun, person.Email, person.Password);
            await ShouldReturnAsync(signIn, HttpStatusCode.Conflict);
        }
    }

    [Fact]
    public async Task A_person_who_came_from_a_tenant_is_not_linkable_to_another_subject()
    {
        await WalletIdentityReadyAsync();
        using var tenant = await OnboardLinkTenantAsync();
        using var elsewhere = await OnboardLinkTenantAsync();
        var first = await BeginAsync(tenant);
        var claimed = await ReadOkAsync<WalletAuthTokenResponse>(await ClaimAsync(first.Child, first.Token, MemberPassword));
        var second = await BeginAsync(tenant);
        using var client = Bearer(claimed.Token);
        using var refused = await ApproveAsync(client, second);
        await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
        (await Code(refused)).Should().Be("ACCOUNT_ALREADY_LINKED");

        var foreign = await BeginAsync(elsewhere);
        using var crossTenant = await ApproveAsync(client, foreign);
        await ShouldReturnAsync(crossTenant, HttpStatusCode.Conflict);
        (await Code(crossTenant)).Should().Be("ACCOUNT_NOT_LINKABLE");
        (await RowsAsync(SurrealQuery<Link>.From())).Should().BeEmpty();
        (await UserRowAsync(second.Child)).IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task A_child_that_holds_anything_blocks_the_link_and_an_empty_one_is_retired()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var held = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        await WriteAsync(SurrealWriter.Create(new Row.FiatPayoutRequestFence
        {
            Id = Guid.NewGuid().ToString("N"), SubjectUserId = UserLink(held.Child), RequestKey = "cash-out-private-9f3c",
            Environment = "test", ChainNetwork = "simulated", Verdict = "admitted", CreatedAt = DateTimeOffset.UtcNow,
        }));
        using var client = Bearer(await LoginAsync(person));
        using var refused = await ApproveAsync(client, held);
        await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
        (await Code(refused)).Should().Be("CUSTODIAL_STATE_PRESENT");
        (await UserRowAsync(held.Child)).IsActive.Should().BeTrue();
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == held.Subject))).Should().BeEmpty();
        (await AuditFor(held.Subject)).Should().ContainSingle(row => row.Action == "refused" && row.ReasonCode == "CUSTODIAL_STATE_PRESENT");

        var empty = await BeginAsync(tenant);
        await ConfirmedAsync(client, tenant, empty);
        (await UserRowAsync(empty.Child)).IsActive.Should().BeFalse();
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == empty.Subject))).Single()
            .RetiredChildUserId.Should().Be(UserLink(empty.Child));
    }

    [Fact]
    public async Task A_provisioned_child_with_an_unfunded_wallet_is_replaced_but_funds_or_an_unreadable_chain_refuse()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var person = await RegisterPersonAsync();
        using var client = Bearer(await LoginAsync(person));
        try
        {
            // Algorand formats a zero native balance as "0.000000"; that is an unused wallet, not a holding.
            var funded = await BeginWithWalletAsync(tenant);
            factory.Chain.Native = "0.100000";
            await RefusedWithStatePresentAsync(client, funded);
            factory.Chain.Reset();
            factory.Chain.AssetAmounts.Add("5");
            await RefusedWithStatePresentAsync(client, funded);
            factory.Chain.Reset();
            factory.Chain.Unreadable = true;
            await RefusedWithStatePresentAsync(client, funded);
            (await UserRowAsync(funded.Child)).IsActive.Should().BeTrue();

            factory.Chain.Reset();
            var unused = await BeginWithWalletAsync(tenant);
            await ConfirmedAsync(client, tenant, unused);
            (await UserRowAsync(unused.Child)).IsActive.Should().BeFalse();
            (await AuditFor(unused.Subject)).Should().Contain(row => row.Action == "retired" && row.UserId == UserLink(unused.Child)
                && row.ReasonCode == "CHILD_RETIRED_UNUSED");
        }
        finally { factory.Chain.Reset(); }
    }

    private async Task<Begun> BeginWithWalletAsync(FlowTenant tenant)
    {
        var begun = await BeginAsync(tenant);
        await WriteAsync(SurrealWriter.Create(new Row.Wallet
        {
            Id = Guid.NewGuid().ToString("N"), UserId = UserLink(begun.Child), ChainType = "Algorand",
            Address = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAY5HFKQ", WalletType = Row.Wallet.WalletTypeKind.Platform, IsDefault = true,
        }));
        return begun;
    }

    private async Task RefusedWithStatePresentAsync(HttpClient client, Begun begun)
    {
        using var refused = await ApproveAsync(client, begun);
        await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
        (await Code(refused)).Should().Be("CUSTODIAL_STATE_PRESENT");
    }

    [Fact]
    public async Task A_claimed_child_blocks_the_link()
    {
        await WalletIdentityReadyAsync();
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        await ReadOkAsync<WalletAuthTokenResponse>(await ClaimAsync(begun.Child, begun.Token, MemberPassword));
        using var client = Bearer(await LoginAsync(person));
        using var refused = await ApproveAsync(client, begun);
        await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_wrong_password_never_links_is_counted_and_caps_the_handoff()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var wrong = await SignInAsync(begun, person.Email, "not-the-private-password-" + attempt);
            await ShouldReturnAsync(wrong, HttpStatusCode.Unauthorized);
            (await Code(wrong)).Should().Be("INVALID_CREDENTIALS");
        }
        (await AuditFor(begun.Subject)).Count(row => row.Action == "sign_in_failed").Should().Be(5);
        using var capped = await SignInAsync(begun, person.Email, person.Password);
        await ShouldReturnAsync(capped, HttpStatusCode.TooManyRequests);
        (await Code(capped)).Should().Be("HANDOFF_ATTEMPTS_EXCEEDED");
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Should().BeEmpty();
    }

    [Fact]
    public async Task Parallel_guesses_cannot_overshoot_the_attempt_cap()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        var answers = await Task.WhenAll(Enumerable.Range(0, 14).Select(async attempt =>
        {
            using var response = await SignInAsync(begun, person.Email, "parallel-private-guess-" + attempt);
            return response.StatusCode;
        }));
        answers.Count(status => status == HttpStatusCode.Unauthorized).Should().Be(5);
        answers.Count(status => status == HttpStatusCode.TooManyRequests).Should().Be(9);
        (await AuditFor(begun.Subject)).Count(row => row.Action == "sign_in_failed").Should().Be(5);
    }

    [Fact]
    public async Task Minting_handoffs_does_not_mint_guessing_budget_for_one_identifier()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var person = await RegisterPersonAsync();
        var first = await BeginAsync(tenant);
        var second = await BeginAsync(tenant);
        var third = await BeginAsync(tenant);
        foreach (var begun in new[] { first, second })
            for (var attempt = 0; attempt < 5; attempt++)
                await ShouldReturnAsync(await SignInAsync(begun, person.Email, "identifier-private-guess-" + attempt), HttpStatusCode.Unauthorized);
        using var throttled = await SignInAsync(third, person.Email.ToUpperInvariant(), person.Password);
        await ShouldReturnAsync(throttled, HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Sign_in_and_approval_need_this_handoffs_own_token()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var other = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var wrongToken = await Anonymous.PostAsJsonAsync("api/user/handoffs/link/sign-in",
            new MemberLinkSignIn(begun.RequestId, other.Token, person.Email, person.Password), JsonOptions);
        await ShouldReturnAsync(wrongToken, HttpStatusCode.NotFound);
        using var client = Bearer(await LoginAsync(person));
        using var crossed = await client.PostAsJsonAsync($"api/user/handoffs/{begun.RequestId}/link/approve", new MemberLinkDecision(other.Token), JsonOptions);
        await ShouldReturnAsync(crossed, HttpStatusCode.NotFound);
        using var guessed = await client.PostAsJsonAsync($"api/user/handoffs/{begun.RequestId}/link/approve", new MemberLinkDecision("guess"), JsonOptions);
        await ShouldReturnAsync(guessed, HttpStatusCode.NotFound);
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.UserId == UserLink(person.Id)))).Should().BeEmpty();
    }

    [Fact]
    public async Task An_ambient_session_older_than_five_minutes_cannot_approve()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var stale = Bearer(StaleLogin(person.Id, person.Email, TimeSpan.FromMinutes(6)));
        using var refused = await ApproveAsync(stale, begun);
        await ShouldReturnAsync(refused, HttpStatusCode.Unauthorized);
        (await Code(refused)).Should().Be("REAUTH_REQUIRED");
        using var fresh = Bearer(StaleLogin(person.Id, person.Email, TimeSpan.FromMinutes(4)));
        await ReadOkAsync<MemberLinkApproved>(await ApproveAsync(fresh, begun));
    }

    [Fact]
    public async Task Declining_spends_the_handoff_and_an_expired_or_old_one_cannot_link_but_can_still_claim()
    {
        await WalletIdentityReadyAsync();
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var client = Bearer(await LoginAsync(person));
        using var declined = await client.PostAsJsonAsync($"api/user/handoffs/{begun.RequestId}/link/decline", new MemberLinkDecision(begun.Token), JsonOptions);
        (await ReadOkAsync<MemberHandoffView>(declined)).Status.Should().Be("declined");
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Should().BeEmpty();
        (await UserRowAsync(begun.Child)).IsActive.Should().BeTrue();
        (await AuditFor(begun.Subject)).Should().ContainSingle(row => row.Action == "declined" && row.UserId == UserLink(person.Id));
        using var afterDecline = await ApproveAsync(client, begun);
        await ShouldReturnAsync(afterDecline, HttpStatusCode.Conflict);
        (await Code(afterDecline)).Should().Be("HANDOFF_NOT_PENDING");

        var expiring = await BeginAsync(tenant);
        var row = (await RowsAsync(SurrealQuery<Handoff>.Key(expiring.RequestId.ToString("N")))).Single();
        await WriteAsync(SurrealWriter.UpdateOnly<Handoff>(expiring.RequestId.ToString("N")).Where(item => item.Version == row.Version)
            .Set(item => item.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)).Build());
        using var late = await ApproveAsync(client, expiring);
        await ShouldReturnAsync(late, HttpStatusCode.Conflict);
        (await Code(late)).Should().Be("HANDOFF_EXPIRED");

        var old = await BeginAsync(tenant);
        var oldRow = (await RowsAsync(SurrealQuery<Handoff>.Key(old.RequestId.ToString("N")))).Single();
        await WriteAsync(SurrealWriter.UpdateOnly<Handoff>(old.RequestId.ToString("N")).Where(item => item.Version == oldRow.Version)
            .Set(item => item.UpdatedAt, DateTimeOffset.UtcNow.AddMinutes(-31)).Build());
        using var tooOld = await ApproveAsync(client, old);
        await ShouldReturnAsync(tooOld, HttpStatusCode.Conflict);
        (await Code(tooOld)).Should().Be("HANDOFF_TOO_OLD");
        using var signIn = await SignInAsync(old, person.Email, person.Password);
        await ShouldReturnAsync(signIn, HttpStatusCode.Conflict);
        await ReadOkAsync<WalletAuthTokenResponse>(await ClaimAsync(old.Child, old.Token, MemberPassword));
        (await RowsAsync(SurrealQuery<Link>.From().Where(item => item.UserId == UserLink(person.Id)))).Should().BeEmpty();
    }

    [Fact]
    public async Task The_member_label_is_plain_bounded_text_shown_on_the_review_step()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant, label: "  Ada private-label-3d9  ");
        var view = await ReadOkAsync<MemberHandoffView>(await Anonymous.PostAsJsonAsync("api/user/handoffs/preview",
            new MemberHandoffPreview(begun.RequestId, begun.Token), JsonOptions));
        view.MemberLabel.Should().Be("Ada private-label-3d9");
        foreach (var bad in new[] { new string('x', 81), "line\nbreak", "tab\there", "evil\u202Elabel", "zero\u200Bwidth", "sep\u2028arator", "tag\U000E0001label" })
        {
            using var refused = await tenant.Client.PostAsJsonAsync($"api/tenant/custodial-accounts/{begun.Subject}/handoff",
                Request with { MemberLabel = bad }, JsonOptions);
            await ShouldReturnAsync(refused, HttpStatusCode.BadRequest);
        }
        using var lone = await tenant.Client.PostAsync($"api/tenant/custodial-accounts/{begun.Subject}/handoff", new StringContent(
            "{\"deliveryEmail\":\"link-member@example.test\",\"returnUrl\":\"https://app.example/portfolio/withdraw\",\"memberLabel\":\"lone\\ud800surrogate\"}",
            Encoding.UTF8, "application/json"));
        await ShouldReturnAsync(lone, HttpStatusCode.BadRequest);
        var plain = await BeginAsync(tenant);
        (await ReadOkAsync<MemberHandoffView>(await Anonymous.PostAsJsonAsync("api/user/handoffs/preview",
            new MemberHandoffPreview(plain.RequestId, plain.Token), JsonOptions))).MemberLabel.Should().BeNull();
    }

    [Fact]
    public async Task A_person_promoted_after_linking_stops_resolving_and_the_retirement_is_audited_once()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var client = Bearer(await LoginAsync(person));
        await ConfirmedAsync(client, tenant, begun);
        (await ReadOkAsync<TenantCustodialAccountStatusResponse>(await tenant.Client.GetAsync(AccountRoute(begun.Subject)))).UserId.Should().Be(person.Id.ToString("D"));

        await WriteAsync(SurrealWriter.UpdateOnly<Row.User>(person.Id.ToString("N")).Where(row => row.IsActive).Set(row => row.DappRole, AzoaDappRoles.Manager).Build());
        for (var read = 0; read < 2; read++)
            await ShouldReturnAsync(await tenant.Client.GetAsync(AccountRoute(begun.Subject)), HttpStatusCode.NotFound);
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Single().RetiredAt.Should().NotBeNull();
        (await AuditFor(begun.Subject)).Should().ContainSingle(row => row.Action == "retired" && row.ReasonCode == "LINKED_PERSON_INELIGIBLE");
        var grants = await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id)));
        grants.Should().ContainSingle().Which.RevokedAt.Should().NotBeNull("the link and the grants it created retire together");
        (await RowsAsync(SurrealQuery<Row.ConsentAudit>.From().Where(row => row.UserId == UserLink(person.Id))))
            .Should().Contain(row => row.Action == "Revoked" && row.TenantId == UserLink(tenant.TenantId));
    }

    [Fact]
    public async Task Relinquishing_retires_the_link_keeps_the_person_and_a_new_handoff_can_link_again()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var client = Bearer(await LoginAsync(person));
        await ConfirmedAsync(client, tenant, begun);

        using var relinquished = await tenant.Client.DeleteAsync(AccountRoute(begun.Subject) + "/consent");
        (await ReadOkAsync<ConsentRelinquishReceipt>(relinquished)).RevokedCount.Should().Be(1);
        var link = (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Single();
        link.RetiredAt.Should().NotBeNull();
        link.RetireKey.Should().Be(link.Id);
        (await AuditFor(begun.Subject)).Should().Contain(row => row.Action == "retired" && row.UserId == UserLink(person.Id));
        (await UserRowAsync(person.Id)).IsActive.Should().BeTrue("the person keeps their own account");
        (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id) && row.RevokedAt == null))).Should().BeEmpty();
        await ShouldReturnAsync(await tenant.Client.GetAsync(AccountRoute(begun.Subject)), HttpStatusCode.NotFound);

        var again = await BeginAsync(tenant, begun.Subject);
        using var fresh = Bearer(await LoginAsync(person));
        await ConfirmedAsync(fresh, tenant, again);
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Should().HaveCount(2)
            .And.ContainSingle(row => row.RetiredAt == null);
        (await ReadOkAsync<TenantCustodialAccountStatusResponse>(await tenant.Client.GetAsync(AccountRoute(begun.Subject))))
            .UserId.Should().Be(person.Id.ToString("D"));
    }

    [Fact]
    public async Task A_child_the_link_did_not_retire_is_never_restored_by_a_new_handoff()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var client = Bearer(await LoginAsync(person));
        await ConfirmedAsync(client, tenant, begun);
        (await ReadOkAsync<ConsentRelinquishReceipt>(await tenant.Client.DeleteAsync(AccountRoute(begun.Subject) + "/consent"))).RevokedCount.Should().Be(1);
        var link = (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Single();
        await WriteAsync(SurrealWriter.UpdateOnly<Link>(link.Id).Where(row => row.RetiredAt != null).Set(row => row.ChildRetiredByLink, false).Build());

        using var refused = await tenant.Client.PostAsJsonAsync($"api/tenant/custodial-accounts/{begun.Subject}/handoff", Request, JsonOptions);
        await ShouldReturnAsync(refused, HttpStatusCode.NotFound);
        (await UserRowAsync(begun.Child)).IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task Both_unique_indexes_reject_a_second_live_row_and_allow_history()
    {
        var tenant = Guid.NewGuid();
        Link Make(string subject, Guid user, string retireKey = "") => new()
        {
            Id = Guid.NewGuid().ToString("N"), TenantId = UserLink(tenant), ExternalSubject = subject, UserId = UserLink(user),
            CreatedByHandoffId = Guid.NewGuid().ToString("N"), CreatedAt = DateTimeOffset.UtcNow, RetireKey = retireKey,
        };
        var user = Guid.NewGuid();
        await WriteAsync(SurrealWriter.Create(Make("subject-private-a1", user)));
        var sameSubject = async () => await WriteAsync(SurrealWriter.Create(Make("subject-private-a1", Guid.NewGuid())));
        await sameSubject.Should().ThrowAsync<Exception>();
        var sameUser = async () => await WriteAsync(SurrealWriter.Create(Make("subject-private-b2", user)));
        await sameUser.Should().ThrowAsync<Exception>();
        await WriteAsync(SurrealWriter.Create(Make("subject-private-a1", user, "retired-1")));
        await WriteAsync(SurrealWriter.Create(Make("subject-private-a1", user, "retired-2")));
    }

    [Fact]
    public async Task A_linked_persons_custodial_read_carries_the_attestation_made_for_that_person()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var client = Bearer(await LoginAsync(person));
        await ConfirmedAsync(client, tenant, begun);
        var before = await ReadOkAsync<TenantCustodialAccountStatusResponse>(await tenant.Client.GetAsync(AccountRoute(begun.Subject)));
        before.UserId.Should().Be(person.Id.ToString("D"));
        before.Verification?.Source.Should().NotBe("operator-attested");

        using var attested = await Operator.PostAsJsonAsync($"api/operator/users/{person.Id}/kyc-attestation",
            new { reason = "pilot walkthrough for a linked member" }, JsonOptions);
        await ShouldReturnAsync(attested, HttpStatusCode.OK);
        var status = await ResultElementAsync(await tenant.Client.GetAsync(AccountRoute(begun.Subject)));
        status.GetProperty("userId").GetString().Should().Be(person.Id.ToString("D"));
        status.GetProperty("kycReady").GetBoolean().Should().BeTrue();
        status.GetProperty("verification").GetProperty("source").GetString().Should().Be("operator-attested");
    }

    [Fact]
    public async Task Two_pending_links_of_one_person_racing_to_confirm_leave_exactly_one_live_and_never_a_500()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var person = await RegisterPersonAsync();
        var first = await BeginAsync(tenant);
        var second = await BeginAsync(tenant);
        using var client = Bearer(await LoginAsync(person));
        var firstCode = (await ReadOkAsync<MemberLinkApproved>(await ApproveAsync(client, first))).LinkCode;
        var secondCode = (await ReadOkAsync<MemberLinkApproved>(await ApproveAsync(client, second))).LinkCode;
        var answers = await Task.WhenAll(
            ConfirmAsync(tenant.Client, first.Subject, firstCode), ConfirmAsync(tenant.Client, second.Subject, secondCode));
        answers.Select(answer => answer.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.UserId == UserLink(person.Id) && row.ConfirmedAt != null && row.RetiredAt == null)))
            .Should().ContainSingle();
        (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id) && row.RevokedAt == null))).Should().ContainSingle();
        foreach (var answer in answers) answer.Dispose();
    }

    [Fact]
    public async Task The_identifier_throttle_is_keyed_by_a_peppered_digest_and_expired_rows_are_swept()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var person = await RegisterPersonAsync();
        var begun = await BeginAsync(tenant);
        var stale = Guid.NewGuid().ToString("N");
        await WriteAsync(SurrealWriter.Create(new Row.TenantMemberLinkThrottle { Id = "i" + stale, Attempts = 3, WindowStartedAt = DateTimeOffset.UtcNow.AddHours(-3) }));
        using var wrong = await SignInAsync(begun, person.Email, "not-the-private-password-sweep");
        await ShouldReturnAsync(wrong, HttpStatusCode.Unauthorized);
        var keys = (await RowsAsync(SurrealQuery<Row.TenantMemberLinkThrottle>.From())).Select(row => row.Id).ToList();
        keys.Should().NotContain("i" + stale, "rows past their window are deleted");
        var plain = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(person.Email.ToLowerInvariant()))).ToLowerInvariant();
        keys.Should().NotContain("i" + plain, "the identifier digest is keyed, not a bare hash of the address");
        keys.Should().Contain(key => key.StartsWith("i", StringComparison.Ordinal) && key.Length == 65);
    }

    // ── Arrangement through public routes ──────────────────────────────────────

    /// <summary>A tenant whose business verification is approved, so its custodial reads answer.</summary>
    private async Task<FlowTenant> OnboardLinkTenantAsync()
    {
        var tenant = await OnboardTenantAsync();
        await TestDataBuilders.KybApprovedTenant(tenant.TenantId).SeedAsync(Factory.Services);
        return tenant;
    }

    private static string AccountRoute(string subject) => $"api/tenant/custodial-accounts/{subject}";

    private Task<HttpResponseMessage> EnsureAsync(FlowTenant tenant, string subject)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, AccountRoute(subject));
        request.Headers.Add("Idempotency-Key", "ensure-" + Guid.NewGuid().ToString("N"));
        return tenant.Client.SendAsync(request);
    }

    /// <summary>The tenant provisions a member (or reuses the subject) and begins a handoff; the token is read from the operator-only delivery record.</summary>
    private async Task<Begun> BeginAsync(FlowTenant tenant, string? subject = null, string? label = null)
    {
        var child = subject is null ? await ProvisionMemberAsync(tenant) : TenantChildCorrelation(tenant.TenantId, subject);
        subject ??= (await UserRowAsync(child)).ExternalUserId!;
        var receipt = await ReadOkAsync<MemberHandoffReceipt>(await tenant.Client.PostAsJsonAsync(
            $"api/tenant/custodial-accounts/{subject}/handoff", Request with { MemberLabel = label }, JsonOptions));
        var delivery = await ReadOkAsync<MemberHandoffDelivery>(await Operator.GetAsync("api/operator/member-handoff-deliveries/" + receipt.RequestId));
        var url = new Uri(delivery.Text.Split('\n').Last());
        var token = Uri.UnescapeDataString(url.Fragment.TrimStart('#').Split('&').Single(part => part.StartsWith("token=", StringComparison.Ordinal))[6..]);
        return new Begun(tenant, subject, child, receipt.RequestId, token);
    }

    private static Guid TenantChildCorrelation(Guid tenant, string subject)
        => AZOA.WebAPI.Helpers.TenantChildCorrelation.DeterministicUserId(tenant, subject);

    /// <summary>Phase one then phase two, as the partner runs them: the code comes from the person's own approval response.</summary>
    private async Task ConfirmedAsync(HttpClient person, FlowTenant tenant, Begun begun)
    {
        var approved = await ReadOkAsync<MemberLinkApproved>(await ApproveAsync(person, begun));
        await ReadOkAsync<bool>(await ConfirmAsync(tenant.Client, begun.Subject, approved.LinkCode));
    }

    private Task<HttpResponseMessage> ConfirmAsync(HttpClient tenantClient, string subject, string code)
        => tenantClient.PostAsJsonAsync($"api/tenant/custodial-accounts/{subject}/link/confirm", new MemberLinkConfirm(code), JsonOptions);

    private async Task<Person> RegisterPersonAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var person = new Person(Guid.Empty, $"person-{suffix}@example.test", "Existing-Account-Pass-" + suffix[..8]);
        using var registered = await Anonymous.PostAsJsonAsync("api/user/register",
            new { username = "person" + suffix, email = person.Email, password = person.Password }, JsonOptions);
        var profile = await ReadOkAsync<UserProfileResponse>(registered);
        return person with { Id = profile.Id };
    }

    private async Task<string> LoginAsync(Person person)
    {
        using var login = await Anonymous.PostAsJsonAsync("api/user/login", new { email = person.Email, password = person.Password }, JsonOptions);
        return await ReadOkAsync<string>(login);
    }

    private Task<HttpResponseMessage> SignInAsync(Begun begun, string email, string password)
        => Anonymous.PostAsJsonAsync("api/user/handoffs/link/sign-in", new MemberLinkSignIn(begun.RequestId, begun.Token, email, password), JsonOptions);

    private async Task<string> LinkSignInAsync(Begun begun, Person person)
    {
        using var response = await SignInAsync(begun, person.Email, person.Password);
        await ShouldReturnAsync(response, HttpStatusCode.OK);
        var body = await ResultElementAsync(response);
        return body.GetProperty("token").GetString()!;
    }

    private Task<HttpResponseMessage> ApproveAsync(HttpClient person, Begun begun)
        => person.PostAsJsonAsync($"api/user/handoffs/{begun.RequestId}/link/approve", new MemberLinkDecision(begun.Token), JsonOptions);

    private HttpClient Bearer(string token)
    {
        var client = Flow.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<string?> Code(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<AZOAResult<object>>(JsonOptions))?.Code;

    private async Task<List<Audit>> AuditFor(string subject)
        => (await RowsAsync(SurrealQuery<Audit>.From())).Where(row => row.ExternalSubject == subject).ToList();

    /// <summary>A real login token whose authentication time is backdated, as an ambient session would be.</summary>
    private string StaleLogin(Guid userId, string email, TimeSpan age)
    {
        var configuration = Flow.Services.GetRequiredService<IConfiguration>();
        var authenticatedAt = DateTimeOffset.UtcNow - age;
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configuration["Jwt:Key"]!)), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(configuration["Jwt:Issuer"], configuration["Jwt:Audience"],
            [
                new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()), new Claim(JwtRegisteredClaimNames.Email, email),
                new Claim(AzoaClaims.TokenUse, AzoaClaims.TokenUseLogin),
                new Claim(AzoaClaims.AuthTime, authenticatedAt.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
                new Claim(JwtRegisteredClaimNames.Iat, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            ], expires: DateTime.UtcNow.AddHours(1), signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
