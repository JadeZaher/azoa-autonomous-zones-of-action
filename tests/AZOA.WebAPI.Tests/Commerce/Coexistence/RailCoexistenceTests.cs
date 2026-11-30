// SPDX-License-Identifier: UNLICENSED
// Unit rail and goods rail share one Stripe account; each acts only on objects it has a row for. See AGENTS.md here.

using AZOA.WebAPI.Core;
using AZOA.WebAPI.Providers.Fiat;
using AZOA.WebAPI.Providers.Stripe.Ownership;
using AZOA.WebAPI.Sagas;
using AZOA.WebAPI.Services.Commerce.Ownership;
using AZOA.WebAPI.Services.Fiat;
using AZOA.WebAPI.Services.Fiat.OnRamp;
using AZOA.WebAPI.Services.Fiat.Reversal;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Tests.Fiat.FakeStripe;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SurrealForge.Client.Query;
using static AZOA.WebAPI.Tests.Commerce.Coexistence.CoexistenceSurrealFixture;

namespace AZOA.WebAPI.Tests.Commerce.Coexistence;

// A namespace per test: FakeStripe numbers its ids from 1 each time, and ownership is matched by id.
public sealed class RailCoexistenceTests : IAsyncLifetime
{
    private readonly CoexistenceSurrealFixture db = new();

    public Task InitializeAsync() => db.InitializeAsync();

    public Task DisposeAsync() => db.DisposeAsync();

    private const string Payment = "commerce_payment";
    private const string UnitReversal = "fiat_reversal";

    // ---- goods-owned objects: acknowledged, no unit-rail row, no commerce row touched ----

    [CoexistenceFact]
    public async Task A_goods_charge_refund_is_acknowledged_and_changes_no_unit_row_and_no_commerce_row()
    {
        var stripe = new FakeStripeHandler();
        var (paymentIntent, charge) = await SettleAsync(stripe, "goods");
        await SeedGoodsPaymentAsync(paymentIntent, charge);
        await RefundAsync(stripe, paymentIntent);
        var commerceBefore = await db.DumpAsync(Payment);

        var outcome = await Handler(stripe, Goods()).ApplyAsync(Context(FiatReversalEventTypes.ChargeRefunded, paymentIntent, charge));

        outcome.Should().Be(FiatEventOutcome.Ignored);
        (await db.CountAsync(UnitReversal)).Should().Be(0);
        (await db.DumpAsync(Payment)).Should().Be(commerceBefore);
    }

    [CoexistenceFact]
    public async Task A_goods_charge_dispute_is_acknowledged_and_changes_no_unit_row()
    {
        var stripe = new FakeStripeHandler();
        var (paymentIntent, charge) = await SettleAsync(stripe, "goods");
        await SeedGoodsPaymentAsync(paymentIntent, charge);
        stripe.OpenDispute(paymentIntent);

        var outcome = await Handler(stripe, Goods()).ApplyAsync(Context(FiatReversalEventTypes.DisputeCreated, paymentIntent, charge));

        outcome.Should().Be(FiatEventOutcome.Ignored);
        (await db.CountAsync(UnitReversal)).Should().Be(0);
    }

    [CoexistenceFact]
    public async Task A_goods_payment_is_recognised_before_its_charge_id_is_recorded_by_its_payment_intent()
    {
        var stripe = new FakeStripeHandler();
        var (paymentIntent, charge) = await SettleAsync(stripe, "goods");
        await SeedGoodsPaymentAsync(paymentIntent, chargeId: null);
        await RefundAsync(stripe, paymentIntent);

        var outcome = await Handler(stripe, Goods()).ApplyAsync(Context(FiatReversalEventTypes.ChargeRefunded, paymentIntent, charge));

        outcome.Should().Be(FiatEventOutcome.Ignored);
        (await db.CountAsync(UnitReversal)).Should().Be(0);
    }

    // ---- unit-rail objects: handled exactly as before, commerce untouched ----

