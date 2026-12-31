// SPDX-License-Identifier: UNLICENSED

using System.Net;
using System.Security.Claims;
using System.Text;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Holds;
using AZOA.WebAPI.Services.Commerce.Holons;
using AZOA.WebAPI.Services.Commerce.Payouts;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace AZOA.WebAPI.Tests.Commerce.Holds;

public sealed class CommerceHoldTests
{
    private const string SubProductId = "auction-house";
    private const string BindingId = "commerce_credential_binding:bind_hold_1";
    private const string PlatformAccountId = "acct_platform_test";

    [Fact]
    public async Task CreateHold_creates_manual_capture_payment_intent_with_connect_fee()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var createdUnix = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Post && path == "/v1/payment_intents")
            {
                return JsonResponse($$"""
                {
                  "id": "pi_hold_1",
                  "client_secret": "pi_hold_1_secret_abc",
                  "amount": 50000,
                  "amount_capturable": 0,
                  "amount_received": 0,
                  "currency": "usd",
                  "status": "requires_payment_method",
                  "created": {{createdUnix}},
                  "livemode": false,
                  "metadata": {"azoa_rail": "goods", "azoa_tenant": "auction-house"}
                }
                """);
            }
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        store.Setup(s => s.GetPayeeAsync("payee_seller_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommercePayee
            {
                Id = "payee_seller_1",
                SubProductId = SubProductId,
                Environment = "test",
                BindingId = BindingId,
                Subject = "seller-1",
                Kind = "seller",
                Status = "active",
                ConnectedAccountId = "commerce_connected_account:ca_1",
            });
        store.Setup(s => s.GetConnectedAccountAsync("commerce_connected_account:ca_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommerceConnectedAccount
            {
                Id = "ca_1",
                StripeAccountId = "acct_seller_1",
            });

        var resolver = CreateResolver();
        var service = new CommerceHoldService(store.Object, resolver.Object, new CommerceStripeClient(gateway));

        var result = await service.CreateHoldAsync(SubProductId, new CreateCommerceHoldRequest(
            Environment: "test",
            ExternalReferenceId: "bid-lot-77",
            AmountMinor: 50_000,
            Currency: "USD",
            CustomerEmail: "bidder@example.test",
            IdempotencyKey: "bid-key-1",
            StripeCustomerId: "cus_bidder_1",
            PayeeId: "payee_seller_1",
            PlatformFeeBps: 500,
            Description: "Auction bid hold"));

        result.IsError.Should().BeFalse();
        result.Result!.HoldId.Should().Be("pi_hold_1");
        result.Result.PaymentIntentId.Should().Be("pi_hold_1");
        result.Result.ClientSecret.Should().Be("pi_hold_1_secret_abc");
        result.Result.Status.Should().Be("requires_payment_method");
        result.Result.ExpiresAtUtc.Should().Be(DateTimeOffset.FromUnixTimeSeconds(createdUnix).AddDays(7));

        requests.Should().ContainSingle();
        requests[0].IdempotencyKey.Should().Be("azoa-cx-hold-auction-house-bid-lot-77-bid-key-1");
        requests[0].Body.Should().Contain("capture_method=manual");
        requests[0].Body.Should().Contain("transfer_data%5Bdestination%5D=acct_seller_1");
        requests[0].Body.Should().Contain("application_fee_amount=2500");
        requests[0].Body.Should().Contain("metadata%5Bazoa_tenant%5D=auction-house");
        requests[0].Body.Should().Contain("metadata%5Bazoa_rail%5D=goods");

        store.Verify(s => s.TryCreateHoldAsync(It.Is<CommerceHold>(h =>
            h.Id == "pi_hold_1"
            && h.PaymentIntentId == "pi_hold_1"
            && h.SubProductId == SubProductId
            && h.Status == "requires_payment_method"
            && h.AmountMinor == 50_000
            && h.PayeeId == "commerce_payee:payee_seller_1"
            && h.TransferGroup == "azoa-hold-pi_hold_1"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CaptureHold_verifies_ownership_and_captures_partial_amount_via_row_context()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_hold_2")
            {
                return JsonResponse("""
                {
                  "id": "pi_hold_2",
                  "amount": 50000,
                  "amount_received": 0,
                  "currency": "usd",
                  "status": "requires_capture",
                  "livemode": false,
                  "metadata": {"azoa_rail": "goods", "azoa_tenant": "auction-house"}
                }
                """);
            }
            if (method == HttpMethod.Post && path == "/v1/payment_intents/pi_hold_2/capture")
            {
                return JsonResponse("""
                {
                  "id": "pi_hold_2",
                  "amount": 50000,
                  "amount_capturable": 0,
                  "amount_received": 42000,
                  "currency": "usd",
                  "status": "succeeded",
                  "livemode": false,
                  "metadata": {"azoa_rail": "goods", "azoa_tenant": "auction-house"}
                }
                """);
            }
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        var resolver = CreateResolver();
        var service = new CommerceHoldService(store.Object, resolver.Object, new CommerceStripeClient(gateway));

        var result = await service.CaptureHoldAsync(SubProductId, "pi_hold_2", new CaptureCommerceHoldRequest(
            Environment: "test",
            IdempotencyKey: "cap-key-1",
            AmountMinor: 42_000));

        result.IsError.Should().BeFalse();
        result.Result!.HoldId.Should().Be("pi_hold_2");
        result.Result.Status.Should().Be("succeeded");
        result.Result.CapturedAmountMinor.Should().Be(42_000);

        requests.Should().HaveCount(2);
        requests[1].IdempotencyKey.Should().Be("azoa-cx-hold-cap-auction-house-pi_hold_2-cap-key-1");
        requests[1].Body.Should().Contain("amount_to_capture=42000");
    }

    [Fact]
    public async Task CaptureHold_rejects_excess_amount_and_foreign_tenant_hold()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_small")
                return JsonResponse("""{"id":"pi_small","amount":1000,"amount_received":0,"currency":"usd","status":"requires_capture","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_foreign")
                return JsonResponse("""{"id":"pi_foreign","amount":5000,"amount_received":0,"currency":"usd","status":"requires_capture","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"other-tenant"}}""");
            throw new InvalidOperationException($"Should not capture: {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        var resolver = CreateResolver();
        var service = new CommerceHoldService(store.Object, resolver.Object, new CommerceStripeClient(gateway));

        var excess = await service.CaptureHoldAsync(SubProductId, "pi_small", new CaptureCommerceHoldRequest("test", "k1", AmountMinor: 1500));
        excess.IsError.Should().BeTrue();
        excess.Code.Should().Be(AzoaErrorCodes.InvalidRequest);

        var foreign = await service.CaptureHoldAsync(SubProductId, "pi_foreign", new CaptureCommerceHoldRequest("test", "k2"));
        foreign.IsError.Should().BeTrue();
        foreign.Code.Should().Be(AzoaErrorCodes.NotFound);
    }

    [Fact]
    public async Task ReleaseHold_maps_custom_reason_and_cancels_payment_intent()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_hold_3")
                return JsonResponse("""{"id":"pi_hold_3","amount":10000,"amount_received":0,"currency":"usd","status":"requires_capture","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            if (method == HttpMethod.Post && path == "/v1/payment_intents/pi_hold_3/cancel")
                return JsonResponse("""{"id":"pi_hold_3","amount":10000,"amount_capturable":0,"amount_received":0,"currency":"usd","status":"canceled","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        var resolver = CreateResolver();
        var service = new CommerceHoldService(store.Object, resolver.Object, new CommerceStripeClient(gateway));

        var result = await service.ReleaseHoldAsync(SubProductId, "pi_hold_3", new ReleaseCommerceHoldRequest(
            Environment: "test",
            IdempotencyKey: "rel-key-1",
            Reason: "outbid"));

        result.IsError.Should().BeFalse();
        result.Result!.HoldId.Should().Be("pi_hold_3");
        result.Result.Status.Should().Be("canceled");
        requests[1].IdempotencyKey.Should().Be("azoa-cx-hold-rel-auction-house-pi_hold_3-rel-key-1");
        requests[1].Body.Should().Contain("cancellation_reason=requested_by_customer");
    }

    [Fact]
    public async Task Controller_enforces_sub_product_authorization_and_error_translation()
    {
        var ownerTenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();

        var store = new Mock<ICommerceMoneyStore>();
        store.Setup(s => s.GetSubProductAsync(SubProductId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubProductState
            {
                Id = SubProductId,
                SubProductId = SubProductId,
                IdentityTenantId = ownerTenantId.ToString(),
                State = "active",
                Circuit = "closed",
            });

        var resolver = CreateResolver();
        var client = new Mock<ICommerceStripeClient>();
        var service = new CommerceHoldService(store.Object, resolver.Object, client.Object);
        var controller = new CommerceHoldsController(store.Object, service);

        // Foreign tenant -> 404
        controller.ControllerContext = MakeControllerContext(otherTenantId, isApiKey: true, hasProvisionScope: true);
        var denied = await controller.CreateHold(SubProductId, new CreateCommerceHoldRequest(
            "test", "ref-1", 1000, "USD", "b@example.test", "k1"), CancellationToken.None);
        denied.Result.Should().BeOfType<NotFoundObjectResult>();

        // Validation failure -> 400
        controller.ControllerContext = MakeControllerContext(ownerTenantId, isApiKey: true, hasProvisionScope: true);
        var badReq = await controller.CreateHold(SubProductId, new CreateCommerceHoldRequest(
            "test", "ref-1", 0, "USD", "b@example.test", "k1"), CancellationToken.None);
        badReq.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task GetHold_returns_owned_hold_and_hides_foreign_hold()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_owned")
            {
                return JsonResponse("""
                {
                  "id": "pi_owned",
                  "amount": 25000,
                  "amount_received": 0,
                  "currency": "usd",
                  "status": "requires_capture",
                  "livemode": false,
                  "metadata": {"azoa_rail": "goods", "azoa_tenant": "auction-house", "azoa_external_ref": "bid:7:42"}
                }
                """);
            }
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_foreign")
            {
                return JsonResponse("""
                {
                  "id": "pi_foreign",
                  "amount": 25000,
                  "amount_received": 0,
                  "currency": "usd",
                  "status": "requires_capture",
                  "livemode": false,
                  "metadata": {"azoa_rail": "goods", "azoa_tenant": "other-tenant", "azoa_external_ref": "bid:9:1"}
                }
                """);
            }
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var service = new CommerceHoldService(new Mock<ICommerceMoneyStore>().Object, CreateResolver().Object, new CommerceStripeClient(gateway));

        var owned = await service.GetHoldAsync(SubProductId, "pi_owned", "test");
        owned.IsError.Should().BeFalse();
        owned.Result!.Status.Should().Be("requires_capture");
        owned.Result.AmountMinor.Should().Be(25_000);
        owned.Result.ExternalReferenceId.Should().Be("bid:7:42");

        var foreign = await service.GetHoldAsync(SubProductId, "pi_foreign", "test");
        foreign.IsError.Should().BeTrue();
        foreign.Code.Should().Be(AzoaErrorCodes.NotFound);
    }

    [Fact]
    public async Task RefundHold_refunds_owned_captured_hold_and_refuses_foreign_or_oversized()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_cap_1")
            {
                return JsonResponse("""
                {
                  "id": "pi_cap_1",
                  "amount": 40000,
                  "amount_received": 40000,
                  "currency": "usd",
                  "status": "succeeded",
                  "livemode": false,
                  "metadata": {"azoa_rail": "goods", "azoa_tenant": "auction-house"}
                }
                """);
            }
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_other")
            {
                return JsonResponse("""
                {
                  "id": "pi_other",
                  "amount": 40000,
                  "amount_received": 40000,
                  "currency": "usd",
                  "status": "succeeded",
                  "livemode": false,
                  "metadata": {"azoa_rail": "goods", "azoa_tenant": "other-tenant"}
                }
                """);
            }
            if (method == HttpMethod.Get && path.StartsWith("/v1/refunds?limit=100&payment_intent=", StringComparison.Ordinal))
                return JsonResponse("""{"object":"list","has_more":false,"data":[]}""");
            if (method == HttpMethod.Get && path.StartsWith("/v1/transfers?limit=100&transfer_group=", StringComparison.Ordinal))
                return JsonResponse("""{"object":"list","has_more":false,"data":[]}""");
            if (method == HttpMethod.Post && path == "/v1/refunds")
            {
                return JsonResponse("""
                {
                  "id": "re_hold_1",
                  "payment_intent": "pi_cap_1",
                  "amount": 15000,
                  "currency": "usd",
                  "status": "succeeded",
                  "livemode": false,
                  "metadata": {"azoa_rail": "goods", "azoa_tenant": "auction-house"}
                }
                """);
            }
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var service = new CommerceHoldService(new Mock<ICommerceMoneyStore>().Object, CreateResolver().Object, new CommerceStripeClient(gateway));

        var partial = await service.RefundHoldAsync(SubProductId, "pi_cap_1", new RefundCommerceHoldRequest("test", "ref-key-1", 15_000, "damaged"));
        partial.IsError.Should().BeFalse();
        partial.Result!.RefundId.Should().Be("re_hold_1");
        partial.Result.AmountMinor.Should().Be(15_000);
        partial.Result.Status.Should().Be("succeeded");

        var tooLarge = await service.RefundHoldAsync(SubProductId, "pi_cap_1", new RefundCommerceHoldRequest("test", "ref-key-2", 50_000));
        tooLarge.IsError.Should().BeTrue();
        tooLarge.Code.Should().Be(AzoaErrorCodes.InvalidRequest);

        var foreign = await service.RefundHoldAsync(SubProductId, "pi_other", new RefundCommerceHoldRequest("test", "ref-key-3", 10_000));
        foreign.IsError.Should().BeTrue();
        foreign.Code.Should().Be(AzoaErrorCodes.NotFound);
    }

    private static ControllerContext MakeControllerContext(Guid tenantId, bool isApiKey, bool hasProvisionScope)
    {
        var claims = new List<Claim>
        {
            new("UserId", tenantId.ToString()),
            new("TenantId", tenantId.ToString()),
        };
        if (isApiKey)
            claims.Add(new("AuthMethod", "ApiKey"));
        if (hasProvisionScope)
            claims.Add(new("scope", ProvisioningScopeGate.Scope));

        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")),
            },
        };
    }

    [Fact]
    public async Task PayoutHold_transfers_captured_hold_to_owned_payee_and_refuses_uncaptured_or_oversized()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_captured")
                return JsonResponse("""{"id":"pi_captured","amount":400,"amount_received":400,"currency":"usd","status":"succeeded","latest_charge":"ch_captured_1","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_uncaptured")
                return JsonResponse("""{"id":"pi_uncaptured","amount":400,"amount_received":0,"currency":"usd","status":"requires_capture","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            if (method == HttpMethod.Get && path == "/v1/transfers?limit=100&transfer_group=azoa-hold-pi_captured")
                return JsonResponse("""{"object":"list","has_more":false,"data":[]}""");
            if (method == HttpMethod.Get && path == "/v1/refunds?limit=100&payment_intent=pi_captured")
                return JsonResponse("""{"object":"list","has_more":false,"data":[]}""");
            if (method == HttpMethod.Post && path == "/v1/transfers")
                return JsonResponse("""{"id":"tr_hold_payout_1","amount":352,"currency":"usd","destination":"acct_seller_1","source_transaction":"ch_captured_1","reversed":false,"livemode":false,"metadata":{"azoa_intent_id":"hold-payout-auction-house-pi_captured-po-1"}}""");
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        store.Setup(s => s.GetPayeeAsync("commerce_payee:seller_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommercePayee
            {
                Id = "commerce_payee:seller_1",
                SubProductId = SubProductId,
                Environment = "test",
                BindingId = BindingId,
                Subject = "42",
                Kind = "seller",
                ConnectedAccountId = "commerce_connected_account:acct_1",
                Status = "active",
            });
        store.Setup(s => s.GetConnectedAccountAsync("commerce_connected_account:acct_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommerceConnectedAccount
            {
                Id = "commerce_connected_account:acct_1",
                StripeAccountId = "acct_seller_1",
            });

        var service = new CommerceHoldService(store.Object, CreateResolver().Object, new CommerceStripeClient(gateway));

        var ok = await service.PayoutHoldAsync(SubProductId, "pi_captured", new PayoutCommerceHoldRequest(
            Environment: "test",
            PayeeId: "commerce_payee:seller_1",
            AmountMinor: 352,
            IdempotencyKey: "po-1"));
        ok.IsError.Should().BeFalse();
        ok.Result!.TransferId.Should().Be("tr_hold_payout_1");
        ok.Result.AmountMinor.Should().Be(352);
        ok.Result.Status.Should().Be("paid");
        requests.Should().ContainSingle(r => r.Method == HttpMethod.Post && r.Path == "/v1/transfers");
        var transferReq = requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/v1/transfers");
        transferReq.IdempotencyKey.Should().Be("azoa-cx-hold-payout-v2-auction-house-pi_captured-po-1");
        transferReq.Body.Should().Contain("amount=352");
        transferReq.Body.Should().Contain("destination=acct_seller_1");
        transferReq.Body.Should().Contain("transfer_group=azoa-hold-pi_captured");
        transferReq.Body.Should().Contain("source_transaction=ch_captured_1");

        var uncaptured = await service.PayoutHoldAsync(SubProductId, "pi_uncaptured", new PayoutCommerceHoldRequest(
            "test", "commerce_payee:seller_1", 352, "po-2"));
        uncaptured.IsError.Should().BeTrue();
        uncaptured.Code.Should().Be(AzoaErrorCodes.OperationNotAllowed);

        var oversized = await service.PayoutHoldAsync(SubProductId, "pi_captured", new PayoutCommerceHoldRequest(
            "test", "commerce_payee:seller_1", 401, "po-3"));
        oversized.IsError.Should().BeTrue();
        oversized.Code.Should().Be(AzoaErrorCodes.InvalidRequest);
    }

    [Fact]
    public async Task PayoutHold_refuses_missing_charge_id_over_transfer_and_held_payee()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_no_charge")
                return JsonResponse("""{"id":"pi_no_charge","amount":600,"amount_received":600,"currency":"usd","status":"succeeded","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_partial")
                return JsonResponse("""{"id":"pi_partial","amount":600,"amount_received":600,"currency":"usd","status":"succeeded","latest_charge":"ch_p1","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            if (method == HttpMethod.Get && path == "/v1/transfers?limit=100&transfer_group=azoa-hold-pi_partial")
                return JsonResponse("""{"object":"list","has_more":false,"data":[{"id":"tr_prev","amount":300,"amount_reversed":0,"currency":"usd","destination":"acct_seller_1","source_transaction":"ch_p1","reversed":false,"livemode":false,"metadata":{"azoa_intent_id":"other-intent"}}]}""");
            if (method == HttpMethod.Get && path == "/v1/refunds?limit=100&payment_intent=pi_partial")
                return JsonResponse("""{"object":"list","has_more":false,"data":[{"id":"re_prev","payment_intent":"pi_partial","amount":200,"currency":"usd","status":"succeeded","livemode":false,"metadata":{}}]}""");
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        store.Setup(s => s.GetPayeeAsync("payee_active", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommercePayee { Id = "payee_active", SubProductId = SubProductId, Environment = "test", BindingId = BindingId, Subject = "s1", Kind = "seller", ConnectedAccountId = "commerce_connected_account:ca_1", Status = "active" });
        store.Setup(s => s.GetPayeeAsync("payee_held", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommercePayee { Id = "payee_held", SubProductId = SubProductId, Environment = "test", BindingId = BindingId, Subject = "s2", Kind = "seller", ConnectedAccountId = "commerce_connected_account:ca_1", Status = "held" });
        store.Setup(s => s.GetConnectedAccountAsync("commerce_connected_account:ca_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommerceConnectedAccount { Id = "ca_1", StripeAccountId = "acct_seller_1" });

        var service = new CommerceHoldService(store.Object, CreateResolver().Object, new CommerceStripeClient(gateway));

        // C-4: missing latest_charge fails closed
        var noCharge = await service.PayoutHoldAsync(SubProductId, "pi_no_charge", new PayoutCommerceHoldRequest("test", "payee_active", 500, "k1"));
        noCharge.IsError.Should().BeTrue();
        noCharge.Code.Should().Be(AzoaErrorCodes.OperationNotAllowed);

        // H-1: held payee rejected on create and payout
        var heldCreate = await service.CreateHoldAsync(SubProductId, new CreateCommerceHoldRequest("test", "ref-held", 600, "usd", "b@example.test", "kh1", PayeeId: "payee_held"));
        heldCreate.IsError.Should().BeTrue();
        heldCreate.Code.Should().Be(AzoaErrorCodes.OperationNotAllowed);

        var heldPayout = await service.PayoutHoldAsync(SubProductId, "pi_partial", new PayoutCommerceHoldRequest("test", "payee_held", 50, "k2"));
        heldPayout.IsError.Should().BeTrue();
        heldPayout.Code.Should().Be(AzoaErrorCodes.OperationNotAllowed);

        // C-4: remaining transferable = 600 - 200 (refunded) - 300 (transferred) = 100
        var over = await service.PayoutHoldAsync(SubProductId, "pi_partial", new PayoutCommerceHoldRequest("test", "payee_active", 101, "k3"));
        over.IsError.Should().BeTrue();
        over.Code.Should().Be(AzoaErrorCodes.InvalidRequest);
        requests.Should().NotContain(r => r.Method == HttpMethod.Post && r.Path == "/v1/transfers");
    }

    [Fact]
    public async Task PayoutHold_adopts_existing_matching_transfer_without_duplicate()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_adopt")
                return JsonResponse("""{"id":"pi_adopt","amount":600,"amount_received":600,"currency":"usd","status":"succeeded","latest_charge":"ch_adopt","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            if (method == HttpMethod.Get && path == "/v1/transfers?limit=100&transfer_group=azoa-hold-pi_adopt")
                return JsonResponse("""{"object":"list","has_more":false,"data":[{"id":"tr_existing_1","amount":528,"amount_reversed":0,"currency":"usd","destination":"acct_seller_1","source_transaction":"ch_adopt","reversed":false,"livemode":false,"metadata":{"azoa_intent_id":"hold-payout-auction-house-pi_adopt-k-dup"}}]}""");
            if (method == HttpMethod.Get && path == "/v1/refunds?limit=100&payment_intent=pi_adopt")
                return JsonResponse("""{"object":"list","has_more":false,"data":[]}""");
            throw new InvalidOperationException($"Should not issue duplicate transfer: {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        store.Setup(s => s.GetPayeeAsync("payee_active", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommercePayee { Id = "payee_active", SubProductId = SubProductId, Environment = "test", BindingId = BindingId, Subject = "s1", Kind = "seller", ConnectedAccountId = "commerce_connected_account:ca_1", Status = "active" });
        store.Setup(s => s.GetConnectedAccountAsync("commerce_connected_account:ca_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommerceConnectedAccount { Id = "ca_1", StripeAccountId = "acct_seller_1" });

        var service = new CommerceHoldService(store.Object, CreateResolver().Object, new CommerceStripeClient(gateway));

        var result = await service.PayoutHoldAsync(SubProductId, "pi_adopt", new PayoutCommerceHoldRequest("test", "payee_active", 528, "k-dup"));
        result.IsError.Should().BeFalse();
        result.Result!.TransferId.Should().Be("tr_existing_1");
        requests.Should().NotContain(r => r.Method == HttpMethod.Post && r.Path == "/v1/transfers");
    }

    [Fact]
    public async Task PayoutHold_enforces_I6_ceiling_while_allowing_source_backed_pending_balance()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_600")
                return JsonResponse("""{"id":"pi_600","amount":600,"amount_received":600,"currency":"usd","status":"succeeded","latest_charge":"ch_600","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            if (method == HttpMethod.Get && path == "/v1/transfers?limit=100&transfer_group=azoa-hold-pi_600")
                return JsonResponse("""{"object":"list","has_more":false,"data":[]}""");
            if (method == HttpMethod.Get && path == "/v1/refunds?limit=100&payment_intent=pi_600")
                return JsonResponse("""{"object":"list","has_more":false,"data":[]}""");
            if (method == HttpMethod.Get && path == "/v1/balance")
                return JsonResponse("""{"available":[{"currency":"usd","amount":0}],"pending":[{"currency":"usd","amount":553}],"livemode":false}""");
            if (method == HttpMethod.Post && path == "/v1/transfers")
                return JsonResponse("""{"id":"tr_528","amount":528,"currency":"usd","destination":"acct_seller_1","source_transaction":"ch_600","reversed":false,"livemode":false,"metadata":{"azoa_intent_id":"hold-payout-auction-house-pi_600-k-ok"}}""");
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        store.Setup(s => s.GetPayeeAsync("payee_active", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommercePayee { Id = "payee_active", SubProductId = SubProductId, Environment = "test", BindingId = BindingId, Subject = "s1", Kind = "seller", ConnectedAccountId = "commerce_connected_account:ca_1", Status = "active" });
        store.Setup(s => s.GetConnectedAccountAsync("commerce_connected_account:ca_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommerceConnectedAccount { Id = "ca_1", StripeAccountId = "acct_seller_1" });

        var resolver = CreateResolver();

        // Unset ceiling refuses (I6 fail-closed)
        var unsetSvc = new CommerceHoldService(store.Object, resolver.Object, new CommerceStripeClient(gateway),
            moneyOptions: Options.Create(new CommerceMoneyOptions { UnitLiabilityCeilingMinor = null }));
        var unset = await unsetSvc.PayoutHoldAsync(SubProductId, "pi_600", new PayoutCommerceHoldRequest("test", "payee_active", 528, "k-unset"));
        unset.IsError.Should().BeTrue();
        unset.Code.Should().Be(CommercePayoutService.UnitLiabilityCeilingUnsetCode);

        // Insufficient headroom refuses
        var highCeilingSvc = new CommerceHoldService(store.Object, resolver.Object, new CommerceStripeClient(gateway),
            moneyOptions: Options.Create(new CommerceMoneyOptions { UnitLiabilityCeilingMinor = 100 }));
        var blocked = await highCeilingSvc.PayoutHoldAsync(SubProductId, "pi_600", new PayoutCommerceHoldRequest("test", "payee_active", 528, "k-low"));
        blocked.IsError.Should().BeTrue();
        blocked.Code.Should().Be(CommercePayoutService.InsufficientBalanceCode);

        // $5.28 on $6.00 pending capture with ceiling=0 succeeds
        var okSvc = new CommerceHoldService(store.Object, resolver.Object, new CommerceStripeClient(gateway),
            moneyOptions: Options.Create(new CommerceMoneyOptions { UnitLiabilityCeilingMinor = 0 }));
        var ok = await okSvc.PayoutHoldAsync(SubProductId, "pi_600", new PayoutCommerceHoldRequest("test", "payee_active", 528, "k-ok"));
        ok.IsError.Should().BeFalse();
        ok.Result!.TransferId.Should().Be("tr_528");
    }

    [Fact]
    public async Task RefundHold_reverses_transfer_before_refund_and_fails_closed_if_reversal_fails()
    {
        var sequence = new List<string>();
        var failReversal = false;
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_rev_1")
                return JsonResponse("""{"id":"pi_rev_1","amount":600,"amount_received":600,"currency":"usd","status":"succeeded","latest_charge":"ch_rev_1","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            if (method == HttpMethod.Get && path == "/v1/refunds?limit=100&payment_intent=pi_rev_1")
                return JsonResponse("""{"object":"list","has_more":false,"data":[]}""");
            if (method == HttpMethod.Get && path == "/v1/transfers?limit=100&transfer_group=azoa-hold-pi_rev_1")
                return JsonResponse("""{"object":"list","has_more":false,"data":[{"id":"tr_paid_1","amount":528,"amount_reversed":0,"currency":"usd","destination":"acct_seller_1","source_transaction":"ch_rev_1","reversed":false,"livemode":false,"metadata":{}}]}""");
            if (method == HttpMethod.Post && path == "/v1/transfers/tr_paid_1/reversals")
            {
                sequence.Add("reverse");
                return failReversal
                    ? JsonResponse("""{"error":{"code":"insufficient_funds","message":"empty"}}""", HttpStatusCode.BadRequest)
                    : JsonResponse("""{"id":"trr_1","transfer":"tr_paid_1","amount":528}""");
            }
            if (method == HttpMethod.Post && path == "/v1/refunds")
            {
                sequence.Add("refund");
                return JsonResponse("""{"id":"re_rev_1","payment_intent":"pi_rev_1","amount":600,"currency":"usd","status":"succeeded","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            }
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var storedHold = new CommerceHold
        {
            Id = "pi_rev_1",
            BrokerId = PlatformAccountId,
            SubProductId = SubProductId,
            Environment = "test",
            BindingId = BindingId,
            StripeAccountId = PlatformAccountId,
            ExternalReferenceId = "lot-rev-1",
            PaymentIntentId = "pi_rev_1",
            AmountMinor = 600,
            CapturedMinor = 600,
            TransferredMinor = 528,
            Currency = "usd",
            Status = "captured",
            TransferGroup = "azoa-hold-pi_rev_1",
            Version = 1,
        };

        var store = new Mock<ICommerceMoneyStore>();
        store.Setup(s => s.GetHoldAsync("pi_rev_1", It.IsAny<CancellationToken>())).ReturnsAsync(storedHold);
        var projector = new Mock<ICommerceHolonProjector>();
        projector.Setup(p => p.ProjectEscrowHoldAsync(It.IsAny<CommerceEscrowHoldProjection>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("transient holon store error"));

        var service = new CommerceHoldService(store.Object, CreateResolver().Object, new CommerceStripeClient(gateway), holonProjector: projector.Object);

        // Reversal failure fails closed without creating refund
        failReversal = true;
        var failed = await service.RefundHoldAsync(SubProductId, "pi_rev_1", new RefundCommerceHoldRequest("test", "rk-fail", 600));
        failed.IsError.Should().BeTrue();
        sequence.Should().Equal("reverse");
        store.Verify(s => s.TryUpdateHoldAsync(It.Is<CommerceHold>(h => h.LastError != null && h.LastError.StartsWith("transfer_reversal_failed")), 1, It.IsAny<CancellationToken>()), Times.Once);

        // Reversal succeeds BEFORE refund; transient holon projection error does NOT fail money move
        sequence.Clear();
        failReversal = false;
        var ok = await service.RefundHoldAsync(SubProductId, "pi_rev_1", new RefundCommerceHoldRequest("test", "rk-ok", 600));
        ok.IsError.Should().BeFalse();
        sequence.Should().Equal("reverse", "refund");
        store.Verify(s => s.TryUpdateHoldAsync(It.Is<CommerceHold>(h =>
            h.Status == "refunded"
            && h.RefundedMinor == 600
            && h.TransferredMinor == 0
            && h.LastError == null), 1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RefundHold_uses_tail_context_for_draining_binding_with_stored_hold_row()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/payment_intents/pi_drain")
                return JsonResponse("""{"id":"pi_drain","amount":500,"amount_received":500,"currency":"usd","status":"succeeded","latest_charge":"ch_drain","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            if (method == HttpMethod.Get && path == "/v1/refunds?limit=100&payment_intent=pi_drain")
                return JsonResponse("""{"object":"list","has_more":false,"data":[]}""");
            if (method == HttpMethod.Get && path == "/v1/transfers?limit=100&transfer_group=azoa-hold-pi_drain")
                return JsonResponse("""{"object":"list","has_more":false,"data":[]}""");
            if (method == HttpMethod.Post && path == "/v1/refunds")
                return JsonResponse("""{"id":"re_drain","payment_intent":"pi_drain","amount":500,"currency":"usd","status":"succeeded","livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"auction-house"}}""");
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var storedHold = new CommerceHold
        {
            Id = "pi_drain",
            BrokerId = PlatformAccountId,
            SubProductId = SubProductId,
            Environment = "test",
            BindingId = BindingId,
            StripeAccountId = PlatformAccountId,
            ExternalReferenceId = "lot-drain",
            PaymentIntentId = "pi_drain",
            AmountMinor = 500,
            CapturedMinor = 500,
            Currency = "usd",
            Status = "captured",
            TransferGroup = "azoa-hold-pi_drain",
        };
        var store = new Mock<ICommerceMoneyStore>();
        store.Setup(s => s.GetHoldAsync("pi_drain", It.IsAny<CancellationToken>())).ReturnsAsync(storedHold);

        var tailCtx = CreateContext(CommerceCredentialPurpose.Tail, CommerceTailKind.Refund, new CommerceParentRow("commerce_hold", "pi_drain", "pi_drain"));
        var resolver = new Mock<ICommerceCredentialResolver>();
        resolver.Setup(r => r.ResolveForRowAsync(It.IsAny<CommerceBindingRow>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCredentialResolution.Refused(CommerceCredentialRefusalCode.BindingNotActive, "draining"));
        resolver.Setup(r => r.ResolveForTailAsync(It.IsAny<CommerceBindingRow>(), It.IsAny<CommerceParentRow>(), CommerceTailKind.Refund, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCredentialResolution.Of(tailCtx));

        var service = new CommerceHoldService(store.Object, resolver.Object, new CommerceStripeClient(gateway));
        var result = await service.RefundHoldAsync(SubProductId, "pi_drain", new RefundCommerceHoldRequest("test", "k-drain", 500));

        result.IsError.Should().BeFalse();
        result.Result!.RefundId.Should().Be("re_drain");
        resolver.Verify(r => r.ResolveForNewWorkAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Mock<ICommerceCredentialResolver> CreateResolver()
    {
        var resolver = new Mock<ICommerceCredentialResolver>();
        var newWorkCtx = CreateContext(CommerceCredentialPurpose.NewWork);
        var rowCtx = CreateContext(CommerceCredentialPurpose.Row);
        var nodeCtx = CreateContext(CommerceCredentialPurpose.Node);
        resolver.Setup(r => r.ResolveForNewWorkAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCredentialResolution.Of(newWorkCtx));
        resolver.Setup(r => r.ResolveForRowAsync(It.IsAny<CommerceBindingRow>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCredentialResolution.Of(rowCtx));
        resolver.Setup(r => r.ResolveNodeAsync(It.IsAny<string>(), It.IsAny<CommerceNodeCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCredentialResolution.Of(nodeCtx));
        return resolver;
    }

    private static CommerceStripeContext CreateContext(
        CommerceCredentialPurpose purpose,
        CommerceTailKind? tailKind = null,
        CommerceParentRow? parent = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Commerce:Stripe:ApiBaseUrl"] = "https://api.stripe.test",
            ["Commerce:Stripe:test:RestrictedKey"] = "rk_test_1234567890",
            ["Commerce:Stripe:test:BrokerAccountId"] = PlatformAccountId,
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<CommerceStripeNodeOptions>().Bind(configuration.GetSection(CommerceStripeNodeOptions.SectionName));
        services.AddSingleton(new CommerceStripeTestOverrides { AllowNonStripeApiBaseUrl = true });
        services.AddSingleton<CommerceStripeConfiguration>();
        var config = services.BuildServiceProvider().GetRequiredService<CommerceStripeConfiguration>();
        var creds = new StripeCredentials("https://api.stripe.test", "rk_test_1234567890", TimeSpan.FromSeconds(5));
        var breaker = new CommerceNodeKeyBreaker(config, new Mock<ICommerceStripeAccountProbe>().Object, TimeProvider.System, NullLogger<CommerceNodeKeyBreaker>.Instance);
        return new CommerceStripeContext(
            BindingId, CommerceModes.Broker, PlatformAccountId, "test", creds,
            purpose, tailKind, parent, breaker, new CommerceAccountCheckCache(config, TimeProvider.System));
    }

    private static StripeCommerceGateway CreateGateway(
        List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)> log,
        Func<HttpMethod, string, string, HttpResponseMessage> responder)
    {
        var handler = new StubHandler(async req =>
        {
            var body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync();
            var idem = req.Headers.TryGetValues("Idempotency-Key", out var vals) ? vals.FirstOrDefault() : null;
            log.Add((req.Method, req.RequestUri!.PathAndQuery, body, idem));
            return responder(req.Method, req.RequestUri.PathAndQuery, body);
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler));
        return new StripeCommerceGateway(factory.Object, NullLogger<StripeCommerceGateway>.Instance);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        var msg = new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        msg.Headers.TryAddWithoutValidation("Stripe-Account", PlatformAccountId);
        return msg;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => fn(request);
    }
}
