using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Helpers;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Signing;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Providers.Stores.Surreal;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.Fungible;
using AZOA.WebAPI.Services.Governance;
using AZOA.WebAPI.Services.Reserve;
using AZOA.WebAPI.Services.Signing;
using FluentAssertions;
using Moq;
using SurrealForge.Client;
using SurrealForge.Client.Connection;
using SurrealForge.Client.Query;
using UserRow = AZOA.WebAPI.Persistence.SurrealDb.Models.User;

namespace AZOA.WebAPI.IntegrationTests.Persistence.Surreal;

/// <summary>GL-20: an operator can discard a genesis claim frozen with a wrong definition, but only while it never reached the chain; real Surreal, nothing faked.</summary>
public sealed class PlatformGenesisDiscardTests : IAsyncLifetime
{
    private const string Key = "original-genesis";
    private const string Reason = "Wrong total claimed; the owner chose 1000000000000000 base units.";
    private readonly string _namespace = $"test{Guid.NewGuid():N}";
    private readonly Guid _operator = NodeOperatorIdentity.UserId;
    private ISurrealExecutor _executor = null!;
    private ISurrealConnection _connection = null!;
    private SurrealFungibleCreationStore _store = null!;
    private SurrealPlatformTokenStore _tokens = null!;
    private FungibleCreationService _service = null!;
    private string _id = null!;

    public async Task InitializeAsync()
    {
        await SurrealTestSchema.BootstrapAsync(_namespace, "user", "holon", "wallet", "consent_grant", "fungible_creation_operation", "fungible_creation_authorization",
            "fungible_creation_projection", "fungible_asset_authority", "platform_token", "platform_genesis_discard", "platform_reserve_ledger", "admin_bootstrap_state",
            "node_governance_parameters", "node_governance_policy_lock");
        _connection = new SurrealDbNetConnection(new SurrealConnectionOptions { Endpoint = SurrealTestDefaults.Endpoint,
            Namespace = _namespace, Database = "test", User = SurrealTestDefaults.User, Password = SurrealTestDefaults.Password });
        _executor = new DefaultSurrealExecutor(_connection);
        _store = new(_executor);
        _tokens = new(_executor);
        _service = new(_store, Mock.Of<IBlockchainProviderFactory>(), Mock.Of<IValueAccessService>(MockBehavior.Strict), NodeGovernanceGuard.Unrestricted, _executor,
            new SigningAdmissionAuthorityFactory(new SurrealUserStore(_executor), new SurrealWalletStore(_executor), _executor));
        await Execute(SurrealWriter.Create(new UserRow { Id = _operator.ToString("N"), Username = "node-operator", IsActive = true, CreatedDate = DateTimeOffset.UtcNow,
            Email = Guid.NewGuid().ToString("N") + "@example.test", PasswordHash = "fixture-no-login" }));
        await Execute(SurrealWriter.Create(new AdminBootstrapState { Id = "local", UserId = $"user:{_operator:N}", CredentialRevision = 1, SessionRevision = 1, ActivatedAt = DateTimeOffset.UtcNow }));
    }

    public async Task DisposeAsync()
    {
        try { await SurrealTestSchema.DropAsync(_namespace); }
        finally { _connection?.Dispose(); }
    }

    [Fact]
    public async Task DiscardingAnUnsentClaimFreesTheNetworkForADifferentDefinition()
    {
        await SeedClaimAsync("AwaitingConsent");
        var version = (await _store.GetAsync(_id))!.Version;

        var result = await _service.DiscardGenesisAsync(_id, new(version, Reason, true), Credential(1));

        result.IsError.Should().BeFalse(result.Message);
        result.Result!.State.Should().Be("Cancelled");
        (await _store.GetAsync(_id))!.State.Should().Be("Cancelled");
        var receipt = (await _executor.QueryAsync<PlatformGenesisDiscard>(SurrealQuery<PlatformGenesisDiscard>.From())).Single();
        (receipt.OperationId, receipt.ActorId, receipt.Reason, receipt.ExpectedVersion).Should().Be((_id, _operator.ToString("N"), Reason, version));
        receipt.PreviousDefinitionJson.Should().Contain("\"TotalSupply\":\"2000000000\"");
        (await _tokens.ListForNetworkAsync("Mainnet")).Result.Should().BeEmpty();

        var corrected = Definition("1000000000000000");
        var claim = await _tokens.ClaimIfAbsentAsync(corrected, default, Credential(1));
        claim.IsError.Should().BeFalse(claim.Message);
        claim.Result!.Created.Should().BeTrue();
        claim.Result.Row.TotalSupply.Should().Be("1000000000000000");
    }

