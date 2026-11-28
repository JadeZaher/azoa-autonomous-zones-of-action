using System.Net;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Helpers;
using AZOA.WebAPI.Interfaces.HostedSessions;
using AZOA.WebAPI.Interfaces.Providers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.HostedSessions;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Kyc;
using AZOA.WebAPI.Services.HostedSessions;
using AZOA.WebAPI.Services.Kyc;
using AZOA.WebAPI.Settings;
using AZOA.WebAPI.Tests.TestSupport;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace AZOA.WebAPI.Tests.Kyc;

/// <summary>
/// Didit stands alone: KYC and AML through Didit on a node with no Identomat configuration, driven through the
/// public seams (flow begin, callback controller, recovery, outcome handler, value gate) with only HTTP faked.
/// </summary>
public sealed class DiditStandaloneKycTests
{
    [Fact]
    public async Task DiditApproval_WithClearDiditAml_OpensTheGate_OnANodeWithoutIdentomat()
    {
        using var node = new Node();
        node.Http.Enqueue(_ => node.Created());
        (await node.Begin()).IsError.Should().BeFalse();
        var create = node.Http.Requests.Single();
        create.Method.Should().Be("POST");
        create.Url.Should().Be("https://verification.didit.me/v3/session/");
        create.Headers["x-api-key"].Should().Be(node.Settings.Didit.ApiKey);
        create.Headers["Idempotency-Key"].Should().Be(node.AttemptId);
        using (var wire = JsonDocument.Parse(create.Body))
        {
            wire.RootElement.GetProperty("workflow_id").GetString().Should().Be(node.Settings.Didit.WorkflowId);
            wire.RootElement.GetProperty("vendor_data").GetString().Should().Be(node.AttemptId);
        }

        node.Http.Enqueue(_ => node.Decision("Approved"));
        (await node.Deliver(node.Webhook("evt-approved", "Approved"))).Should().BeOfType<AcceptedResult>();

        node.Submission.Status.Should().Be(KycStatus.APPROVED);
        node.Submission.ExpiresAt.Should().Be(new DateTimeOffset(node.DocumentExpiry.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)),
            "an approval never outlives the document Didit verified");
        node.Binding.Verify(binding => binding.BindHostedAsync(node.User, null, KycProvider.DIDIT, "didit",
            It.Is<HostedSessionSubjectAttributes>(subject => subject.IssuingState == "ES" && subject.Citizenship == "ES"
                && subject.DocumentNumber == "CAA000000" && subject.Birthday == "1980-01-01"),
            It.IsAny<KycSubmission>(), It.IsAny<HostedSession>(), It.IsAny<CancellationToken>()), Times.Once);
        var screened = node.Screening.SavedResults.Single();
        screened.ScreeningSource.Should().Be("didit");
        screened.Decision.Should().Be(KycScreeningDecision.NO_HIT);
        screened.LineageKey.Should().Be(node.Submission.AmlLineageKey);
        node.Screening.SavedMonitors.Single().ProviderMonitorId.Should().Be(node.RemoteId);
        node.Http.Requests.Should().HaveCount(2, "one create, one authoritative decision; no Identomat call exists to make");
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeFalse();

