using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Stores.Surreal;
using FluentAssertions;
using SurrealForge.Client;
using SurrealForge.Client.Connection;
using SurrealForge.Client.Query;
using UserRow = AZOA.WebAPI.Persistence.SurrealDb.Models.User;

namespace AZOA.WebAPI.IntegrationTests.Persistence.Surreal;

public sealed class SurrealCredentialSecurityTests : IAsyncLifetime
{
    private readonly string _namespace = $"test{Guid.NewGuid():N}";
    private ISurrealConnection _connection = null!;
    private ISurrealExecutor _executor = null!;
    private SurrealUserStore _users = null!;
    private SurrealNftStore _nfts = null!;

    public async Task InitializeAsync()
    {
        await SurrealTestSchema.BootstrapAsync(_namespace, "user", "nft_ownership", "nft_asset_authority");
        _connection = new SurrealDbNetConnection(new SurrealConnectionOptions
        {
            Endpoint = SurrealTestDefaults.Endpoint,
            Namespace = _namespace,
            Database = "test",
            User = SurrealTestDefaults.User,
            Password = SurrealTestDefaults.Password,
        });
        _executor = new DefaultSurrealExecutor(_connection);
        _users = new SurrealUserStore(_executor);
        _nfts = new SurrealNftStore(_executor);
    }

    public async Task DisposeAsync()
    {
        _connection?.Dispose();
        await SurrealTestSchema.DropAsync(_namespace);
    }

    [Fact]
    public async Task TryAssignDappRoleAsync_BumpsAuthNotBeforeOnlyOnDemotion()
    {
        var userId = Guid.NewGuid();
        var id = userId.ToString("N");
        var initialWatermark = DateTimeOffset.UtcNow.AddHours(-2);
        (await _executor.ExecuteAsync(SurrealWriter.Create(new UserRow
        {
            Id = id,
            Username = id,
            Email = id + "@test.invalid",
            PasswordHash = "fixture",
            IsActive = true,
            DappRole = AzoaDappRoles.User,
            AuthNotBefore = initialWatermark,
        }))).EnsureAllOk();

        // Promotion preserves the active session watermark.
        var promoted = await _users.TryAssignDappRoleAsync(userId, AzoaDappRoles.User, AzoaDappRoles.Manager);
        promoted.IsError.Should().BeFalse(promoted.Message);
        (await _executor.QuerySingleAsync<UserRow>(SurrealQuery<UserRow>.Key(id)))!.AuthNotBefore
            .Should().BeCloseTo(initialWatermark, TimeSpan.FromMilliseconds(1));

        // Demoting manager -> developer bumps AuthNotBefore atomically.
        var halfDemoted = await _users.TryAssignDappRoleAsync(userId, AzoaDappRoles.Manager, AzoaDappRoles.Developer);
        halfDemoted.IsError.Should().BeFalse(halfDemoted.Message);
        var afterManagerLoss = (await _executor.QuerySingleAsync<UserRow>(SurrealQuery<UserRow>.Key(id)))!.AuthNotBefore!.Value;
        afterManagerLoss.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(-1));