    [Fact]
    public async Task ReplayingTheSameDiscardIsIdempotentAndADifferentReasonIsRefused()
    {
        await SeedClaimAsync("AwaitingConsent");
        var version = (await _store.GetAsync(_id))!.Version;
        var request = new FungibleGenesisDiscardRequest(version, Reason, true);
        await _service.DiscardGenesisAsync(_id, request, Credential(1));
        var versionAfterFirst = (await _store.GetAsync(_id))!.Version;

        var replay = await _service.DiscardGenesisAsync(_id, request, Credential(1));

        replay.IsError.Should().BeFalse(replay.Message);
        (await _store.GetAsync(_id))!.Version.Should().Be(versionAfterFirst);
        (await _executor.QueryAsync<PlatformGenesisDiscard>(SurrealQuery<PlatformGenesisDiscard>.From())).Should().ContainSingle();
        (await _service.DiscardGenesisAsync(_id, request with { Reason = Reason + " (edited)" }, Credential(1))).Code.Should().Be(GenesisDiscardCodes.NotDiscardable);
    }

    [Fact]
    public async Task ExpiredAbsentProofMakesAPreparedGenerationDiscardable()
    {
        await SeedClaimAsync("FailedNoEffect", withExpiredAbsentProof: true);
        var version = (await _store.GetAsync(_id))!.Version;

        var result = await _service.DiscardGenesisAsync(_id, new(version, Reason, true), Credential(1));

        result.IsError.Should().BeFalse(result.Message);
        (await _store.GetAsync(_id))!.State.Should().Be("Cancelled");
        (await _tokens.ListForNetworkAsync("Mainnet")).Result.Should().BeEmpty();
    }

    public enum Evidence { Prepared, Submitted, Completed, AssetAuthority, ReserveLedger, DefinitionBoundToAnotherOperation, OtherOperator, StaleSession }

    [Theory]
    [InlineData(Evidence.Prepared)]
    [InlineData(Evidence.Submitted)]
    [InlineData(Evidence.Completed)]
    [InlineData(Evidence.AssetAuthority)]
    [InlineData(Evidence.ReserveLedger)]
    [InlineData(Evidence.DefinitionBoundToAnotherOperation)]
    [InlineData(Evidence.OtherOperator)]
    [InlineData(Evidence.StaleSession)]
    public async Task AnythingThatMayHaveReachedTheChainOrBelongsToAnotherActorIsRefusedAndLeavesEverythingUntouched(Evidence evidence)
    {
        var state = evidence switch { Evidence.Prepared => "Prepared", Evidence.Submitted => "Submitted", Evidence.Completed => "Completed", _ => "AwaitingConsent" };
        await SeedClaimAsync(state, assetId: evidence == Evidence.Completed ? "42" : null, boundOperation: evidence == Evidence.DefinitionBoundToAnotherOperation ? "other-operation" : null);
        if (evidence == Evidence.AssetAuthority) await SeedAuthorityAsync();
        if (evidence == Evidence.ReserveLedger) await SeedReserveLedgerAsync();
        var before = (await _store.GetAsync(_id))!;
        var credential = evidence == Evidence.OtherOperator ? Credential(1, Guid.NewGuid()) : Credential(evidence == Evidence.StaleSession ? 30 : 1);

        var result = await _service.DiscardGenesisAsync(_id, new(before.Version, Reason, true), credential);

        result.IsError.Should().BeTrue();
        result.Code.Should().Be(GenesisDiscardCodes.NotDiscardable);
        var after = (await _store.GetAsync(_id))!;
        (after.State, after.Version).Should().Be((before.State, before.Version));
        (await _tokens.ListForNetworkAsync("Mainnet")).Result.Should().ContainSingle();
        (await _executor.QueryAsync<PlatformGenesisDiscard>(SurrealQuery<PlatformGenesisDiscard>.From())).Should().BeEmpty();
    }

    [Theory]
    [InlineData("too short", true)]
    [InlineData(Reason, false)]
    public async Task AShortReasonOrMissingConfirmationIsInvalidNotDiscardable(string reason, bool confirm)
    {
        await SeedClaimAsync("AwaitingConsent");
        var result = await _service.DiscardGenesisAsync(_id, new(0, reason, confirm), Credential(1));
        result.Code.Should().Be(GenesisDiscardCodes.InvalidRequest);
        (await _store.GetAsync(_id))!.State.Should().Be("AwaitingConsent");
    }

