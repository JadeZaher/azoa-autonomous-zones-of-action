using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Helpers;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.Signing;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Providers.Stores.Surreal;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.Fungible;
using AZOA.WebAPI.Services.Governance;
using AZOA.WebAPI.Services.Signing;
using FluentAssertions;
using Moq;
using SurrealForge.Client;
using SurrealForge.Client.Connection;
using SurrealForge.Client.Query;
using UserRow = AZOA.WebAPI.Persistence.SurrealDb.Models.User;

namespace AZOA.WebAPI.IntegrationTests.Persistence.Surreal;

/// <summary>GL-19: one operator call re-binds authority and accepts a fresh quote even when the claim-time login is stale; real Surreal fences, only the chain quote edge is faked.</summary>
public sealed class PlatformGenesisAuthorizeAcceptTests : IAsyncLifetime
{
    private const string Key = "original-genesis";
    private readonly string _namespace = $"test{Guid.NewGuid():N}";
    private readonly Guid _operator = NodeOperatorIdentity.UserId;
    private ISurrealConnection _connection = null!;
    private ISurrealExecutor _executor = null!;
    private SurrealFungibleCreationStore _store = null!;
    private Mock<IFungibleCreationModule> _module = null!;
    private FungibleCreationService _service = null!;
    private string _id = null!;

