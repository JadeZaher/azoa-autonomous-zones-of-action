// SPDX-License-Identifier: UNLICENSED
// Each uniqueness rule is enforced by the database: the conflicting second row is refused, the first is untouched,
// and a row differing in the key part is accepted. See AGENTS.md in this directory.

using FluentAssertions;
using static AZOA.WebAPI.Tests.Commerce.Persistence.CommerceSurrealFixture;

namespace AZOA.WebAPI.Tests.Commerce.Persistence;

public sealed class CommerceUniquenessTests(CommerceSurrealFixture db) : IClassFixture<CommerceSurrealFixture>
{
    private const string Binding = "commerce_credential_binding";
    private const string Account = "commerce_connected_account";
    private const string Payee = "commerce_payee";

    private static string BindingRow(string sub, string environment, string mode, string stripeAccount, string state) =>
        $"{{ sub_product_id: '{sub}', environment: '{environment}', mode: '{mode}', stripe_account_id: '{stripeAccount}', state: '{state}', hash: 'h', created_at: time::now(), updated_at: time::now() }}";

    private static string AccountRow(string environment, string platform, string stripeAccount, string subject) =>
        $"{{ environment: '{environment}', platform_account_id: '{platform}', stripe_account_id: '{stripeAccount}', subject: '{subject}', created_at: time::now() }}";

    private static string PayeeRow(string sub, string binding, string subject, string kind, string? account = null) =>
        $"{{ sub_product_id: '{sub}', environment: 'test', binding_id: type::record('{Binding}', '{binding}'), subject: '{subject}', kind: '{kind}', " +
        (account is null ? "" : $"connected_account_id: type::record('{Account}', '{account}'), ") + "created_at: time::now() }";

    [RealSurrealFact]
    public async Task One_active_binding_per_sub_product_and_environment_even_when_a_second_is_activated_later()
    {
        var sub = NewId();
        var (first, second, third, otherEnvironment, pending) = (NewId(), NewId(), NewId(), NewId(), NewId());
        (await db.CreateAsync(Binding, first, BindingRow(sub, "test", "broker", "acct_node", "active"))).Should().BeTrue();
        var before = await db.RowAsync(Binding, first);

        (await db.CreateAsync(Binding, second, BindingRow(sub, "test", "broker", "acct_node", "active"))).Should().BeFalse();
        (await db.CreateAsync(Binding, otherEnvironment, BindingRow(sub, "live", "broker", "acct_node", "active"))).Should().BeTrue();
        (await db.CreateAsync(Binding, third, BindingRow(sub, "test", "broker", "acct_node", "draining"))).Should().BeTrue();

        // Activating a second binding in place is refused too: the key is computed by the database from state.
        (await db.CreateAsync(Binding, pending, BindingRow(sub, "test", "broker", "acct_node", "pending_verification"))).Should().BeTrue();
        (await db.RunAsync($"UPDATE type::record('{Binding}', '{pending}') SET state = 'active'")).Accepted.Should().BeFalse();

        (await db.RowAsync(Binding, first)).Should().Be(before);
        (await db.CountAsync(Binding, $"sub_product_id = '{sub}' AND environment = 'test' AND state = 'active'")).Should().Be(1);
    }

    [RealSurrealFact]
    public async Task One_non_revoked_own_keys_binding_per_stripe_account_and_a_revoked_one_frees_it()
    {
        var account = "acct_" + NewId();
        var (first, otherSubProduct, otherEnvironment, afterRevoke) = (NewId(), NewId(), NewId(), NewId());
        (await db.CreateAsync(Binding, first, BindingRow(NewId(), "test", "own_keys", account, "pending_verification"))).Should().BeTrue();
        var before = await db.RowAsync(Binding, first);

        (await db.CreateAsync(Binding, otherSubProduct, BindingRow(NewId(), "test", "own_keys", account, "draining"))).Should().BeFalse();
        (await db.CreateAsync(Binding, otherEnvironment, BindingRow(NewId(), "live", "own_keys", account, "pending_verification"))).Should().BeTrue();
        (await db.RowAsync(Binding, first)).Should().Be(before);

        (await db.RunAsync($"UPDATE type::record('{Binding}', '{first}') SET state = 'revoked'")).Accepted.Should().BeTrue();
        (await db.CreateAsync(Binding, afterRevoke, BindingRow(NewId(), "test", "own_keys", account, "pending_verification"))).Should().BeTrue();
    }

