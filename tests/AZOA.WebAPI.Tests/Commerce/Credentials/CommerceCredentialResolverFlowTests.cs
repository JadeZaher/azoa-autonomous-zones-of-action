// SPDX-License-Identifier: UNLICENSED
// Flow tests through ICommerceCredentialResolver with real SurrealDB rows and the fake Stripe; see AGENTS.md in this directory.

using System.Text.Json;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Tests.Commerce.Persistence;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static AZOA.WebAPI.Tests.Commerce.Credentials.CredentialSeamHarness;

namespace AZOA.WebAPI.Tests.Commerce.Credentials;

public sealed class CommerceCredentialResolverFlowTests(CredentialSeamHarness seam) : IClassFixture<CredentialSeamHarness>
{
    private static string Sub() => "sp_" + Guid.NewGuid().ToString("N")[..10];

    private static CommerceBindingRow Row(string key, string sub, string environment = "test") => new("commerce_credential_binding:" + key, sub, environment);

    private static CommerceParentRow Order(string key) => new("commerce_order", key);

    private static ICommerceCredentialResolver ResolverOf(ServiceProvider services) =>
        services.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>();

    private static CommerceStripeContext Resolved(CommerceCredentialResolution resolution)
    {
        resolution.Refusal.Should().BeNull();
        return resolution.Context!;
    }

    private static void RefusedWith(CommerceCredentialResolution resolution, CommerceCredentialRefusalCode code)
    {
        resolution.Context.Should().BeNull();
        resolution.Refusal!.Code.Should().Be(code);
        resolution.ToString().Should().NotContain("SENTINEL", "a refusal never carries key material");
    }

    [RealSurrealFact]
    public async Task A_second_binding_of_another_sub_product_resolves_through_the_same_seam_with_its_own_key_and_account()
    {
        var aevani = Sub();
        var partner = Sub();
        await seam.AddBindingAsync(aevani, "broker", BrokerAccount, "active");
        var partnerBinding = await seam.AddBindingAsync(partner, "own_keys", PartnerAccount, "active");
        seam.OwnKeys.KeyByBinding[partnerBinding] = PartnerKey;
        await using var services = seam.Services();
        var resolver = ResolverOf(services);

        var broker = Resolved(await resolver.ResolveForNewWorkAsync(aevani, "test"));
        var second = Resolved(await resolver.ResolveForNewWorkAsync(partner, "test"));
        var node = Resolved(await resolver.ResolveNodeAsync("test", CommerceNodeCommand.BalanceCheck));

        (broker.StripeAccountId, broker.Mode, broker.GatewayCredentials().SecretKey).Should().Be((BrokerAccount, "broker", BrokerKey));
        (second.StripeAccountId, second.Mode, second.GatewayCredentials().SecretKey).Should().Be((PartnerAccount, "own_keys", PartnerKey));
        second.BindingId.Should().Be("commerce_credential_binding:" + partnerBinding);
        (node.BindingId, node.StripeAccountId).Should().Be((CommerceStripeContext.NodeBindingId, BrokerAccount));

        // The real gateway, driven with the second context, sends the second account's key.
        var gateway = new StripeGateway(seam.Stripe, NullLogger<StripeGateway>.Instance);
        await gateway.ListRefundsForPaymentAsync(second.GatewayCredentials(), "pi_partner_two");
        seam.Stripe.Requests.Last().Should().Be(("/v1/refunds", PartnerKey));
        second.CheckResponseAccount(PartnerAccount).Should().BeNull();
        second.CheckResponseAccount(BrokerAccount)!.Code.Should().Be(CommerceCredentialRefusalCode.AccountMismatch);
    }