    [CoexistenceFact]
    public async Task A_dashboard_refund_on_an_unstamped_unit_charge_still_lands_unmatched_and_commerce_is_untouched()
    {
        var stripe = new FakeStripeHandler();
        var (goodsIntent, goodsCharge) = await SettleAsync(stripe, "goods");
        await SeedGoodsPaymentAsync(goodsIntent, goodsCharge);   // commerce has rows, none for this charge
        var (unitIntent, unitCharge) = await SettleAsync(stripe, rail: null);
        await RefundAsync(stripe, unitIntent);
        var commerceBefore = await CommerceDumpAsync();

        var outcome = await Handler(stripe, Goods()).ApplyAsync(Context(FiatReversalEventTypes.ChargeRefunded, unitIntent, unitCharge));

        outcome.Should().Be(FiatEventOutcome.Applied);
        var reversals = await db.RunAsync($"SELECT status, charge_id FROM {UnitReversal} WHERE charge_id = '{unitCharge}'");
        reversals.Result.GetArrayLength().Should().Be(1);
        reversals.Result[0].GetProperty("status").GetString().Should().Be(FiatReversalStatuses.Unmatched);
        (await CommerceDumpAsync()).Should().Be(commerceBefore);
    }

    [CoexistenceFact]
    public async Task A_legacy_unit_refund_behaves_the_same_with_or_without_the_goods_check_registered()
    {
        var stripe = new FakeStripeHandler();
        var (withIntent, withCharge) = await SettleAsync(stripe, rail: null);
        var (withoutIntent, withoutCharge) = await SettleAsync(stripe, rail: null);
        await RefundAsync(stripe, withIntent);
        await RefundAsync(stripe, withoutIntent);

        var with = await Handler(stripe, Goods()).ApplyAsync(Context(FiatReversalEventTypes.ChargeRefunded, withIntent, withCharge));
        var without = await Handler(stripe, ownership: null).ApplyAsync(Context(FiatReversalEventTypes.ChargeRefunded, withoutIntent, withoutCharge));

        with.Should().Be(without).And.Be(FiatEventOutcome.Applied);
        (await db.CountAsync(UnitReversal)).Should().BeGreaterThanOrEqualTo(2);
    }

    [CoexistenceFact]
    public void The_unit_reversal_handler_does_not_claim_checkout_session_events()
        => Handler(new FakeStripeHandler(), Goods()).Handles("checkout.session.completed").Should().BeFalse();

    [CoexistenceFact]
    public async Task Another_brands_charge_is_still_acknowledged_and_writes_nothing_with_the_goods_check_registered()
    {
        var stripe = new FakeStripeHandler();
        var (paymentIntent, charge) = await SettleAsync(stripe, rail: null, brand: "aevani");
        await RefundAsync(stripe, paymentIntent);
        var before = await db.CountAsync(UnitReversal);

        var outcome = await Handler(stripe, Goods()).ApplyAsync(Context(FiatReversalEventTypes.ChargeRefunded, paymentIntent, charge));

        outcome.Should().Be(FiatEventOutcome.Ignored);
        (await db.CountAsync(UnitReversal)).Should().Be(before);
    }

    // ---- a lookup that fails is a retry, never "foreign" and never "goods" ----

    [CoexistenceFact]
    public async Task A_failed_goods_ownership_read_is_a_retry_and_records_nothing()
    {
        var stripe = new FakeStripeHandler();
        var (paymentIntent, charge) = await SettleAsync(stripe, rail: null);
        await RefundAsync(stripe, paymentIntent);
        var before = await db.CountAsync(UnitReversal);
        var unreachable = new CommerceStripeObjectOwnership(db.ExecutorFor("http://127.0.0.1:1"));

        var outcome = await Handler(stripe, unreachable).ApplyAsync(Context(FiatReversalEventTypes.ChargeRefunded, paymentIntent, charge));

        outcome.Should().Be(FiatEventOutcome.Failed);
        (await db.CountAsync(UnitReversal)).Should().Be(before);
    }