    [RealSurrealFact]
    public async Task Broker_bindings_may_share_the_broker_account_across_sub_products()
    {
        var account = "acct_" + NewId();
        (await db.CreateAsync(Binding, NewId(), BindingRow(NewId(), "test", "broker", account, "active"))).Should().BeTrue();
        (await db.CreateAsync(Binding, NewId(), BindingRow(NewId(), "test", "broker", account, "active"))).Should().BeTrue();
    }

    [RealSurrealFact]
    public async Task One_connected_account_per_stripe_id_and_per_subject_on_a_platform_account()
    {
        var (platform, subject, first) = ("plat_" + NewId(), "subj_" + NewId(), NewId());
        (await db.CreateAsync(Account, first, AccountRow("test", platform, "acct_a", subject))).Should().BeTrue();
        var before = await db.RowAsync(Account, first);

        (await db.CreateAsync(Account, NewId(), AccountRow("test", platform, "acct_a", "subj_" + NewId()))).Should().BeFalse();
        (await db.CreateAsync(Account, NewId(), AccountRow("test", platform, "acct_b", subject))).Should().BeFalse();
        (await db.CreateAsync(Account, NewId(), AccountRow("test", "plat_" + NewId(), "acct_b", subject))).Should().BeTrue();
        (await db.CreateAsync(Account, NewId(), AccountRow("live", platform, "acct_a", subject))).Should().BeTrue();

        (await db.RowAsync(Account, first)).Should().Be(before);
    }

    [RealSurrealFact]
    public async Task One_payee_per_binding_subject_and_kind()
    {
        var (sub, binding, subject, first) = (NewId(), NewId(), "subj_" + NewId(), NewId());
        (await db.CreateAsync(Payee, first, PayeeRow(sub, binding, subject, "seller"))).Should().BeTrue();
        var before = await db.RowAsync(Payee, first);

        (await db.CreateAsync(Payee, NewId(), PayeeRow(sub, binding, subject, "seller"))).Should().BeFalse();
        (await db.CreateAsync(Payee, NewId(), PayeeRow(sub, binding, subject, "affiliate"))).Should().BeTrue();
        (await db.CreateAsync(Payee, NewId(), PayeeRow(sub, NewId(), subject, "seller"))).Should().BeTrue();
        (await db.CreateAsync(Payee, NewId(), PayeeRow(sub, binding, "subj_" + NewId(), "seller"))).Should().BeTrue();

        (await db.RowAsync(Payee, first)).Should().Be(before);
    }

    [RealSurrealFact]
    public async Task One_payee_of_a_kind_per_connected_account_in_a_sub_product()
    {
        var (sub, account) = (NewId(), NewId());
        (await db.CreateAsync(Payee, NewId(), PayeeRow(sub, NewId(), "subj_" + NewId(), "seller", account))).Should().BeTrue();

        (await db.CreateAsync(Payee, NewId(), PayeeRow(sub, NewId(), "subj_" + NewId(), "seller", account))).Should().BeFalse();
        (await db.CreateAsync(Payee, NewId(), PayeeRow(sub, NewId(), "subj_" + NewId(), "affiliate", account))).Should().BeTrue();
        (await db.CreateAsync(Payee, NewId(), PayeeRow(NewId(), NewId(), "subj_" + NewId(), "seller", account))).Should().BeTrue();
    }

    [RealSurrealFact]
    public async Task A_new_payee_is_invited_and_only_known_statuses_are_stored()
    {
        var id = NewId();
        (await db.CreateAsync(Payee, id, PayeeRow(NewId(), NewId(), "subj_" + NewId(), "seller"))).Should().BeTrue();
        (await db.RunAsync($"RETURN (SELECT VALUE status FROM type::record('{Payee}', '{id}'))[0]")).Result.GetString().Should().Be("invited");

        (await db.RunAsync($"UPDATE type::record('{Payee}', '{id}') SET status = 'paid_out'")).Accepted.Should().BeFalse();
        (await db.RunAsync($"UPDATE type::record('{Payee}', '{id}') SET status = 'active', accepted_at = time::now()")).Accepted.Should().BeTrue();
    }