    public async Task InitializeAsync()
    {
        await SurrealTestSchema.BootstrapAsync(_namespace, "user", "holon", "wallet", "consent_grant", "fungible_creation_operation", "fungible_creation_authorization",
            "fungible_creation_projection", "fungible_asset_authority", "platform_token", "admin_bootstrap_state", "node_governance_parameters", "node_governance_policy_lock");
        _connection = new SurrealDbNetConnection(new SurrealConnectionOptions { Endpoint = SurrealTestDefaults.Endpoint,
            Namespace = _namespace, Database = "test", User = SurrealTestDefaults.User, Password = SurrealTestDefaults.Password });
        _executor = new DefaultSurrealExecutor(_connection);
        _store = new(_executor);
        _module = new Mock<IFungibleCreationModule>();
        _module.Setup(module => module.QuoteFungibleCreationAsync(It.IsAny<FungibleCreationIntent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((FungibleCreationIntent intent, CancellationToken _) => AZOAResult<FungibleCreationQuote>.Success(FreshQuote(intent)));
        var provider = new Mock<IBlockchainProvider>();
        provider.Setup(value => value.TryGetModule<IFungibleCreationModule>(out It.Ref<IFungibleCreationModule?>.IsAny))
            .Returns((out IFungibleCreationModule? selected) => { selected = _module.Object; return true; });
        var providers = new Mock<IBlockchainProviderFactory>();
        providers.Setup(value => value.GetProvider("Algorand", ChainNetwork.Devnet)).Returns(provider.Object);
        _service = new(_store, providers.Object, Mock.Of<IValueAccessService>(MockBehavior.Strict), NodeGovernanceGuard.Unrestricted, _executor,
            new SigningAdmissionAuthorityFactory(new SurrealUserStore(_executor), new SurrealWalletStore(_executor), _executor));
        await SeedStaleGenesisAsync();
    }

    public async Task DisposeAsync()
    {
        try { await SurrealTestSchema.DropAsync(_namespace); }
        finally { _connection?.Dispose(); }
    }

    [Fact]
    public async Task StaleClaimLoginDoesNotBlockOneCallAuthorizeAndAcceptWithFreshCallerCredential()
    {
        var row = (await _store.GetAsync(_id))!;
        // Contrast: the legacy two-step path is dead because the stored claim authority is 30 minutes old.
        (await _service.OfferQuoteAsync(_id, _operator, null)).IsError.Should().BeTrue();
        (await _store.GetAsync(_id))!.Version.Should().Be(row.Version);

        var result = await _service.AuthorizeAndAcceptAsync(_id, _operator, null, Credential(TimeSpan.FromMinutes(1)), Request(row.Version));

        result.IsError.Should().BeFalse(result.Message);
        result.Result!.State.Should().Be("Admitted");
        result.Result.Quote.Should().NotBeNull();
        var saved = (await _store.GetAsync(_id))!;
        saved.State.Should().Be("Admitted");
        JsonSerializer.Deserialize<FungibleCreationIntent>(saved.IntentJson)!.Quote!.QuoteId.Should().Be(result.Result.Quote!.QuoteId);
        saved.CurrentAuthorityJson.Should().NotBeNull("the fresh credential was re-bound as part of the call");
    }

    public static TheoryData<string, string, string, string, int, string> Refusals => new()
    {
        { "fee over cap", "999", "100000", "reserve", 1, FungibleAuthorizeAcceptCodes.QuoteOverCap },
        { "minimum balance over cap", "1000", "99999", "reserve", 1, FungibleAuthorizeAcceptCodes.QuoteOverCap },
        { "different payer", "1000", "100000", "someone-else", 1, FungibleAuthorizeAcceptCodes.PayerMismatch },
        { "stale caller session", "1000", "100000", "reserve", 15, FungibleAuthorizeAcceptCodes.StaleOperatorSession },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task RefusalsCarryTheirCodeAndLeaveTheOperationUntouched(string _, string feeCap, string minimumCap, string payer, int sessionAgeMinutes, string code)
    {
        var before = (await _store.GetAsync(_id))!;
        var request = new FungibleAuthorizeAcceptRequest(before.Version, Guid.NewGuid(), feeCap, minimumCap, payer);

        var result = await _service.AuthorizeAndAcceptAsync(_id, _operator, null, Credential(TimeSpan.FromMinutes(sessionAgeMinutes)), request);

        result.IsError.Should().BeTrue();
        result.Code.Should().Be(code);
        var after = (await _store.GetAsync(_id))!;
        (after.Version, after.State, after.OfferedQuoteJson, after.CurrentAuthorityJson).Should().Be((before.Version, "AwaitingConsent", null, null));
    }

    [Fact]
    public async Task OutdatedVersionIsRefusedAsVersionChanged()
    {
        var row = (await _store.GetAsync(_id))!;
        var result = await _service.AuthorizeAndAcceptAsync(_id, _operator, null, Credential(TimeSpan.FromMinutes(1)), Request(row.Version + 5));
        result.Code.Should().Be(FungibleAuthorizeAcceptCodes.VersionChanged);
    }

    [Fact]
    public async Task ReplayingTheSameRequestIsIdempotentAndQuotesOnce()
    {
        var row = (await _store.GetAsync(_id))!;
        var request = Request(row.Version);
        var first = await _service.AuthorizeAndAcceptAsync(_id, _operator, null, Credential(TimeSpan.FromMinutes(1)), request);
        var versionAfterFirst = (await _store.GetAsync(_id))!.Version;

        var replay = await _service.AuthorizeAndAcceptAsync(_id, _operator, null, Credential(TimeSpan.FromMinutes(1)), request);

        replay.IsError.Should().BeFalse(replay.Message);
        replay.Result!.Quote!.QuoteId.Should().Be(first.Result!.Quote!.QuoteId);
        (await _store.GetAsync(_id))!.Version.Should().Be(versionAfterFirst);
        _module.Verify(module => module.QuoteFungibleCreationAsync(It.IsAny<FungibleCreationIntent>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static FungibleAuthorizeAcceptRequest Request(long version) => new(version, Guid.NewGuid(), "1000", "100000", "reserve");

    private static FungibleCreationQuote FreshQuote(FungibleCreationIntent intent)
    {
        var quote = new FungibleCreationQuote("", FungibleCreationIdentity.IntentHash(intent), "genesis", "1000", "100000", "ALGO", 6, "reserve", DateTimeOffset.UtcNow.AddMinutes(10));
        return quote with { QuoteId = FungibleCreationIdentity.QuoteId(quote) };
    }

    private SigningCredentialWitness Credential(TimeSpan age) => new(1, "Jwt", _operator, null, null, DateTimeOffset.UtcNow - age,
        DateTimeOffset.UtcNow.AddMinutes(20), null, null, [], false, TokenUse: AzoaClaims.TokenUseNodeOperator,
        OperatorCredentialRevision: 1, OperatorSessionRevision: 1);

    private async Task SeedStaleGenesisAsync()
    {
        await Execute(SurrealWriter.Create(new UserRow { Id = _operator.ToString("N"), Username = "node-operator", IsActive = true, CreatedDate = DateTimeOffset.UtcNow,
            Email = Guid.NewGuid().ToString("N") + "@example.test", PasswordHash = "fixture-no-login" }));
        await Execute(SurrealWriter.Create(new AdminBootstrapState { Id = "local", UserId = $"user:{_operator:N}", CredentialRevision = 1, SessionRevision = 1, ActivatedAt = DateTimeOffset.UtcNow }));
        _id = FungibleCreationIdentity.OperationId(_operator, null, Key);
        var intent = new FungibleCreationIntent(_id, 0, _operator, null, "Algorand", ChainNetwork.Devnet, "reserve",
            SigningContext.PlatformFor("Algorand") with { Scope = AzoaScopes.TokenCreateSign }, "Unit", "UNT", "1000", 2, false,
            "reserve", "reserve", "reserve", "reserve");
        var definitionId = PlatformToken.RecordIdFor("Algorand", "Devnet");
        // The claim-time operator login is 30 minutes old: PlatformGenesisFence would THROW on it.
        var purpose = new PlatformGenesisAuthority(1, Credential(TimeSpan.FromMinutes(30)), definitionId, Key, PlatformGenesisIdentity.DefinitionHash(intent, Key), "genesis");
        var command = new FungibleCreationCommand(_operator, null, Key, Guid.Empty, "reserve", false, "PlatformReserve", null, intent, GenesisAuthority: purpose);
        await Execute(SurrealWriter.Create(new PlatformToken { Id = definitionId, Chain = "Algorand", Network = "Devnet", Name = "Unit", UnitName = "UNT",
            Decimals = 2, TotalSupply = "1000", ReserveAddress = "reserve", GenesisOperationKey = Key, GenesisUserId = $"user:{_operator:N}",
            ClaimedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow }));
        await Execute(SurrealWriter.Create(new FungibleCreationOperation { Id = _id, ActorUserId = _operator.ToString("N"), RequestHash = CanonicalJson.Hash(command),
            RequestJson = JsonSerializer.Serialize(command), IntentJson = JsonSerializer.Serialize(intent), State = "AwaitingConsent",
            QuoteExpiresAt = DateTimeOffset.UtcNow, AcceptedAt = DateTimeOffset.UnixEpoch, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow }));
    }

    private async Task Execute(SurrealQuery query) => (await _executor.ExecuteAsync(query)).EnsureAllOk();
}
