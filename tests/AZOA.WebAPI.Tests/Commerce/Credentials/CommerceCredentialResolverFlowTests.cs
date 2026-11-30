// SPDX-License-Identifier: UNLICENSED
// Flow tests through ICommerceCredentialResolver with real SurrealDB rows and the fake Stripe; see AGENTS.md in this directory.

using System.Text.Json;
using AZOA.WebAPI.Providers.Fiat;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Tests.Commerce.Persistence;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static AZOA.WebAPI.Tests.Commerce.Credentials.CredentialSeamHarness;

namespace AZOA.WebAPI.Tests.Commerce.Credentials;

public sealed class CommerceCredentialResolverFlowTests(CredentialSeamHarness seam) : IClassFixture<CredentialSeamHarness>
{
    private static string Sub() => "sp_" + Guid.NewGuid().ToString("N")[..10];

    private static CommerceBindingRow Row(string key, string sub, string environment = "test") => new("commerce_credential_binding:" + key, sub, environment);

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
        using var scope = services.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<ICommerceCredentialResolver>();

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
        var resolver = services.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>();
        RefusedWith(await resolver.ResolveForRowAsync(Row(binding, sub)), CommerceCredentialRefusalCode.AccountMismatch);

        // Broker side: the node key answers for a different account than the configured broker pin.
        var brokerSub = Sub();
        await seam.AddBindingAsync(brokerSub, "broker", "acct_configured_pin", "active");
        await using var misPinned = seam.Services(new Dictionary<string, string?> { ["Commerce:Stripe:test:BrokerAccountId"] = "acct_configured_pin" });
        var brokerResolver = misPinned.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>();
        RefusedWith(await brokerResolver.ResolveForNewWorkAsync(brokerSub, "test"), CommerceCredentialRefusalCode.AccountMismatch);
        RefusedWith(await brokerResolver.ResolveNodeAsync("test", CommerceNodeCommand.EventsReconciliation), CommerceCredentialRefusalCode.AccountMismatch);
    }

    [RealSurrealFact]
    public async Task A_draining_binding_refuses_new_sales_but_resolves_a_refund_whose_parent_carries_it()
    {
        var sub = Sub();
        var draining = await seam.AddBindingAsync(sub, "broker", BrokerAccount, "draining");
        var successor = await seam.AddBindingAsync(sub, "broker", BrokerAccount, "pending_verification");
        await using var services = seam.Services();
        var resolver = services.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>();
        var tail = Row(draining, sub);

        RefusedWith(await resolver.ResolveForNewWorkAsync(sub, "test"), CommerceCredentialRefusalCode.BindingNotFound);
        RefusedWith(await resolver.ResolveForRowAsync(tail), CommerceCredentialRefusalCode.BindingNotActive);
        Resolved(await resolver.ResolveForTailAsync(tail, "commerce_credential_binding:" + draining, CommerceTailKind.Refund))
            .BindingId.Should().Be("commerce_credential_binding:" + draining);
        RefusedWith(await resolver.ResolveForTailAsync(tail, "commerce_credential_binding:" + successor, CommerceTailKind.Refund), CommerceCredentialRefusalCode.TailParentMismatch);
        RefusedWith(await resolver.ResolveForTailAsync(tail, null, CommerceTailKind.Dispute), CommerceCredentialRefusalCode.TailParentMissing);
        RefusedWith(await resolver.ResolveForRowAsync(Row(successor, sub)), CommerceCredentialRefusalCode.BindingNotActive);
        RefusedWith(await resolver.ResolveForRowAsync(Row(draining, "sp_someone_else")), CommerceCredentialRefusalCode.BindingMismatch);
    }

    [RealSurrealFact]
    public async Task Revoked_and_compromised_bindings_refuse_everything_and_compromise_parks_refunds()
    {
        var sub = Sub();
        var revoked = await seam.AddBindingAsync(sub, "broker", BrokerAccount, "revoked");
        var leaked = await seam.AddBindingAsync(Sub(), "broker", BrokerAccount, "draining", compromised: true);
        await using var services = seam.Services();
        var resolver = services.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>();

        RefusedWith(await resolver.ResolveForRowAsync(Row(revoked, sub)), CommerceCredentialRefusalCode.BindingRevoked);
        RefusedWith(await resolver.ResolveForTailAsync(Row(revoked, sub), "commerce_credential_binding:" + revoked, CommerceTailKind.Refund), CommerceCredentialRefusalCode.BindingRevoked);
        var parked = await resolver.ResolveForTailAsync(new("commerce_credential_binding:" + leaked, (await SubOf(leaked))!, "test"),
            "commerce_credential_binding:" + leaked, CommerceTailKind.Refund);
        RefusedWith(parked, CommerceCredentialRefusalCode.KeyCompromised);
        parked.Refusal!.AwaitsCredentials.Should().BeTrue("a refund on a compromised key parks in awaiting_credentials");
    }

    [RealSurrealFact]
    public async Task Pins_follow_the_mode_and_own_keys_is_refused_until_its_key_store_exists()
    {
        var brokerElsewhere = Sub();
        var ownOnBroker = Sub();
        var ownWithoutStore = Sub();
        var b1 = await seam.AddBindingAsync(brokerElsewhere, "broker", PartnerAccount, "active");
        var b2 = await seam.AddBindingAsync(ownOnBroker, "own_keys", BrokerAccount, "active");
        var b3 = await seam.AddBindingAsync(ownWithoutStore, "own_keys", "acct_partner_three", "active");
        seam.OwnKeys.KeyByBinding[b2] = BrokerKey;
        await using var services = seam.Services();
        var resolver = services.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>();

        RefusedWith(await resolver.ResolveForRowAsync(Row(b1, brokerElsewhere)), CommerceCredentialRefusalCode.BrokerPinMismatch);
        RefusedWith(await resolver.ResolveForRowAsync(Row(b2, ownOnBroker)), CommerceCredentialRefusalCode.OwnKeysPinsBrokerAccount);

        // Production registration (no test source): own-keys is a known mode with no key store yet.
        var services0a = new ServiceCollection().AddLogging();
        services0a.AddCommerceCredentials(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Commerce:Stripe:test:RestrictedKey"] = BrokerKey, ["Commerce:Stripe:test:BrokerAccountId"] = BrokerAccount,
        }).Build(), runHealthWorker: false);
        services0a.AddScoped(_ => seam.Executor!);
        await using var production = services0a.BuildServiceProvider();
        RefusedWith(await production.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>()
            .ResolveForRowAsync(Row(b3, ownWithoutStore)), CommerceCredentialRefusalCode.OwnKeysUnavailable);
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
        var resolver = services.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>();

        Resolved(await resolver.ResolveForRowAsync(Row(firstBinding, first)));
        var probes = seam.Stripe.AccountProbes;
        Resolved(await resolver.ResolveForRowAsync(Row(firstBinding, first)));
        seam.Stripe.AccountProbes.Should().Be(probes, "the account check is cached for the same binding and key");
        RefusedWith(await resolver.ResolveForRowAsync(Row(secondBinding, second)), CommerceCredentialRefusalCode.AccountMismatch);

        // Rotating the first binding's key to one Stripe does not know invalidates the cached check.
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
        var resolver = services.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>();
        var probes = seam.Stripe.AccountProbes;

        RefusedWith(await resolver.ResolveForRowAsync(Row(live, sub, "live")), CommerceCredentialRefusalCode.KeyEnvironmentMismatch);
        seam.Stripe.AccountProbes.Should().Be(probes, "a wrong-environment key is refused before it is ever sent");
    }

    [RealSurrealFact]
    public async Task A_rejected_broker_key_opens_the_node_circuit_and_a_passing_health_probe_closes_it()
    {
        var sub = Sub();
        await seam.AddBindingAsync(sub, "broker", BrokerAccount, "active");
        const string revokedKey = "rk_test_revoked_SENTINEL_0003";
        await using var services = seam.Services(new Dictionary<string, string?> { ["Commerce:Stripe:test:RestrictedKey"] = revokedKey });
        var resolver = services.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>();

        var rejected = await resolver.ResolveForNewWorkAsync(sub, "test");
        RefusedWith(rejected, CommerceCredentialRefusalCode.CredentialsRejected);
        rejected.Refusal!.AwaitsCredentials.Should().BeTrue();
        var probes = seam.Stripe.AccountProbes;
        RefusedWith(await resolver.ResolveForNewWorkAsync(sub, "test"), CommerceCredentialRefusalCode.CircuitOpen);
        seam.Stripe.AccountProbes.Should().Be(probes, "an open circuit sends nothing (no retry storm)");

        seam.Stripe.AccountByKey[revokedKey] = BrokerAccount; // access restored in the Dashboard
        var health = await services.GetRequiredService<CommerceNodeKeyHealthProbe>().ProbeAsync("test", default);
        health.CurrentKeyRefusal.Should().BeNull();
        Resolved(await resolver.ResolveForNewWorkAsync(sub, "test"));
        seam.Stripe.AccountByKey.TryRemove(revokedKey, out _);
    }

    [RealSurrealFact]
    public async Task A_resolved_context_cannot_be_serialized_or_printed_with_its_key()
    {
        var sub = Sub();
        await seam.AddBindingAsync(sub, "broker", BrokerAccount, "active");
        await using var services = seam.Services();
        var context = Resolved(await services.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>().ResolveForNewWorkAsync(sub, "test"));

        context.ToString().Should().NotContain("SENTINEL");
        FluentActions.Invoking(() => JsonSerializer.Serialize(context)).Should().Throw<NotSupportedException>();
        FluentActions.Invoking(() => JsonSerializer.Serialize(new { context })).Should().Throw<NotSupportedException>();
    }

    private async Task<string?> SubOf(string bindingKey) =>
        (await new SurrealCommerceBindingReader(seam.Executor!).GetAsync(bindingKey, default))?.SubProductId;
}
