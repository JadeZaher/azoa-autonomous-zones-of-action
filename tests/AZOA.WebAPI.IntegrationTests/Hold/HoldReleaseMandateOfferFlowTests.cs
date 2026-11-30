using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Helpers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Stores.Surreal;
using AZOA.WebAPI.Services.Hold;
using AZOA.WebAPI.Services.Reserve;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SurrealForge.Client;
using SurrealForge.Client.Query;
using StoredWallet = AZOA.WebAPI.Models.Wallet;

namespace AZOA.WebAPI.IntegrationTests.Hold;

/// <summary>
/// A partner owns a worker hold and builds a release offer from the liability read alone; see Services/Hold/AGENTS.md
/// §offer-inputs and §mandate-codes. Real host, routes, auth, SurrealDB and release worker; only the chain is a fixture.
/// </summary>
public sealed class HoldReleaseMandateOfferFlowTests : IntegrationTestBase, IClassFixture<HoldMandateWebApplicationFactory>, IAsyncLifetime
{
    private static readonly Guid Owner = Guid.Parse(TestAuthHandler.DefaultUserId);
    private readonly HoldMandateWebApplicationFactory _chain;
    private readonly Guid _beneficiary = Guid.NewGuid();
    private readonly Guid _outsider = Guid.NewGuid();
    private readonly Guid _beneficiaryWallet = Guid.NewGuid();
    private const string BeneficiaryAddress = "contributor-address";
    private ISurrealExecutor _executor = null!;

    public HoldReleaseMandateOfferFlowTests(HoldMandateWebApplicationFactory factory) : base(factory) => _chain = factory;

    protected override bool SeedsDefaultPrincipalUser => true;

