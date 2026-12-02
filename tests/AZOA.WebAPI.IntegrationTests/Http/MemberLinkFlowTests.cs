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
/// A person who already has a node account links it to a tenant's member through the handoff.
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
    public async Task Existing_person_signs_in_approves_and_the_tenant_read_resolves_to_that_person()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        var childStatus = await ReadOkAsync<TenantCustodialAccountStatusResponse>(await tenant.Client.GetAsync(AccountRoute(begun.Subject)));
        childStatus.UserId.Should().Be(begun.Child.ToString("D"));

        var token = await LinkSignInAsync(begun, person);
        using var client = Bearer(token);
        var approved = await ReadOkAsync<MemberHandoffView>(await ApproveAsync(client, begun));
        approved.Status.Should().Be("approved");
        approved.ReturnUrl.Should().Be(Request.ReturnUrl);
        approved.Scopes.Should().BeEquivalentTo(FiveScopes);

        var link = (await RowsAsync(SurrealQuery<Link>.From())).Single(row => row.ExternalSubject == begun.Subject);
        link.UserId.Should().Be(UserLink(person.Id));
        link.TenantId.Should().Be(UserLink(tenant.TenantId));
        link.RetiredAt.Should().BeNull();
        link.RetireKey.Should().BeEmpty();
        link.CreatedByHandoffId.Should().Be(begun.RequestId.ToString("N"));
        (await UserRowAsync(begun.Child)).IsActive.Should().BeFalse("the empty provisioned child is retired by the link");
        var handoff = (await RowsAsync(SurrealQuery<Handoff>.Key(begun.RequestId.ToString("N")))).Single();
        handoff.Status.Should().Be("approved");
        var grant = (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id) && row.RevokedAt == null))).Single();
        grant.Origin.Should().Be("UserExplicit");
        grant.TenantId.Should().Be(UserLink(tenant.TenantId));
        grant.Scopes.Split(',').Should().BeEquivalentTo(FiveScopes);
        grant.ExpiresAt.Should().Be(approved.GrantExpiresAt);
        (await InviteRowAsync(begun.Child)).ConsumedAt.Should().NotBeNull();
        var audit = (await RowsAsync(SurrealQuery<Audit>.From())).Where(row => row.ExternalSubject == begun.Subject).ToList();
        audit.Should().ContainSingle(row => row.Action == "created" && row.UserId == UserLink(person.Id) && row.Actor == UserLink(person.Id)
            && row.TenantId == UserLink(tenant.TenantId));

        var status = await ReadOkAsync<TenantCustodialAccountStatusResponse>(await tenant.Client.GetAsync(AccountRoute(begun.Subject)));
        status.UserId.Should().Be(person.Id.ToString("D"));
        status.Ownership.Should().Be(TenantMemberOwnership.Claimed);
        status.Consent.Should().Be(TenantMemberConsent.Granted);
        status.ConsentScopes.Should().BeEquivalentTo(FiveScopes);
        using var ensured = await EnsureAsync(tenant, begun.Subject);
        (await ReadOkAsync<TenantCustodialAccountStatusResponse>(ensured)).UserId.Should().Be(person.Id.ToString("D"));
    }

    [Fact]
    public async Task Replaying_the_handoff_changes_nothing_and_another_person_cannot_use_it()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var first = await RegisterPersonAsync();
        var second = await RegisterPersonAsync();
        using var firstClient = Bearer(await LoginAsync(first));
        await ReadOkAsync<MemberHandoffView>(await ApproveAsync(firstClient, begun));

        using var again = await ApproveAsync(firstClient, begun);
        (await ReadOkAsync<MemberHandoffView>(again)).Status.Should().Be("approved");
        using var rival = Bearer(await LoginAsync(second));
        using var refused = await ApproveAsync(rival, begun);
        await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
        (await Code(refused)).Should().Be("HANDOFF_NOT_PENDING");

        (await RowsAsync(SurrealQuery<Link>.From())).Count(row => row.ExternalSubject == begun.Subject).Should().Be(1);
        (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.TenantId == UserLink(tenant.TenantId) && row.RevokedAt == null && row.Origin == "UserExplicit"))).Should().HaveCount(1);
        (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(second.Id)))).Should().BeEmpty();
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
        await ReadOkAsync<MemberHandoffView>(await ApproveAsync(client, first));
        var second = await BeginAsync(tenant);

        using var refused = await ApproveAsync(client, second);
        await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
        (await Code(refused)).Should().Be("ACCOUNT_ALREADY_LINKED");
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.UserId == UserLink(person.Id)))).Should().ContainSingle();
        (await UserRowAsync(second.Child)).IsActive.Should().BeTrue("a refused link leaves the provisioned child alone");
        (await RowsAsync(SurrealQuery<Handoff>.Key(second.RequestId.ToString("N")))).Single().Status.Should().Be("pending");
        (await AuditFor(second.Subject)).Should().ContainSingle(row => row.Action == "refused" && row.ReasonCode == "ACCOUNT_ALREADY_LINKED");
    }

    [Fact]
    public async Task One_subject_cannot_resolve_to_two_people_and_a_linked_subject_takes_no_new_handoff()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var first = await RegisterPersonAsync();
        var second = await RegisterPersonAsync();
        using var firstClient = Bearer(await LoginAsync(first));
        await ReadOkAsync<MemberHandoffView>(await ApproveAsync(firstClient, begun));

        using var reissue = await tenant.Client.PostAsJsonAsync($"api/tenant/custodial-accounts/{begun.Subject}/handoff", Request, JsonOptions);
        await ShouldReturnAsync(reissue, HttpStatusCode.Conflict);
        (await Code(reissue)).Should().Be("SUBJECT_ALREADY_LINKED");

        // A second person reaching the approval of a still-pending handoff for the linked subject (state arranged directly).
        var saved = (await RowsAsync(SurrealQuery<Handoff>.Key(begun.RequestId.ToString("N")))).Single();
        await WriteAsync(SurrealWriter.UpdateOnly<Handoff>(begun.RequestId.ToString("N"))
            .Where(row => row.Version == saved.Version).Set(row => row.Status, "pending").Set(row => row.Version, saved.Version + 1).Build());
        using var secondClient = Bearer(await LoginAsync(second));
        using var refused = await ApproveAsync(secondClient, begun);
        await ShouldReturnAsync(refused, HttpStatusCode.Conflict);
        (await Code(refused)).Should().Be("SUBJECT_ALREADY_LINKED");
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Should().ContainSingle()
            .Which.UserId.Should().Be(UserLink(first.Id));
        (await ReadOkAsync<TenantCustodialAccountStatusResponse>(await tenant.Client.GetAsync(AccountRoute(begun.Subject))))
            .UserId.Should().Be(first.Id.ToString("D"));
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
            (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id)))).Should().BeEmpty();
            (await UserRowAsync(begun.Child)).IsActive.Should().BeTrue();
            using var signIn = await SignInAsync(begun, person.Email, person.Password);
            await ShouldReturnAsync(signIn, HttpStatusCode.Conflict);
        }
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
        await ReadOkAsync<MemberHandoffView>(await ApproveAsync(client, empty));
        (await UserRowAsync(empty.Child)).IsActive.Should().BeFalse();
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == empty.Subject))).Single()
            .RetiredChildUserId.Should().Be(UserLink(empty.Child));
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
        (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id)))).Should().BeEmpty();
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
        await ReadOkAsync<MemberHandoffView>(await ApproveAsync(fresh, begun));
    }

    [Fact]
    public async Task Declining_and_declined_or_expired_handoffs_link_nothing()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var client = Bearer(await LoginAsync(person));
        using var declined = await client.PostAsJsonAsync($"api/user/handoffs/{begun.RequestId}/link/decline", new MemberLinkDecision(begun.Token), JsonOptions);
        (await ReadOkAsync<MemberHandoffView>(declined)).Status.Should().Be("pending", "declining the link consumes nothing");
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Should().BeEmpty();
        (await UserRowAsync(begun.Child)).IsActive.Should().BeTrue();
        (await AuditFor(begun.Subject)).Should().ContainSingle(row => row.Action == "declined" && row.UserId == UserLink(person.Id));

        var saved = (await RowsAsync(SurrealQuery<Handoff>.Key(begun.RequestId.ToString("N")))).Single();
        await WriteAsync(SurrealWriter.UpdateOnly<Handoff>(begun.RequestId.ToString("N")).Where(row => row.Version == saved.Version)
            .Set(row => row.Status, "declined").Set(row => row.Version, saved.Version + 1).Build());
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
        (await RowsAsync(SurrealQuery<Link>.From().Where(item => item.UserId == UserLink(person.Id)))).Should().BeEmpty();
    }

    [Fact]
    public async Task Relinquishing_retires_the_link_keeps_the_person_and_a_new_handoff_can_link_again()
    {
        using var tenant = await OnboardLinkTenantAsync();
        var begun = await BeginAsync(tenant);
        var person = await RegisterPersonAsync();
        using var client = Bearer(await LoginAsync(person));
        await ReadOkAsync<MemberHandoffView>(await ApproveAsync(client, begun));

        using var relinquished = await tenant.Client.DeleteAsync(AccountRoute(begun.Subject) + "/consent");
        (await ReadOkAsync<ConsentRelinquishReceipt>(relinquished)).RevokedCount.Should().Be(1);
        var link = (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Single();
        link.RetiredAt.Should().NotBeNull();
        link.RetireKey.Should().Be(link.Id);
        (await AuditFor(begun.Subject)).Should().Contain(row => row.Action == "retired" && row.UserId == UserLink(person.Id));
        (await UserRowAsync(person.Id)).IsActive.Should().BeTrue("the person keeps their own account");
        (await RowsAsync(SurrealQuery<Grant>.From().Where(row => row.GrantorUserId == UserLink(person.Id) && row.RevokedAt == null))).Should().BeEmpty();
        using var gone = await tenant.Client.GetAsync(AccountRoute(begun.Subject));
        await ShouldReturnAsync(gone, HttpStatusCode.NotFound);

        var again = await BeginAsync(tenant, begun.Subject);
        using var fresh = Bearer(await LoginAsync(person));
        await ReadOkAsync<MemberHandoffView>(await ApproveAsync(fresh, again));
        (await RowsAsync(SurrealQuery<Link>.From().Where(row => row.ExternalSubject == begun.Subject))).Should().HaveCount(2)
            .And.ContainSingle(row => row.RetiredAt == null);
        (await ReadOkAsync<TenantCustodialAccountStatusResponse>(await tenant.Client.GetAsync(AccountRoute(begun.Subject))))
            .UserId.Should().Be(person.Id.ToString("D"));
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
    private async Task<Begun> BeginAsync(FlowTenant tenant, string? subject = null)
    {
        var child = subject is null ? await ProvisionMemberAsync(tenant) : TenantChildCorrelation(tenant.TenantId, subject);
        subject ??= (await UserRowAsync(child)).ExternalUserId!;
        var receipt = await ReadOkAsync<MemberHandoffReceipt>(await tenant.Client.PostAsJsonAsync(
            $"api/tenant/custodial-accounts/{subject}/handoff", Request, JsonOptions));
        var delivery = await ReadOkAsync<MemberHandoffDelivery>(await Operator.GetAsync("api/operator/member-handoff-deliveries/" + receipt.RequestId));
        var url = new Uri(delivery.Text.Split('\n').Last());
        var token = Uri.UnescapeDataString(url.Fragment.TrimStart('#').Split('&').Single(part => part.StartsWith("token=", StringComparison.Ordinal))[6..]);
        return new Begun(tenant, subject, child, receipt.RequestId, token);
    }

    private static Guid TenantChildCorrelation(Guid tenant, string subject)
        => AZOA.WebAPI.Helpers.TenantChildCorrelation.DeterministicUserId(tenant, subject);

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
