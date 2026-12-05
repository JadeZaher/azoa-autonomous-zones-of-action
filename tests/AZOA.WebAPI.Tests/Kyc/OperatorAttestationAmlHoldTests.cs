// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Providers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.OperatorAttestation;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Kyc;
using AZOA.WebAPI.Settings;
using AZOA.WebAPI.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;

namespace AZOA.WebAPI.Tests.Kyc;

/// <summary>A testing-only operator attestation never masks an AML hold, with or without vendor evidence.</summary>
public sealed class OperatorAttestationAmlHoldTests
{
    private const string ProviderKey = "veriff";
    private const string Lineage = "current-approved-attempt";

    private sealed class FixedReader(bool live) : IOperatorAttestationReader
    {
        public Task<LiveOperatorAttestation?> GetLiveAsync(string kind, Guid subjectId, CancellationToken ct = default)
            => Task.FromResult(live
                ? new LiveOperatorAttestation(kind, subjectId, VerificationSources.OperatorAttested, "legacy-operator", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1))
                : null);

        public async Task<OperatorAttestationReading?> ReadAsync(string kind, Guid subjectId, CancellationToken ct = default)
            => await GetLiveAsync(kind, subjectId, ct) is { } live2 ? new OperatorAttestationReading(live2, true) : null;
    }

    private static KycGateService Gate(Guid userId, KycSubmission? submission, InMemoryKycScreeningStore screening, bool attested)
    {
        var store = new Mock<IKycStore>();
        var result = new AZOAResult<KycSubmission> { Result = submission };
        store.Setup(item => item.GetLatestSubmissionAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(result);
        store.Setup(item => item.GetLatestSubmissionByUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(result);

        var provider = new Mock<IKycProviderService>();
        provider.SetupGet(item => item.Provider).Returns(KycProvider.VERIFF);
        provider.SetupGet(item => item.ProviderKey).Returns(ProviderKey);
        provider.Setup(item => item.GetCapabilities()).Returns(new KycProviderCapabilitiesModel
        {
            Provider = KycProvider.VERIFF,
            ProviderKey = ProviderKey,
            Available = true,
        });
        var settings = new KycSettings
        {
            Provider = ProviderKey,
            ApprovalPolicy = new KycApprovalPolicySettings
            {
                PolicyVersion = "production-v1",
                AssuranceLevel = "substantial",
                TrustedProviderKeys = [ProviderKey],
            },
        };
        var registry = new Mock<IKycProviderRegistry>();
        registry.Setup(item => item.ResolveNodeDefault())
            .Returns(AZOAResult<KycProviderResolution>.Success(new KycProviderResolution(provider.Object, settings, null, 0, 0, ProviderKey)));

        return new KycGateService(store.Object, screening, provider.Object, registry.Object, Options.Create(settings),
            Mock.Of<IHostEnvironment>(environment => environment.EnvironmentName == Environments.Production), new FixedReader(attested));
    }

    private static KycSubmission Approved(Guid userId) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        UserId = userId.ToString("N"),
        Provider = KycProvider.VERIFF,
        ProviderKey = ProviderKey,
        ProviderResult = KycApprovalTrust.CreateEnvelope(new KycApprovalProfile(KycProvider.VERIFF, ProviderKey, "production-v1", "substantial")),
        AmlLineageKey = Lineage,
        Status = KycStatus.APPROVED,
        ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
    };

    [Fact]
    public async Task Vendor_approval_with_an_open_aml_review_stays_shut_despite_an_attestation()
    {
        var userId = Guid.NewGuid();
        var screening = new InMemoryKycScreeningStore();
        screening.SeedResult(userId, null, KycScreeningDecision.MANUAL_REVIEW, lineageKey: Lineage);

        var gate = Gate(userId, Approved(userId), screening, attested: true);

        (await gate.RequireVerifiedAsync(userId)).IsError.Should().BeTrue();
        (await gate.RequireCurrentApprovalAsync(userId)).IsError.Should().BeTrue();
    }

    [Fact]
    public async Task Attestation_without_vendor_evidence_stays_shut_while_an_aml_review_is_open()
    {
        var userId = Guid.NewGuid();
        var screening = new InMemoryKycScreeningStore();
        screening.SeedResult(userId, null, KycScreeningDecision.HIT, lineageKey: "earlier-attempt");

        var gate = Gate(userId, null, screening, attested: true);

        (await gate.RequireVerifiedAsync(userId)).IsError.Should().BeTrue();
        (await gate.DiagnoseKycAsync(userId, null, true)).Should().Be(KycGateDiagnosis.Kyc(false, KycGateFactors.AmlHold, KycGateFactors.OperatorAttestation, "unresolved-hit"));
    }

    [Fact]
    public async Task Attestation_without_vendor_evidence_and_without_an_aml_hold_opens_the_gate()
    {
        var userId = Guid.NewGuid();
        var gate = Gate(userId, null, new InMemoryKycScreeningStore(), attested: true);

        (await gate.RequireVerifiedAsync(userId)).IsError.Should().BeFalse();
        (await gate.DiagnoseKycAsync(userId, null, true)).Factor.Should().Be(KycGateFactors.OperatorAttestation);
    }

    [Fact]
    public async Task An_unreadable_screening_ledger_is_a_hold()
    {
        var userId = Guid.NewGuid();
        var screening = new InMemoryKycScreeningStore { FailReads = true };

        (await Gate(userId, null, screening, attested: true).RequireVerifiedAsync(userId)).IsError.Should().BeTrue();
    }

    /// <summary>Vendor-approved rows of the diagnosis invariant: the diagnosis verdict is the gate verdict, with the cause named.</summary>
    [Theory]
    [InlineData(null, false, true, "vendor-approved", null)]
    [InlineData(KycScreeningDecision.HIT, false, false, "aml-hold", "unresolved-hit")]
    [InlineData(KycScreeningDecision.MANUAL_REVIEW, false, false, "aml-hold", "lineage-not-cleared")]
    [InlineData(null, true, false, "aml-hold", "lineage-not-cleared")]
    public async Task A_vendor_approval_is_diagnosed_exactly_as_the_gate_decides(
        KycScreeningDecision? screening, bool nullLineage, bool allowed, string factor, string? cause)
    {
        var userId = Guid.NewGuid();
        var store = new InMemoryKycScreeningStore();
        store.SeedResult(userId, null, screening ?? KycScreeningDecision.NO_HIT, lineageKey: Lineage);
        var submission = Approved(userId);
        if (nullLineage) submission.AmlLineageKey = null;
        var gate = Gate(userId, submission, store, attested: false);

        var diagnosis = await gate.DiagnoseKycAsync(userId, null, true);
        diagnosis.Allowed.Should().Be(!(await gate.RequireCurrentApprovalAsync(userId)).IsError);
        diagnosis.Should().Be(allowed
            ? KycGateDiagnosis.Kyc(true, factor)
            : KycGateDiagnosis.Kyc(false, factor, KycGateFactors.VendorApproved, cause));
    }

    [Fact]
    public async Task An_unreadable_kyc_store_refuses_as_store_unreadable_not_as_an_aml_hold()
    {
        var store = new Mock<IKycStore>();
        store.Setup(item => item.GetLatestSubmissionAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<KycSubmission>.Failure("down"));
        var settings = new KycSettings { Provider = ProviderKey };
        var gate = new KycGateService(store.Object, new InMemoryKycScreeningStore(), Mock.Of<IKycProviderService>(), Mock.Of<IKycProviderRegistry>(),
            Options.Create(settings), Mock.Of<IHostEnvironment>(), new FixedReader(true));

        (await gate.DiagnoseKycAsync(Guid.NewGuid(), null, true)).Should().Be(KycGateDiagnosis.Kyc(false, KycGateFactors.StoreUnreadable));
    }
}