    public new async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _executor = await CreateExecutorAsync(TestNamespace);
        _chain.Chain.QuoteFails = false;
        foreach (var user in new[] { _beneficiary, _outsider })
            await Execute(SurrealWriter.Create(new User { Id = user.ToString("N"), Username = user.ToString("N"),
                Email = user + "@test.invalid", PasswordHash = "test", IsActive = true }));
        using var scope = Factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IWalletStore>().UpsertAsync(new StoredWallet
            { Id = _beneficiaryWallet, UserId = _beneficiary, ChainType = "Algorand", Address = BeneficiaryAddress,
              WalletType = AZOA.WebAPI.Core.WalletType.Platform })).IsError.Should().BeFalse();
        var reserveId = PlatformReserveLedger.RecordIdFor("Algorand", "Devnet", "42");
        if (await _executor.QuerySingleAsync<PlatformReserveLedger>(SurrealQuery<PlatformReserveLedger>.Key(reserveId)) is null)
            await Execute(SurrealWriter.Create(new PlatformReserveLedger { Id = reserveId, Chain = "Algorand", Network = "Devnet",
                ProtocolIdentity = "genesis", AssetId = "42", ReserveAddress = "reserve", UnitName = "UNIT", TotalSupply = "1000000",
                TenantId = "user:" + Owner.ToString("N"),
                Partitions = ReservePartitionCodec.Encode(new Dictionary<string, ReservePartitionCounters>
                    { ["contributors"] = ReservePartitionCounters.Declaring(1_000_000) }) }));
    }

    [Fact]
    public async Task OwnerBuildsAnOfferFromTheLiabilityReadAloneAndTheNodeReleasesIt()
    {
        var hold = await OpenHoldAsync();
        var read = await ReadLiabilityAsync(Client, hold);
        read["version"]!.GetValue<long>().Should().Be(0);
        read["definitionHash"]!.GetValue<string>().Should().Be((await Stored(hold)).DefinitionHash);

        var request = OfferFrom(read);
        var offer = await Client.PostAsJsonAsync("api/hold-release-mandates/offers", request);
        offer.StatusCode.Should().Be(HttpStatusCode.OK, await offer.Content.ReadAsStringAsync());
        var disclosed = (await Body(offer))["result"]!;
        var mandateId = disclosed["id"]!.GetValue<string>();
        mandateId.Should().Be(HoldReleaseMandateIdentity.Id(Owner, null, Guid.Parse(request["requestId"]!.GetValue<string>())),
            "the offer response carries the mandate id a partner needs");

        var accept = await Client.PostAsJsonAsync("api/hold-release-mandates/accept",
            new { offerId = mandateId, requestHash = disclosed["requestHash"]!.GetValue<string>() });
        accept.StatusCode.Should().Be(HttpStatusCode.OK, await accept.Content.ReadAsStringAsync());
        (await Body(accept))["result"]!["status"]!.GetValue<string>().Should().Be("Active");

        await RunReleaseWorkerAsync();
        var mandate = (await Body(await Client.GetAsync($"api/hold-release-mandates/{mandateId}")))["result"]!;
        mandate["status"]!.GetValue<string>().Should().Be("Completed");
        mandate["operationId"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        (await ReadLiabilityAsync(Client, hold))["state"]!.GetValue<string>().Should().Be("Released");
    }

    [Fact]
    public async Task AnotherTenantCannotReadTheHold()
    {
        var hold = await OpenHoldAsync();
        using var outsider = Factory.CreateAuthenticatedClientForUser(_outsider);
        (await outsider.GetAsync($"api/hold-commands/liabilities/{hold}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var list = (await Body(await outsider.GetAsync("api/hold-commands/liabilities?limit=50")))["result"]!["items"]!.AsArray();
        list.Select(item => item!["holdRecordId"]!.GetValue<string>()).Should().NotContain(hold);
    }

    [Fact]
    public async Task OfferWithAStaleVersionIsRefusedAfterTheHoldMoved()
    {
        var hold = await OpenHoldAsync();
        var stale = await ReadLiabilityAsync(Client, hold);
        var first = await Body(await Client.PostAsJsonAsync("api/hold-release-mandates/offers", OfferFrom(stale)));
        var accepted = await Body(await Client.PostAsJsonAsync("api/hold-release-mandates/accept", new
        { offerId = first["result"]!["id"]!.GetValue<string>(), requestHash = first["result"]!["requestHash"]!.GetValue<string>() }));
        var revoke = await Client.PostAsJsonAsync($"api/hold-release-mandates/{accepted["result"]!["id"]!.GetValue<string>()}/revoke",
            new { requestId = Guid.NewGuid(), version = accepted["result"]!["version"]!.GetValue<long>(), reason = "Window moved." });
        revoke.StatusCode.Should().Be(HttpStatusCode.OK, await revoke.Content.ReadAsStringAsync());
        (await ReadLiabilityAsync(Client, hold))["version"]!.GetValue<long>().Should().BeGreaterThan(stale["version"]!.GetValue<long>());

        await ExpectRefusalAsync(OfferFrom(stale), HttpStatusCode.Conflict, "TERMS_CHANGED");
        await ExpectRefusalAsync(OfferFrom(await ReadLiabilityAsync(Client, hold)), HttpStatusCode.OK, null);
    }

    [Fact]
    public async Task EveryRefusedOfferNamesItsCause()
    {
        var hold = await OpenHoldAsync();
        var read = await ReadLiabilityAsync(Client, hold);
        var cutoff = DateTimeOffset.Parse(read["releaseNotBefore"]!.GetValue<string>());

        await ExpectRefusalAsync(Mutate(OfferFrom(read), offer => offer["terms"]!["notBefore"] = cutoff.AddMinutes(-1)),
            HttpStatusCode.BadRequest, "WINDOW_NOT_OPEN");
        await ExpectRefusalAsync(Mutate(OfferFrom(read), offer => offer["terms"]!["expiresAt"] = DateTimeOffset.UtcNow.AddMinutes(-1)),
            HttpStatusCode.BadRequest, "MANDATE_EXPIRED");
        await ExpectRefusalAsync(Mutate(OfferFrom(read), offer => offer["terms"]!["maximumCosts"]!["networkFeeBaseUnits"] = "999"),
            HttpStatusCode.BadRequest, "COSTS_EXCEED_MAXIMUM");
        await ExpectRefusalAsync(Mutate(OfferFrom(read), offer => offer["terms"]!["definitionHash"] = new string('0', 64)),
            HttpStatusCode.Conflict, "TERMS_CHANGED");
        await ExpectRefusalAsync(Mutate(OfferFrom(read), offer => offer["terms"]!["recipient"] = JsonSerializer.SerializeToNode(
            new { id = Guid.NewGuid(), ownerUserId = _beneficiary, address = BeneficiaryAddress, chainType = "Algorand" })),
            HttpStatusCode.BadRequest, "RECIPIENT_MISMATCH");

        _chain.Chain.QuoteFails = true;
        await ExpectRefusalAsync(OfferFrom(read), HttpStatusCode.ServiceUnavailable, "QUOTE_UNAVAILABLE");
        _chain.Chain.QuoteFails = false;

        using var unknownSigner = Factory.CreateAuthenticatedClientForUser(Guid.NewGuid());
        await ExpectRefusalAsync(OfferFrom(read), HttpStatusCode.BadRequest, "AUTHORITY_MISSING", unknownSigner);

        var original = OfferFrom(read);
        await ExpectRefusalAsync(original, HttpStatusCode.OK, null);
        await ExpectRefusalAsync(Mutate(original, offer => offer["terms"]!["expiresAt"] = DateTimeOffset.UtcNow.AddDays(30)),
            HttpStatusCode.Conflict, "IMMUTABLE_CONFLICT");
    }

    [Fact]
    public async Task BusyAndFinishedHoldsAreToldApartFromRetryableOnes()
    {
        var hold = await OpenHoldAsync();
        var read = await ReadLiabilityAsync(Client, hold);
        var offer = await Body(await Client.PostAsJsonAsync("api/hold-release-mandates/offers", OfferFrom(read)));
        var acceptance = new { offerId = offer["result"]!["id"]!.GetValue<string>(), requestHash = offer["result"]!["requestHash"]!.GetValue<string>() };
        (await Client.PostAsJsonAsync("api/hold-release-mandates/accept", acceptance)).StatusCode.Should().Be(HttpStatusCode.OK);

        await ExpectRefusalAsync(OfferFrom(await ReadLiabilityAsync(Client, hold)), HttpStatusCode.Conflict, "HOLD_BUSY");
        await RunReleaseWorkerAsync();
        await ExpectRefusalAsync(OfferFrom(await ReadLiabilityAsync(Client, hold)), HttpStatusCode.BadRequest, "HOLD_NOT_RELEASABLE");

        var other = await OpenHoldAsync();
        var shortLived = Mutate(OfferFrom(await ReadLiabilityAsync(Client, other)),
            value => value["terms"]!["expiresAt"] = DateTimeOffset.UtcNow.AddSeconds(2));
        var lapsing = await Body(await Client.PostAsJsonAsync("api/hold-release-mandates/offers", shortLived));
        await Task.Delay(TimeSpan.FromSeconds(3));
        var expired = await Client.PostAsJsonAsync("api/hold-release-mandates/accept", new
        { offerId = lapsing["result"]!["id"]!.GetValue<string>(), requestHash = lapsing["result"]!["requestHash"]!.GetValue<string>() });
        expired.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Body(expired))["code"]!.GetValue<string>().Should().Be("MANDATE_EXPIRED");
    }

    [Fact]
    public async Task AMandateThatExpiresUnexecutedFreesTheHoldAndCannotBeRevived()
    {
        var hold = await OpenHoldAsync();
        var mandateId = await LapseMandateAsync(hold);

        var lapsed = (await Body(await Client.GetAsync($"api/hold-release-mandates/{mandateId}")))["result"]!;
        lapsed["status"]!.GetValue<string>().Should().Be("Expired");
        lapsed["operationId"].Should().BeNull("no transfer was ever started");
        (await ReadLiabilityAsync(Client, hold))["activeReleaseMandateId"].Should().BeNull();

        await RunReleaseWorkerAsync();
        (await Body(await Client.GetAsync($"api/hold-release-mandates/{mandateId}")))["result"]!["status"]!.GetValue<string>()
            .Should().Be("Expired", "the release worker never executes an expired mandate");
        (await ReadLiabilityAsync(Client, hold))["state"]!.GetValue<string>().Should().Be("Held");

        var revive = await Client.PostAsJsonAsync($"api/hold-release-mandates/{mandateId}/reauthorize",
            new { requestId = Guid.NewGuid(), version = lapsed["version"]!.GetValue<long>(), reason = "Try to extend." });
        revive.StatusCode.Should().Be(HttpStatusCode.BadRequest, "an Expired mandate is terminal");

        var fresh = await Body(await Client.PostAsJsonAsync("api/hold-release-mandates/offers", OfferFrom(await ReadLiabilityAsync(Client, hold))));
        var accepted = await Client.PostAsJsonAsync("api/hold-release-mandates/accept", new
        { offerId = fresh["result"]!["id"]!.GetValue<string>(), requestHash = fresh["result"]!["requestHash"]!.GetValue<string>() });
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OnlyOneOfTwoRacingOffersAfterExpiryIsAccepted()
    {
        var hold = await OpenHoldAsync();
        await LapseMandateAsync(hold);
        var read = await ReadLiabilityAsync(Client, hold);
        var offers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Client.PostAsJsonAsync("api/hold-release-mandates/offers", OfferFrom(read))));
        offers.Should().OnlyContain(response => response.StatusCode == HttpStatusCode.OK);
        var disclosed = await Task.WhenAll(offers.Select(Body));
        var accepts = await Task.WhenAll(disclosed.Select(offer => Client.PostAsJsonAsync("api/hold-release-mandates/accept", new
        { offerId = offer["result"]!["id"]!.GetValue<string>(), requestHash = offer["result"]!["requestHash"]!.GetValue<string>() })));
        accepts.Select(response => response.StatusCode).Order().Should().Equal(HttpStatusCode.OK, HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData("exchange")]
    [InlineData("workflow")]
    public async Task ExchangeOrWorkflowSourcedMandatePastExpiryStaysActiveAndKeepsItsHoldPointer(string source)
    {
        var hold = await OpenHoldAsync();
        var id = await LapseMandateAsync(hold, mandate => Execute(source == "exchange"
            ? SurrealWriter.UpdateOnly<HoldReleaseMandate>(mandate).Where(row => row.Version >= 0).Set(row => row.ExchangeSourceJson, "{}").Build()
            : SurrealWriter.UpdateOnly<HoldReleaseMandate>(mandate).Where(row => row.Version >= 0).Set(row => row.WorkflowSourceJson, "{}").Build()));

        await Client.GetAsync($"api/hold-release-mandates/{id}");
        await RunReleaseWorkerAsync();

        (await StoredStateAsync(id, hold)).Should().Be(("Active", id), "only mandates with no exchange or workflow source expire");
    }

    [Fact]
    public async Task AFastAppClockCannotExpireAMandateBeforeTheDatabaseClockReachesItsExpiry()
    {
        var hold = await OpenHoldAsync();
        var id = (await AcceptUnexecutableAsync([hold], TimeSpan.FromHours(1)))[0];
        using var scope = Factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IHoldReleaseMandateStore>();

        (await store.ExpireAsync((await store.GetAsync(id))!, DateTimeOffset.UtcNow.AddDays(1))).Should().BeFalse();

        (await StoredStateAsync(id, hold)).Should().Be(("Active", id));
    }

    [Fact]
    public async Task ACallerWhoDoesNotOwnTheHoldCannotTriggerItsMandateExpiry()
    {
        var hold = await OpenHoldAsync();
        var id = await LapseMandateAsync(hold);
        using var outsider = Factory.CreateAuthenticatedClientForUser(_outsider);

        var refused = await outsider.PostAsJsonAsync("api/hold-release-mandates/offers", OfferFrom(await ReadLiabilityAsync(Client, hold)));

        refused.StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await StoredStateAsync(id, hold)).Should().Be(("Active", id), "the outsider was refused before any expiry write");
    }

    [Fact]
    public async Task OneMandateWhoseExpiryFailsDoesNotStopTheSweepOrBreakItsRead()
    {
        var hold = await OpenHoldAsync();
        var id = (await AcceptUnexecutableAsync([hold], TimeSpan.FromSeconds(3)))[0];
        var broken = await StoreUnexpirableMandateAsync(id);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4));
            var read = await Client.GetAsync($"api/hold-release-mandates/{broken}");
            read.StatusCode.Should().Be(HttpStatusCode.OK, "a failed lazy expiry returns the row as read");
            await RunReleaseWorkerAsync();
            (await StoredStateAsync(broken, hold)).Status.Should().Be("Active");
            (await StoredStateAsync(id, hold)).Should().Be(("Expired", null), "the sweep moves on past the failing row");
        }
        finally { await Remove(broken); }
    }

    [Fact]
    public async Task ListingWritesAtMostTenLazyExpiriesPerPage()
    {
        var holds = new List<string>();
        for (var index = 0; index < 12; index++) holds.Add(await OpenHoldAsync());
        var ids = await AcceptUnexecutableAsync(holds, TimeSpan.FromSeconds(3));
        await Task.Delay(TimeSpan.FromSeconds(4));

        (await Client.GetAsync("api/hold-release-mandates?limit=50")).StatusCode.Should().Be(HttpStatusCode.OK);

        var expired = 0;
        for (var index = 0; index < ids.Count; index++) if ((await StoredStateAsync(ids[index], holds[index])).Status == "Expired") expired++;
        expired.Should().BeInRange(1, 10);
    }

    [Fact]
    public async Task MandateListFiltersByHoldWithinTheCallersOwnMandatesOnly()
    {
        var first = await OpenHoldAsync();
        var second = await OpenHoldAsync();
        var firstOffer = await Body(await Client.PostAsJsonAsync("api/hold-release-mandates/offers", OfferFrom(await ReadLiabilityAsync(Client, first))));
        await Client.PostAsJsonAsync("api/hold-release-mandates/accept", new
        { offerId = firstOffer["result"]!["id"]!.GetValue<string>(), requestHash = firstOffer["result"]!["requestHash"]!.GetValue<string>() });
        var secondOffer = await Body(await Client.PostAsJsonAsync("api/hold-release-mandates/offers", OfferFrom(await ReadLiabilityAsync(Client, second))));
        await Client.PostAsJsonAsync("api/hold-release-mandates/accept", new
        { offerId = secondOffer["result"]!["id"]!.GetValue<string>(), requestHash = secondOffer["result"]!["requestHash"]!.GetValue<string>() });

        (await MandateHoldsAsync(Client, first)).Should().Equal(first);
        (await MandateHoldsAsync(Client, second)).Should().Equal(second);
        (await MandateHoldsAsync(Client, "no-such-hold")).Should().BeEmpty();

        using var outsider = Factory.CreateAuthenticatedClientForUser(_outsider);
        var theirs = await outsider.GetAsync($"api/hold-release-mandates?holdRecordId={first}");
        var nothing = await outsider.GetAsync("api/hold-release-mandates?holdRecordId=no-such-hold");
        (await theirs.Content.ReadAsStringAsync()).Should().Be(await nothing.Content.ReadAsStringAsync(),
            "the filter cannot tell a hold the caller does not own from one that does not exist");
        (await MandateHoldsAsync(outsider, first)).Should().BeEmpty();
    }

    private async Task<IReadOnlyList<string>> MandateHoldsAsync(HttpClient caller, string hold)
    {
        var page = await Body(await caller.GetAsync($"api/hold-release-mandates?holdRecordId={hold}&limit=50"));
        return page["result"]!["items"]!.AsArray().Select(item => item!["terms"]!["holdRecordId"]!.GetValue<string>()).ToArray();
    }

    /// <summary>Accepts a mandate whose quote can never succeed before it expires, then waits it out; returns its id.</summary>
    private async Task<string> LapseMandateAsync(string hold, Func<string, Task>? mark = null)
    {
        var id = (await AcceptUnexecutableAsync([hold], TimeSpan.FromSeconds(3), mark))[0];
        await Task.Delay(TimeSpan.FromSeconds(4));
        return id;
    }

    /// <summary>Accepts one mandate per hold whose quote always fails, so none can execute; `mark` runs on each before it lapses.</summary>
    private async Task<IReadOnlyList<string>> AcceptUnexecutableAsync(IReadOnlyList<string> holds, TimeSpan lifetime, Func<string, Task>? mark = null)
    {
        var ids = new List<string>();
        foreach (var hold in holds)
        {
            var offer = OfferFrom(await ReadLiabilityAsync(Client, hold));
            offer["terms"]!["expiresAt"] = DateTimeOffset.UtcNow.Add(lifetime);
            var disclosed = (await Body(await Client.PostAsJsonAsync("api/hold-release-mandates/offers", offer)))["result"]!;
            _chain.Chain.QuoteFails = true;
            try
            {
                var accepted = await Client.PostAsJsonAsync("api/hold-release-mandates/accept", new
                { offerId = disclosed["id"]!.GetValue<string>(), requestHash = disclosed["requestHash"]!.GetValue<string>() });
                accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
            }
            finally { _chain.Chain.QuoteFails = false; }
            ids.Add(disclosed["id"]!.GetValue<string>());
            if (mark is not null) await mark(ids[^1]);
        }
        return ids;
    }

    private async Task<(string Status, string? Pointer)> StoredStateAsync(string mandateId, string hold)
    {
        using var scope = Factory.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<IHoldReleaseMandateStore>().GetAsync(mandateId);
        return (row!.Status, (await Stored(hold)).ActiveReleaseMandateId);
    }

    /// <summary>Stores an owner-scoped lapsed mandate whose hold id is empty, so expiring it fails the way a corrupt row would.</summary>
    private async Task<string> StoreUnexpirableMandateAsync(string likeMandateId)
    {
        using var scope = Factory.Services.CreateScope();
        var real = (await scope.ServiceProvider.GetRequiredService<IHoldReleaseMandateStore>().GetAsync(likeMandateId))!;
        var broken = JsonSerializer.Deserialize<HoldReleaseMandate>(JsonSerializer.Serialize(real))!;
        broken.Id = "broken" + Guid.NewGuid().ToString("N"); broken.HoldRecordId = ""; broken.ExpiresAt = DateTimeOffset.UtcNow.AddYears(-1);
        broken.NotBefore = broken.ExpiresAt.AddDays(-1); broken.NextAttemptAt = null; broken.Status = "Active"; broken.OperationId = null;
        await Execute(SurrealWriter.Create(broken));
        return broken.Id;
    }

    private Task Remove(string mandateId) => Execute(SurrealWriter.DeleteOnly<HoldReleaseMandate>(mandateId).Where(row => row.Version >= 0).Build());

    private JsonObject OfferFrom(JsonNode read)
    {
        var asset = read["asset"]!;
        var holdingAddress = asset["holdingAddress"]!.GetValue<string>();
        var cutoff = DateTimeOffset.Parse(read["releaseNotBefore"]!.GetValue<string>());
        return JsonSerializer.SerializeToNode(new
        {
            requestId = Guid.NewGuid(),
            holdVersion = read["version"]!.GetValue<long>(),
            terms = new
            {
                version = 1,
                holdRecordId = read["holdRecordId"]!.GetValue<string>(),
                definitionHash = read["definitionHash"]!.GetValue<string>(),
                asset,
                quantityBaseUnits = read["quantityBaseUnits"]!.GetValue<string>(),
                recipient = new { id = _beneficiaryWallet, ownerUserId = read["beneficiaryUserId"]!.GetValue<Guid>(),
                    address = BeneficiaryAddress, chainType = "Algorand" },
                notBefore = cutoff,
                expiresAt = DateTimeOffset.UtcNow.AddDays(1),
                nativeCurrency = "ALGO",
                nativeDecimals = 6,
                maximumCosts = new { payerAddress = holdingAddress, refundRecipientAddress = holdingAddress,
                    networkFeeBaseUnits = "1000", lockedBalanceBaseUnits = "0", nonrefundableProtocolCostBaseUnits = "0" },
            },
        })!.AsObject();
    }

    private static JsonObject Mutate(JsonObject offer, Action<JsonObject> change)
    {
        var copy = JsonNode.Parse(offer.ToJsonString())!.AsObject();
        change(copy);
        return copy;
    }

    private async Task ExpectRefusalAsync(JsonObject offer, HttpStatusCode status, string? code, HttpClient? caller = null)
    {
        var response = await (caller ?? Client).PostAsJsonAsync("api/hold-release-mandates/offers", offer);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(status, body);
        if (code is not null) JsonNode.Parse(body)!["code"]!.GetValue<string>().Should().Be(code, body);
    }

    private async Task<string> OpenHoldAsync()
    {
        var asset = new HoldAssetIdentity("Algorand", ChainNetwork.Devnet, "genesis", "42", "reserve");
        var open = new HoldCommandIntent(1, "open-" + Guid.NewGuid().ToString("N"), "Open", "worker-" + Guid.NewGuid().ToString("N"), Owner, Owner, null, null,
            asset, new(asset, "10", "Reserve", _beneficiary, null, "contributors", DateTimeOffset.UtcNow.AddMinutes(-5), false, "worker hold"));
        var authority = new HoldCommandAuthority(1, Direct: new(1, new(1, "Jwt", Owner, null, null, DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(1), null, null, [], true, TokenUse: AzoaClaims.TokenUseLogin), [AzoaScopes.TransferSign], []));
        var store = new SurrealHoldCommandStore(_executor, new ReserveOptions());
        (await store.CommitLocalAsync(open, authority)).Should().NotBeNull();
        return HoldCommandIdentity.Hold(open);
    }

    private async Task<JsonNode> ReadLiabilityAsync(HttpClient client, string hold)
    {
        var response = await client.GetAsync($"api/hold-commands/liabilities/{hold}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await Body(response))["result"]!;
    }

    private Task<HoldLedger> Stored(string hold)
        => _executor.QuerySingleAsync<HoldLedger>(SurrealQuery<HoldLedger>.Key(hold))!;

    private async Task RunReleaseWorkerAsync()
    {
        var worker = new HoldReleaseMandateWorker(Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<HoldReleaseMandateWorker>.Instance);
        await worker.SweepAsync();
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    private async Task Execute(SurrealQuery query) => (await _executor.ExecuteAsync(query)).EnsureAllOk();
}
