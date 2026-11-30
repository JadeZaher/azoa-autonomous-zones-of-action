// SPDX-License-Identifier: UNLICENSED
// Money columns refuse negatives and absurd sizes; waiting and reversal states exist in the schema.

using FluentAssertions;
using static AZOA.WebAPI.Tests.Commerce.Persistence.CommerceSurrealFixture;

namespace AZOA.WebAPI.Tests.Commerce.Persistence;

public sealed class CommerceMoneyAndStateTests(CommerceSurrealFixture db) : IClassFixture<CommerceSurrealFixture>
{
    private static string Payment(long amount, long fee) =>
        $"{{ order_id: type::record('commerce_order', 'o'), sub_product_id: 's', environment: 'test', binding_id: type::record('commerce_credential_binding', 'b'), stripe_account_id: 'acct', stripe_payment_intent_id: 'pi_{NewId()}', amount_minor: {amount}, fee_minor: {fee}, created_at: time::now() }}";

    [RealSurrealFact]
    public async Task Unsigned_money_columns_refuse_negative_and_oversized_amounts_but_signed_events_take_debits()
    {
        (await db.CreateAsync("commerce_payment", NewId(), Payment(1000, 30))).Should().BeTrue();
        (await db.CreateAsync("commerce_payment", NewId(), Payment(-1, 0))).Should().BeFalse();
        (await db.CreateAsync("commerce_payment", NewId(), Payment(1000, -30))).Should().BeFalse();
        (await db.CreateAsync("commerce_payment", NewId(), Payment(100_000_000_001, 0))).Should().BeFalse();
        (await db.CreateAsync("account_send_slot", NewId(), "{ environment: 'test', stripe_account_id: 'acct_neg', reserved_minor: -5 }")).Should().BeFalse();

        string Funds(long amount, string kind, int sequence) =>
            $"{{ sub_product_id: 'neg', environment: 'test', binding_id: type::record('commerce_credential_binding', 'b'), sequence: {sequence}, kind: '{kind}', amount_minor: {amount}, stripe_ref: 'r{sequence}', hash: 'h', created_at: time::now() }}";
        (await db.CreateAsync("tenant_funds_event", NewId(), Funds(-250, "refund", 1))).Should().BeTrue();
        (await db.CreateAsync("tenant_funds_event", NewId(), Funds(-250, "not_a_kind", 2))).Should().BeFalse();
    }

    [RealSurrealFact]
    public async Task Refund_waits_for_credentials_and_a_refused_reversal_has_its_own_ledger_kind()
    {
        string Refund(string status) =>
            $"{{ order_id: type::record('commerce_order', 'o'), payment_id: type::record('commerce_payment', 'p'), sub_product_id: 's', environment: 'test', binding_id: type::record('commerce_credential_binding', 'b'), stripe_account_id: 'acct', request_key: '{NewId()}', creation_token: 't', amount_minor: 100, status: '{status}', created_at: time::now() }}";
        (await db.CreateAsync("commerce_refund", NewId(), Refund("awaiting_credentials"))).Should().BeTrue();
        (await db.CreateAsync("commerce_refund", NewId(), Refund("awaiting_funds"))).Should().BeTrue();
        (await db.CreateAsync("commerce_refund", NewId(), Refund("resumed_somehow"))).Should().BeFalse();

        string Funds(string kind, int sequence) =>
            $"{{ sub_product_id: 'kinds', environment: 'test', binding_id: type::record('commerce_credential_binding', 'b'), sequence: {sequence}, kind: '{kind}', amount_minor: -10, stripe_ref: 'k{sequence}', hash: 'h', created_at: time::now() }}";
        (await db.CreateAsync("tenant_funds_event", NewId(), Funds("reversal_shortfall", 1))).Should().BeTrue();
        (await db.CreateAsync("tenant_funds_event", NewId(), Funds("connect_collection", 2))).Should().BeTrue();
    }

    [RealSurrealFact]
    public async Task Instruction_states_follow_the_glitxz_machine_and_parts_stay_inside_the_size_limits()
    {
        string Instruction(string status) =>
            $"{{ part_id: type::record('payout_batch_part', 'p'), payee_id: type::record('commerce_payee', '{NewId()}'), sub_product_id: 's', environment: 'test', binding_id: type::record('commerce_credential_binding', 'b'), stripe_account_id: 'acct', amount_minor: 5, creation_token: 't', status: '{status}', created_at: time::now() }}";
        foreach (var state in new[] { "pending", "sending", "paid", "failed", "voided" })
            (await db.CreateAsync("payout_instruction", NewId(), Instruction(state))).Should().BeTrue(state);
        (await db.CreateAsync("payout_instruction", NewId(), Instruction("ambiguous"))).Should().BeFalse();

        var batch = NewId();
        string BatchPart(int lines, int bytes) =>
            $"{{ batch_id: type::record('payout_batch', '{batch}'), part_no: {Random.Shared.Next(1, int.MaxValue)}, line_count: {lines}, detail_bytes: {bytes}, created_at: time::now() }}";
        (await db.CreateAsync("payout_batch_part", NewId(), BatchPart(50, 65_536))).Should().BeTrue();
        (await db.CreateAsync("payout_batch_part", NewId(), BatchPart(51, 100))).Should().BeFalse();
        (await db.CreateAsync("payout_batch_part", NewId(), BatchPart(10, 65_537))).Should().BeFalse();
    }
}
