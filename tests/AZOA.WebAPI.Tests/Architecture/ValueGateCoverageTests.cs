using System.Reflection;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Services.Kyc;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Architecture;

/// <summary>
/// Value paths must reach the KYC decision only through the risk-hold-wrapped <see cref="IRealValueKycGate"/>
/// (RV-L2 L2-8 / RV-X X-2); see Architecture/AGENTS.md §value-gate-coverage.
/// </summary>
public sealed class ValueGateCoverageTests
{
    [Fact]
    public void No_production_service_depends_on_the_unwrapped_kyc_gate()
    {
        var offenders = typeof(Program).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && type != typeof(KycGateService))
            .Where(type => type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Any(constructor => constructor.GetParameters().Any(parameter => parameter.ParameterType == typeof(IKycGateService))))
            .Select(type => type.FullName)
            .ToList();

        offenders.Should().BeEmpty("IKycGateService is the bare KYC decision; a value path built on it skips the reversal risk hold");
    }

    [Fact]
    public void Every_kyc_gate_implementation_is_the_one_shared_evaluation_or_its_risk_hold_decorator()
    {
        // A second implementation would be a KYC entry point that need not honour the invite/operator attestations or the AML guard.
        var implementations = typeof(Program).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false }
                && (typeof(IRealValueKycGate).IsAssignableFrom(type) || typeof(IKycGateService).IsAssignableFrom(type)
                    || typeof(IValueAccessService).IsAssignableFrom(type)
                    || typeof(IKycGateDiagnostics).IsAssignableFrom(type)))
            .Select(type => type.FullName)
            .ToList();

        implementations.Should().BeEquivalentTo(
            typeof(KycGateService).FullName,
            typeof(AZOA.WebAPI.Services.Fiat.Reversal.RiskHoldValueGate).FullName,
            typeof(ValueAccessService).FullName,
            typeof(ValueGateDiagnostics).FullName);
    }
}