    [RealSurrealFact]
    public async Task A_key_owned_by_another_account_is_refused_not_warned()
    {
        var sub = Sub();
        var binding = await seam.AddBindingAsync(sub, "own_keys", "acct_not_the_key_owner", "active");
        seam.OwnKeys.KeyByBinding[binding] = PartnerKey;
        await using var services = seam.Services();
        RefusedWith(await ResolverOf(services).ResolveForRowAsync(Row(binding, sub)), CommerceCredentialRefusalCode.AccountMismatch);

        var brokerSub = Sub();
        await seam.AddBindingAsync(brokerSub, "broker", "acct_configured_pin", "active");
        await using var misPinned = seam.Services(new Dictionary<string, string?> { ["Commerce:Stripe:test:BrokerAccountId"] = "acct_configured_pin" });
        var brokerResolver = ResolverOf(misPinned);
        RefusedWith(await brokerResolver.ResolveForNewWorkAsync(brokerSub, "test"), CommerceCredentialRefusalCode.AccountMismatch);
        RefusedWith(await brokerResolver.ResolveNodeAsync("test", CommerceNodeCommand.EventsReconciliation), CommerceCredentialRefusalCode.AccountMismatch);
    }

    [RealSurrealFact]
    public async Task A_draining_binding_refuses_new_sales_but_resolves_a_refund_on_an_order_it_carries()
    {
        var sub = Sub();
        var draining = await seam.AddBindingAsync(sub, "broker", BrokerAccount, "draining");
        var successor = await seam.AddBindingAsync(sub, "broker", BrokerAccount, "pending_verification");
        var oldOrder = await seam.AddOrderAsync(draining, sub);
        await using var services = seam.Services();
        var resolver = ResolverOf(services);
        var tail = Row(draining, sub);

        RefusedWith(await resolver.ResolveForNewWorkAsync(sub, "test"), CommerceCredentialRefusalCode.BindingNotFound);
        RefusedWith(await resolver.ResolveForRowAsync(tail), CommerceCredentialRefusalCode.BindingNotActive);
        Resolved(await resolver.ResolveForTailAsync(tail, Order(oldOrder), CommerceTailKind.Refund))
            .BindingId.Should().Be("commerce_credential_binding:" + draining);
        Resolved(await resolver.ResolveForTailAsync(tail, Order("commerce_order:" + oldOrder), CommerceTailKind.Dispute));
        RefusedWith(await resolver.ResolveForRowAsync(Row(successor, sub)), CommerceCredentialRefusalCode.BindingNotActive);
        RefusedWith(await resolver.ResolveForRowAsync(Row(draining, "sp_someone_else")), CommerceCredentialRefusalCode.BindingMismatch);
    }

    public static TheoryData<string> TailBypasses => new() { "missing_parent", "parent_on_other_binding", "parent_of_other_sub_product", "kind_not_allowed_for_parent", "unknown_parent_table" };

    [RealSurrealTheory]
    [MemberData(nameof(TailBypasses))]
    public async Task A_tail_whose_parent_does_not_hold_up_on_re_read_is_refused(string bypass)
    {
        var sub = Sub();
        var draining = await seam.AddBindingAsync(sub, "broker", BrokerAccount, "draining");
        var other = await seam.AddBindingAsync(Sub(), "broker", BrokerAccount, "draining");
        var tail = Row(draining, sub);
        var (parent, kind, expected) = bypass switch
        {
            // The review's bypass: no real parent, the caller just names its own binding as the parent.
            "missing_parent" => (Order(draining), CommerceTailKind.Refund, CommerceCredentialRefusalCode.TailParentMissing),
            "parent_on_other_binding" => (Order(await seam.AddOrderAsync(other, sub)), CommerceTailKind.Refund, CommerceCredentialRefusalCode.TailParentMismatch),
            "parent_of_other_sub_product" => (Order(await seam.AddOrderAsync(draining, "sp_other")), CommerceTailKind.Refund, CommerceCredentialRefusalCode.TailParentMismatch),
            "kind_not_allowed_for_parent" => (Order(await seam.AddOrderAsync(draining, sub)), CommerceTailKind.TransferReversal, CommerceCredentialRefusalCode.TailKindNotAllowed),
            _ => (new CommerceParentRow("commerce_credential_binding", draining), CommerceTailKind.Refund, CommerceCredentialRefusalCode.TailKindNotAllowed),
        };
        await using var services = seam.Services();

        RefusedWith(await ResolverOf(services).ResolveForTailAsync(tail, parent, kind), expected);
    }