    [CoexistenceFact]
    public async Task A_failed_stripe_refetch_is_a_retry_and_records_nothing()
    {
        var stripe = new FakeStripeHandler();
        var (paymentIntent, charge) = await SettleAsync(stripe, "goods");
        await SeedGoodsPaymentAsync(paymentIntent, charge);
        await RefundAsync(stripe, paymentIntent);
        stripe.InjectFault(HttpMethod.Get, "/v1/charges", FakeStripeFault.ServerErrorBeforeApply);
        var before = await db.CountAsync(UnitReversal);

        var outcome = await Handler(stripe, Goods()).ApplyAsync(Context(FiatReversalEventTypes.ChargeRefunded, paymentIntent, charge));

        outcome.Should().Be(FiatEventOutcome.Failed);
        (await db.CountAsync(UnitReversal)).Should().Be(before);
    }

    // ---- the commerce side of the question ----

    [CoexistenceFact]
    public async Task Ownership_follows_commerce_rows_by_payment_intent_charge_claim_and_refund_within_one_environment()
    {
        var (paymentIntent, charge, claimIntent, refund) = ("pi_" + NewId(), "ch_" + NewId(), "pi_" + NewId(), "re_" + NewId());
        await SeedGoodsPaymentAsync(paymentIntent, charge);
        await SeedClaimAsync(claimIntent);
        await SeedRefundAsync(refund);
        var ownership = new CommerceStripeObjectOwnership(db.Executor);

        foreach (var owned in new[] { paymentIntent, charge, claimIntent, refund })
            (await ownership.IsGoodsOwnedAsync("test", [owned])).Result.Should().BeTrue(owned);
        (await ownership.IsGoodsOwnedAsync("test", ["pi_" + NewId(), null, " "])).Result.Should().BeFalse();
        (await ownership.IsGoodsOwnedAsync("live", [paymentIntent])).Result.Should().BeFalse("a test-mode row owns nothing in live");
        (await ownership.IsGoodsOwnedAsync("test", [])).Result.Should().BeFalse();
    }

    [CoexistenceFact]
    public async Task A_foreign_object_is_counted_in_quarantine_and_never_adopted_into_commerce_or_the_unit_rail()
    {
        var recorder = new CommerceForeignObjectRecorder(db.Executor);
        var (account, stripeId) = ("acct_" + NewId(), "ch_" + NewId());
        var before = (await db.CountAsync(Payment), await db.CountAsync("commerce_refund"), await db.CountAsync(UnitReversal));

        var first = await recorder.RecordAsync("test", account, "charge", stripeId, new Dictionary<string, string> { ["azoa_rail"] = "goods" });
        var second = await recorder.RecordAsync("test", account, "charge", stripeId);
        var other = await recorder.RecordAsync("test", account, "charge", "ch_" + NewId());

        (first.Result, second.Result, other.Result).Should().Be((1L, 2L, 1L));
        var row = await db.RunAsync($"SELECT count, hints FROM stripe_foreign_object WHERE stripe_id = '{stripeId}'");
        row.Result.GetArrayLength().Should().Be(1);
        row.Result[0].GetProperty("hints").GetProperty("azoa_rail").GetString().Should().Be("goods", "the first sighting's hints are kept");
        (await db.CountAsync(Payment), await db.CountAsync("commerce_refund"), await db.CountAsync(UnitReversal)).Should().Be(before);
    }

    // ---- harness ----

    private IStripeObjectOwnership Goods() => new CommerceStripeObjectOwnership(db.Executor);

