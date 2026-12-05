using System.Numerics;
using System.Reflection;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Reserve;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.IntegrationTests.Http.Infrastructure;

/// <summary>
/// Makes a flow host look genesised for the per-checkout credit probe: the platform unit and its reserve ledger (declared, non-empty
/// <c>on-ramp</c> partition) answer from a fixed unit; every other member forwards to the real service. The node price is NOT faked:
/// the flow registers it through <c>POST api/operator/fiat/price-schedule</c>. Real genesis needs on-chain evidence, which is the edge.
/// The unit only reads as genesised inside <see cref="Switch.Open"/>, so the rest of the flow keeps its un-genesised host.
/// </summary>
public static class CreditableNodeEdge
{
    /// <summary>Whether the unit currently reads as genesised; flipped by the test around the one call that needs it.</summary>
    public sealed class Switch
    {
        private volatile bool _open;

        public bool IsOpen => _open;

        /// <summary>Genesised until the returned scope is disposed.</summary>
        public IDisposable Open()
        {
            _open = true;
            return new Closer(this);
        }

        private sealed class Closer(Switch owner) : IDisposable
        {
            public void Dispose() => owner._open = false;
        }
    }

    public const string ChainType = "Algorand";
    public const string AssetId = "742000001";
    private const string Network = "Testnet";
    private const string ReserveAddress = "RESERVEADDRESSNOTAREALONE";

    /// <summary>Wraps the registered <see cref="IPlatformTokenGenesis"/> and <see cref="IPlatformReserve"/> so the unit and partition read as declared.</summary>
    public static void Apply(IServiceCollection services)
    {
        services.AddSingleton<Switch>();
        Wrap<IPlatformTokenGenesis>(services, "GetStateAsync", _ => Task.FromResult(AZOAResult<PlatformTokenState>.Success(Unit())));
        Wrap<IPlatformReserve>(services, "GetLedgerAsync", _ => Task.FromResult(AZOAResult<PlatformReserveLedger>.Success(Ledger())));
    }

    private static PlatformTokenState Unit() => new(
        new PlatformTokenDefinition(
            ChainType, Network, AssetId, PlatformTokenGenesisDefaults.Name, PlatformTokenGenesisDefaults.UnitName,
            PlatformTokenGenesisDefaults.Decimals, new BigInteger(PlatformTokenGenesisDefaults.TotalBaseUnits),
            ReserveAddress, DateTimeOffset.UtcNow.AddDays(-30)),
        new PlatformTokenSupply(
            new BigInteger(PlatformTokenGenesisDefaults.TotalBaseUnits), BigInteger.Zero, BigInteger.Zero,
            new BigInteger(PlatformTokenGenesisDefaults.TotalBaseUnits)));

    private static PlatformReserveLedger Ledger() => new()
    {
        Id = PlatformReserveLedger.RecordIdFor(ChainType, Network, AssetId),
        AssetId = AssetId,
        Chain = ChainType,
        Network = Network,
        ReserveAddress = ReserveAddress,
        TotalSupply = "2000000000",
        Partitions = ReservePartitionCodec.Encode(new Dictionary<string, ReservePartitionCounters>(StringComparer.Ordinal)
        {
            ["on-ramp"] = ReservePartitionCounters.Declaring(new BigInteger(1_000_000)),
        }),
        Version = 1,
    };

    private static void Wrap<T>(IServiceCollection services, string member, Func<object?[], object?> answer) where T : class
    {
        var original = services.Last(descriptor => descriptor.ServiceType == typeof(T));
        services.Remove(original);
        services.Add(ServiceDescriptor.Describe(typeof(T), provider =>
        {
            var inner = (T)(original.ImplementationFactory?.Invoke(provider)
                ?? original.ImplementationInstance
                ?? ActivatorUtilities.CreateInstance(provider, original.ImplementationType!));
            var proxy = DispatchProxy.Create<T, ForwardingProxy<T>>();
            ((ForwardingProxy<T>)(object)proxy).Configure(inner, member, answer, provider.GetRequiredService<Switch>());
            return proxy;
        }, original.Lifetime));
    }

    /// <summary>Forwards every call to the real service except one member, which answers from the fixed unit.</summary>
    public class ForwardingProxy<T> : DispatchProxy where T : class
    {
        private T _inner = null!;
        private string _member = string.Empty;
        private Func<object?[], object?> _answer = _ => null;
        private Switch _switch = null!;

        internal void Configure(T inner, string member, Func<object?[], object?> answer, Switch gate)
            => (_inner, _member, _answer, _switch) = (inner, member, answer, gate);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (_switch.IsOpen && targetMethod.Name == _member) return _answer(args ?? []);
            try { return targetMethod.Invoke(_inner, args); }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
