// SPDX-License-Identifier: UNLICENSED

using System.Security.Claims;
using System.Text.Json;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Payees;
using AZOA.WebAPI.Tests.Fiat.FakeStripe;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AZOA.WebAPI.Tests.Commerce.Payees;

public sealed class CommercePayeeTests
{
    private const string PlatformAccount = "acct_broker_test";
    private const string BrokerKey = "rk_test_payees_0001";
    private const string BindingKey = "bnd_test_1";
    private const string SubProductId = "sp_commerce_test";
    private static readonly Guid PartnerTenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid SellerUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid OtherUserId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public async Task Partner_invite_returns_only_partner_safe_fields_without_link_or_stripe_ids()
    {
        var harness = CreateHarness();
        var controller = CreateController(harness.Service, PartnerApiKeyPrincipal(PartnerTenantId));

        var response = await controller.Invite(
            SubProductId,
            new CommercePayeeInviteRequest(SellerUserId.ToString("D"), "seller", "test"),
            CancellationToken.None);

        var ok = response.Result.Should().BeOfType<OkObjectResult>().Subject;
        var result = ok.Value.Should().BeOfType<AZOAResult<CommercePayeePartnerView>>().Subject;
        result.IsError.Should().BeFalse();

        var view = result.Result!;
        view.SubProductId.Should().Be(SubProductId);
        view.Environment.Should().Be("test");
        view.Subject.Should().Be(SellerUserId.ToString("D"));
        view.Kind.Should().Be("seller");
        view.Status.Should().Be("invited");
        view.ReadyToReceive.Should().BeFalse();

        var json = JsonSerializer.Serialize(view);
        json.Should().NotContainEquivalentOf("connected_account_id");
        json.Should().NotContainEquivalentOf("connectedAccountId");
        json.Should().NotContainEquivalentOf("stripe_account_id");
        json.Should().NotContainEquivalentOf("stripeAccountId");
        json.Should().NotContainEquivalentOf("url");
        json.Should().NotContainEquivalentOf("currently_due");
        json.Should().NotContainEquivalentOf("disabled_reason");
        json.Should().NotContain("acct_");
        harness.Stripe.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Partner_invite_for_subject_with_existing_connected_account_stays_invited_and_unattached()
    {
        var harness = CreateHarness();
        var existingAccount = new CommerceConnectedAccount
        {
            Id = CommercePayeeId.DeterministicConnectedAccountKey("test", PlatformAccount, SellerUserId.ToString("D")),
            Environment = "test",
            PlatformAccountId = PlatformAccount,
            StripeAccountId = "acct_existing_seller",
            Subject = SellerUserId.ToString("D"),
            IdentityStatus = "approved",
            CapabilityStatus = "active",
            Hold = false,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await harness.Store.TryCreateConnectedAccountAsync(existingAccount);

        var controller = CreateController(harness.Service, PartnerApiKeyPrincipal(PartnerTenantId));
        var response = await controller.Invite(
            SubProductId,
            new CommercePayeeInviteRequest(SellerUserId.ToString("D"), "seller", "test"),
            CancellationToken.None);

        var ok = response.Result.Should().BeOfType<OkObjectResult>().Subject;
        var view = ok.Value.Should().BeOfType<AZOAResult<CommercePayeePartnerView>>().Subject.Result!;
        view.Status.Should().Be("invited");
        view.ReadyToReceive.Should().BeFalse();

        var stored = await harness.Store.GetPayeeAsync(view.PayeeId);
        stored.Should().NotBeNull();
        stored!.Status.Should().Be("invited");
        stored.AcceptedAt.Should().BeNull();
        stored.ConnectedAccountId.Should().BeNull();
    }

    [Fact]
    public async Task Partner_invite_is_idempotent_and_status_read_rejects_mismatched_sub_product()
    {
        var harness = CreateHarness();
        var partner = CreateController(harness.Service, PartnerApiKeyPrincipal(PartnerTenantId));

        var first = ((OkObjectResult)(await partner.Invite(
            SubProductId,
            new CommercePayeeInviteRequest(SellerUserId.ToString("D"), "affiliate", "test"),
            CancellationToken.None)).Result!).Value.As<AZOAResult<CommercePayeePartnerView>>().Result!;

        var second = ((OkObjectResult)(await partner.Invite(
            SubProductId,
            new CommercePayeeInviteRequest(SellerUserId.ToString("D"), "affiliate", "test"),
            CancellationToken.None)).Result!).Value.As<AZOAResult<CommercePayeePartnerView>>().Result!;

        second.PayeeId.Should().Be(first.PayeeId);

        var otherSub = "sp_other";
        harness.Store.SeedSubProduct(otherSub, PartnerTenantId.ToString("D"));
        var mismatch = await partner.GetPartnerView(otherSub, first.PayeeId, CancellationToken.None);
        mismatch.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Api_key_and_wrong_user_are_refused_with_account_holder_required_on_accept_and_onboarding_link()
    {
        var harness = CreateHarness();
        var invited = await InviteSellerAsync(harness);

        var apiKeyController = CreateController(harness.Service, PartnerApiKeyPrincipal(PartnerTenantId));
        var wrongUserController = CreateController(harness.Service, FirstPartyPrincipal(OtherUserId));
        var linkRequest = new CommercePayeeOnboardingLinkRequest("https://app.example/refresh", "https://app.example/return");

        var apiAccept = (ObjectResult)(await apiKeyController.Accept(invited.PayeeId, CancellationToken.None)).Result!;
        apiAccept.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ((AZOAResult<CommercePayeeAcceptView>)apiAccept.Value!).Code.Should().Be(CommercePayeeService.AccountHolderRequiredCode);

        var apiLink = (ObjectResult)(await apiKeyController.CreateOnboardingLink(invited.PayeeId, linkRequest, CancellationToken.None)).Result!;
        apiLink.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ((AZOAResult<CommercePayeeOnboardingLinkView>)apiLink.Value!).Code.Should().Be(CommercePayeeService.AccountHolderRequiredCode);

        var wrongAccept = (ObjectResult)(await wrongUserController.Accept(invited.PayeeId, CancellationToken.None)).Result!;
        wrongAccept.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ((AZOAResult<CommercePayeeAcceptView>)wrongAccept.Value!).Code.Should().Be(CommercePayeeService.AccountHolderRequiredCode);

        var wrongLink = (ObjectResult)(await wrongUserController.CreateOnboardingLink(invited.PayeeId, linkRequest, CancellationToken.None)).Result!;
        wrongLink.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ((AZOAResult<CommercePayeeOnboardingLinkView>)wrongLink.Value!).Code.Should().Be(CommercePayeeService.AccountHolderRequiredCode);

        harness.Stripe.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task First_party_accept_creates_account_activates_payee_and_onboarding_link_returns_hosted_url()
    {
        var harness = CreateHarness();
        var invited = await InviteSellerAsync(harness);
        var seller = CreateController(harness.Service, FirstPartyPrincipal(SellerUserId));

        var acceptResult = (OkObjectResult)(await seller.Accept(invited.PayeeId, CancellationToken.None)).Result!;
        var accepted = ((AZOAResult<CommercePayeeAcceptView>)acceptResult.Value!).Result!;
        accepted.PayeeId.Should().Be(invited.PayeeId);
        accepted.Status.Should().Be("active");

        var stored = await harness.Store.GetPayeeAsync(invited.PayeeId);
        stored.Should().NotBeNull();
        stored!.Status.Should().Be("active");
        stored.AcceptedAt.Should().NotBeNull();
        stored.ConnectedAccountId.Should().NotBeNullOrWhiteSpace();
        harness.Stripe.AccountCount.Should().Be(1);

        var linkResponse = await seller.CreateOnboardingLink(
            invited.PayeeId,
            new CommercePayeeOnboardingLinkRequest("https://app.example/refresh", "https://app.example/return"),
            CancellationToken.None);
        var linkOk = linkResponse.Result.Should().BeOfType<OkObjectResult>().Subject;
        var link = ((AZOAResult<CommercePayeeOnboardingLinkView>)linkOk.Value!).Result!;
        link.Url.Should().StartWith("https://");
        seller.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    [Fact]
    public async Task First_party_accept_reuses_existing_connected_account_without_creating_second_stripe_account()
    {
        var harness = CreateHarness();
        var existingAccount = new CommerceConnectedAccount
        {
            Id = CommercePayeeId.DeterministicConnectedAccountKey("test", PlatformAccount, SellerUserId.ToString("D")),
            Environment = "test",
            PlatformAccountId = PlatformAccount,
            StripeAccountId = "acct_reused_1",
            Subject = SellerUserId.ToString("D"),
            IdentityStatus = "approved",
            CapabilityStatus = "active",
            Hold = false,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await harness.Store.TryCreateConnectedAccountAsync(existingAccount);

        var invited = await InviteSellerAsync(harness);
        var seller = CreateController(harness.Service, FirstPartyPrincipal(SellerUserId));

        var accepted = ((AZOAResult<CommercePayeeAcceptView>)((OkObjectResult)(await seller.Accept(invited.PayeeId, CancellationToken.None)).Result!).Value!).Result!;
        accepted.Status.Should().Be("active");
        accepted.ReadyToReceive.Should().BeTrue();
        accepted.ReadinessReason.Should().Be("ready");
        harness.Stripe.AccountCount.Should().Be(0);

        var stored = await harness.Store.GetPayeeAsync(invited.PayeeId);
        stored!.ConnectedAccountId.Should().Be(CommercePayeeId.CanonicalConnectedAccount(existingAccount.Id));
    }

    [Theory]
    [InlineData("US", "active", true, false, null, true, "active", "ready")]
    [InlineData("GB", "active", true, false, null, false, "restricted", "unsupported_country")]
    [InlineData("US", "pending", true, false, null, false, "inactive", "transfers_not_active")]
    [InlineData("US", "active", false, false, null, false, "inactive", "payouts_not_enabled")]
    [InlineData("US", "active", true, true, null, false, "restricted", "requirements_due")]
    [InlineData("US", "active", true, false, "requirements.past_due", false, "restricted", "account_disabled")]
    public void Evaluate_account_enforces_commerce_readiness_rules(
        string country,
        string transfersStatus,
        bool payoutsEnabled,
        bool hasCurrentlyDue,
        string? disabledReason,
        bool expectedReady,
        string expectedCapability,
        string expectedReason)
    {
        var diagnostics = new CommercePlatformAccountDiagnostics(
            Id: "acct_diag",
            Country: country,
            ChargesEnabled: true,
            PayoutsEnabled: payoutsEnabled,
            DetailsSubmitted: true,
            Capabilities: new Dictionary<string, string> { ["transfers"] = transfersStatus },
            ControllerType: "application",
            DisabledReason: disabledReason,
            CurrentlyDue: hasCurrentlyDue ? ["external_account"] : [],
            Livemode: false);

        var result = CommercePayeeReadiness.EvaluateAccount(diagnostics);

        result.Ready.Should().Be(expectedReady);
        result.CapabilityStatus.Should().Be(expectedCapability);
        result.Reason.Should().Be(expectedReason);
    }

    [Theory]
    [InlineData("invited")]
    [InlineData("held")]
    [InlineData("suspended")]
    [InlineData("offboarded")]
    public async Task Non_active_payee_is_never_eligible_for_payout_and_never_calls_stripe(string status)
    {
        var harness = CreateHarness();
        var account = new CommerceConnectedAccount
        {
            Id = "acct_row_1",
            Environment = "test",
            PlatformAccountId = PlatformAccount,
            StripeAccountId = "acct_stripe_1",
            Subject = SellerUserId.ToString("D"),
            IdentityStatus = "approved",
            CapabilityStatus = "active",
            Hold = false,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await harness.Store.TryCreateConnectedAccountAsync(account);

        var payee = new CommercePayee
        {
            Id = "payee_" + status,
            SubProductId = SubProductId,
            Environment = "test",
            BindingId = CommerceBindingId.Canonical(BindingKey),
            Subject = SellerUserId.ToString("D"),
            Kind = "seller",
            ConnectedAccountId = CommercePayeeId.CanonicalConnectedAccount(account.Id),
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await harness.Store.TryCreatePayeeAsync(payee);

        var eligibility = await harness.Readiness.IsEligibleForPayoutAsync(payee.Id, CancellationToken.None);

        eligibility.Eligible.Should().BeFalse();
        eligibility.ReadyToReceive.Should().BeFalse();
        eligibility.Status.Should().Be(status);
        harness.Stripe.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Active_payee_with_held_connected_account_is_not_eligible_for_payout()
    {
        var harness = CreateHarness();
        var account = new CommerceConnectedAccount
        {
            Id = "acct_held",
            Environment = "test",
            PlatformAccountId = PlatformAccount,
            StripeAccountId = "acct_stripe_held",
            Subject = SellerUserId.ToString("D"),
            IdentityStatus = "approved",
            CapabilityStatus = "active",
            Hold = true,
            HoldReason = "risk_review",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await harness.Store.TryCreateConnectedAccountAsync(account);

        var payee = new CommercePayee
        {
            Id = "payee_active_held",
            SubProductId = SubProductId,
            Environment = "test",
            BindingId = CommerceBindingId.Canonical(BindingKey),
            Subject = SellerUserId.ToString("D"),
            Kind = "seller",
            ConnectedAccountId = CommercePayeeId.CanonicalConnectedAccount(account.Id),
            Status = "active",
            AcceptedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await harness.Store.TryCreatePayeeAsync(payee);

        var eligibility = await harness.Readiness.IsEligibleForPayoutAsync(payee.Id, CancellationToken.None);

        eligibility.Eligible.Should().BeFalse();
        eligibility.ReadyToReceive.Should().BeFalse();
        eligibility.Reason.Should().Be("connected_account_held");
    }

    [Fact]
    public async Task Webhook_sink_updates_capability_status_on_account_updated()
    {
        var harness = CreateHarness();
        var account = new CommerceConnectedAccount
        {
            Id = "acct_wh",
            Environment = "test",
            PlatformAccountId = PlatformAccount,
            StripeAccountId = "acct_stripe_wh",
            Subject = SellerUserId.ToString("D"),
            IdentityStatus = "pending",
            CapabilityStatus = "inactive",
            Hold = false,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await harness.Store.TryCreateConnectedAccountAsync(account);

        var sink = new CommercePayeeWebhookSink(harness.Store);
        sink.Handles("account.updated").Should().BeTrue();
        sink.Handles("charge.refunded").Should().BeFalse();

        var readyDiagnostics = new CommercePlatformAccountDiagnostics(
            "acct_stripe_wh", "US", true, true, true,
            new Dictionary<string, string> { ["transfers"] = "active" },
            "application", null, [], false);

        var evt = new VerifiedCommerceWebhookEvent(
            "evt_1", "account.updated", "test", PlatformAccount, false,
            null, null, "acct_stripe_wh", null, null, null, "acct_stripe_wh",
            new Dictionary<string, string>(), null, null, readyDiagnostics, DateTimeOffset.UtcNow);

        var handled = await sink.HandleAsync(evt, CancellationToken.None);
        handled.Handled.Should().BeTrue();
        (await harness.Store.GetConnectedAccountAsync(account.Id))!.CapabilityStatus.Should().Be("active");

        var restrictedDiagnostics = readyDiagnostics with { DisabledReason = "requirements.past_due" };
        await sink.HandleAsync(evt with { EventId = "evt_2", AccountDiagnostics = restrictedDiagnostics }, CancellationToken.None);
        (await harness.Store.GetConnectedAccountAsync(account.Id))!.CapabilityStatus.Should().Be("restricted");
    }

    [Fact]
    public async Task Webhook_sink_uses_platform_account_id_and_emits_partner_safe_payee_updated_callback()
    {
        var harness = CreateHarness();
        var account = new CommerceConnectedAccount
        {
            Id = "acct_wh_platform",
            Environment = "test",
            PlatformAccountId = PlatformAccount,
            StripeAccountId = "acct_stripe_wh_platform",
            Subject = SellerUserId.ToString("D"),
            IdentityStatus = "pending",
            CapabilityStatus = "inactive",
            Hold = false,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await harness.Store.TryCreateConnectedAccountAsync(account);

        var payee = new CommercePayee
        {
            Id = "payee_wh_platform",
            SubProductId = SubProductId,
            Environment = "test",
            BindingId = CommerceBindingId.Canonical(BindingKey),
            Subject = "ext-seller-42",
            Kind = "seller",
            ConnectedAccountId = CommercePayeeId.CanonicalConnectedAccount(account.Id),
            Status = "active",
            AcceptedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await harness.Store.TryCreatePayeeAsync(payee);

        var dispatcher = new RecordingCallbackDispatcher();
        var sink = new CommercePayeeWebhookSink(harness.Store, dispatcher);

        var readyDiagnostics = new CommercePlatformAccountDiagnostics(
            "acct_stripe_wh_platform", "US", true, true, true,
            new Dictionary<string, string> { ["transfers"] = "active" },
            "application", null, [], false);

        // StripeAccountId intentionally differs from PlatformAccountId to verify PlatformAccountId wins.
        var evt = new VerifiedCommerceWebhookEvent(
            "evt_platform_1", "account.updated", "test", "acct_stripe_wh_platform", false,
            null, null, "acct_stripe_wh_platform", null, null, null, "acct_stripe_wh_platform",
            new Dictionary<string, string>(), null, null, readyDiagnostics, DateTimeOffset.UtcNow,
            PlatformAccountId: PlatformAccount);

        var handled = await sink.HandleAsync(evt, CancellationToken.None);
        handled.Handled.Should().BeTrue();
        (await harness.Store.GetConnectedAccountAsync(account.Id))!.CapabilityStatus.Should().Be("active");

        dispatcher.Events.Should().ContainSingle();
        var cb = dispatcher.Events[0];
        cb.SubProductId.Should().Be(SubProductId);
        cb.Environment.Should().Be("test");
        cb.EventType.Should().Be(CommercePayeeWebhookSink.PayeeUpdatedEventType);
        cb.IdempotencyId.Should().Be("evt_platform_1:payee_wh_platform");
        var cbJson = JsonSerializer.Serialize(cb.Data);
        cbJson.Should().NotContain("acct_stripe_wh_platform");
        cbJson.Should().NotContain("acct_wh_platform");
        cbJson.Should().Contain("\"readyToReceive\":true");

        // Callback failures must never fail the webhook after capability update.
        var failingSink = new CommercePayeeWebhookSink(harness.Store, new ThrowingCallbackDispatcher());
        var stillHandled = await failingSink.HandleAsync(evt with { EventId = "evt_platform_2" }, CancellationToken.None);
        stillHandled.Handled.Should().BeTrue();
    }

    [Fact]
    public async Task External_subject_payee_accepts_with_claim_token_and_attaches_to_caller_user_account()
    {
        var harness = CreateHarness();
        var partner = CreateController(harness.Service, PartnerApiKeyPrincipal(PartnerTenantId));
        var inviteResult = (OkObjectResult)(await partner.Invite(
            SubProductId,
            new CommercePayeeInviteRequest("ext-seller-123", "seller", "test"),
            CancellationToken.None)).Result!;
        var invited = ((AZOAResult<CommercePayeePartnerView>)inviteResult.Value!).Result!;

        invited.Status.Should().Be("invited");
        invited.ClaimToken.Should().NotBeNullOrWhiteSpace();

        var seller = CreateController(harness.Service, FirstPartyPrincipal(SellerUserId));
        var acceptResult = (OkObjectResult)(await seller.Accept(
            invited.PayeeId,
            CancellationToken.None,
            new AcceptCommercePayeeRequest(invited.ClaimToken))).Result!;
        var accepted = ((AZOAResult<CommercePayeeAcceptView>)acceptResult.Value!).Result!;
        accepted.Status.Should().Be("active");

        var storedPayee = await harness.Store.GetPayeeAsync(invited.PayeeId);
        storedPayee!.Id.Should().Be(invited.PayeeId);
        storedPayee.Subject.Should().Be("ext-seller-123");
        storedPayee.ConnectedAccountId.Should().NotBeNullOrWhiteSpace();

        var storedAccount = await harness.Store.GetConnectedAccountAsync(storedPayee.ConnectedAccountId!);
        storedAccount!.Subject.Should().Be(SellerUserId.ToString("D"));

        // Accepting user can request onboarding link; another user cannot.
        var linkOk = await seller.CreateOnboardingLink(
            invited.PayeeId,
            new CommercePayeeOnboardingLinkRequest("https://app.example/refresh", "https://app.example/return"),
            CancellationToken.None);
        linkOk.Result.Should().BeOfType<OkObjectResult>();

        var other = CreateController(harness.Service, FirstPartyPrincipal(OtherUserId));
        var otherLink = (ObjectResult)(await other.CreateOnboardingLink(
            invited.PayeeId,
            new CommercePayeeOnboardingLinkRequest("https://app.example/refresh", "https://app.example/return"),
            CancellationToken.None)).Result!;
        otherLink.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ((AZOAResult<CommercePayeeOnboardingLinkView>)otherLink.Value!).Code.Should().Be(CommercePayeeService.AccountHolderRequiredCode);

        // Replaying the claim token as a different user after activation is rejected.
        var replay = (ObjectResult)(await other.Accept(
            invited.PayeeId,
            CancellationToken.None,
            new AcceptCommercePayeeRequest(invited.ClaimToken))).Result!;
        replay.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ((AZOAResult<CommercePayeeAcceptView>)replay.Value!).Code.Should().Be(CommercePayeeService.AccountHolderRequiredCode);

        // Connected-account owner can re-accept idempotently with no claimToken.
        var reaccept = (OkObjectResult)(await seller.Accept(invited.PayeeId, CancellationToken.None)).Result!;
        var reaccepted = ((AZOAResult<CommercePayeeAcceptView>)reaccept.Value!).Result!;
        reaccepted.PayeeId.Should().Be(invited.PayeeId);
        reaccepted.Status.Should().Be("active");
    }

    [Fact]
    public void Is_allowed_redirect_url_rejects_userinfo_fragment_and_oversized_urls()
    {
        CommercePayeeService.IsAllowedRedirectUrl("https://app.example/return").Should().BeTrue();
        CommercePayeeService.IsAllowedRedirectUrl("https://user:pass@app.example/return").Should().BeFalse();
        CommercePayeeService.IsAllowedRedirectUrl("https://app.example/return#frag").Should().BeFalse();
        CommercePayeeService.IsAllowedRedirectUrl("https://app.example/return#").Should().BeFalse();
        CommercePayeeService.IsAllowedRedirectUrl("https://app.example/" + new string('a', 2040)).Should().BeFalse();
    }

    [Theory]
    [InlineData("frozen", "closed", StatusCodes.Status503ServiceUnavailable)]
    [InlineData("offboarding", "closed", StatusCodes.Status503ServiceUnavailable)]
    [InlineData("test", "open", StatusCodes.Status503ServiceUnavailable)]
    [InlineData("offboarded", "closed", StatusCodes.Status404NotFound)]
    public async Task Payee_mutations_enforce_sub_product_lifecycle_and_circuit(string state, string circuit, int expectedStatus)
    {
        var harness = CreateHarness();
        var invited = await InviteSellerAsync(harness);
        var seller = CreateController(harness.Service, FirstPartyPrincipal(SellerUserId));
        var partner = CreateController(harness.Service, PartnerApiKeyPrincipal(PartnerTenantId));

        harness.Store.SeedSubProduct(SubProductId, PartnerTenantId.ToString("D"), state: state, circuit: circuit);

        var inviteRes = (ObjectResult)(await partner.Invite(
            SubProductId,
            new CommercePayeeInviteRequest(OtherUserId.ToString("D"), "seller", "test"),
            CancellationToken.None)).Result!;
        inviteRes.StatusCode.Should().Be(expectedStatus);

        var acceptRes = (ObjectResult)(await seller.Accept(invited.PayeeId, CancellationToken.None)).Result!;
        acceptRes.StatusCode.Should().Be(expectedStatus);

        var linkRes = (ObjectResult)(await seller.CreateOnboardingLink(
            invited.PayeeId,
            new CommercePayeeOnboardingLinkRequest("https://app.example/refresh", "https://app.example/return"),
            CancellationToken.None)).Result!;
        linkRes.StatusCode.Should().Be(expectedStatus);
    }

    [Fact]
    public async Task Accept_returns_conflict_when_concurrent_winner_attached_different_connected_account()
    {
        var harness = CreateHarness();
        var invited = await InviteSellerAsync(harness);
        harness.Store.RaceWinnerAccountId = CommercePayeeId.CanonicalConnectedAccount("acct_winner_other");

        var seller = CreateController(harness.Service, FirstPartyPrincipal(SellerUserId));
        var acceptRes = (ObjectResult)(await seller.Accept(invited.PayeeId, CancellationToken.None)).Result!;
        acceptRes.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        ((AZOAResult<CommercePayeeAcceptView>)acceptRes.Value!).Code.Should().Be(AzoaErrorCodes.Conflict);
    }

    [Fact]
    public void Require_request_body_filter_allows_empty_body_when_attributed()
    {
        var method = typeof(CommercePayeesController).GetMethod(nameof(CommercePayeesController.Accept))!;
        var requestParam = method.GetParameters().Single(p => p.Name == "request");
        var descriptor = new Microsoft.AspNetCore.Mvc.Controllers.ControllerParameterDescriptor
        {
            Name = requestParam.Name!,
            ParameterType = requestParam.ParameterType,
            ParameterInfo = requestParam,
        };
        var actionDescriptor = new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor
        {
            Parameters = [descriptor],
        };
        var actionContext = new ActionContext(
            new DefaultHttpContext(),
            new Microsoft.AspNetCore.Routing.RouteData(),
            actionDescriptor);
        var executing = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(
            actionContext,
            [],
            new Dictionary<string, object?> { ["request"] = null },
            controller: new object());

        new AZOA.WebAPI.Core.Filters.RequireRequestBodyFilter().OnActionExecuting(executing);
        executing.Result.Should().BeNull();
    }

    [Fact]
    public async Task Expired_tampered_or_wrong_payee_claim_token_is_rejected()
    {
        var harness = CreateHarness();
        var partner = CreateController(harness.Service, PartnerApiKeyPrincipal(PartnerTenantId));

        var invitedA = ((AZOAResult<CommercePayeePartnerView>)((OkObjectResult)(await partner.Invite(
            SubProductId,
            new CommercePayeeInviteRequest("ext-a", "seller", "test"),
            CancellationToken.None)).Result!).Value!).Result!;

        var invitedB = ((AZOAResult<CommercePayeePartnerView>)((OkObjectResult)(await partner.Invite(
            SubProductId,
            new CommercePayeeInviteRequest("ext-b", "seller", "test"),
            CancellationToken.None)).Result!).Value!).Result!;

        var seller = CreateController(harness.Service, FirstPartyPrincipal(SellerUserId));

        // Wrong payee token.
        var wrongPayee = (ObjectResult)(await seller.Accept(
            invitedB.PayeeId,
            CancellationToken.None,
            new AcceptCommercePayeeRequest(invitedA.ClaimToken))).Result!;
        wrongPayee.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ((AZOAResult<CommercePayeeAcceptView>)wrongPayee.Value!).Code.Should().Be(CommercePayeeService.AccountHolderRequiredCode);

        // Tampered token.
        var tamperedToken = invitedA.ClaimToken![..^2] + (invitedA.ClaimToken.EndsWith("AA", StringComparison.Ordinal) ? "BB" : "AA");
        var tampered = (ObjectResult)(await seller.Accept(
            invitedA.PayeeId,
            CancellationToken.None,
            new AcceptCommercePayeeRequest(tamperedToken))).Result!;
        tampered.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ((AZOAResult<CommercePayeeAcceptView>)tampered.Value!).Code.Should().Be(CommercePayeeService.AccountHolderRequiredCode);

        // Expired token.
        harness.Clock.Advance(TimeSpan.FromMinutes(31));
        var expired = (ObjectResult)(await seller.Accept(
            invitedA.PayeeId,
            CancellationToken.None,
            new AcceptCommercePayeeRequest(invitedA.ClaimToken))).Result!;
        expired.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ((AZOAResult<CommercePayeeAcceptView>)expired.Value!).Code.Should().Be(CommercePayeeService.AccountHolderRequiredCode);

        harness.Stripe.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Get_partner_view_by_subject_returns_404_when_absent_and_reads_without_mutating_when_present()
    {
        var harness = CreateHarness();
        var partner = CreateController(harness.Service, PartnerApiKeyPrincipal(PartnerTenantId));

        var missing = await partner.GetPartnerViewBySubject(SubProductId, "ext-missing", "seller", "test", CancellationToken.None);
        missing.Result.Should().BeOfType<NotFoundObjectResult>();
        harness.Store.PayeeCount.Should().Be(0);

        var invited = ((AZOAResult<CommercePayeePartnerView>)((OkObjectResult)(await partner.Invite(
            SubProductId,
            new CommercePayeeInviteRequest("ext-lookup", "seller", "test"),
            CancellationToken.None)).Result!).Value!).Result!;
        invited.ClaimToken.Should().NotBeNullOrWhiteSpace();

        var found = await partner.GetPartnerViewBySubject(SubProductId, "ext-lookup", "seller", "test", CancellationToken.None);
        var ok = found.Result.Should().BeOfType<OkObjectResult>().Subject;
        var view = ((AZOAResult<CommercePayeePartnerView>)ok.Value!).Result!;
        view.PayeeId.Should().Be(invited.PayeeId);
        view.Subject.Should().Be("ext-lookup");
        view.Status.Should().Be("invited");
        view.ClaimToken.Should().BeNull();
        harness.Store.PayeeCount.Should().Be(1);
    }

    [Fact]
    public async Task Non_first_party_login_token_is_refused_with_account_holder_required()
    {
        var harness = CreateHarness();
        var invited = await InviteSellerAsync(harness);
        var linkRequest = new CommercePayeeOnboardingLinkRequest("https://app.example/refresh", "https://app.example/return");

        var bearerWithoutTokenUse = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, SellerUserId.ToString("D"))], "Bearer"));
        var nodeOperatorToken = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, SellerUserId.ToString("D")), new Claim(AzoaClaims.TokenUse, AzoaClaims.TokenUseNodeOperator)], "Bearer"));
        var childToken = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, SellerUserId.ToString("D")), new Claim(AzoaClaims.TokenUse, AzoaClaims.TokenUseChild), new Claim("act_as_tenant", PartnerTenantId.ToString("D"))], "Bearer"));

        foreach (var principal in new[] { bearerWithoutTokenUse, nodeOperatorToken, childToken })
        {
            var ctrl = CreateController(harness.Service, principal);
            var accept = (ObjectResult)(await ctrl.Accept(invited.PayeeId, CancellationToken.None)).Result!;
            accept.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            ((AZOAResult<CommercePayeeAcceptView>)accept.Value!).Code.Should().Be(CommercePayeeService.AccountHolderRequiredCode);

            var link = (ObjectResult)(await ctrl.CreateOnboardingLink(invited.PayeeId, linkRequest, CancellationToken.None)).Result!;
            link.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            ((AZOAResult<CommercePayeeOnboardingLinkView>)link.Value!).Code.Should().Be(CommercePayeeService.AccountHolderRequiredCode);
        }

        harness.Stripe.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Onboarding_link_enforces_allowed_return_origins_when_configured()
    {
        var harness = CreateHarness();
        harness.Store.SeedSubProduct(
            SubProductId,
            PartnerTenantId.ToString("D"),
            capabilities: JsonSerializer.SerializeToElement(new { allowedReturnOrigins = new[] { "https://allowed.example" } }));

        var invited = await InviteSellerAsync(harness);
        var seller = CreateController(harness.Service, FirstPartyPrincipal(SellerUserId));
        await seller.Accept(invited.PayeeId, CancellationToken.None);

        var bad = await seller.CreateOnboardingLink(
            invited.PayeeId,
            new CommercePayeeOnboardingLinkRequest("https://evil.example/refresh", "https://allowed.example/return"),
            CancellationToken.None);
        bad.Result.Should().BeOfType<BadRequestObjectResult>();

        var good = await seller.CreateOnboardingLink(
            invited.PayeeId,
            new CommercePayeeOnboardingLinkRequest("https://allowed.example/refresh", "https://allowed.example/return"),
            CancellationToken.None);
        good.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Evaluate_readiness_with_refresh_fetches_diagnostics_and_updates_capability_status()
    {
        var harness = CreateHarness();
        var invited = await InviteSellerAsync(harness);
        var seller = CreateController(harness.Service, FirstPartyPrincipal(SellerUserId));
        await seller.Accept(invited.PayeeId, CancellationToken.None);

        var stripeAccountId = harness.Stripe.AccountIds.Single();
        harness.Stripe.CompleteAccountOnboarding(stripeAccountId);

        var refreshed = await harness.Readiness.EvaluateReadinessAsync(invited.PayeeId, refreshFromStripe: true, CancellationToken.None);

        refreshed.Eligible.Should().BeTrue();
        refreshed.ReadyToReceive.Should().BeTrue();
        refreshed.Reason.Should().Be("ready");
        harness.Stripe.CallsTo(HttpMethod.Get, $"/v1/accounts/{stripeAccountId}").Should().ContainSingle();
    }

    [Fact]
    public async Task Partner_authz_rejects_role_claims_missing_scope_and_returns_404_for_foreign_unknown_or_offboarded_sub_products()
    {
        var harness = CreateHarness();
        harness.Store.SeedSubProduct("sp_offboarded", PartnerTenantId.ToString("D"), state: "offboarded");
        var request = new CommercePayeeInviteRequest(SellerUserId.ToString("D"), "partner", "test");

        var adminRole = CreateController(harness.Service, new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, OtherUserId.ToString("D")), new Claim(ClaimTypes.Role, "Admin")], "Bearer")));
        ((ObjectResult)(await adminRole.Invite(SubProductId, request, CancellationToken.None)).Result!)
            .StatusCode.Should().Be(StatusCodes.Status403Forbidden);

        var operatorRole = CreateController(harness.Service, new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, OtherUserId.ToString("D")), new Claim(ClaimTypes.Role, "NodeOperator")], "Bearer")));
        ((ObjectResult)(await operatorRole.Invite(SubProductId, request, CancellationToken.None)).Result!)
            .StatusCode.Should().Be(StatusCodes.Status403Forbidden);

        var wrongTenant = CreateController(harness.Service, PartnerApiKeyPrincipal(OtherUserId));
        ((ObjectResult)(await wrongTenant.Invite(SubProductId, request, CancellationToken.None)).Result!)
            .StatusCode.Should().Be(StatusCodes.Status404NotFound);

        var unknown = CreateController(harness.Service, PartnerApiKeyPrincipal(PartnerTenantId));
        ((ObjectResult)(await unknown.Invite("sp_missing", request, CancellationToken.None)).Result!)
            .StatusCode.Should().Be(StatusCodes.Status404NotFound);

        var offboarded = CreateController(harness.Service, PartnerApiKeyPrincipal(PartnerTenantId));
        ((ObjectResult)(await offboarded.Invite("sp_offboarded", request, CancellationToken.None)).Result!)
            .StatusCode.Should().Be(StatusCodes.Status404NotFound);

        var noScope = CreateController(harness.Service, new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("AuthMethod", "ApiKey"), new Claim("UserId", PartnerTenantId.ToString("D"))], "ApiKey")));
        ((ObjectResult)(await noScope.Invite(SubProductId, request, CancellationToken.None)).Result!)
            .StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public void Add_commerce_payees_registers_expected_services()
    {
        var services = new ServiceCollection();
        services.AddCommercePayees();

        services.Should().Contain(d => d.ServiceType == typeof(CommercePayeeClaimToken) && d.Lifetime == ServiceLifetime.Singleton);
        services.Should().Contain(d => d.ServiceType == typeof(ICommercePayeeStore) && d.ImplementationType == typeof(SurrealCommercePayeeStore));
        services.Should().Contain(d => d.ServiceType == typeof(CommercePayeeReadiness));
        services.Should().Contain(d => d.ServiceType == typeof(ICommercePayeeEligibilityReader));
        services.Should().Contain(d => d.ServiceType == typeof(CommercePayeeService));
        services.Should().Contain(d => d.ServiceType == typeof(ICommerceWebhookEventSink) && d.ImplementationType == typeof(CommercePayeeWebhookSink));
    }

    private static async Task<CommercePayeePartnerView> InviteSellerAsync(Harness harness)
    {
        var partner = CreateController(harness.Service, PartnerApiKeyPrincipal(PartnerTenantId));
        var response = await partner.Invite(
            SubProductId,
            new CommercePayeeInviteRequest(SellerUserId.ToString("D"), "seller", "test"),
            CancellationToken.None);
        return ((AZOAResult<CommercePayeePartnerView>)((OkObjectResult)response.Result!).Value!).Result!;
    }

    private static CommercePayeesController CreateController(CommercePayeeService service, ClaimsPrincipal principal) =>
        new(service)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = principal },
            },
        };

    private static ClaimsPrincipal PartnerApiKeyPrincipal(Guid tenantId) =>
        new(new ClaimsIdentity(
        [
            new Claim("AuthMethod", "ApiKey"),
            new Claim("UserId", tenantId.ToString("D")),
            new Claim("scope", AzoaScopes.TenantProvision),
        ], "ApiKey"));

    private static ClaimsPrincipal FirstPartyPrincipal(Guid userId) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString("D")),
            new Claim(AzoaClaims.TokenUse, AzoaClaims.TokenUseLogin),
        ], "Bearer"));

    private static Harness CreateHarness()
    {
        var stripe = new FakeStripeHandler { PlatformAccountId = PlatformAccount };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Commerce:Stripe:ApiBaseUrl"] = FakeStripeHandler.BaseUrl,
            ["Commerce:Stripe:test:RestrictedKey"] = BrokerKey,
            ["Commerce:Stripe:test:BrokerAccountId"] = PlatformAccount,
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<CommerceStripeNodeOptions>().Bind(configuration.GetSection(CommerceStripeNodeOptions.SectionName));
        services.AddSingleton(new CommerceStripeTestOverrides { AllowNonStripeApiBaseUrl = true });
        services.AddSingleton<CommerceStripeConfiguration>();
        var sp = services.BuildServiceProvider();
        var config = sp.GetRequiredService<CommerceStripeConfiguration>();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var probe = new StubProbe(PlatformAccount);
        var breaker = new CommerceNodeKeyBreaker(config, probe, clock, NullLogger<CommerceNodeKeyBreaker>.Instance);
        var cache = new CommerceAccountCheckCache(config, clock);
        var gateway = new StripeCommerceGateway(stripe.HttpClientFactory, NullLogger<StripeCommerceGateway>.Instance);
        var stripeClient = new CommerceStripeClient(gateway);
        var store = new InMemoryPayeeStore();
        store.SeedSubProduct(SubProductId, PartnerTenantId.ToString("D"));
        var resolver = new StubResolver(breaker, cache);
        var readiness = new CommercePayeeReadiness(store, resolver, stripeClient);
        var claimTokens = new CommercePayeeClaimToken(new EphemeralDataProtectionProvider());
        var service = new CommercePayeeService(store, resolver, stripeClient, readiness, claimTokens, clock);
        return new Harness(stripe, store, resolver, stripeClient, readiness, service, clock);
    }

    private sealed record Harness(
        FakeStripeHandler Stripe,
        InMemoryPayeeStore Store,
        StubResolver Resolver,
        ICommerceStripeClient StripeClient,
        CommercePayeeReadiness Readiness,
        CommercePayeeService Service,
        TestClock Clock);

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class RecordingCallbackDispatcher : ICommercePartnerCallbackDispatcher
    {
        public List<CommercePartnerCallbackEvent> Events { get; } = [];

        public Task DispatchAsync(CommercePartnerCallbackEvent evt, CancellationToken ct = default)
        {
            Events.Add(evt);
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingCallbackDispatcher : ICommercePartnerCallbackDispatcher
    {
        public Task DispatchAsync(CommercePartnerCallbackEvent evt, CancellationToken ct = default)
            => throw new InvalidOperationException("Callback endpoint unavailable.");
    }

    private sealed class StubProbe(string accountId) : ICommerceStripeAccountProbe
    {
        public Task<CommerceAccountProbeResult> AccountOfAsync(StripeCredentials credentials, CancellationToken ct)
            => Task.FromResult(new CommerceAccountProbeResult(CommerceAccountProbeOutcome.Account, accountId));
    }

    private sealed class StubResolver(CommerceNodeKeyBreaker breaker, CommerceAccountCheckCache cache) : ICommerceCredentialResolver
    {
        public Task<CommerceCredentialResolution> ResolveForNewWorkAsync(string subProductId, string environment, CancellationToken ct = default)
            => Task.FromResult(CommerceCredentialResolution.Of(MakeContext(environment, CommerceCredentialPurpose.NewWork)));

        public Task<CommerceCredentialResolution> ResolveForRowAsync(CommerceBindingRow row, CancellationToken ct = default)
            => Task.FromResult(CommerceCredentialResolution.Of(MakeContext(row.Environment, CommerceCredentialPurpose.Row)));

        public Task<CommerceCredentialResolution> ResolveForTailAsync(
            CommerceBindingRow tail, CommerceParentRow parent, CommerceTailKind kind, CancellationToken ct = default)
            => Task.FromResult(CommerceCredentialResolution.Refused(CommerceCredentialRefusalCode.TailKindNotAllowed, "Not used in payee tests."));

        public Task<CommerceCredentialResolution> ResolveNodeAsync(string environment, CommerceNodeCommand command, CancellationToken ct = default)
            => Task.FromResult(CommerceCredentialResolution.Of(MakeContext(environment, CommerceCredentialPurpose.Node)));

        public IReadOnlyList<string> BrokerWebhookSecrets(string environment, CommerceBrokerEndpoint endpoint) => [];

        private CommerceStripeContext MakeContext(string environment, CommerceCredentialPurpose purpose) =>
            new(
                bindingId: CommerceBindingId.Canonical(BindingKey),
                mode: CommerceModes.Broker,
                stripeAccountId: PlatformAccount,
                environment: environment,
                credentials: new StripeCredentials(FakeStripeHandler.BaseUrl, FakeStripeHandler.SecretKey, TimeSpan.FromSeconds(5), StampBrand: true),
                purpose: purpose,
                tailKind: null,
                parent: null,
                breaker: breaker,
                accountChecks: cache);
    }

    private sealed class InMemoryPayeeStore : ICommercePayeeStore
    {
        private readonly Dictionary<string, SubProductState> _subProducts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CommercePayee> _payees = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CommerceConnectedAccount> _accounts = new(StringComparer.Ordinal);

        public int PayeeCount => _payees.Count;

        public string? RaceWinnerAccountId { get; set; }

        public void SeedSubProduct(string subProductId, string identityTenantId, string state = "test", JsonElement? capabilities = null, string circuit = "closed")
        {
            _subProducts[subProductId] = new SubProductState
            {
                Id = subProductId,
                SubProductId = subProductId,
                IdentityTenantId = identityTenantId,
                State = state,
                Circuit = circuit,
                Capabilities = capabilities,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
        }

        public Task<SubProductState?> GetSubProductStateAsync(string subProductId, CancellationToken ct = default)
            => Task.FromResult(_subProducts.GetValueOrDefault(subProductId));

        public Task<CommercePayee?> GetPayeeAsync(string payeeId, CancellationToken ct = default)
        {
            var key = CommercePayeeId.PayeeKeyOf(payeeId);
            return Task.FromResult(key is null ? null : _payees.GetValueOrDefault(key));
        }

        public Task<CommercePayee?> FindPayeeByBindingSubjectKindAsync(string bindingId, string subject, string kind, CancellationToken ct = default)
        {
            var bindingKey = CommerceBindingId.KeyOf(bindingId);
            var match = _payees.Values.FirstOrDefault(p =>
                string.Equals(CommerceBindingId.KeyOf(p.BindingId), bindingKey, StringComparison.Ordinal)
                && string.Equals(p.Subject, subject, StringComparison.Ordinal)
                && string.Equals(p.Kind, kind, StringComparison.Ordinal));
            return Task.FromResult(match);
        }

        public Task<IReadOnlyList<CommercePayee>> ListPayeesByConnectedAccountAsync(string connectedAccountId, CancellationToken ct = default)
        {
            var key = CommercePayeeId.ConnectedAccountKeyOf(connectedAccountId);
            if (key is null) return Task.FromResult<IReadOnlyList<CommercePayee>>([]);

            var canonical = CommercePayeeId.CanonicalConnectedAccount(key);
            IReadOnlyList<CommercePayee> matches = _payees.Values
                .Where(p => string.Equals(p.ConnectedAccountId, canonical, StringComparison.Ordinal))
                .ToList();
            return Task.FromResult(matches);
        }

        public Task<bool> TryCreatePayeeAsync(CommercePayee payee, CancellationToken ct = default)
        {
            var key = CommercePayeeId.PayeeKeyOf(payee.Id) ?? payee.Id;
            var bindingKey = CommerceBindingId.KeyOf(payee.BindingId);
            if (_payees.ContainsKey(key) || _payees.Values.Any(p =>
                    string.Equals(CommerceBindingId.KeyOf(p.BindingId), bindingKey, StringComparison.Ordinal)
                    && string.Equals(p.Subject, payee.Subject, StringComparison.Ordinal)
                    && string.Equals(p.Kind, payee.Kind, StringComparison.Ordinal)))
                return Task.FromResult(false);

            payee.Id = key;
            _payees[key] = payee;
            return Task.FromResult(true);
        }

        public Task<bool> ActivatePayeeAsync(string payeeId, string connectedAccountId, DateTimeOffset acceptedAt, CancellationToken ct = default)
        {
            var key = CommercePayeeId.PayeeKeyOf(payeeId);
            if (key is null || !_payees.TryGetValue(key, out var payee) || !string.Equals(payee.Status, "invited", StringComparison.Ordinal))
                return Task.FromResult(false);

            if (RaceWinnerAccountId is { } winner)
            {
                payee.ConnectedAccountId = winner;
                payee.Status = "active";
                payee.AcceptedAt = acceptedAt;
                payee.Version++;
                return Task.FromResult(false);
            }

            payee.ConnectedAccountId = CommercePayeeId.CanonicalConnectedAccount(connectedAccountId);
            payee.Status = "active";
            payee.AcceptedAt = acceptedAt;
            payee.Version++;
            return Task.FromResult(true);
        }

        public Task<CommerceConnectedAccount?> GetConnectedAccountAsync(string connectedAccountId, CancellationToken ct = default)
        {
            var key = CommercePayeeId.ConnectedAccountKeyOf(connectedAccountId);
            return Task.FromResult(key is null ? null : _accounts.GetValueOrDefault(key));
        }

        public Task<CommerceConnectedAccount?> FindConnectedAccountBySubjectAsync(string environment, string platformAccountId, string subject, CancellationToken ct = default)
        {
            var match = _accounts.Values.FirstOrDefault(a =>
                string.Equals(a.Environment, environment, StringComparison.Ordinal)
                && string.Equals(a.PlatformAccountId, platformAccountId, StringComparison.Ordinal)
                && string.Equals(a.Subject, subject, StringComparison.Ordinal));
            return Task.FromResult(match);
        }

        public Task<CommerceConnectedAccount?> FindConnectedAccountByStripeIdAsync(string environment, string platformAccountId, string stripeAccountId, CancellationToken ct = default)
        {
            var match = _accounts.Values.FirstOrDefault(a =>
                string.Equals(a.Environment, environment, StringComparison.Ordinal)
                && string.Equals(a.PlatformAccountId, platformAccountId, StringComparison.Ordinal)
                && string.Equals(a.StripeAccountId, stripeAccountId, StringComparison.Ordinal));
            return Task.FromResult(match);
        }

        public Task<bool> TryCreateConnectedAccountAsync(CommerceConnectedAccount account, CancellationToken ct = default)
        {
            var key = CommercePayeeId.ConnectedAccountKeyOf(account.Id) ?? account.Id;
            if (_accounts.ContainsKey(key) || _accounts.Values.Any(a =>
                    string.Equals(a.Environment, account.Environment, StringComparison.Ordinal)
                    && string.Equals(a.PlatformAccountId, account.PlatformAccountId, StringComparison.Ordinal)
                    && (string.Equals(a.Subject, account.Subject, StringComparison.Ordinal)
                        || string.Equals(a.StripeAccountId, account.StripeAccountId, StringComparison.Ordinal))))
                return Task.FromResult(false);

            account.Id = key;
            _accounts[key] = account;
            return Task.FromResult(true);
        }

        public Task<bool> UpdateConnectedAccountCapabilityStatusAsync(string connectedAccountId, string capabilityStatus, CancellationToken ct = default)
        {
            var key = CommercePayeeId.ConnectedAccountKeyOf(connectedAccountId);
            if (key is null || !_accounts.TryGetValue(key, out var account))
                return Task.FromResult(false);

            account.CapabilityStatus = capabilityStatus;
            account.Version++;
            return Task.FromResult(true);
        }
    }
}
