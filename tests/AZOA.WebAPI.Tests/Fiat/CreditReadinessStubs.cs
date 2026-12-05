// SPDX-License-Identifier: UNLICENSED

using System.Numerics;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Fiat;
using AZOA.WebAPI.Services.Fiat.OnRamp;
using AZOA.WebAPI.Services.Reserve;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace AZOA.WebAPI.Tests.Fiat;

/// <summary>
/// The two facts the per-checkout capability probe reads (a node-scope price and an on-ramp partition with units left),
/// served from stores a test flips by hand. The rail runs the probe in test mode too, so every rail harness registers these;
/// the default is a node that CAN credit, and a test turns one fact off to watch the checkout refuse.
/// </summary>
internal sealed class CreditReadinessStubs
{
    private const string ChainType = "Algorand";
    private const string AssetId = "742000001";
    private const string PartitionName = "on-ramp";
    /// <summary>The day before the rail harnesses' fixed clock (2026-10-17), so the price is current, not future-dated.</summary>
    private static readonly DateTimeOffset PriceDeclared = new(2026, 10, 16, 12, 0, 0, TimeSpan.Zero);

    /// <summary>False models a node where the operator never registered the node-wide price.</summary>
    public bool NodePriceRegistered { get; set; } = true;

    /// <summary>False models a declared on-ramp partition that is fully drawn.</summary>
    public bool PartitionHasUnits { get; set; } = true;

    /// <summary>Registers the stores the probe resolves; call before building the provider.</summary>
    public IServiceCollection AddTo(IServiceCollection services)
    {
        var genesis = new Mock<IPlatformTokenGenesis>();
        genesis.Setup(store => store.GetStateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<PlatformTokenState>.Success(new PlatformTokenState(
                new PlatformTokenDefinition(
                    ChainType, "Testnet", AssetId, PlatformTokenGenesisDefaults.Name, PlatformTokenGenesisDefaults.UnitName,
                    PlatformTokenGenesisDefaults.Decimals, new BigInteger(PlatformTokenGenesisDefaults.TotalBaseUnits),
                    "RESERVEADDRESSNOTAREALONE", PriceDeclared),
                new PlatformTokenSupply(
                    new BigInteger(PlatformTokenGenesisDefaults.TotalBaseUnits), BigInteger.Zero, BigInteger.Zero,
                    new BigInteger(PlatformTokenGenesisDefaults.TotalBaseUnits)))));

        var reserve = new Mock<IPlatformReserve>();
        reserve.Setup(store => store.GetLedgerAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => AZOAResult<PlatformReserveLedger>.Success(new PlatformReserveLedger
            {
                Id = PlatformReserveLedger.RecordIdFor(ChainType, "Testnet", AssetId),
                AssetId = AssetId,
                Chain = ChainType,
                Network = "Testnet",
                ReserveAddress = "RESERVEADDRESSNOTAREALONE",
                TotalSupply = "2000000000",
                Partitions = ReservePartitionCodec.Encode(new Dictionary<string, ReservePartitionCounters>(StringComparer.Ordinal)
                {
                    [PartitionName] = ReservePartitionCounters.Declaring(PartitionHasUnits ? new BigInteger(1_000_000) : BigInteger.Zero),
                }),
                Version = 1,
            }));

        var schedules = new Mock<ITenantPriceScheduleStore>();
        schedules.Setup(store => store.GetLatestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string scope, string _, string _, CancellationToken _) => AZOAResult<RegisteredPriceSchedule?>.Success(
                NodePriceRegistered && PriceScheduleScope.IsNode(scope) ? NodePrice() : null));
        schedules.Setup(store => store.ListLatestPerScopeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => AZOAResult<IReadOnlyList<RegisteredPriceSchedule>>.Success(
                NodePriceRegistered ? [NodePrice()] : []));

        return services
            .AddSingleton(new OnRampOptions { ReservePartition = PartitionName })
            .AddScoped(_ => genesis.Object)
            .AddScoped(_ => reserve.Object)
            .AddScoped(_ => schedules.Object);
    }

    private static RegisteredPriceSchedule NodePrice() => new(
        RecordId: "tenant_price_schedule:node_1", ScopeKey: PriceScheduleScope.Node, TenantId: null, ChainType: ChainType, AssetId: AssetId,
        CurrencyCode: PriceScheduleLimits.SupportedCurrencyCode, Version: 1, UnitsPerMinorUnit: 100m, Source: "operator", Note: null,
        Status: PriceScheduleStatuses.Active, DeclaredAt: PriceDeclared, RegisteredAt: PriceDeclared);
}