        // Ongoing monitoring: Didit later declines the AML report; the signed callback re-reads it and the gate shuts.
        node.Http.Enqueue(_ => node.Decision("Approved", amlStatus: "Declined"));
        (await node.Deliver(node.Webhook("evt-monitoring", "Approved", webhookType: "data.updated"))).Should().BeOfType<AcceptedResult>();
        node.Submission.Status.Should().Be(KycStatus.APPROVED, "an AML change is AML evidence, not an identity decision");
        node.Screening.SavedResults.Should().HaveCount(2);
        node.Screening.SavedResults[^1].Decision.Should().Be(KycScreeningDecision.HIT);
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Theory]
    [InlineData("bad-signature")]
    [InlineData("stale-timestamp")]
    [InlineData("sandbox-environment")]
    public async Task UnauthenticatedOrForeignWebhook_IsAcknowledgedButNeverFetchesOrApproves(string damage)
    {
        using var node = new Node();
        node.Http.Enqueue(_ => node.Created());
        (await node.Begin()).IsError.Should().BeFalse();
        var body = node.Webhook("evt-1", "Approved", environment: damage == "sandbox-environment" ? "sandbox" : "live",
            timestamp: damage == "stale-timestamp" ? DateTimeOffset.UtcNow.AddMinutes(-6) : null);
        var headers = node.Signed(body);
        if (damage == "bad-signature") headers["X-Signature"] = HostedIdentityProtocol.Hmac(new string('x', 40), body);
        if (damage == "stale-timestamp") headers["X-Timestamp"] = DateTimeOffset.UtcNow.AddMinutes(-6).ToUnixTimeSeconds().ToString();

        (await node.Deliver(body, headers)).Should().BeOfType<AcceptedResult>();

        node.Http.Requests.Should().HaveCount(1, "only the create call; a rejected trigger fetches nothing");
        node.Submission.Status.Should().Be(KycStatus.PENDING);
    }

    [Fact]
    public async Task SandboxDecision_OnALiveNode_CannotApprove_AndAProductionHostRefusesSandboxConfiguration()
    {
        using var node = new Node();
        node.Http.Enqueue(_ => node.Created());
        (await node.Begin()).IsError.Should().BeFalse();
        node.Http.Enqueue(_ => node.Decision("Approved", environment: "sandbox"));

        (await node.Deliver(node.Webhook("evt-1", "Approved"))).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);

        node.Submission.Status.Should().Be(KycStatus.PENDING);
        node.Settings.Didit.ExpectedEnvironment = "sandbox";
        node.Didit.GetHostedCapabilities().MissingConfigurationKeys.Should().Contain(DiditKycSettings.ExpectedEnvironmentName);
    }

    [Fact]
    public async Task ReplayedEventId_IsANoOp()
    {
        using var node = new Node();
        node.Http.Enqueue(_ => node.Created());
        (await node.Begin()).IsError.Should().BeFalse();
        node.Http.Enqueue(_ => node.Decision("In Review"));
        var body = node.Webhook("evt-replayed", "In Review");
        (await node.Deliver(body)).Should().BeOfType<AcceptedResult>();
        var requests = node.Http.Requests.Count;

        (await node.Deliver(body)).Should().BeOfType<AcceptedResult>();

        node.Http.Requests.Should().HaveCount(requests, "the second delivery of one event_id is a processed receipt");
    }

    [Fact]
    public async Task WebhookSaysApproved_ButTheDecisionSaysDeclined_RejectsAndKeepsTheGateShut()
    {
        using var node = new Node();
        node.Http.Enqueue(_ => node.Created());
        (await node.Begin()).IsError.Should().BeFalse();
        node.Http.Enqueue(_ => node.Decision("Declined"));

        (await node.Deliver(node.Webhook("evt-1", "Approved"))).Should().BeOfType<AcceptedResult>();

        node.Submission.Status.Should().Be(KycStatus.REJECTED);
        node.Screening.SavedResults.Should().BeEmpty();
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Fact]
    public async Task InReview_StaysNonTerminal()
    {
        using var node = new Node();
        node.Http.Enqueue(_ => node.Created());
        (await node.Begin()).IsError.Should().BeFalse();
        node.Http.Enqueue(_ => node.Decision("In Review"));

        (await node.Deliver(node.Webhook("evt-1", "In Review"))).Should().BeOfType<AcceptedResult>();

        node.Submission.Status.Should().Be(KycStatus.PENDING);
        (await node.Sessions.GetByIdAsync(node.Id)).Result!.State.Should().Be(HostedSessionStates.AwaitingOutcome);
        node.Binding.Verify(binding => binding.BindHostedAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<KycProvider>(), It.IsAny<string>(),
            It.IsAny<HostedSessionSubjectAttributes>(), It.IsAny<KycSubmission>(), It.IsAny<HostedSession>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DiditAmlHit_RecordsTheVerifiedIdentity_ButTheGateStaysShut()
    {
        using var node = new Node();
        node.Http.Enqueue(_ => node.Created());
        (await node.Begin()).IsError.Should().BeFalse();
        node.Http.Enqueue(_ => node.Decision("Approved", amlStatus: "Declined"));

        (await node.Deliver(node.Webhook("evt-1", "Approved"))).Should().BeOfType<AcceptedResult>();

        node.Screening.SavedResults.Single().Decision.Should().Be(KycScreeningDecision.HIT);
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("not-finished")]
    [InlineData("unmonitored")]
    public async Task ApprovalWithoutAFinishedMonitoredDiditAmlReport_FailsClosed(string damage)
    {
        using var node = new Node();
        node.Http.Enqueue(_ => node.Created());
        (await node.Begin()).IsError.Should().BeFalse();
        node.Http.Enqueue(_ => node.Decision("Approved", amlStatus: damage == "not-finished" ? "Not Finished" : "Approved",
            amlPresent: damage != "missing", monitored: damage != "unmonitored"));

        (await node.Deliver(node.Webhook("evt-1", "Approved"))).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);

        node.Submission.Status.Should().Be(KycStatus.PENDING);
        node.Screening.SavedResults.Should().BeEmpty();
        node.Binding.Verify(binding => binding.BindHostedAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<KycProvider>(), It.IsAny<string>(),
            It.IsAny<HostedSessionSubjectAttributes>(), It.IsAny<KycSubmission>(), It.IsAny<HostedSession>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void RotatedSecret_IsAcceptedThroughThePreviousHeaderOrABoundedRetiredSecret()
    {
        using var node = new Node();
        var body = node.Webhook("evt-rotation", "Approved");
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var rotatedTo = new string('n', 40);
        var configured = node.Settings.Didit.WebhookSecret!;
        // Didit rotated first: the new secret signs X-Signature, the one this node holds signs X-Signature-Previous.
        node.Didit.VerifyCallback(body, Headers(stamp, ("X-Signature", rotatedTo), ("X-Signature-Previous", configured))).IsError.Should().BeFalse();
        node.Didit.VerifyCallback(body, Headers(stamp, ("X-Signature", rotatedTo))).IsError.Should().BeTrue();

        // The node rotated first: its retired secret still verifies, but only inside the grace window.
        var now = DateTimeOffset.UtcNow;
        node.Settings.Didit.WebhookSecret = rotatedTo;
        node.Settings.Didit.RetiredWebhookSecret = new() { Secret = configured, RetiredAt = now.AddHours(-1), AcceptUntil = now.AddHours(1) };
        node.Didit.VerifyCallback(body, Headers(stamp, ("X-Signature", configured))).IsError.Should().BeFalse();
        node.Settings.Didit.RetiredWebhookSecret.AcceptUntil = now.AddMinutes(-1);
        node.Didit.VerifyCallback(body, Headers(stamp, ("X-Signature", configured))).IsError.Should().BeTrue();
        node.Settings.Didit.RetiredWebhookSecret.AcceptUntil = now.AddHours(30);
        node.Didit.GetHostedCapabilities().MissingConfigurationKeys.Should().Contain(DiditKycSettings.RetiredWebhookSecretName);

        Dictionary<string, string> Headers(string timestamp, params (string Name, string Secret)[] signatures)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-Timestamp"] = timestamp };
            foreach (var (name, secret) in signatures) headers[name] = HostedIdentityProtocol.Hmac(secret, body);
            return headers;
        }
    }

    [Fact]
    public async Task VeriffApproval_WithNoScreeningSourceConfigured_FailsClosedWithTheExplicitCode()
    {
        using var node = new Node();
        var resumed = await node.Handler.ResumeAsync(node.VeriffSession(), Node.VeriffApproval());

        resumed.IsError.Should().BeTrue();
        resumed.Code.Should().Be(KycScreeningErrorCodes.SourceUnconfigured);
        node.Submission.Status.Should().Be(KycStatus.PENDING);
        node.Http.Requests.Should().BeEmpty();
        node.Binding.Verify(binding => binding.BindHostedAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<KycProvider>(), It.IsAny<string>(),
            It.IsAny<HostedSessionSubjectAttributes>(), It.IsAny<KycSubmission>(), It.IsAny<HostedSession>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("didit")]
    [InlineData("identomat")]
    public async Task VeriffApproval_WithAConfiguredScreeningSource_Completes(string source)
    {
        using var node = new Node();
        node.Settings.Screening.Sources["veriff"] = source;
        var amlSession = Guid.NewGuid().ToString("D");
        string? lineage = null;
        node.Http.Enqueue(request =>
        {
            lineage = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement.GetProperty("vendor_data").GetString();
            return node.Json(new { request_id = amlSession, vendor_data = lineage,
                aml = new { status = "Approved", total_hits = 0, score = 0, hits = Array.Empty<object>(), warnings = Array.Empty<object>() } });
        });
        node.Http.Enqueue(_ => node.AmlSession(amlSession, lineage!, "Approved"));
        if (source == "identomat") node.SeedIdentomatClear();

        var resumed = await node.Handler.ResumeAsync(node.VeriffSession(), Node.VeriffApproval());

        resumed.IsError.Should().BeFalse(resumed.Message);
        node.Submission.Status.Should().Be(KycStatus.APPROVED);
        if (source == "didit")
        {
            node.Http.Requests.Should().HaveCount(2);
            var aml = node.Http.Requests[0];
            aml.Url.Should().Be("https://verification.didit.me/v3/aml/");
            node.Http.Requests[1].Url.Should().Be($"https://verification.didit.me/v3/session/{amlSession}/decision/");
            aml.Headers["Idempotency-Key"].Should().Be(node.Submission.AmlLineageKey);
            using var wire = JsonDocument.Parse(aml.Body);
            wire.RootElement.GetProperty("include_ongoing_monitoring").GetBoolean().Should().BeTrue();
            wire.RootElement.GetProperty("nationality").GetString().Should().Be("US");
            node.Screening.SavedResults.Single().ScreeningSource.Should().Be("didit");
            node.Screening.SavedMonitors.Single().ProviderMonitorId.Should().Be(amlSession);
            node.Screening.SavedMonitors.Single().ReferenceKind.Should().Be(DiditScreeningSource.StandaloneReference);
        }
        else
        {
            node.Http.Requests.Should().BeEmpty();
            node.Identomat.Verify(service => service.RegisterMonitorAsync(node.User, null, "Synthetic Person", "1990-01-01",
                node.Submission.AmlLineageKey!, It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Theory]
    [InlineData("Declined", KycStatus.REJECTED)]
    [InlineData("Kyc Expired", KycStatus.EXPIRED)]
    public async Task PostApprovalIdentityWithdrawal_ActsOnTheSubmission_AndAnOperatorCannotReopenIt(string didit, KycStatus expected)
    {
        using var node = new Node();
        await node.Approve(amlStatus: "In Review");
        node.Http.Enqueue(_ => node.Decision(didit, amlStatus: "In Review", identityStatus: "Declined"));

        (await node.Deliver(node.Webhook("evt-withdrawn", didit))).Should().BeOfType<AcceptedResult>();

        node.Submission.Status.Should().Be(expected);
        node.Screening.SavedResults.Should().ContainSingle("a withdrawn identity is not AML evidence");
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
        var cleared = await node.Decide(AmlManualReviewDecisionRequest.Clear);
        cleared.IsError.Should().BeTrue("an AML clear cannot resurrect a withdrawn approval");
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Fact]
    public async Task OperatorDeny_SurvivesALaterDiditClear_AsManualReview()
    {
        using var node = new Node();
        await node.Approve(amlStatus: "In Review");
        (await node.Decide(AmlManualReviewDecisionRequest.Deny)).IsError.Should().BeFalse();
        node.Http.Enqueue(_ => node.Decision("Approved", amlStatus: "Approved"));

        (await node.Deliver(node.Webhook("evt-vendor-clear", "Approved", webhookType: "data.updated"))).Should().BeOfType<AcceptedResult>();

        KycAmlStreams.Effective(node.Screening.SavedResults).Should().Be(KycScreeningDecision.MANUAL_REVIEW,
            "a vendor clear never undoes an operator deny on its own");
        node.Latest.ProviderDecision.Should().Be(nameof(KycScreeningDecision.NO_HIT));
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Fact]
    public async Task OperatorClear_SurvivesAnUnrelatedDataUpdate()
    {
        using var node = new Node();
        await node.Approve(amlStatus: "In Review");
        (await node.Decide(AmlManualReviewDecisionRequest.Clear)).IsError.Should().BeFalse();
        var rows = node.Screening.SavedResults.Count;
        node.Http.Enqueue(_ => node.Decision("Approved", amlStatus: "In Review"));

        (await node.Deliver(node.Webhook("evt-unrelated", "Approved", webhookType: "data.updated"))).Should().BeOfType<AcceptedResult>();

        node.Screening.SavedResults.Should().HaveCount(rows, "Didit's AML verdict did not change");
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DocumentOnlyWorkflow_ApprovesOnlyWithTheExplicitOptOut(bool requireBiometrics, bool approves)
    {
        using var node = new Node();
        node.Settings.Didit.RequireLiveness = requireBiometrics;
        node.Settings.Didit.RequireFaceMatch = requireBiometrics;
        node.Http.Enqueue(_ => node.Created());
        (await node.Begin()).IsError.Should().BeFalse();
        node.Http.Enqueue(_ => node.Decision("Approved", biometrics: false));

        await node.Deliver(node.Webhook("evt-1", "Approved"));

        node.Submission.Status.Should().Be(approves ? KycStatus.APPROVED : KycStatus.PENDING);
    }

    [Fact]
    public async Task DecisionForAnotherWorkflow_CannotApprove()
    {
        using var node = new Node();
        node.Http.Enqueue(_ => node.Created());
        (await node.Begin()).IsError.Should().BeFalse();
        node.Http.Enqueue(_ => node.Decision("Approved", workflowId: Guid.NewGuid().ToString("D")));

        (await node.Deliver(node.Webhook("evt-1", "Approved"))).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);

        node.Submission.Status.Should().Be(KycStatus.PENDING);
    }

    [Fact]
    public async Task UnmappableIssuingState_IsATerminalRefusal_NotARetryLoop()
    {
        using var node = new Node();
        node.Http.Enqueue(_ => node.Created());
        (await node.Begin()).IsError.Should().BeFalse();
        node.Http.Enqueue(_ => node.Decision("Approved", issuingState: "XXA"));

        (await node.Deliver(node.Webhook("evt-1", "Approved"))).Should().BeOfType<AcceptedResult>();

        node.Submission.Status.Should().Be(KycStatus.REJECTED);
        node.Submission.RejectionReason.Should().Be(DiditKycProviderService.UnsupportedCountryCode);
    }

    [Theory]
    [InlineData("ESP", "ES")]
    [InlineData("esp", "ES")]
    [InlineData("D", "DE")]
    [InlineData("XKX", "XK")]
    [InlineData("RKS", "XK")]
    [InlineData("gb", "GB")]
    [InlineData("XXA", null)]
    [InlineData("XXB", null)]
    [InlineData("XXC", null)]
    [InlineData("UNO", null)]
    [InlineData("EUE", null)]
    [InlineData("ZZ", null)]
    public void IssuingStateCodes_MapToAlpha2_OrRefuse(string code, string? alpha2)
        => IsoCountryCodes.ToAlpha2(code).Should().Be(alpha2);

    [Fact]
    public async Task StandaloneMonitor_RefreshesThroughTheSavedSession_AndRepeatedFailureClosesTheGate()
    {
        using var node = new Node();
        node.Settings.Screening.Sources["veriff"] = "didit";
        var amlSession = Guid.NewGuid().ToString("D");
        string? lineage = null;
        node.Http.Enqueue(request =>
        {
            lineage = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement.GetProperty("vendor_data").GetString();
            return node.Json(new { request_id = amlSession, vendor_data = lineage, aml = new { status = "Approved" } });
        });
        node.Http.Enqueue(_ => node.AmlSession(amlSession, lineage!, "Approved"));
        (await node.Handler.ResumeAsync(node.VeriffSession(), Node.VeriffApproval())).IsError.Should().BeFalse();
        var source = new DiditScreeningSource(node.Didit, node.Screening, Mock.Of<IKycTenantQuota>(), Options.Create(node.Settings));

        node.Http.Enqueue(_ => node.AmlSession(amlSession, lineage!, "Declined"));
        (await source.RefreshAsync(amlSession)).Result.Should().BeTrue();
        node.Http.Requests[^1].Url.Should().Be($"https://verification.didit.me/v3/session/{amlSession}/decision/");
        node.Latest.Decision.Should().Be(KycScreeningDecision.HIT);

        node.Http.Enqueue(_ => node.AmlSession(amlSession, "another-lineage", "Approved"));
        (await source.RefreshAsync(amlSession)).IsError.Should().BeTrue("a report for another lineage is unreadable, and the first miss retries");
        node.Http.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        (await source.RefreshAsync(amlSession)).Result.Should().BeTrue("the second consecutive miss stops retrying");
        node.Latest.Decision.Should().Be(KycScreeningDecision.MANUAL_REVIEW);
        node.Latest.ProviderDecision.Should().Be(DiditScreeningSource.UnreadableVerdict);
    }

    [Fact]
    public async Task OnePassportThroughTwoVendors_DerivesOnePersonKey()
    {
        var options = Options.Create(new KycSettings { Identity = new KycIdentitySettings { PersonKeySecret = new string('s', 48) } });
        var keys = new List<string>();
        var store = new Mock<AZOA.WebAPI.Interfaces.Stores.IKycIdentityStore>();
        store.Setup(item => item.GetByPersonKeyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<KycIdentity>.Success(null!));
        store.Setup(item => item.GetByGlobalPersonKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<IReadOnlyList<KycIdentity>>.Success([]));
        store.Setup(item => item.BindUserAsync(It.IsAny<KycIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((KycIdentity candidate, CancellationToken _) => { keys.Add(candidate.PersonKey); return AZOAResult<KycIdentity>.Success(candidate); });
        var binding = new KycIdentityBindingService(store.Object, new KycPersonKeyDeriver(options), options,
            NullLogger<KycIdentityBindingService>.Instance);

        foreach (var (provider, state) in new[] { (KycProvider.VERIFF, "ES"), (KycProvider.IDENTOMAT, "ESP"), (KycProvider.DIDIT, " es ") })
            (await binding.BindAsync(Guid.NewGuid(), null, provider, provider.ToString().ToLowerInvariant(), new HostedSessionSubjectAttributes
                { FirstName = "Carmen", LastName = "Example", Birthday = "1980-01-01", DocumentNumber = "CAA000000", IssuingState = state })).IsError.Should().BeFalse();

        keys.Should().HaveCount(3).And.OnlyContain(key => key == keys[0]);
    }

    [Fact]
    public async Task AmlCausedDecline_KeepsTheApproval_ShutsTheGate_AndAnOperatorClearReopensIt()
    {
        using var node = new Node();
        await node.Approve();
        node.Http.Enqueue(_ => node.Decision("Declined", amlStatus: "Declined"));

        (await node.Deliver(node.Webhook("evt-aml-decline", "Declined"))).Should().BeOfType<AcceptedResult>();

        node.Submission.Status.Should().Be(KycStatus.APPROVED, "the identity checks still stand; the decline came from AML monitoring");
        node.Latest.Decision.Should().Be(KycScreeningDecision.HIT);
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
        (await node.Decide(AmlManualReviewDecisionRequest.Clear)).IsError.Should().BeFalse("a false positive is the operator's to clear");
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeFalse();
    }

    [Theory]
    [InlineData("In Review")]
    [InlineData("Resubmitted")]
    [InlineData("Abandoned")]
    [InlineData("Something New")]
    public async Task NonApprovedStatusAfterApproval_SuspendsReversibly_AndOnlyTheVendorLiftsIt(string didit)
    {
        using var node = new Node();
        await node.Approve();
        node.Http.Enqueue(_ => node.Decision(didit));

        (await node.Deliver(node.Webhook("evt-suspend", didit))).Should().BeOfType<AcceptedResult>();

        node.Submission.Status.Should().Be(KycStatus.IN_REVIEW);
        node.Submission.SuspensionReason.Should().Be("provider-status:" + didit);
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
        (await node.Decide(AmlManualReviewDecisionRequest.Clear)).IsError.Should().BeTrue("an AML clear cannot lift a vendor suspension");

        node.Http.Enqueue(_ => node.Decision("Approved"));
        (await node.Deliver(node.Webhook("evt-restore", "Approved"))).Should().BeOfType<AcceptedResult>();

        node.Submission.Status.Should().Be(KycStatus.APPROVED);
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeFalse();
    }

    [Fact]
    public async Task ReApprovalWithoutTheOriginalBiometrics_DoesNotLiftTheSuspension()
    {
        using var node = new Node();
        await node.Approve();
        node.Http.Enqueue(_ => node.Decision("In Review"));
        await node.Deliver(node.Webhook("evt-suspend", "In Review"));
        node.Http.Enqueue(_ => node.Decision("Approved", biometrics: false));

        await node.Deliver(node.Webhook("evt-weak-restore", "Approved"));

        node.Submission.Status.Should().Be(KycStatus.IN_REVIEW);
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Fact]
    public async Task TwoUnreadablePostCompletionReads_CloseTheGate_AndStillAskTheVendorToRetry()
    {
        using var node = new Node();
        await node.Approve();
        node.Http.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        (await node.Deliver(node.Webhook("evt-miss-1", "Approved"))).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeFalse("one miss is retried, not punished");

        node.Http.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        (await node.Deliver(node.Webhook("evt-miss-2", "Approved"))).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);

        node.Latest.ProviderDecision.Should().Be(DiditScreeningSource.UnreadableVerdict);
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
        node.Http.Requests.Count(request => request.Method == "GET").Should().Be(3, "one approval read plus ONE read per post-completion callback");
    }

    public enum AmlEvent { OperatorDeny, OperatorClear, VendorHit, VendorReview, VendorUnreadable, VendorClear }

    public static TheoryData<string> AmlSequences()
    {
        var data = new TheoryData<string>();
        var events = Enum.GetValues<AmlEvent>();
        IEnumerable<IReadOnlyList<AmlEvent>> Grow(IReadOnlyList<AmlEvent> prefix, int depth)
        {
            if (prefix.Count > 0) yield return prefix;
            if (depth == 0) yield break;
            foreach (var next in events)
                foreach (var sequence in Grow([.. prefix, next], depth - 1))
                    yield return sequence;
        }
        foreach (var sequence in Grow([], 4)) data.Add(string.Join(",", sequence));
        return data;
    }

    [Fact]
    public void AmlSequenceTable_CoversEverySequenceUpToFour() => AmlSequences().Cast<object[]>().Count().Should().Be(6 + 36 + 216 + 1296);

    [Theory]
    [MemberData(nameof(AmlSequences))]
    [InlineData("OperatorDeny,VendorHit,VendorClear")]
    [InlineData("OperatorDeny,VendorUnreadable,VendorClear")]
    [InlineData("OperatorDeny,VendorClear,VendorHit,VendorClear")]
    public async Task AmlStreamPrecedence_ThroughTheRealGate(string sequence)
    {
        using var node = new Node();
        await node.Approve();
        var approvalRow = node.Screening.SavedResults.Single();
        var store = new InMemoryKycScreeningStore();
        await store.SaveResultAsync(approvalRow);
        var events = sequence.Split(',').Select(Enum.Parse<AmlEvent>).ToList();
        var at = approvalRow.ScreenedAt;
        foreach (var amlEvent in events)
        {
            at = at.AddMinutes(1);
            var row = new KycScreeningResult
            {
                Id = Guid.NewGuid().ToString("N"), SubjectUserId = approvalRow.SubjectUserId, TenantId = approvalRow.TenantId,
                LineageKey = approvalRow.LineageKey, ScreenedAt = at, CreatedDate = at,
            };
            switch (amlEvent)
            {
                case AmlEvent.OperatorDeny: row.PolicyVersion = KycAmlStreams.OperatorPolicyVersion; row.Decision = KycScreeningDecision.HIT; break;
                case AmlEvent.OperatorClear: row.PolicyVersion = KycAmlStreams.OperatorPolicyVersion; row.Decision = KycScreeningDecision.NO_HIT; break;
                default:
                    row.PolicyVersion = DiditScreeningSource.PolicyVersion;
                    row.ScreeningSource = "didit";
                    row.Decision = amlEvent switch
                    {
                        AmlEvent.VendorHit => KycScreeningDecision.HIT,
                        AmlEvent.VendorClear => KycScreeningDecision.NO_HIT,
                        _ => KycScreeningDecision.MANUAL_REVIEW,
                    };
                    row.ProviderDecision = amlEvent == AmlEvent.VendorUnreadable ? DiditScreeningSource.UnreadableVerdict : row.Decision.ToString();
                    break;
            }
            await store.SaveResultAsync(row);
        }

        var open = !(await node.Gate(store).RequireVerifiedAsync(node.User)).IsError;
        KycAmlStreams.Effective(store.SavedResults).Should().Be(ExpectedDecision(events), sequence);

        // Specification oracle: written from the rule, not from the implementation.
        var lastOperator = events.FindLastIndex(item => item is AmlEvent.OperatorDeny or AmlEvent.OperatorClear);
        var expected = lastOperator < 0
            ? events[^1] == AmlEvent.VendorClear
            : events[lastOperator] == AmlEvent.OperatorClear
                && events.Skip(lastOperator + 1).All(item => item == AmlEvent.VendorClear);
        open.Should().Be(expected, sequence);
        if (lastOperator >= 0 && events[lastOperator] == AmlEvent.OperatorDeny) open.Should().BeFalse("the last operator verdict is Deny");
    }

    // Specification of the effective decision, written from the precedence table in Services/Kyc/AGENTS.md.
    private static KycScreeningDecision ExpectedDecision(IReadOnlyList<AmlEvent> events)
    {
        static KycScreeningDecision Of(AmlEvent item) => item switch
        {
            AmlEvent.OperatorDeny or AmlEvent.VendorHit => KycScreeningDecision.HIT,
            AmlEvent.OperatorClear or AmlEvent.VendorClear => KycScreeningDecision.NO_HIT,
            _ => KycScreeningDecision.MANUAL_REVIEW,
        };
        var lastOperator = events.ToList().FindLastIndex(item => item is AmlEvent.OperatorDeny or AmlEvent.OperatorClear);
        if (lastOperator < 0) return Of(events[^1]);
        var after = events.Skip(lastOperator + 1).Select(Of).ToList();
        if (after.Count == 0) return Of(events[lastOperator]);
        if (events[lastOperator] == AmlEvent.OperatorDeny)
            return after[^1] == KycScreeningDecision.NO_HIT ? KycScreeningDecision.MANUAL_REVIEW : KycScreeningDecision.HIT;
        if (after[^1] != KycScreeningDecision.NO_HIT) return after[^1];
        return after.Any(decision => decision != KycScreeningDecision.NO_HIT) ? KycScreeningDecision.MANUAL_REVIEW : KycScreeningDecision.NO_HIT;
    }

    [Fact]
    public async Task AmlCausedDecline_WithNoMonitorOwningTheSession_SuspendsInsteadOfTrustingAStaleClear()
    {
        using var node = new Node();
        await node.Approve();
        foreach (var monitor in node.Screening.SavedMonitors) monitor.State = KycMonitorState.REMOVED;
        node.Http.Enqueue(_ => node.Decision("Declined", amlStatus: "Declined"));

        (await node.Deliver(node.Webhook("evt-aml-decline", "Declined"))).Should().BeOfType<AcceptedResult>();

        node.Submission.Status.Should().Be(KycStatus.IN_REVIEW);
        node.Submission.SuspensionReason.Should().Be("provider-declined-aml-unapplied");
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restore_RequiresTheSamePerson_ElseRevokes(bool samePerson)
    {
        using var node = new Node();
        await node.Approve();
        node.Http.Enqueue(_ => node.Decision("Resubmitted"));
        await node.Deliver(node.Webhook("evt-suspend", "Resubmitted"));
        node.BoundSubjectMatches = samePerson;
        node.Http.Enqueue(_ => node.Decision("Approved"));

        await node.Deliver(node.Webhook("evt-reapproved", "Approved"));

        node.Submission.Status.Should().Be(samePerson ? KycStatus.APPROVED : KycStatus.REJECTED);
        if (samePerson)
            node.Submission.ExpiresAt.Should().Be(new DateTimeOffset(node.DocumentExpiry.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)));
        else
            node.Submission.RejectionReason.Should().Be("provider-identity-changed");
        node.Binding.Verify(binding => binding.BindHostedAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<KycProvider>(), It.IsAny<string>(),
            It.IsAny<HostedSessionSubjectAttributes>(), It.IsAny<KycSubmission>(), It.IsAny<HostedSession>(), It.IsAny<CancellationToken>()), Times.Once,
            "the re-approved document is compared with the original binding, never bound in its place");
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().Be(!samePerson);
    }

    [Fact]
    public async Task AmlWriteFailureDuringRestore_LeavesTheApprovalSuspended()
    {
        using var node = new Node();
        await node.Approve();
        node.Http.Enqueue(_ => node.Decision("In Review"));
        await node.Deliver(node.Webhook("evt-suspend", "In Review"));
        node.Screening.FailMonitorLookup = true;
        node.Http.Enqueue(_ => node.Decision("Approved"));

        (await node.Deliver(node.Webhook("evt-reapproved", "Approved"))).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);

        node.Submission.Status.Should().Be(KycStatus.IN_REVIEW);
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Fact]
    public async Task LineageAtTheReadCap_FailsClosedWithADistinctCode()
    {
        using var node = new Node();
        await node.Approve();
        var approvalRow = node.Screening.SavedResults.Single();
        for (var index = 1; index < KycAmlStreams.LineageReadLimit; index++)
            await node.Screening.SaveResultAsync(new KycScreeningResult { Id = Guid.NewGuid().ToString("N"), SubjectUserId = approvalRow.SubjectUserId,
                LineageKey = approvalRow.LineageKey, Decision = KycScreeningDecision.NO_HIT, ScreeningSource = "didit", ScreenedAt = DateTimeOffset.UtcNow });

        var read = await KycAmlStreams.ReadAsync(node.Screening, node.User, null, approvalRow.LineageKey!, default);

        read.Code.Should().Be(KycScreeningErrorCodes.LineageTooLong);
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Fact]
    public async Task SkewedVendorClock_CannotSortAHitBehindAnOperatorClear()
    {
        using var node = new Node();
        await node.Approve(amlStatus: "In Review");
        (await node.Decide(AmlManualReviewDecisionRequest.Clear)).IsError.Should().BeFalse();
        var skewed = new SkewedClock(TimeSpan.FromHours(-1));
        var source = new DiditScreeningSource(node.Didit, node.Screening, Mock.Of<IKycTenantQuota>(), Options.Create(node.Settings), clock: skewed);
        var hit = new HostedSessionAmlEvidence { Source = "didit", ProviderReference = node.RemoteId,
            ScreeningsJson = "[{\"status\":\"Declined\",\"total_hits\":1,\"score\":100}]" };
        var rows = node.Screening.SavedResults.Count;

        (await source.ApplyAsync(node.RemoteId, hit)).Result.Should().BeTrue();
        (await source.ApplyAsync(node.RemoteId, hit)).Result.Should().BeTrue();

        node.Screening.SavedResults.Should().HaveCount(rows + 1, "the repeated verdict is deduplicated by sequence order");
        KycAmlStreams.Effective(node.Screening.SavedResults).Should().Be(KycScreeningDecision.HIT);
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Fact]
    public async Task AnUnsequencedRowAmongSequencedOnes_CannotOpenTheGate()
    {
        using var node = new Node();
        await node.Approve();
        var approvalRow = node.Screening.SavedResults.Single();
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeFalse();
        var store = new InMemoryKycScreeningStore();
        await store.SaveResultAsync(approvalRow);
        await store.SaveResultAsync(new KycScreeningResult { Id = "half-written", SubjectUserId = approvalRow.SubjectUserId,
            LineageKey = approvalRow.LineageKey, Decision = KycScreeningDecision.NO_HIT, ScreeningSource = "didit", ScreenedAt = DateTimeOffset.UtcNow });
        store.SavedResults[^1].Sequence = null; // a write whose ordering never landed

        KycAmlStreams.Effective(store.SavedResults).Should().Be(KycScreeningDecision.MANUAL_REVIEW);
        (await node.Gate(store).RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Theory]
    [InlineData("deny-then-vendor-clear")]
    [InlineData("skewed-hit-after-clear")]
    public void GovernanceFence_DeniesWhenTheEffectiveDecisionIsNotClear_ThoughTheRawNewestRowIsClear(string race)
    {
        var now = DateTimeOffset.UtcNow;
        KycScreeningResult Row(KycScreeningDecision decision, string policy, long sequence, DateTimeOffset at) => new()
            { Id = Guid.NewGuid().ToString("N"), LineageKey = "lineage", Decision = decision, PolicyVersion = policy, Sequence = sequence, ScreenedAt = at };
        var lineage = race == "deny-then-vendor-clear"
            ? new[] { Row(KycScreeningDecision.NO_HIT, DiditScreeningSource.PolicyVersion, 1, now), Row(KycScreeningDecision.HIT, KycAmlStreams.OperatorPolicyVersion, 2, now.AddSeconds(1)),
                Row(KycScreeningDecision.NO_HIT, DiditScreeningSource.PolicyVersion, 3, now.AddSeconds(2)) }
            : new[] { Row(KycScreeningDecision.NO_HIT, KycAmlStreams.OperatorPolicyVersion, 1, now), Row(KycScreeningDecision.HIT, DiditScreeningSource.PolicyVersion, 2, now.AddHours(-1)) };

        var (clear, head) = KycAmlStreams.FenceFor(lineage);

        lineage.OrderBy(row => row.ScreenedAt).Last().Decision.Should().Be(KycScreeningDecision.NO_HIT,
            "the raw newest-by-time row reads clear, which is what the old guard trusted");
        clear.Should().BeFalse();
        head.Should().Be(lineage.Max(row => row.Sequence));
    }

    [Fact]
    public async Task OperatorDecision_OverAHitThatLandedAfterTheRead_IsRefused()
    {
        using var node = new Node();
        await node.Approve(amlStatus: "In Review");
        var review = node.Latest;
        node.Screening.BeforeNextSave = () => node.Screening.SaveResultAsync(new KycScreeningResult { Id = "racing-hit",
            SubjectUserId = review.SubjectUserId, LineageKey = review.LineageKey, Decision = KycScreeningDecision.HIT,
            PolicyVersion = DiditScreeningSource.PolicyVersion, ScreeningSource = "didit", ScreenedAt = DateTimeOffset.UtcNow }).GetAwaiter().GetResult();

        var cleared = await node.Decide(AmlManualReviewDecisionRequest.Clear);

        cleared.IsError.Should().BeTrue("the operator never saw the HIT");
        node.Screening.SavedResults.Should().NotContain(row => row.PolicyVersion == KycAmlStreams.OperatorPolicyVersion);
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Fact]
    public async Task RepeatedDiditAmlDecline_OverAnOperatorClear_SuspendsRatherThanTrustingTheClear()
    {
        using var node = new Node();
        await node.Approve(amlStatus: "Declined");
        (await node.Decide(AmlManualReviewDecisionRequest.Clear)).IsError.Should().BeFalse();
        node.Http.Enqueue(_ => node.Decision("Declined", amlStatus: "Declined"));

        await node.Deliver(node.Webhook("evt-repeat-decline", "Declined"));

        node.Submission.Status.Should().Be(KycStatus.IN_REVIEW, "an AML clear cannot overrule a provider that declined the whole session");
        node.Submission.SuspensionReason.Should().Be("provider-declined-aml-unapplied");
        (await node.Gate().RequireVerifiedAsync(node.User)).IsError.Should().BeTrue();
    }

    [Fact]
    public async Task MonitorWithoutASubject_IsNotAppliedEvidence()
    {
        using var node = new Node();
        await node.Approve();
        node.Screening.SavedMonitors.Single().SubjectUserId = "not-a-guid";
        var source = new DiditScreeningSource(node.Didit, node.Screening, Mock.Of<IKycTenantQuota>(), Options.Create(node.Settings));

        var applied = await source.ApplyAsync(node.RemoteId, new HostedSessionAmlEvidence { Source = "didit", ProviderReference = node.RemoteId,
            ScreeningsJson = "[{\"status\":\"Declined\",\"total_hits\":1}]" });

        applied.IsError.Should().BeTrue();
    }

    [Fact]
    public async Task Restore_NeverLengthensTheApproval()
    {
        using var node = new Node();
        await node.Approve();
        node.Http.Enqueue(_ => node.Decision("In Review"));
        await node.Deliver(node.Webhook("evt-suspend", "In Review"));
        var shortened = DateTimeOffset.UtcNow.AddDays(10);
        node.Submission.ExpiresAt = shortened;
        node.Http.Enqueue(_ => node.Decision("Approved"));

        await node.Deliver(node.Webhook("evt-restore", "Approved"));

        node.Submission.Status.Should().Be(KycStatus.APPROVED);
        node.Submission.ExpiresAt.Should().Be(shortened, "the document is valid for 100 days but the original approval ended sooner");
    }

    [Fact]
    public async Task Restore_WithOnlyANameDifference_StaysSuspendedForOperatorReview()
    {
        using var node = new Node();
        await node.Approve();
        node.Http.Enqueue(_ => node.Decision("In Review"));
        await node.Deliver(node.Webhook("evt-suspend", "In Review"));
        node.BoundSubject = KycIdentityMatch.NameMismatch;
        node.Http.Enqueue(_ => node.Decision("Approved"));

        await node.Deliver(node.Webhook("evt-restore", "Approved"));

        node.Submission.Status.Should().Be(KycStatus.IN_REVIEW);
        node.Submission.SuspensionReason.Should().Be("provider-name-mismatch-review");
    }

    [Theory]
    [InlineData("Müller", "MUELLER", true)]
    [InlineData("Müller", "Muller", true)]
    [InlineData("José", "JOSE", true)]
    [InlineData("Anne-Marie", "ANNE  MARIE", true)]
    [InlineData("Straße", "STRASSE", true)]
    [InlineData("Łukasz", "LUKASZ", true)]
    [InlineData("Øster", "OSTER", true)]
    [InlineData("Smith", "Smyth", false)]
    [InlineData("Anna", "Hanna", false)]
    [InlineData("", "ANNA", false)]
    public void NamesCompareAcrossVendorSpellings(string stored, string verified, bool same)
        => KycNameMatching.SameName(stored, verified).Should().Be(same);

    [Theory]
    [InlineData("1980-01-01", "1980-01-01", true)]
    [InlineData("1980-01-01", " 1980-01-01 ", true)]
    [InlineData("1980-01-01", "1980-01-02", false)]
    [InlineData("1980-01-01", "01/01/1980", false)]
    public void BirthdaysCompareAsDates(string stored, string verified, bool same)
        => KycNameMatching.SameBirthday(stored, verified).Should().Be(same);

    [Fact]
    public async Task ObjectValuedFailingFeature_MeansTheDeclineIsNotAmlOnly()
    {
        using var node = new Node();
        await node.Approve();
        node.Http.Enqueue(_ =>
        {
            var response = node.Decision("Declined", amlStatus: "Declined");
            var body = JsonDocument.Parse(response.Content.ReadAsStringAsync().Result).RootElement;
            var map = JsonSerializer.Deserialize<Dictionary<string, object?>>(body.GetRawText())!;
            map["database_validation"] = new { status = "Declined" };
            return node.Json(map);
        });

        await node.Deliver(node.Webhook("evt-decline", "Declined"));

        node.Submission.Status.Should().Be(KycStatus.REJECTED, "an unknown failing check means the cause is unknown: revoke");
    }

    [Theory]
    [InlineData("1980-01-01", KycIdentityMatch.SamePerson)]
    [InlineData("19800101", KycIdentityMatch.SamePerson)]
    [InlineData("1980-01-02", KycIdentityMatch.DifferentPerson)]
    [InlineData("01/02/1980", KycIdentityMatch.NameMismatch)]
    public async Task RestoreComparesTheStoredBirthDate_RevokingOnlyOnAParsedDifference(string storedBirthday, KycIdentityMatch expected)
    {
        var options = Options.Create(new KycSettings { Identity = new KycIdentitySettings { PersonKeySecret = new string('s', 48) } });
        var deriver = new KycPersonKeyDeriver(options);
        var scope = deriver.ScopeFor(null);
        var user = Guid.NewGuid();
        var store = new Mock<AZOA.WebAPI.Interfaces.Stores.IKycIdentityStore>();
        store.Setup(item => item.GetByUserAsync(scope, user.ToString("N"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<KycIdentity?>.Success(new KycIdentity { PersonKey = deriver.DerivePersonKey(scope, "CAA000000", "ES")!,
                FirstName = "Carmen", LastName = "Example", Birthday = storedBirthday }));
        var binding = new KycIdentityBindingService(store.Object, deriver, options, NullLogger<KycIdentityBindingService>.Instance);

        var match = await binding.MatchesBoundIdentityAsync(user, null, new HostedSessionSubjectAttributes
            { FirstName = "Carmen", LastName = "Example", Birthday = "1980-01-01", DocumentNumber = "CAA000000", IssuingState = "ESP" });

        match.Result.Should().Be(expected);
    }

    private sealed class SkewedClock(TimeSpan skew) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.Add(skew);
    }

    [Fact]
    public async Task LegacyGlobalKeyFromAnotherScope_IsReused_SoOnePersonKeepsOneGlobalKey()
    {
        var options = Options.Create(new KycSettings { Identity = new KycIdentitySettings { PersonKeySecret = new string('s', 48) } });
        var deriver = new KycPersonKeyDeriver(options);
        var legacyGlobal = deriver.DeriveLegacyPersonKey(deriver.GlobalScope, "CAA000000", "ESP")!;
        var store = new Mock<AZOA.WebAPI.Interfaces.Stores.IKycIdentityStore>();
        store.Setup(item => item.GetByPersonKeyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<KycIdentity>.Success(null!));
        store.Setup(item => item.GetByGlobalPersonKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<IReadOnlyList<KycIdentity>>.Success([]));
        store.Setup(item => item.GetByGlobalPersonKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken _) => AZOAResult<IReadOnlyList<KycIdentity>>.Success(key == legacyGlobal
                ? [new KycIdentity { Id = "tenant-a-binding", TenantScope = Guid.NewGuid().ToString("N"), GlobalPersonKey = legacyGlobal, PersonKeyVersion = 1 }]
                : []));
        KycIdentity? written = null;
        store.Setup(item => item.BindUserAsync(It.IsAny<KycIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((KycIdentity candidate, CancellationToken _) => { written = candidate; return AZOAResult<KycIdentity>.Success(candidate); });
        var binding = new KycIdentityBindingService(store.Object, deriver, options, NullLogger<KycIdentityBindingService>.Instance);

        var user = Guid.NewGuid();
        (await binding.BindAsync(user, Guid.NewGuid(), KycProvider.DIDIT, "didit", new HostedSessionSubjectAttributes
            { FirstName = "Carmen", LastName = "Example", Birthday = "1980-01-01", DocumentNumber = "CAA000000", IssuingState = "ES" })).IsError.Should().BeFalse();

        written!.GlobalPersonKey.Should().Be(legacyGlobal);
    }

    [Fact]
    public async Task IdentityBoundUnderTheLegacyRecipe_IsRecognisedWhenReVerifiedThroughDidit()
    {
        var options = Options.Create(new KycSettings { Identity = new KycIdentitySettings { PersonKeySecret = new string('s', 48) } });
        var deriver = new KycPersonKeyDeriver(options);
        var scope = deriver.ScopeFor(null);
        var legacyKey = deriver.DeriveLegacyPersonKey(scope, "CAA000000", "ESP")!;
        legacyKey.Should().NotBe(deriver.DerivePersonKey(scope, "CAA000000", "ESP"), "recipe 2 maps ESP to ES");
        var user = Guid.NewGuid();
        var legacy = new KycIdentity { Id = KycPersonKeyDeriver.RecordId(scope, legacyKey), TenantScope = scope, PersonKey = legacyKey,
            GlobalPersonKey = deriver.DeriveLegacyPersonKey(deriver.GlobalScope, "CAA000000", "ESP")!, PersonKeyVersion = 1, UserIds = [user.ToString("N")] };
        var store = new Mock<AZOA.WebAPI.Interfaces.Stores.IKycIdentityStore>();
        store.Setup(item => item.GetByPersonKeyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<KycIdentity>.Success(null!));
        store.Setup(item => item.GetByGlobalPersonKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<IReadOnlyList<KycIdentity>>.Success([]));
        store.Setup(item => item.GetByPersonKeyAsync(scope, legacyKey, It.IsAny<CancellationToken>())).ReturnsAsync(AZOAResult<KycIdentity>.Success(legacy));
        KycIdentity? written = null;
        store.Setup(item => item.BindUserAsync(It.IsAny<KycIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((KycIdentity candidate, CancellationToken _) => { written = candidate; return AZOAResult<KycIdentity>.Success(legacy); });
        var binding = new KycIdentityBindingService(store.Object, deriver, options, NullLogger<KycIdentityBindingService>.Instance);

        var bound = await binding.BindAsync(user, null, KycProvider.DIDIT, "didit", new HostedSessionSubjectAttributes
            { FirstName = "Carmen", LastName = "Example", Birthday = "1980-01-01", DocumentNumber = "CAA000000", IssuingState = "ES" });

        bound.IsError.Should().BeFalse();
        written!.Id.Should().Be(legacy.Id, "the same person keeps the record it was bound under");
        written.PersonKey.Should().Be(legacyKey);
        written.PersonKeyVersion.Should().Be(KycPersonKeyDeriver.LegacyRecipeVersion);
        written.RecipeTwoPersonKey.Should().Be(deriver.DerivePersonKey(scope, "CAA000000", "ES"), "the record learns its recipe-2 key");
    }

    private sealed class Node : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public Guid User { get; } = Guid.NewGuid();
        public string AttemptId => Id.ToString("N");
        public string RemoteId { get; } = Guid.NewGuid().ToString("D");
        public DateOnly DocumentExpiry { get; } = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(100));
        public KycSettings Settings { get; } = new()
        {
            Provider = "didit",
            Identomat = new() { BeginBaseUrl = null, ResultBaseUrl = null },
            Didit = new() { ApiKey = "didit-test-api-key-0001", WebhookSecret = new string('w', 40), WorkflowId = Guid.NewGuid().ToString("D"),
                ReturnUrl = "https://app.example/verify-identity", ExpectedEnvironment = "live" },
            ApprovalPolicy = new() { PolicyVersion = "policy-1", AssuranceLevel = "substantial", TrustedProviderKeys = ["didit"] },
        };
        public ScriptedHttp Http { get; } = new();
        public InMemoryHostedSessionStore Sessions { get; } = new();
        public InMemoryKycScreeningStore Screening { get; } = new();
        public Mock<IKycIdentityBindingService> Binding { get; } = new();
        public Mock<IIdentomatScreeningService> Identomat { get; } = new(MockBehavior.Strict);
        public Mock<IHostedProviderAttemptStore> Attempts { get; } = new(MockBehavior.Strict);
        public KycSubmission Submission { get; }
        public DiditKycProviderService Didit { get; }
        public KycHostedSessionOutcomeHandler Handler { get; }
        public HostedSessionFlow Flow { get; }
        public HostedIdentityRecovery Recovery { get; }
        private readonly Mock<IKycStore> _kyc = new();
        public Guid Operator { get; } = AZOA.WebAPI.Services.Admin.NodeOperatorIdentity.UserId;
        public bool BoundSubjectMatches { get; set; } = true;
        public KycIdentityMatch? BoundSubject { get; set; }
        private readonly HttpClient _client;
        private readonly Dictionary<string, HostedProviderCallback> _receipts = [];
        private HostedProviderAttempt? _attempt;
        private string? _pin;

        public Node()
        {
            _client = new HttpClient(Http);
            var clients = new Mock<IHttpClientFactory>();
            clients.Setup(factory => factory.CreateClient(HostedIdentityHttp.ClientName)).Returns(_client);
            var transport = new HostedIdentityHttp(clients.Object);
            var options = Options.Create(Settings);
            var production = Mock.Of<IHostEnvironment>(environment => environment.EnvironmentName == Environments.Production);
            Didit = new(options, Attempts.Object, Sessions, transport, production);
            var quota = Mock.Of<IKycTenantQuota>(item => item.TryConsume(It.IsAny<Guid?>(), It.IsAny<KycQuotaOperation>()) == true);
            var diditAml = new DiditScreeningSource(Didit, Screening, quota, options);
            var resolver = new KycScreeningSourceResolver([new IdentomatScreeningSource(Identomat.Object), diditAml], options);
            Submission = new()
            {
                Id = AttemptId, UserId = User.ToString("N"), Provider = KycProvider.DIDIT, ProviderKey = "didit",
                ProviderSessionId = AttemptId, Status = KycStatus.PENDING, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
                ProviderResult = KycApprovalTrust.CreateEnvelope(new(KycProvider.DIDIT, "didit", "policy-1", "substantial")),
            };
            _kyc.Setup(store => store.GetActiveSubmissionAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => AZOAResult<KycSubmission>.Success(Submission.Status is KycStatus.PENDING or KycStatus.IN_REVIEW ? Submission : null!));
            _kyc.Setup(store => store.GetLatestSubmissionAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => AZOAResult<KycSubmission>.Success(Submission));
            _kyc.Setup(store => store.GetLatestSubmissionByUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => AZOAResult<KycSubmission>.Success(Submission));
            _kyc.Setup(store => store.GetSubmissionByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => AZOAResult<KycSubmission>.Success(Submission));
            _kyc.Setup(store => store.TryCompleteHostedAsync(It.IsAny<KycSubmission>(), It.IsAny<HostedSession>(), It.IsAny<KycStatus>(),
                    It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((KycSubmission expected, HostedSession _, KycStatus status, DateTimeOffset _, DateTimeOffset? expiresAt, string? reason, CancellationToken _) =>
                {
                    expected.Status = status;
                    expected.ExpiresAt = expiresAt;
                    expected.RejectionReason = reason;
                    return AZOAResult<KycSubmission>.Success(expected);
                });
            _kyc.As<IKycHostedRevocationStore>().Setup(store => store.TryRevokeHostedApprovalAsync(It.IsAny<KycSubmission>(),
                    It.IsAny<KycStatus>(), It.IsAny<DateTimeOffset>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((KycSubmission expected, KycStatus status, DateTimeOffset now, string reason, CancellationToken _) =>
                {
                    expected.Status = status;
                    expected.ExpiresAt = now;
                    expected.RejectionReason = reason;
                    return AZOAResult<KycSubmission>.Success(expected);
                });
            _kyc.As<IKycHostedRevocationStore>().Setup(store => store.TrySuspendHostedApprovalAsync(It.IsAny<KycSubmission>(),
                    It.IsAny<DateTimeOffset>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((KycSubmission expected, DateTimeOffset now, string reason, CancellationToken _) =>
                {
                    expected.Status = KycStatus.IN_REVIEW;
                    expected.SuspendedAt = now;
                    expected.SuspensionReason = reason;
                    return AZOAResult<KycSubmission>.Success(expected);
                });
            _kyc.As<IKycHostedRevocationStore>().Setup(store => store.TryRestoreHostedApprovalAsync(It.IsAny<KycSubmission>(),
                    It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((KycSubmission expected, DateTimeOffset _, DateTimeOffset expiresAt, CancellationToken _) =>
                {
                    expected.Status = KycStatus.APPROVED;
                    expected.ExpiresAt = expiresAt;
                    expected.SuspendedAt = null;
                    expected.SuspensionReason = null;
                    return AZOAResult<KycSubmission>.Success(expected);
                });
            Binding.Setup(binding => binding.MatchesBoundIdentityAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(),
                    It.IsAny<HostedSessionSubjectAttributes>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => AZOAResult<KycIdentityMatch>.Success(BoundSubject ?? (BoundSubjectMatches ? KycIdentityMatch.SamePerson : KycIdentityMatch.DifferentPerson)));
            Binding.Setup(binding => binding.BindHostedAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<KycProvider>(), It.IsAny<string>(),
                    It.IsAny<HostedSessionSubjectAttributes>(), It.IsAny<KycSubmission>(), It.IsAny<HostedSession>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(AZOAResult<KycIdentity>.Success(new KycIdentity { Id = "binding-1" }));
            Handler = new(_kyc.Object, Binding.Object, resolver, NullLogger<KycHostedSessionOutcomeHandler>.Instance);
            Flow = new(Sessions, Handler);
            var settingsOnly = Options.Create(new KycSettings());
            Recovery = new(Attempts.Object, Sessions, Flow, HostedIdentityTestFactory.Veriff(settingsOnly), HostedIdentityTestFactory.Generic(settingsOnly),
                Mock.Of<IKycProviderRegistry>(), Didit, [diditAml], Handler);

            Attempts.Setup(store => store.EnsureAsync(It.IsAny<HostedProviderAttempt>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((HostedProviderAttempt row, CancellationToken _) => _attempt ??= row);
            Attempts.Setup(store => store.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, CancellationToken _) => _attempt?.Id == id ? _attempt : null);
            Attempts.Setup(store => store.GetByRemoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string _, string remote, CancellationToken _) => _attempt?.RemoteSessionId == remote ? _attempt : null);
            Attempts.Setup(store => store.ClaimAsync(It.IsAny<HostedSession>(), It.IsAny<bool>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((HostedSession _, bool _, DateTimeOffset now, CancellationToken _) => { _attempt!.SendStartedAt ??= now; return _attempt; });
            Attempts.Setup(store => store.SaveCreationAsync(It.IsAny<HostedProviderAttempt>(), It.IsAny<HostedSessionCreation>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((HostedProviderAttempt row, HostedSessionCreation creation, CancellationToken _) =>
                { row.RemoteSessionId = creation.ProviderSessionId; row.RedirectUrl = creation.RedirectUrl; row.ExpiresAt = creation.ExpiresAt; return row; });
            Attempts.Setup(store => store.ScheduleAsync(It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Attempts.Setup(store => store.PinTerminalAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string _, string decision, string digest, CancellationToken _) => { _pin ??= decision + digest; return _pin == decision + digest; });
            Attempts.Setup(store => store.AdmitCallbackAsync(It.IsAny<HostedProviderCallback>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((HostedProviderCallback receipt, CancellationToken _) => _receipts.TryGetValue(receipt.Id, out var known) ? known : _receipts[receipt.Id] = receipt);
            Attempts.Setup(store => store.CompleteCallbackAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback((string id, CancellationToken _) => _receipts[id].Processed = true).Returns(Task.CompletedTask);
        }

        public Task<AZOAResult<HostedSessionStartResult>> Begin() => Flow.BeginAsync(Didit, new()
            { SessionId = Id, SubjectUserId = User, AdmissionKey = AttemptId, PolicyRevision = "policy-1" });

        public KycGateService Gate(IKycScreeningStore? screening = null) => new(_kyc.Object, screening ?? Screening, Didit, Options.Create(Settings),
            Mock.Of<IHostEnvironment>(environment => environment.EnvironmentName == Environments.Production));

        public Task<IActionResult> Deliver(string body, Dictionary<string, string>? headers = null)
        {
            var http = new DefaultHttpContext();
            http.Request.Path = "/api/kyc/callback/didit";
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            foreach (var header in headers ?? Signed(body)) http.Request.Headers[header.Key] = header.Value;
            return new HostedIdentityCallbackController(Recovery) { ControllerContext = new ControllerContext { HttpContext = http } }.Didit(default);
        }

        public Dictionary<string, string> Signed(string body) => new(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),
            ["X-Signature"] = HostedIdentityProtocol.Hmac(Settings.Didit.WebhookSecret!, body),
        };

        public string Webhook(string eventId, string status, string environment = "live", DateTimeOffset? timestamp = null,
            string webhookType = "status.updated")
            => JsonSerializer.Serialize(new
            {
                event_id = eventId, webhook_type = webhookType, timestamp = (timestamp ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds(),
                application_id = Guid.NewGuid().ToString("D"), environment, session_id = RemoteId, status, vendor_data = AttemptId,
            });

        public HttpResponseMessage Created() => Json(new
        {
            session_id = RemoteId, session_token = "token", url = $"https://verify.didit.me/session/{RemoteId}", status = "Not Started",
            vendor_data = AttemptId, workflow_id = Settings.Didit.WorkflowId, expires_at = DateTimeOffset.UtcNow.AddDays(7).ToString("O"),
        }, HttpStatusCode.Created);

        public HttpResponseMessage Decision(string status, string amlStatus = "Approved", bool amlPresent = true, bool monitored = true,
            string environment = "live", bool biometrics = true, string issuingState = "ESP", string? workflowId = null,
            string identityStatus = "Approved") => Json(new Dictionary<string, object?>
        {
            ["session_id"] = RemoteId, ["status"] = status, ["environment"] = environment, ["workflow_id"] = workflowId ?? Settings.Didit.WorkflowId,
            ["vendor_data"] = AttemptId,
            ["id_verifications"] = new[] { new { node_id = "feature_ocr_1", status = identityStatus, document_type = "Identity Card",
                document_number = "CAA000000", date_of_birth = "1980-01-01", expiration_date = DocumentExpiry.ToString("yyyy-MM-dd"), issuing_state = issuingState,
                first_name = "Carmen", last_name = "Española Española", nationality = "ESP" } },
            ["liveness_checks"] = biometrics ? new[] { new { node_id = "feature_liveness_1", status = "Approved", score = 0.98 } } : null,
            ["face_matches"] = biometrics ? new[] { new { node_id = "feature_face_match_1", status = "Approved", score = 0.94 } } : null,
            ["aml_screenings"] = amlPresent ? new[] { new { node_id = "feature_aml_1", status = amlStatus,
                total_hits = amlStatus == "Approved" ? 0 : 1, score = amlStatus == "Approved" ? 0 : 100, is_ongoing_monitoring_enabled = monitored,
                hits = amlStatus == "Approved" ? Array.Empty<object>() : [new { id = "hit_7c1e9a40b2d35f86e0a4c912" }],
                warnings = amlStatus == "Approved" ? Array.Empty<object>() : [new { risk = "SANCTIONED_ENTITY" }] } } : null,
        });

        public HttpResponseMessage AmlSession(string sessionId, string vendorData, string amlStatus) => Json(new
        {
            session_id = sessionId, status = amlStatus, environment = "live", vendor_data = vendorData,
            aml_screenings = new[] { new { node_id = "aml", status = amlStatus, total_hits = 0, score = 0, is_ongoing_monitoring_enabled = true } },
        });

        public AZOA.WebAPI.Managers.KycControlPlaneManager ControlPlane() => new(Mock.Of<IKycControlStore>(), _kyc.Object,
            Mock.Of<IKycProviderRegistry>(), Mock.Of<AZOA.WebAPI.Interfaces.Managers.IKycManager>(), Mock.Of<IApiKeyStore>(), Mock.Of<IUserStore>(),
            Mock.Of<IAdminBootstrapStateStore>(), Mock.Of<IHostEnvironment>(environment => environment.EnvironmentName == Environments.Production),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), Screening);

        public Task<AZOAResult<AmlManualReviewItem>> Decide(string decision) => ControlPlane().DecideAmlReviewAsync(User,
            new AmlManualReviewDecisionRequest { Decision = decision, Reason = "operator reviewed the report",
                ExpectedScreeningId = Screening.SavedResults.OrderBy(row => row.ScreenedAt).Last().Id }, Operator);

        public KycScreeningResult Latest => Screening.SavedResults.OrderBy(row => row.ScreenedAt).Last();

        public async Task Approve(string amlStatus = "Approved")
        {
            Http.Enqueue(_ => Created());
            (await Begin()).IsError.Should().BeFalse();
            Http.Enqueue(_ => Decision("Approved", amlStatus: amlStatus));
            (await Deliver(Webhook("evt-approved", "Approved"))).Should().BeOfType<AcceptedResult>();
            Submission.Status.Should().Be(KycStatus.APPROVED);
        }

        public HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        public HostedSession VeriffSession()
        {
            Submission.Provider = KycProvider.VERIFF;
            Submission.ProviderKey = "veriff";
            return new() { Id = AttemptId, FlowKind = HostedSessionFlowKinds.Kyc, ProviderKey = "veriff", AdmissionKey = AttemptId,
                SubjectUserId = User.ToString("N"), ProviderSessionId = Guid.NewGuid().ToString("D"), State = HostedSessionStates.Resuming };
        }

        public static HostedSessionOutcome VeriffApproval() => new()
        {
            SessionExists = true, IsTerminal = true, IsApproved = true, Outcome = "APPROVED",
            Subject = new() { FirstName = "Synthetic", LastName = "Person", Birthday = "1990-01-01", IssuingState = "US",
                DocumentNumber = "SYNTHETIC-DOC", Citizenship = "US" },
        };

        public void SeedIdentomatClear()
        {
            Identomat.Setup(service => service.ScreenAsync(User, null, "Synthetic Person", "1990-01-01", It.IsAny<CancellationToken>(), It.IsAny<string?>()))
                .ReturnsAsync((Guid _, Guid? _, string _, string? _, CancellationToken _, string? lineage) => AZOAResult<KycScreeningResult>.Success(
                    new KycScreeningResult { Id = "identomat-1", LineageKey = lineage, ScreeningSource = "identomat", Decision = KycScreeningDecision.NO_HIT }));
            Identomat.Setup(service => service.RegisterMonitorAsync(User, null, "Synthetic Person", "1990-01-01", It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, Guid? _, string _, string? _, string lineage, CancellationToken _) => AZOAResult<KycScreeningMonitor>.Success(
                    new KycScreeningMonitor { Id = "monitor-1", LineageKey = lineage, ProviderMonitorId = "identomat-monitor" }));
        }

        public void Dispose() => _client.Dispose();
    }

    private sealed class ScriptedHttp : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();
        public List<(string Method, string Url, string Body, Dictionary<string, string> Headers)> Requests { get; } = [];
        public void Enqueue(Func<HttpRequestMessage, HttpResponseMessage> response) => _responses.Enqueue(response);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method.Method, request.RequestUri!.ToString(), body,
                request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase)));
            return _responses.Dequeue()(request);
        }
    }
}
