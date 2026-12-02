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
        (await gate.GetKycStatusAsync(userId)).IsError.Should().BeTrue("the attested status must not read APPROVED over an AML hold");
    }

    [Fact]
    public async Task Attestation_without_vendor_evidence_and_without_an_aml_hold_opens_the_gate()
    {
        var userId = Guid.NewGuid();
        var gate = Gate(userId, null, new InMemoryKycScreeningStore(), attested: true);

        (await gate.RequireVerifiedAsync(userId)).IsError.Should().BeFalse();
        (await gate.GetKycStatusAsync(userId)).Result.Should().Be(KycStatus.APPROVED);
    }

    [Fact]
    public async Task An_unreadable_screening_ledger_is_a_hold()
    {
        var userId = Guid.NewGuid();
        var screening = new InMemoryKycScreeningStore { FailReads = true };

        (await Gate(userId, null, screening, attested: true).RequireVerifiedAsync(userId)).IsError.Should().BeTrue();
    }
}
