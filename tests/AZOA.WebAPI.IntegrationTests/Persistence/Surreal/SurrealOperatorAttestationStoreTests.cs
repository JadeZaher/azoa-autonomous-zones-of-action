using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.IntegrationTests.Persistence.Surreal;

/// <summary>The attestation row and its audit commit together, and a concurrent writer at the same version loses without a stray audit row.</summary>
public sealed class SurrealOperatorAttestationStoreTests(AZOATestWebApplicationFactory factory) : IntegrationTestBase(factory)
{
    private static OperatorVerificationAttestation Row(Guid subject, long version) => new()
    {
        Id = $"kyc_{subject:N}",
        Kind = "kyc",
        SubjectId = subject.ToString("N"),
        Reason = "store test",
        AttestedBy = "legacy-operator",
        AttestedAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
        Posture = "simulated",
        Version = version,
    };

    private static OperatorVerificationAttestationAudit Audit(Guid subject, string outcome) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Action = "attest",
        Outcome = outcome,
        Kind = "kyc",
        SubjectId = subject.ToString("N"),
        Actor = "legacy-operator",
        Posture = "simulated",
    };

    [Fact]
    public async Task Stale_version_is_refused_by_the_throw_guard_and_rolls_back_its_audit_row()
    {
        var subject = Guid.NewGuid();
        using var scope = Factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IOperatorVerificationAttestationStore>();
        (await store.TryAttestAsync(Row(subject, 0), null, Audit(subject, "ok"))).Should().BeTrue();

        (await store.TryAttestAsync(Row(subject, 5), expectedVersion: 3, Audit(subject, "ok"))).Should().BeFalse("version 3 is not current");

        (await store.GetAsync("kyc", subject))!.Version.Should().Be(0);
        (await store.ListAuditAsync("kyc", subject, 10)).Should().ContainSingle("the refused write must leave no audit row");
    }

    [Fact]
    public async Task Concurrent_first_attestations_have_one_winner()
    {
        var subject = Guid.NewGuid();
        using var scope = Factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IOperatorVerificationAttestationStore>();

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            store.TryAttestAsync(Row(subject, 0), null, Audit(subject, "ok"))));

        results.Count(won => won).Should().Be(1);
        (await store.ListAuditAsync("kyc", subject, 10)).Should().ContainSingle();
    }
}