    [RealSurrealFact]
    public async Task Revoked_and_compromised_bindings_refuse_everything_and_compromise_parks_refunds()
    {
        var sub = Sub();
        var revoked = await seam.AddBindingAsync(sub, "broker", BrokerAccount, "revoked");
        var revokedOrder = await seam.AddOrderAsync(revoked, sub);
        var leakedSub = Sub();
        var leaked = await seam.AddBindingAsync(leakedSub, "broker", BrokerAccount, "draining", compromised: true);
        var leakedOrder = await seam.AddOrderAsync(leaked, leakedSub);
        await using var services = seam.Services();
        var resolver = ResolverOf(services);

        RefusedWith(await resolver.ResolveForRowAsync(Row(revoked, sub)), CommerceCredentialRefusalCode.BindingRevoked);
        RefusedWith(await resolver.ResolveForTailAsync(Row(revoked, sub), Order(revokedOrder), CommerceTailKind.Refund), CommerceCredentialRefusalCode.BindingRevoked);
        var parked = await resolver.ResolveForTailAsync(Row(leaked, leakedSub), Order(leakedOrder), CommerceTailKind.Refund);
        RefusedWith(parked, CommerceCredentialRefusalCode.KeyCompromised);
        parked.Refusal!.AwaitsCredentials.Should().BeTrue("a refund on a compromised key parks in awaiting_credentials");
    }