    [RealSurrealFact]
    public async Task Duplicate_webhook_delivery_is_refused_per_account_and_event()
    {
        var (eventId, first) = ("evt_" + NewId(), NewId());
        string Row(string account) => $"{{ environment: 'test', stripe_account_id: '{account}', stripe_event_id: '{eventId}', event_type: 'charge.refunded', received_at: time::now() }}";
        (await db.CreateAsync("commerce_webhook_event", first, Row("acct_a"))).Should().BeTrue();
        var before = await db.RowAsync("commerce_webhook_event", first);

        (await db.CreateAsync("commerce_webhook_event", NewId(), Row("acct_a"))).Should().BeFalse();
        (await db.CreateAsync("commerce_webhook_event", NewId(), Row("acct_b"))).Should().BeTrue();
        (await db.RowAsync("commerce_webhook_event", first)).Should().Be(before);
    }

    [RealSurrealFact]
    public async Task Funds_events_are_unique_per_kind_and_stripe_reference_and_chain_position()
    {
        var (sub, first) = (NewId(), NewId());
        string Row(string kind, string reference, int sequence) =>
            $"{{ sub_product_id: '{sub}', environment: 'test', binding_id: type::record('{Binding}', 'b'), sequence: {sequence}, kind: '{kind}', amount_minor: 100, stripe_ref: '{reference}', hash: 'h', created_at: time::now() }}";
        (await db.CreateAsync("tenant_funds_event", first, Row("processor_fee", "txn_1", 1))).Should().BeTrue();
        var before = await db.RowAsync("tenant_funds_event", first);

        (await db.CreateAsync("tenant_funds_event", NewId(), Row("processor_fee", "txn_1", 2))).Should().BeFalse();
        (await db.CreateAsync("tenant_funds_event", NewId(), Row("refund", "txn_1", 1))).Should().BeFalse();
        (await db.CreateAsync("tenant_funds_event", NewId(), Row("refund", "txn_1", 2))).Should().BeTrue();
        (await db.RowAsync("tenant_funds_event", first)).Should().Be(before);
    }

    [RealSurrealFact]
    public async Task Order_request_key_and_ledger_idempotency_key_replays_are_refused()
    {
        var sub = NewId();
        string Order(string key) =>
            $"{{ sub_product_id: '{sub}', environment: 'test', binding_id: type::record('{Binding}', 'b'), request_key: '{key}', request_hash: 'h', policy_version: 1, total_minor: 500, created_at: time::now() }}";
        (await db.CreateAsync("commerce_order", NewId(), Order("k1"))).Should().BeTrue();
        (await db.CreateAsync("commerce_order", NewId(), Order("k1"))).Should().BeFalse();
        (await db.CreateAsync("commerce_order", NewId(), Order("k2"))).Should().BeTrue();

        string Event(string key, int sequence) =>
            $"{{ sub_product_id: '{sub}', environment: 'test', binding_id: type::record('{Binding}', 'b'), sequence: {sequence}, kind: 'accrued', amount_minor: 10, idempotency_key: '{key}', hash: 'h', created_at: time::now() }}";
        (await db.CreateAsync("commerce_ledger_event", NewId(), Event("i1", 1))).Should().BeTrue();
        (await db.CreateAsync("commerce_ledger_event", NewId(), Event("i1", 2))).Should().BeFalse();
        (await db.CreateAsync("commerce_ledger_event", NewId(), Event("i2", 1))).Should().BeFalse();
    }

    [RealSurrealFact]
    public async Task One_send_slot_per_stripe_account_and_one_foreign_object_per_stripe_id()
    {
        var account = "acct_" + NewId();
        string Slot(string environment) => $"{{ environment: '{environment}', stripe_account_id: '{account}', reserved_minor: 0 }}";
        (await db.CreateAsync("account_send_slot", NewId(), Slot("test"))).Should().BeTrue();
        (await db.CreateAsync("account_send_slot", NewId(), Slot("test"))).Should().BeFalse();
        (await db.CreateAsync("account_send_slot", NewId(), Slot("live"))).Should().BeTrue();

        string Foreign(string stripeId) => $"{{ environment: 'test', stripe_account_id: '{account}', object_type: 'charge', stripe_id: '{stripeId}', first_seen: time::now() }}";
        (await db.CreateAsync("stripe_foreign_object", NewId(), Foreign("ch_1"))).Should().BeTrue();
        (await db.CreateAsync("stripe_foreign_object", NewId(), Foreign("ch_1"))).Should().BeFalse();
        (await db.CreateAsync("stripe_foreign_object", NewId(), Foreign("ch_2"))).Should().BeTrue();
    }
}