        // Demoting developer -> user bumps AuthNotBefore again.
        await Task.Delay(25);
        var demoted = await _users.TryAssignDappRoleAsync(userId, AzoaDappRoles.Developer, AzoaDappRoles.User);
        demoted.IsError.Should().BeFalse(demoted.Message);
        var stored = await _executor.QuerySingleAsync<UserRow>(SurrealQuery<UserRow>.Key(id));
        stored!.DappRole.Should().Be(AzoaDappRoles.User);
        stored.AuthNotBefore!.Value.Should().BeOnOrAfter(afterManagerLoss);
    }

    [Fact]
    public async Task UpsertUserNFTAsync_EnforcesAtomicIssuerWriteOnceAndCurrentSingleton()
    {
        var issuer = Guid.NewGuid();
        var otherIssuer = Guid.NewGuid();
        var holder = Guid.NewGuid();
        await SeedUsersAsync(issuer, otherIssuer, holder);

        var firstId = Guid.NewGuid();
        var prior = Credential(firstId, holder, issuer, "1001");
        (await _nfts.UpsertUserNFTAsync(prior)).IsError.Should().BeFalse();

        var secondId = Guid.NewGuid();
        var conflict = Credential(firstId, holder, otherIssuer, "1001");
        var failed = await _nfts.UpsertUserNFTAsync(conflict);
        failed.IsError.Should().BeTrue("conflicting issuer must fail in-transaction without re-pointing authority");

        var replacement = Credential(secondId, holder, issuer, "1001");
        (await _nfts.UpsertUserNFTAsync(replacement)).IsError.Should().BeFalse();

        var priorRow = await _executor.QuerySingleAsync<NftOwnership>(SurrealQuery<NftOwnership>.Key(firstId.ToString("N")));
        var liveRow = await _executor.QuerySingleAsync<NftOwnership>(SurrealQuery<NftOwnership>.Key(secondId.ToString("N")));
        priorRow!.IsCurrent.Should().BeFalse();
        priorRow.IssuerUserId.Should().Be("user:" + issuer.ToString("N"));
        liveRow!.IsCurrent.Should().BeTrue();
        liveRow.IssuerUserId.Should().Be("user:" + issuer.ToString("N"));
    }

    [Fact]
    public async Task RecordCredentialRevokedAsync_CommitsOwnershipAndAuthorityTogetherAndRefusesReplayOrWrongIssuer()
    {
        var issuer = Guid.NewGuid();
        var wrongIssuer = Guid.NewGuid();
        var holder = Guid.NewGuid();
        await SeedUsersAsync(issuer, wrongIssuer, holder);

        var nftId = Guid.NewGuid();
        (await _nfts.UpsertUserNFTAsync(Credential(nftId, holder, issuer, "2002"))).IsError.Should().BeFalse();
        (await _executor.ExecuteAsync(SurrealWriter.Create(new NftAssetAuthority
        {
            Id = Guid.NewGuid().ToString("N"),
            NftId = nftId.ToString("N"),
            ChainType = "Algorand",
            Network = "Devnet",
            ProtocolIdentity = "genesis",
            ContractAddress = "CREDENTIALS",
            AssetId = "2002",
            TokenStandard = "ASA",
            IssuerUserId = issuer.ToString("N"),
            CreatorUserId = issuer.ToString("N"),
            HolderUserId = holder.ToString("N"),
            OwnerAddress = "HOLDER-ADDR",
            IssuanceLifecycleId = Guid.NewGuid().ToString("N"),
            LatestLifecycleId = Guid.NewGuid().ToString("N"),
            CreationTransactionId = "create-tx",
            LatestTransactionId = "create-tx",
            Soulbound = true,
            Burned = false,
            Revoked = false,
            Version = 1,
            UpdatedAt = DateTimeOffset.UtcNow,
        }))).EnsureAllOk();

        var wrongCaller = await _nfts.RecordCredentialRevokedAsync(nftId, wrongIssuer, "WRONG-ADDR");
        wrongCaller.IsError.Should().BeTrue();

        var revoked = await _nfts.RecordCredentialRevokedAsync(nftId, issuer, "ISSUER-ADDR");
        revoked.IsError.Should().BeFalse(revoked.Message);

        var secondRevoke = await _nfts.RecordCredentialRevokedAsync(nftId, issuer, "ISSUER-ADDR");
        secondRevoke.IsError.Should().BeTrue("an inactive/already-revoked credential must fail the guard");

        var storedOwnership = await _executor.QuerySingleAsync<NftOwnership>(SurrealQuery<NftOwnership>.Key(nftId.ToString("N")));
        storedOwnership!.UserId.Should().Be("user:" + issuer.ToString("N"));
        storedOwnership.CurrentOwner.Should().Be("ISSUER-ADDR");
        storedOwnership.IsCurrent.Should().BeTrue();
        storedOwnership.IsActive.Should().BeFalse();

        var storedAuthority = (await _executor.QueryAsync<NftAssetAuthority>(
            SurrealQuery<NftAssetAuthority>.From().Where(row => row.NftId == nftId.ToString("N")))).Single();
        storedAuthority.Revoked.Should().BeTrue();
        storedAuthority.HolderUserId.Should().Be(issuer.ToString("N"));
        storedAuthority.OwnerAddress.Should().Be("ISSUER-ADDR");
    }

    private async Task SeedUsersAsync(params Guid[] ids)
    {
        foreach (var uid in ids)
        {
            var s = uid.ToString("N");
            (await _executor.ExecuteAsync(SurrealWriter.Create(new UserRow
            {
                Id = s,
                Username = s,
                Email = s + "@test.invalid",
                PasswordHash = "fixture",
                IsActive = true,
            }))).EnsureAllOk();
        }
    }

    private static UserNFT Credential(Guid id, Guid holder, Guid issuer, string tokenId) => new()
    {
        Id = id,
        UserId = holder,
        IssuerUserId = issuer,
        ChainType = "Algorand",
        NFTContractAddress = "CREDENTIALS",
        TokenId = tokenId,
        TokenStandard = "ASA",
        MetadataURI = "ipfs://credential/" + tokenId,
        IsSoulbound = true,
        IsTransferable = false,
        IsActive = true,
        CurrentOwner = "HOLDER-ADDR",
        MintedDate = DateTime.UtcNow,
    };
}