    private PlatformToken Definition(string total) => new()
    {
        Id = PlatformToken.RecordIdFor("Algorand", "Mainnet"), Chain = "Algorand", Network = "Mainnet", Name = "Unit", UnitName = "UNT", Decimals = 2,
        TotalSupply = total, ReserveAddress = "reserve", GenesisOperationKey = "key-" + total, GenesisUserId = _operator.ToString("N"),
        ClaimedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
    };

    private SigningCredentialWitness Credential(int ageMinutes, Guid? actor = null) => new(1, "Jwt", actor ?? _operator, null, null, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(ageMinutes),
        DateTimeOffset.UtcNow.AddMinutes(20), null, null, [], false, TokenUse: AzoaClaims.TokenUseNodeOperator, OperatorCredentialRevision: 1, OperatorSessionRevision: 1);

    private async Task SeedClaimAsync(string state, bool withExpiredAbsentProof = false, string? assetId = null, string? boundOperation = null)
    {
        _id = FungibleCreationIdentity.OperationId(_operator, null, Key);
        var intent = new FungibleCreationIntent(_id, 0, _operator, null, "Algorand", ChainNetwork.Mainnet, "reserve",
            SigningContext.PlatformFor("Algorand") with { Scope = AzoaScopes.TokenCreateSign }, "Unit", "UNT", "2000000000", 2, false, "reserve", "reserve", "reserve", "reserve");
        var definitionId = PlatformToken.RecordIdFor("Algorand", "Mainnet");
        var purpose = new PlatformGenesisAuthority(1, Credential(1), definitionId, Key, PlatformGenesisIdentity.DefinitionHash(intent, Key), "genesis");
        var command = new FungibleCreationCommand(_operator, null, Key, Guid.Empty, "reserve", false, "PlatformReserve", null, intent, GenesisAuthority: purpose);
        await Execute(SurrealWriter.Create(new PlatformToken { Id = definitionId, Chain = "Algorand", Network = "Mainnet", Name = "Unit", UnitName = "UNT",
            Decimals = 2, TotalSupply = "2000000000", ReserveAddress = "reserve", GenesisOperationKey = Key, GenesisUserId = $"user:{_operator:N}",
            CreationOperationId = boundOperation ?? _id, ClaimedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow }));
        var prepared = state is "AwaitingConsent" ? null : new PreparedFungibleCreation("prep", "tx-1", "c2lnbmVk", "genesis", intent);
        var observation = withExpiredAbsentProof ? new FungibleCreationObservation("ExpiredAbsent", "tx-1", "genesis", EvidenceJson: "{\"lastValidPassed\":true}") : null;
        await Execute(SurrealWriter.Create(new FungibleCreationOperation { Id = _id, ActorUserId = _operator.ToString("N"), RequestHash = CanonicalJson.Hash(command),
            RequestJson = JsonSerializer.Serialize(command), IntentJson = JsonSerializer.Serialize(intent), State = state, AssetId = assetId,
            PreparedJson = prepared is null ? null : JsonSerializer.Serialize(prepared), ObservationJson = observation is null ? null : JsonSerializer.Serialize(observation),
            QuoteExpiresAt = DateTimeOffset.UtcNow, AcceptedAt = DateTimeOffset.UnixEpoch, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow }));
    }

    private Task SeedAuthorityAsync() => Execute(SurrealWriter.Create(new FungibleAssetAuthority { Id = "authority", OperationId = _id, IssuerUserId = _operator.ToString("N"),
        ChainType = "Algorand", Network = "Mainnet", ProtocolIdentity = "genesis", AssetId = "42", CreatorAddress = "reserve", CreationTransactionId = "tx-1",
        IntentHash = "h", IntentJson = "{}", EvidenceJson = "{}", CreatedAt = DateTimeOffset.UtcNow }));

    private Task SeedReserveLedgerAsync() => Execute(SurrealWriter.Create(new PlatformReserveLedger { Id = PlatformReserveLedger.RecordIdFor("Algorand", "Mainnet", "42"),
        AssetId = "42", Chain = "Algorand", Network = "Mainnet", ReserveAddress = "reserve", UnitName = "UNT", Decimals = 2, TotalSupply = "2000000000",
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow }));

    private async Task Execute(SurrealQuery query) => (await _executor.ExecuteAsync(query)).EnsureAllOk();
}