    [RealSurrealFact]
    public async Task Pins_follow_the_mode_key_refs_are_confined_and_own_keys_is_refused_until_its_key_store_exists()
    {
        var brokerElsewhere = Sub();
        var ownOnBroker = Sub();
        var ownWithoutStore = Sub();
        var redirected = Sub();
        var b1 = await seam.AddBindingAsync(brokerElsewhere, "broker", PartnerAccount, "active");
        var b2 = await seam.AddBindingAsync(ownOnBroker, "own_keys", BrokerAccount, "active");
        var b3 = await seam.AddBindingAsync(ownWithoutStore, "own_keys", "acct_partner_three", "active");
        var b4 = await seam.AddBindingAsync(redirected, "broker", BrokerAccount, "active", keyRefs: "{ money: 'Fiat:Live:SecretKey' }");
        seam.OwnKeys.KeyByBinding[b2] = BrokerKey;
        await using var services = seam.Services();
        var resolver = ResolverOf(services);

        RefusedWith(await resolver.ResolveForRowAsync(Row(b1, brokerElsewhere)), CommerceCredentialRefusalCode.BrokerPinMismatch);
        RefusedWith(await resolver.ResolveForRowAsync(Row(b2, ownOnBroker)), CommerceCredentialRefusalCode.OwnKeysPinsBrokerAccount);
        RefusedWith(await resolver.ResolveForRowAsync(Row(b4, redirected)), CommerceCredentialRefusalCode.KeyRefInvalid);

        var production = new ServiceCollection().AddLogging();
        production.AddSingleton(new CommerceStripeTestOverrides { AllowNonStripeApiBaseUrl = true });
        production.AddCommerceCredentials(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Commerce:Stripe:ApiBaseUrl"] = "https://fake-stripe.test",
            ["Commerce:Stripe:test:RestrictedKey"] = BrokerKey, ["Commerce:Stripe:test:BrokerAccountId"] = BrokerAccount,
        }).Build(), runHealthWorker: false);
        production.AddScoped(_ => seam.Executor!);
        await using var productionServices = production.BuildServiceProvider();
        RefusedWith(await ResolverOf(productionServices).ResolveForRowAsync(Row(b3, ownWithoutStore)), CommerceCredentialRefusalCode.OwnKeysUnavailable);
    }

    [RealSurrealFact]
    public async Task One_bindings_credentials_are_never_served_to_another_even_from_the_cache()
    {
        var first = Sub();
        var second = Sub();
        const string sharedKey = "rk_test_cache_SENTINEL_0004";
        seam.Stripe.AccountByKey[sharedKey] = "acct_cache_owner";
        var firstBinding = await seam.AddBindingAsync(first, "own_keys", "acct_cache_owner", "active");
        var secondBinding = await seam.AddBindingAsync(second, "own_keys", "acct_cache_other", "active");
        seam.OwnKeys.KeyByBinding[firstBinding] = sharedKey;
        seam.OwnKeys.KeyByBinding[secondBinding] = sharedKey; // same key, different pin: must not ride the first binding's check
        await using var services = seam.Services();
        var resolver = ResolverOf(services);

        Resolved(await resolver.ResolveForRowAsync(Row(firstBinding, first)));
        var probes = seam.Stripe.AccountProbes;
        Resolved(await resolver.ResolveForRowAsync(Row(firstBinding, first)));
        seam.Stripe.AccountProbes.Should().Be(probes, "the account check is cached for the same binding and key");
        RefusedWith(await resolver.ResolveForRowAsync(Row(secondBinding, second)), CommerceCredentialRefusalCode.AccountMismatch);

        seam.OwnKeys.KeyByBinding[firstBinding] = "rk_test_rotated_SENTINEL_unknown";
        RefusedWith(await resolver.ResolveForRowAsync(Row(firstBinding, first)), CommerceCredentialRefusalCode.CredentialsRejected);
    }

    [RealSurrealFact]
    public async Task A_test_key_never_resolves_for_a_live_binding()
    {
        var sub = Sub();
        var live = await seam.AddBindingAsync(sub, "own_keys", PartnerAccount, "active", environment: "live");
        seam.OwnKeys.KeyByBinding[live] = PartnerKey;
        await using var services = seam.Services(new Dictionary<string, string?> { ["Commerce:Stripe:live:BrokerAccountId"] = "acct_escherbridge_live" });
        var probes = seam.Stripe.AccountProbes;

        RefusedWith(await ResolverOf(services).ResolveForRowAsync(Row(live, sub, "live")), CommerceCredentialRefusalCode.KeyEnvironmentMismatch);
        seam.Stripe.AccountProbes.Should().Be(probes, "a wrong-environment key is refused before it is ever sent");
    }

    [RealSurrealFact]
    public async Task A_rejected_broker_key_opens_the_circuit_which_backs_off_and_closes_once_the_key_verifies_again()
    {
        var sub = Sub();
        await seam.AddBindingAsync(sub, "broker", BrokerAccount, "active");
        const string revokedKey = "rk_test_revoked_SENTINEL_0003";
        var clock = new ManualClock();
        await using var services = seam.Services(new Dictionary<string, string?> { ["Commerce:Stripe:test:RestrictedKey"] = revokedKey }, clock);
        var resolver = ResolverOf(services);
        var breaker = services.GetRequiredService<CommerceNodeKeyBreaker>();

        var rejected = await resolver.ResolveForNewWorkAsync(sub, "test");
        RefusedWith(rejected, CommerceCredentialRefusalCode.CredentialsRejected);
        rejected.Refusal!.AwaitsCredentials.Should().BeTrue();
        breaker.IsOpen("test").Should().BeTrue("Stripe rejected the broker key");

        var probes = seam.Stripe.ProbesWith(revokedKey);
        RefusedWith(await resolver.ResolveForNewWorkAsync(sub, "test"), CommerceCredentialRefusalCode.CircuitOpen);
        seam.Stripe.ProbesWith(revokedKey).Should().Be(probes, "inside the cooldown nothing is sent (no retry storm)");

        clock.Advance(TimeSpan.FromSeconds(61));
        RefusedWith(await resolver.ResolveForNewWorkAsync(sub, "test"), CommerceCredentialRefusalCode.CredentialsRejected);
        seam.Stripe.ProbesWith(revokedKey).Should().Be(probes + 1, "one recovery probe after the cooldown");
        clock.Advance(TimeSpan.FromSeconds(61));
        RefusedWith(await resolver.ResolveForNewWorkAsync(sub, "test"), CommerceCredentialRefusalCode.CircuitOpen);
        seam.Stripe.ProbesWith(revokedKey).Should().Be(probes + 1, "a still-rejected key backs off (120 s now)");
        breaker.IsOpen("test").Should().BeTrue();

        seam.Stripe.AccountByKey[revokedKey] = BrokerAccount; // access restored in the Dashboard
        clock.Advance(TimeSpan.FromSeconds(60));
        Resolved(await resolver.ResolveForNewWorkAsync(sub, "test"));
        breaker.IsOpen("test").Should().BeFalse("a passing recovery probe closes the circuit within minutes, not a day");
        seam.Stripe.AccountByKey.TryRemove(revokedKey, out _);
    }

    [RealSurrealFact]
    public async Task A_signature_burst_alerts_but_never_opens_the_money_circuit()
    {
        var sub = Sub();
        await seam.AddBindingAsync(sub, "broker", BrokerAccount, "active");
        var logs = new CapturedLogs();
        await using var services = seam.Services(logs: logs);
        var breaker = services.GetRequiredService<CommerceNodeKeyBreaker>();

        for (var attempt = 0; attempt < 50; attempt++) breaker.ReportSignatureFailure("test");

        breaker.IsOpen("test").Should().BeFalse("forged webhooks must not stop sales");
        breaker.SignatureBurstAlerts.Should().BeGreaterThan(0);
        logs.Lines.Should().Contain(line => line.Level == LogLevel.Critical && line.Message.Contains("signature-failure burst"));
        Resolved(await ResolverOf(services).ResolveForNewWorkAsync(sub, "test"));
    }

    [RealSurrealFact]
    public async Task A_partners_connected_account_refusing_a_call_does_not_stop_commerce_for_anyone_else()
    {
        var partner = Sub();
        var bystander = Sub();
        await seam.AddBindingAsync(partner, "broker", BrokerAccount, "active");
        await seam.AddBindingAsync(bystander, "broker", BrokerAccount, "active");
        await using var services = seam.Services();
        var resolver = ResolverOf(services);
        var breaker = services.GetRequiredService<CommerceNodeKeyBreaker>();
        var context = Resolved(await resolver.ResolveForNewWorkAsync(partner, "test"));

        // Transfer to a disconnected payee: Stripe answers 403 account_invalid; then a 401 the platform probe does not confirm.
        (await context.ObserveResponseAsync(403, "account_invalid", null))!.Code.Should().Be(CommerceCredentialRefusalCode.ConnectedAccountRejected);
        (await context.ObserveResponseAsync(401, null, null))!.Code.Should().Be(CommerceCredentialRefusalCode.ConnectedAccountRejected);

        breaker.IsOpen("test").Should().BeFalse("the platform key still verifies");
        Resolved(await resolver.ResolveForNewWorkAsync(bystander, "test"));
        (await context.ObserveResponseAsync(200, null, BrokerAccount)).Should().BeNull();
        (await context.ObserveResponseAsync(200, null, "acct_someone_else"))!.Code.Should().Be(CommerceCredentialRefusalCode.AccountMismatch);
    }

    [RealSurrealFact]
    public async Task A_missing_permission_classified_by_status_and_code_refuses_without_opening_the_circuit()
    {
        var sub = Sub();
        await seam.AddBindingAsync(sub, "broker", BrokerAccount, "active");
        await using var services = seam.Services();
        var context = Resolved(await ResolverOf(services).ResolveForNewWorkAsync(sub, "test"));
        var probes = seam.Stripe.AccountProbes;

        (await context.ObserveResponseAsync(403, null, null))!.Code.Should().Be(CommerceCredentialRefusalCode.KeyLacksPermission);
        (await context.ObserveResponseAsync(403, "some_other_code", null))!.Code.Should().Be(CommerceCredentialRefusalCode.KeyLacksPermission);

        services.GetRequiredService<CommerceNodeKeyBreaker>().IsOpen("test").Should().BeFalse();
        seam.Stripe.AccountProbes.Should().Be(probes, "a permission error is not a key question");
    }

    [RealSurrealFact]
    public async Task An_observed_401_opens_the_circuit_only_when_the_platform_probe_is_rejected_too()
    {
        var sub = Sub();
        await seam.AddBindingAsync(sub, "broker", BrokerAccount, "active");
        const string revokable = "rk_test_revokable_SENTINEL_0007";
        seam.Stripe.AccountByKey[revokable] = BrokerAccount;
        await using var services = seam.Services(new Dictionary<string, string?> { ["Commerce:Stripe:test:RestrictedKey"] = revokable });
        var resolver = ResolverOf(services);
        var context = Resolved(await resolver.ResolveForNewWorkAsync(sub, "test"));

        seam.Stripe.AccountByKey.TryRemove(revokable, out _); // the key is revoked in the Dashboard
        (await context.ObserveResponseAsync(401, null, null))!.Code.Should().Be(CommerceCredentialRefusalCode.CredentialsRejected);

        services.GetRequiredService<CommerceNodeKeyBreaker>().IsOpen("test").Should().BeTrue();
        RefusedWith(await resolver.ResolveForNewWorkAsync(sub, "test"), CommerceCredentialRefusalCode.CircuitOpen);
    }

    [RealSurrealFact]
    public async Task Many_concurrent_observed_401s_send_exactly_one_platform_probe()
    {
        var sub = Sub();
        await seam.AddBindingAsync(sub, "broker", BrokerAccount, "active");
        const string busyKey = "rk_test_busy_SENTINEL_0008";
        seam.Stripe.AccountByKey[busyKey] = BrokerAccount;
        await using var services = seam.Services(new Dictionary<string, string?> { ["Commerce:Stripe:test:RestrictedKey"] = busyKey });
        var context = Resolved(await ResolverOf(services).ResolveForNewWorkAsync(sub, "test"));
        var probes = seam.Stripe.ProbesWith(busyKey);
        seam.Stripe.ProbeDelay = TimeSpan.FromMilliseconds(200);

        var refusals = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() => context.ObserveResponseAsync(401, null, null))));
        seam.Stripe.ProbeDelay = TimeSpan.Zero;

        seam.Stripe.ProbesWith(busyKey).Should().Be(probes + 1, "observed errors cannot be used to hammer Stripe");
        refusals.Should().OnlyContain(refusal => refusal!.Code == CommerceCredentialRefusalCode.ConnectedAccountRejected);
    }

    [RealSurrealFact]
    public async Task A_context_permits_only_the_operations_of_its_purpose()
    {
        var sub = Sub();
        var draining = await seam.AddBindingAsync(sub, "broker", BrokerAccount, "draining");
        var order = await seam.AddOrderAsync(draining, sub);
        var activeSub = Sub();
        await seam.AddBindingAsync(activeSub, "broker", BrokerAccount, "active");
        await using var services = seam.Services();
        var resolver = ResolverOf(services);

        var refund = Resolved(await resolver.ResolveForTailAsync(Row(draining, sub), Order(order), CommerceTailKind.Refund));
        (refund.Purpose, refund.TailKind, refund.Parent).Should().Be((CommerceCredentialPurpose.Tail, CommerceTailKind.Refund, Order(order)));
        refund.Permits(CommerceStripeOperation.CreateRefund).Should().BeTrue();
        refund.Permits(CommerceStripeOperation.CreateCheckoutSession).Should().BeFalse("a refund context must not open a sale");
        refund.Permits(CommerceStripeOperation.CreateTransfer).Should().BeFalse();

        var sale = Resolved(await resolver.ResolveForNewWorkAsync(activeSub, "test"));
        sale.Permits(CommerceStripeOperation.CreateCheckoutSession).Should().BeTrue();
        sale.Permits(CommerceStripeOperation.CreateRefund).Should().BeFalse();
    }

    [Fact]
    public void The_public_resolver_offers_no_way_to_force_a_probe()
    {
        Enum.GetNames<CommerceNodeCommand>().Should().NotContain("KeyHealthProbe");
        typeof(ICommerceCredentialResolver).GetMethods()
            .SelectMany(method => method.GetParameters())
            .Should().NotContain(parameter => parameter.ParameterType == typeof(bool), "no public flag may bypass the cache or the circuit");
        typeof(CommerceCredentialResolver).GetMethod("ResolveNodeForHealthProbeAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!.IsAssembly.Should().BeTrue();
    }

    [RealSurrealFact]
    public async Task A_key_without_account_read_is_refused_for_that_reason_and_does_not_open_the_circuit()
    {
        var sub = Sub();
        await seam.AddBindingAsync(sub, "broker", BrokerAccount, "active");
        const string narrowKey = "rk_test_narrow_SENTINEL_0005";
        seam.Stripe.KeysLackingAccountRead[narrowKey] = true;
        await using var services = seam.Services(new Dictionary<string, string?> { ["Commerce:Stripe:test:RestrictedKey"] = narrowKey });

        RefusedWith(await ResolverOf(services).ResolveForNewWorkAsync(sub, "test"), CommerceCredentialRefusalCode.KeyLacksPermission);
        services.GetRequiredService<CommerceNodeKeyBreaker>().IsOpen("test").Should().BeFalse();
    }

    [RealSurrealFact]
    public async Task The_health_probe_rechecks_the_key_and_never_sends_a_wrong_environment_rotation_key()
    {
        const string wrongNext = "rk_live_next_SENTINEL_0006";
        await using var services = seam.Services(new Dictionary<string, string?> { ["Commerce:Stripe:test:RestrictedKeyNext"] = "rk_test_next_SENTINEL_ok" });
        seam.Stripe.AccountByKey["rk_test_next_SENTINEL_ok"] = BrokerAccount;
        var health = await services.GetRequiredService<CommerceNodeKeyHealthProbe>().ProbeAsync("test", default);
        (health.CurrentKeyRefusal, health.NextKeyMatchesAccount).Should().Be((null, true));

        // A wrong-environment Next key makes the whole config invalid, so commerce is disabled and nothing is sent.
        await using var wrong = seam.Services(new Dictionary<string, string?> { ["Commerce:Stripe:test:RestrictedKeyNext"] = wrongNext });
        (await wrong.GetRequiredService<CommerceNodeKeyHealthProbe>().ProbeAsync("test", default)).Configured.Should().BeFalse();
        seam.Stripe.ProbesWith(wrongNext).Should().Be(0);
    }

    [RealSurrealFact]
    public async Task A_resolved_context_cannot_be_serialized_or_printed_with_its_key()
    {
        var sub = Sub();
        await seam.AddBindingAsync(sub, "broker", BrokerAccount, "active");
        await using var services = seam.Services();
        var context = Resolved(await ResolverOf(services).ResolveForNewWorkAsync(sub, "test"));

        context.ToString().Should().NotContain("SENTINEL");
        FluentActions.Invoking(() => JsonSerializer.Serialize(context)).Should().Throw<NotSupportedException>();
        FluentActions.Invoking(() => JsonSerializer.Serialize(new { context })).Should().Throw<NotSupportedException>();
    }
}
