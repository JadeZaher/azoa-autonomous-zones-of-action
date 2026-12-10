// SPDX-License-Identifier: UNLICENSED

using System.Numerics;
using System.Security.Claims;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Managers;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Services.Reserve;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace AZOA.WebAPI.Tests.Exchange;

public sealed class ExchangeTenantReadTests
{
    private const string Chain = "Algorand";
    private const string PlatformAssetId = "778954680";
    private const string ProjectReference = "proj-001";
    private const string TreasuryAddress = "TREASURYADDR123";
    private const string WalletAddress = "WALLETADDR456";

    private static readonly Guid TenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherTenantId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid MemberId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Read_endpoints_require_api_key_with_exchange_scope(bool isApiKey, bool hasScope)
    {
        var controller = CreateController(isApiKey: isApiKey, hasSwapScope: hasScope);

        var unit = await controller.GetPlatformUnit(CancellationToken.None);
        var treasury = await controller.GetProjectTreasuryBalance(Chain, ProjectReference, PlatformAssetId, CancellationToken.None);
        var holding = await controller.GetParticipantHolding(MemberId, Chain, PlatformAssetId, CancellationToken.None);

        StatusOf(unit).Should().Be(StatusCodes.Status403Forbidden);
        StatusOf(treasury).Should().Be(StatusCodes.Status403Forbidden);
        StatusOf(holding).Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task Read_endpoints_refuse_conflicting_acting_tenant_claim()
    {
        var controller = CreateController(actingTenantId: OtherTenantId);

        var unit = await controller.GetPlatformUnit(CancellationToken.None);
        var treasury = await controller.GetProjectTreasuryBalance(Chain, ProjectReference, PlatformAssetId, CancellationToken.None);
        var holding = await controller.GetParticipantHolding(MemberId, Chain, PlatformAssetId, CancellationToken.None);

        StatusOf(unit).Should().Be(StatusCodes.Status403Forbidden);
        StatusOf(treasury).Should().Be(StatusCodes.Status403Forbidden);
        StatusOf(holding).Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task GetPlatformUnit_returns_active_definition_without_internal_fields()
    {
        var genesis = new Mock<IPlatformTokenGenesis>();
        var activatedAt = new DateTimeOffset(2026, 12, 5, 20, 3, 13, TimeSpan.Zero);
        genesis.Setup(g => g.GetStateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<PlatformTokenState>.Success(new PlatformTokenState(
                new PlatformTokenDefinition(Chain, "TestNet", PlatformAssetId, "Arda", "ARDA", 2, new BigInteger(2_000_000_000), "RESERVEADDR", activatedAt),
                new PlatformTokenSupply(new BigInteger(2_000_000_000), BigInteger.Zero, BigInteger.Zero, new BigInteger(2_000_000_000)))));

        var controller = CreateController(platformToken: genesis.Object);
        var response = await controller.GetPlatformUnit(CancellationToken.None);

        var ok = response.Result.Should().BeOfType<OkObjectResult>().Which;
        var envelope = ok.Value.Should().BeOfType<AZOAResult<ExchangePlatformUnitResponse>>().Which;
        envelope.IsError.Should().BeFalse();
        envelope.Result.Should().Be(new ExchangePlatformUnitResponse(
            PlatformAssetId, "ARDA", 2, Chain, "TestNet", activatedAt));
    }

    [Fact]
    public async Task GetPlatformUnit_returns_404_when_not_genesised()
    {
        var genesis = new Mock<IPlatformTokenGenesis>();
        genesis.Setup(g => g.GetStateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<PlatformTokenState>.FailureWithCode(
                "No platform unit exists.", PlatformTokenGenesisCodes.NotGenesised));

        var controller = CreateController(platformToken: genesis.Object);
        var response = await controller.GetPlatformUnit(CancellationToken.None);

        StatusOf(response).Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task GetProjectTreasuryBalance_returns_balance_for_owned_treasury()
    {
        var treasuries = new Mock<IProjectTreasury>();
        treasuries.Setup(t => t.FindAsync(
                It.Is<ProjectTreasuryReference>(r => r.TenantId == TenantId && r.ProjectReference == ProjectReference && r.ChainType == Chain),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<ProjectTreasuryAccount>.Success(
                new ProjectTreasuryAccount(Chain, TenantId, ProjectReference, TreasuryAddress, "v1", ProjectTreasuryStatus.Open)));
        treasuries.Setup(t => t.GetBalanceAsync(
                It.Is<ProjectTreasuryReference>(r => r.TenantId == TenantId && r.ProjectReference == ProjectReference),
                PlatformAssetId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<string>.Success("45000"));

        var controller = CreateController(projectTreasuries: treasuries.Object);
        var response = await controller.GetProjectTreasuryBalance(Chain, ProjectReference, PlatformAssetId, CancellationToken.None);

        var ok = response.Result.Should().BeOfType<OkObjectResult>().Which;
        var body = ok.Value.Should().BeOfType<AZOAResult<ExchangeProjectTreasuryBalanceResponse>>().Which.Result!;
        body.ProjectReference.Should().Be(ProjectReference);
        body.ChainType.Should().Be(Chain);
        body.Address.Should().Be(TreasuryAddress);
        body.AssetId.Should().Be(PlatformAssetId);
        body.BalanceBaseUnits.Should().Be("45000");
    }

    [Fact]
    public async Task GetProjectTreasuryBalance_returns_404_when_treasury_belongs_to_another_tenant_or_is_missing()
    {
        var treasuries = new Mock<IProjectTreasury>();
        treasuries.Setup(t => t.FindAsync(It.IsAny<ProjectTreasuryReference>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<ProjectTreasuryAccount>.Success(
                new ProjectTreasuryAccount(Chain, OtherTenantId, ProjectReference, TreasuryAddress, "v1", ProjectTreasuryStatus.Open)));

        var controller = CreateController(projectTreasuries: treasuries.Object);
        var response = await controller.GetProjectTreasuryBalance(Chain, ProjectReference, PlatformAssetId, CancellationToken.None);

        StatusOf(response).Should().Be(StatusCodes.Status404NotFound);
        treasuries.Verify(t => t.GetBalanceAsync(It.IsAny<ProjectTreasuryReference>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetParticipantHolding_refuses_403_when_live_consent_is_absent()
    {
        var wallets = new Mock<IWalletStore>();
        var controller = CreateController(consentGiven: false, wallets: wallets.Object);

        var response = await controller.GetParticipantHolding(MemberId, Chain, PlatformAssetId, CancellationToken.None);

        StatusOf(response).Should().Be(StatusCodes.Status403Forbidden);
        wallets.Verify(w => w.GetByUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetParticipantHolding_refuses_503_when_consent_gate_is_missing()
    {
        var controller = CreateController(includeConsentGate: false);

        var response = await controller.GetParticipantHolding(MemberId, Chain, PlatformAssetId, CancellationToken.None);

        StatusOf(response).Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task GetParticipantHolding_returns_404_when_consented_member_has_no_wallet_on_chain()
    {
        var wallets = new Mock<IWalletStore>();
        wallets.Setup(w => w.GetByUserAsync(MemberId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<IEnumerable<IWallet>>.Success(Array.Empty<IWallet>()));

        var controller = CreateController(wallets: wallets.Object, providers: new Mock<IBlockchainProviderFactory>().Object);
        var response = await controller.GetParticipantHolding(MemberId, Chain, PlatformAssetId, CancellationToken.None);

        StatusOf(response).Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task GetParticipantHolding_returns_503_when_provider_fails_rather_than_fabricating_zero()
    {
        var wallets = WalletsFor(MemberId, Chain, WalletAddress);
        var provider = new Mock<IBlockchainProvider>();
        provider.Setup(p => p.GetBalanceAsync(WalletAddress, PlatformAssetId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<string>.Failure("Algod offline"));

        var factory = FactoryFor(Chain, provider.Object);
        var controller = CreateController(wallets: wallets.Object, providers: factory.Object);

        var response = await controller.GetParticipantHolding(MemberId, Chain, PlatformAssetId, CancellationToken.None);

        StatusOf(response).Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task GetParticipantHolding_returns_live_chain_holding_for_consented_member_default_wallet()
    {
        var wallets = new Mock<IWalletStore>();
        var secondary = new Wallet { Id = Guid.NewGuid(), UserId = MemberId, ChainType = Chain, Address = "SECONDARYADDR", IsDefault = false };
        var primary = new Wallet { Id = Guid.NewGuid(), UserId = MemberId, ChainType = Chain, Address = WalletAddress, IsDefault = true };
        wallets.Setup(w => w.GetByUserAsync(MemberId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<IEnumerable<IWallet>>.Success(new IWallet[] { secondary, primary }));

        var provider = new Mock<IBlockchainProvider>();
        provider.Setup(p => p.GetBalanceAsync(WalletAddress, PlatformAssetId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<string>.Success("12345"));

        var factory = FactoryFor(Chain, provider.Object);
        var controller = CreateController(wallets: wallets.Object, providers: factory.Object);

        var response = await controller.GetParticipantHolding(MemberId, Chain, PlatformAssetId, CancellationToken.None);

        var ok = response.Result.Should().BeOfType<OkObjectResult>().Which;
        var body = ok.Value.Should().BeOfType<AZOAResult<ExchangeParticipantHoldingResponse>>().Which.Result!;
        body.UserId.Should().Be(MemberId);
        body.ChainType.Should().Be(Chain);
        body.AssetId.Should().Be(PlatformAssetId);
        body.WalletAddress.Should().Be(WalletAddress);
        body.BalanceBaseUnits.Should().Be("12345");
    }

    private static Mock<IWalletStore> WalletsFor(Guid userId, string chainType, string address)
    {
        var wallets = new Mock<IWalletStore>();
        wallets.Setup(w => w.GetByUserAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<IEnumerable<IWallet>>.Success(new IWallet[]
            {
                new Wallet { Id = Guid.NewGuid(), UserId = userId, ChainType = chainType, Address = address, IsDefault = true },
            }));
        return wallets;
    }

    private static Mock<IBlockchainProviderFactory> FactoryFor(string chainType, IBlockchainProvider provider)
    {
        var factory = new Mock<IBlockchainProviderFactory>();
        factory.SetupGet(f => f.DefaultNetwork).Returns(ChainNetwork.Testnet);
        factory.Setup(f => f.GetProvider(chainType, ChainNetwork.Testnet)).Returns(provider);
        return factory;
    }

    private static int StatusOf<T>(ActionResult<T> result) => result.Result switch
    {
        ObjectResult objectResult when objectResult.StatusCode is { } code => code,
        StatusCodeResult statusResult => statusResult.StatusCode,
        _ => throw new InvalidOperationException($"Unexpected action result {result.Result?.GetType().Name}"),
    };

    private static ExchangeController CreateController(
        bool isApiKey = true,
        bool hasSwapScope = true,
        bool consentGiven = true,
        bool includeConsentGate = true,
        Guid? actingTenantId = null,
        IProjectTreasury? projectTreasuries = null,
        IWalletStore? wallets = null,
        IBlockchainProviderFactory? providers = null,
        IPlatformTokenGenesis? platformToken = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, TenantId.ToString()),
            new("UserId", TenantId.ToString()),
        };
        if (isApiKey)
        {
            claims.Add(new Claim("AuthMethod", "ApiKey"));
            claims.Add(new Claim("ApiKeyId", Guid.NewGuid().ToString()));
        }
        if (hasSwapScope)
        {
            claims.Add(new Claim("scope", ReserveExchangeManager.ExchangeSigningScope));
        }
        if (actingTenantId is { } acting)
        {
            claims.Add(new Claim("act_as_tenant", acting.ToString()));
        }

        ITenantConsentGate? gate = null;
        if (includeConsentGate)
        {
            var gateMock = new Mock<ITenantConsentGate>();
            gateMock.Setup(g => g.EnsureAllowedAsync(
                    It.Is<SigningContext>(ctx =>
                        ctx.IsTenantDriven
                        && ctx.ActingTenantId == TenantId
                        && ctx.GrantorUserId == MemberId
                        && ctx.Scope == ReserveExchangeManager.ExchangeSigningScope),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(consentGiven ? new AZOAResult<bool> { Result = true } : AZOAResult<bool>.Failure("No live consent."));
            gate = gateMock.Object;
        }

        return new ExchangeController(
            new Mock<IReserveExchangeManager>().Object,
            gate,
            signing: null,
            retiredRows: null,
            projectTreasuries: projectTreasuries,
            wallets: wallets,
            providers: providers,
            platformToken: platformToken)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")),
                },
            },
        };
    }
}
