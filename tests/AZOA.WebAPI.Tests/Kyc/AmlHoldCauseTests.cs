using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.OperatorAttestation;
using FluentAssertions;
using Moq;

namespace AZOA.WebAPI.Tests.Kyc;

/// <summary>The operator-visible hold cause for each screening-ledger state; see Services/Kyc/AGENTS.md §gate-diagnosis.</summary>
public sealed class AmlHoldCauseTests
{
    private static KycScreeningResult Row(KycScreeningDecision decision, string lineage = "l1") => new()
    {
        Id = Guid.NewGuid().ToString("N"), LineageKey = lineage, Decision = decision, ScreenedAt = DateTimeOffset.UtcNow,
    };

    public static TheoryData<string, string?> Ledgers() => new()
    {
        { "empty", null },
        { "clear", null },
        { "hit", AmlHoldCauses.UnresolvedHit },
        { "manual-review", AmlHoldCauses.LineageNotCleared },
        { "unreadable", AmlHoldCauses.LedgerUnreadable },
        { "row-limit", AmlHoldCauses.RowLimitReached },
    };

    [Theory]
    [MemberData(nameof(Ledgers))]
    public async Task Each_ledger_state_names_its_cause(string ledger, string? expected)
    {
        var store = new Mock<IKycScreeningStore>();
        AZOAResult<IReadOnlyList<KycScreeningResult>> rows = ledger switch
        {
            "empty" => AZOAResult<IReadOnlyList<KycScreeningResult>>.Success([]),
            "clear" => AZOAResult<IReadOnlyList<KycScreeningResult>>.Success([Row(KycScreeningDecision.NO_HIT)]),
            "hit" => AZOAResult<IReadOnlyList<KycScreeningResult>>.Success([Row(KycScreeningDecision.NO_HIT, "a"), Row(KycScreeningDecision.HIT, "b")]),
            "manual-review" => AZOAResult<IReadOnlyList<KycScreeningResult>>.Success([Row(KycScreeningDecision.MANUAL_REVIEW)]),
            "unreadable" => AZOAResult<IReadOnlyList<KycScreeningResult>>.Failure("down"),
            _ => AZOAResult<IReadOnlyList<KycScreeningResult>>.Success(Enumerable.Range(0, 500).Select(_ => Row(KycScreeningDecision.NO_HIT)).ToList()),
        };
        store.Setup(s => s.GetResultsForUserAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(rows);

        (await AmlHoldGuard.HoldCauseAsync(store.Object, Guid.NewGuid(), null, CancellationToken.None)).Should().Be(expected);
        (await AmlHoldGuard.HasHoldAsync(store.Object, Guid.NewGuid(), null, CancellationToken.None)).Should().Be(expected is not null);
    }

    [Fact]
    public async Task A_tenant_scope_only_read_ignores_a_node_scope_hold()
    {
        var tenant = Guid.NewGuid();
        var store = new Mock<IKycScreeningStore>();
        store.Setup(s => s.GetResultsForUserAsync(It.IsAny<Guid>(), tenant, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<IReadOnlyList<KycScreeningResult>>.Success([]));
        store.Setup(s => s.GetResultsForUserAsync(It.IsAny<Guid>(), null, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<IReadOnlyList<KycScreeningResult>>.Success([Row(KycScreeningDecision.HIT)]));

        (await AmlHoldGuard.HoldCauseAsync(store.Object, Guid.NewGuid(), tenant, CancellationToken.None, includeNodeScope: false)).Should().BeNull();
        (await AmlHoldGuard.HoldCauseAsync(store.Object, Guid.NewGuid(), tenant, CancellationToken.None)).Should().Be(AmlHoldCauses.UnresolvedHit);
    }
}