    private FiatReversalEventHandler Handler(FakeStripeHandler stripe, IStripeObjectOwnership? ownership)
    {
        var fiat = new FiatOptions
        {
            Enabled = true, Environment = RailEnvironmentNames.Test,
            Test = { IsEnabled = true, SecretKey = FakeStripeHandler.SecretKey, WebhookSecret = "whsec_x" },
        };
        fiat.Checkout.Currency = "usd";
        var facts = new StripeReversalFactSource(stripe.HttpClientFactory, NullLogger<StripeReversalFactSource>.Instance);
        var sagas = new Mock<ISagaCoordinator>();
        return new FiatReversalEventHandler(
            fiat, new ReversalOptions(), facts, new SurrealFiatReversalLedger(db.Executor), new SurrealOnRampLotLookup(db.Executor),
            sagas.Object, NullLogger<FiatReversalEventHandler>.Instance, goodsOwnership: ownership);
    }

    private static FiatEventContext Context(string eventType, string paymentIntent, string charge) => new(
        new FiatEvent { Id = NewId(), Provider = FiatRailIds.StripeProviderKey, ProviderEventId = "evt_" + NewId(), EventType = eventType },
        eventType, CheckoutSessionId: null, PaymentIntentId: paymentIntent, ChargeId: charge,
        IntentId: null, SubjectUserId: null, RailEnvironment.Test);

    private static async Task<(string PaymentIntent, string Charge)> SettleAsync(FakeStripeHandler stripe, string? rail, string? brand = null)
    {
        using var client = stripe.CreateClient();
        var form = new List<(string, string)> { ("amount", "1000"), ("currency", "usd"), ("confirm", "true") };
        if (rail is not null) form.Add(("metadata[azoa_rail]", rail));
        if (brand is not null) form.Add(("metadata[eb_brand]", brand));
        var (_, body) = await client.PostFormAsync("/v1/payment_intents", null, form.ToArray());
        return (body.GetProperty("id").GetString()!, body.GetProperty("latest_charge").GetString()!);
    }

    private static async Task RefundAsync(FakeStripeHandler stripe, string paymentIntent)
    {
        using var client = stripe.CreateClient();
        await client.PostFormAsync("/v1/refunds", null, ("payment_intent", paymentIntent));
    }

    private async Task SeedGoodsPaymentAsync(string paymentIntent, string? chargeId) =>
        (await db.CreateAsync(Payment, NewId(),
            $"{{ order_id: type::record('commerce_order', '{NewId()}'), sub_product_id: 'sp', environment: 'test', "
            + $"binding_id: type::record('commerce_credential_binding', '{NewId()}'), stripe_account_id: 'acct_node', "
            + $"stripe_payment_intent_id: '{paymentIntent}', {(chargeId is null ? string.Empty : $"stripe_charge_id: '{chargeId}', ")}"
            + "amount_minor: 1000, fee_minor: 0, created_at: time::now() }")).Should().BeTrue();

    private async Task SeedClaimAsync(string paymentIntent) =>
        (await db.CreateAsync("commerce_payment_claim", NewId(),
            $"{{ order_id: type::record('commerce_order', '{NewId()}'), sub_product_id: 'sp', environment: 'test', "
            + $"binding_id: type::record('commerce_credential_binding', '{NewId()}'), stripe_account_id: 'acct_node', creation_token: 't', "
            + $"stripe_payment_intent_id: '{paymentIntent}', created_at: time::now() }}")).Should().BeTrue();

    private async Task SeedRefundAsync(string refundId) =>
        (await db.CreateAsync("commerce_refund", NewId(),
            $"{{ order_id: type::record('commerce_order', '{NewId()}'), payment_id: type::record('{Payment}', '{NewId()}'), sub_product_id: 'sp', "
            + $"environment: 'test', binding_id: type::record('commerce_credential_binding', '{NewId()}'), stripe_account_id: 'acct_node', "
            + $"request_key: 'k{NewId()}', creation_token: 't', amount_minor: 100, stripe_refund_id: '{refundId}', created_at: time::now() }}")).Should().BeTrue();

    private async Task<string> CommerceDumpAsync() =>
        await db.DumpAsync(Payment) + await db.DumpAsync("commerce_refund") + await db.DumpAsync("commerce_payment_claim")
        + await db.DumpAsync("stripe_foreign_object");
}
