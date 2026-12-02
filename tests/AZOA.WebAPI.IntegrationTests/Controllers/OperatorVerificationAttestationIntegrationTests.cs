using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Kyb;
using AZOA.WebAPI.Models.Kyc;
using KycScreeningResult = AZOA.WebAPI.Persistence.SurrealDb.Models.KycScreeningResult;
using KybVerification = AZOA.WebAPI.Persistence.SurrealDb.Models.KybVerification;
using AZOA.WebAPI.Providers.Kyb;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.Kyb;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.IntegrationTests.Controllers;

/// <summary>Operator-attested KYC/KYB through the real host, auth and SurrealDB; see Services/OperatorAttestation/AGENTS.md.</summary>
public class OperatorVerificationAttestationIntegrationTests : IntegrationTestBase
{
    private const string Source = "operator-attested";
    private readonly AZOATestWebApplicationFactory _factory;

    public OperatorVerificationAttestationIntegrationTests(AZOATestWebApplicationFactory factory) : base(factory)
        => _factory = factory;

    private WebApplicationFactory<Program> Enabled(params (string Key, string Value)[] extra)
        => _factory.WithWebHostBuilder(host =>
        {
            host.UseSetting("Kyc:OperatorAttestation:Enabled", "true");
            foreach (var (key, value) in extra)
                host.UseSetting(key, value);
        });

    private WebApplicationFactory<Program> RealValueArmed()
        => Enabled(("Blockchain:Bridge:RealValueEnabled", "true"));

    private static HttpClient OperatorOn(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.OperatorHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, NodeOperatorIdentity.UserId.ToString());
        return client;
    }

    private static HttpClient UserOn(WebApplicationFactory<Program> host, Guid userId)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, userId.ToString());
        return client;
    }

    private static HttpClient KeyOn(WebApplicationFactory<Program> host, string rawKey)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", rawKey);
        return client;
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string url, object? body)
        => client.SendAsync(new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) });

    private static async Task<JsonElement> Json(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static Task<HttpResponseMessage> AttestUser(HttpClient op, Guid userId, string reason = "pilot walkthrough", DateTimeOffset? expiresAt = null)
        => Send(op, HttpMethod.Post, $"api/operator/users/{userId}/kyc-attestation", new { reason, expiresAt });

    private static Task<HttpResponseMessage> WithdrawUser(HttpClient op, Guid userId, string reason = "walkthrough over")
        => Send(op, HttpMethod.Delete, $"api/operator/users/{userId}/kyc-attestation", new { reason });

    private static Task<HttpResponseMessage> AttestTenant(HttpClient op, Guid tenantId, string reason = "partner pilot")
        => Send(op, HttpMethod.Post, $"api/operator/tenants/{tenantId}/kyb-attestation", new { reason });

    private static async Task<bool> IdentityGatePasses(WebApplicationFactory<Program> host, Guid userId)
    {
        using var scope = host.Services.CreateScope();
        var gate = scope.ServiceProvider.GetRequiredService<IRealValueKycGate>();
        return !(await gate.RequireCurrentApprovalAsync(userId)).IsError;
    }

    private static async Task<bool> BusinessGatePasses(WebApplicationFactory<Program> host, Guid tenantId)
    {
        using var scope = host.Services.CreateScope();
        var gate = scope.ServiceProvider.GetRequiredService<IKybGate>();
        return !(await gate.RequireVerifiedTenantAsync(tenantId, KybCapability.PayoutPriceSchedule)).IsError;
    }

    /// <summary>An active user holding a real tenant:provision key, i.e. a tenant; returns its raw key.</summary>
    private async Task<(Guid TenantId, string RawKey)> SeedTenantAsync()
    {
        var tenant = await SeedUserAsync();
        var rawKey = ApiKeyAuthenticationHandler.GenerateRawKey();
        using var scope = Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IApiKeyStore>().CreateAsync(new ApiKey
        {
            UserId = tenant.Id,
            Name = "attestation-test-tenant-key",
            KeyHash = ApiKeyAuthenticationHandler.HashKey(rawKey),
            KeyPrefix = rawKey[..16],
            Scopes = $"{AzoaScopes.TenantProvision},{AzoaScopes.KycRead},{AzoaScopes.WalletManage}",
        }, CancellationToken.None);
        return (tenant.Id, rawKey);
    }

    private static object PriceBody() => new
    {
        chainType = "Algorand",
        assetId = "98765432",
        currencyCode = "USD",
        unitsPerMinorUnit = "100",
        source = "attestation-flow-test",
    };

    private async Task<JsonElement> AuditFor(HttpClient op, Guid subjectId)
        => (await Json(await op.GetAsync($"api/operator/verification-attestations/audit?subjectId={subjectId}"))).GetProperty("result");

    [Fact]
    public async Task User_attestation_opens_the_identity_gate_with_provenance_and_withdrawal_closes_it()
    {
        var user = await SeedUserAsync();
        using var host = Enabled();
        using var op = OperatorOn(host);
        using var asUser = UserOn(host, user.Id);

        (await IdentityGatePasses(host, user.Id)).Should().BeFalse("no verification exists yet");

        var attested = await AttestUser(op, user.Id, "walkthrough for partner demo");
        attested.StatusCode.Should().Be(HttpStatusCode.OK);
        var view = (await Json(attested)).GetProperty("result");
        view.GetProperty("source").GetString().Should().Be(Source);
        view.GetProperty("honoured").GetBoolean().Should().BeTrue();
        view.GetProperty("testingOnly").GetBoolean().Should().BeTrue();
        view.GetProperty("attestedBy").GetString().Should().Be("legacy-operator");

        (await IdentityGatePasses(host, user.Id)).Should().BeTrue();
        var summary = (await Json(await asUser.GetAsync("api/kyc/status/summary"))).GetProperty("result");
        summary.GetProperty("isVerified").GetBoolean().Should().BeTrue();
        summary.GetProperty("source").GetString().Should().Be(Source);
        summary.GetProperty("attestedInTestPosture").GetBoolean().Should().BeTrue();

        (await WithdrawUser(op, user.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await IdentityGatePasses(host, user.Id)).Should().BeFalse("withdrawal returns the subject to its vendor state, which is none");
        var after = (await Json(await asUser.GetAsync("api/kyc/status/summary"))).GetProperty("result");
        after.GetProperty("isVerified").GetBoolean().Should().BeFalse();

        var audit = (await AuditFor(op, user.Id)).EnumerateArray().ToArray();
        audit.Select(row => (row.GetProperty("action").GetString(), row.GetProperty("outcome").GetString()))
            .Should().BeEquivalentTo(new[] { ("attest", "ok"), ("withdraw", "ok") });
        audit.Should().OnlyContain(row => row.GetProperty("actor").GetString() == "legacy-operator"
            && row.GetProperty("posture").GetString() == "test-network");
        audit.Single(row => row.GetProperty("action").GetString() == "attest")
            .GetProperty("reason").GetString().Should().Be("walkthrough for partner demo");
    }

    [Fact]
    public async Task Tenant_attestation_passes_the_price_schedule_gate_and_reads_back_as_attested()
    {
        var (tenantId, rawKey) = await SeedTenantAsync();
        using var host = Enabled();
        using var op = OperatorOn(host);
        using var tenant = KeyOn(host, rawKey);

        var refused = await tenant.PostAsJsonAsync("api/fiat/price-schedule", PriceBody());
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Json(refused)).GetProperty("code").GetString().Should().Be("KYB_REQUIRED");

        (await AttestTenant(op, tenantId)).StatusCode.Should().Be(HttpStatusCode.OK);

        var accepted = await tenant.PostAsJsonAsync("api/fiat/price-schedule", PriceBody());
        (await Json(accepted)).TryGetProperty("code", out var code).Should().BeFalse(
            "a KYB_REQUIRED refusal would carry a code: " + await accepted.Content.ReadAsStringAsync());
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);

        var status = (await Json(await tenant.GetAsync("api/tenant/business-verification"))).GetProperty("result");
        status.GetProperty("verified").GetBoolean().Should().BeTrue();
        status.GetProperty("source").GetString().Should().Be(Source);
        status.GetProperty("attestedInTestPosture").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Tenant_custodial_read_reports_the_verdict_with_provenance_and_node_computed_readiness()
    {
        var (tenantId, rawKey) = await SeedTenantAsync();
        using var host = Enabled();
        using var op = OperatorOn(host);
        using var tenant = KeyOn(host, rawKey);
        await AttestTenant(op, tenantId);
        var subject = $"member-{Guid.NewGuid():N}";
        var childId = await ProvisionChildAsync(tenant, subject);
        childId.Should().NotBeNull("the tenant must be able to provision a custodial child once its KYB is attested");

        // No verdict yet.
        var none = (await Json(await tenant.GetAsync($"api/tenant/custodial-accounts/{subject}"))).GetProperty("result");
        none.GetProperty("verification").ValueKind.Should().Be(JsonValueKind.Null);

        await AttestUser(op, childId!.Value);
        var attested = (await Json(await tenant.GetAsync($"api/tenant/custodial-accounts/{subject}"))).GetProperty("result");
        var verdict = attested.GetProperty("verification");
        verdict.GetProperty("source").GetString().Should().Be(Source);
        verdict.GetProperty("status").GetString().Should().Be("APPROVED");
        verdict.GetProperty("attestedInTestPosture").GetBoolean().Should().BeTrue();
        attested.GetProperty("kycReady").GetBoolean().Should().BeTrue();

        // An open AML review is never masked: the same attested member now reads as under review and not ready, and the gate refuses.
        using (var scope = host.Services.CreateScope())
        {
            var saved = await scope.ServiceProvider.GetRequiredService<IKycScreeningStore>().SaveResultAsync(new KycScreeningResult
            {
                Id = Guid.NewGuid().ToString("N"),
                LineageKey = "attestation-aml-hold",
                SubjectUserId = childId.Value.ToString("N"),
                QueryFullName = "Test Subject",
                QueryBirthdayTimeFrom = "1990-01-01",
                Decision = KycScreeningDecision.MANUAL_REVIEW,
                PolicyVersion = "attestation-test",
                ScreenedAt = DateTimeOffset.UtcNow,
                CreatedDate = DateTimeOffset.UtcNow,
            }, CancellationToken.None);
            saved.IsError.Should().BeFalse(saved.Message);
        }
        var held = (await Json(await tenant.GetAsync($"api/tenant/custodial-accounts/{subject}"))).GetProperty("result");
        held.GetProperty("ready").GetBoolean().Should().BeFalse();
        held.GetProperty("verification").GetProperty("status").GetString().Should().Be("UNDER_REVIEW");
        held.GetProperty("verification").GetProperty("attestedInTestPosture").GetBoolean().Should().BeFalse();
        (await IdentityGatePasses(host, childId.Value)).Should().BeFalse("an attestation never masks an AML hold");
        await ExecuteSurrealSqlAsync("DELETE kyc_screening_result WHERE lineage_key = 'attestation-aml-hold';");

        // The same row, read by a node that is now in a real-value posture, is dropped: never ready, never "in test posture".
        using var armed = RealValueArmed();
        using var tenantArmed = KeyOn(armed, rawKey);
        var dropped = (await Json(await tenantArmed.GetAsync($"api/tenant/custodial-accounts/{subject}"))).GetProperty("result");
        dropped.GetProperty("kycReady").GetBoolean().Should().BeFalse();
        dropped.GetProperty("ready").GetBoolean().Should().BeFalse();
        var droppedVerdict = dropped.GetProperty("verification");
        droppedVerdict.GetProperty("attestedInTestPosture").GetBoolean().Should().BeFalse();
        droppedVerdict.GetProperty("status").GetString().Should().Be("UNVERIFIED");
    }

    private async Task<Guid?> ProvisionChildAsync(HttpClient tenant, string subject)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"api/tenant/custodial-accounts/{subject}");
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        var response = await tenant.SendAsync(request);
        if (!response.IsSuccessStatusCode) return null;
        var userId = (await Json(response)).GetProperty("result").GetProperty("userId").GetString();
        return Guid.TryParse(userId, out var id) ? id : null;
    }

    [Fact]
    public async Task Tenant_owner_user_and_tenant_key_and_anonymous_callers_are_refused()
    {
        var user = await SeedUserAsync();
        var (tenantId, rawKey) = await SeedTenantAsync();
        using var host = Enabled();
        using var ordinaryUser = UserOn(host, user.Id);
        using var tenantKey = KeyOn(host, rawKey);
        using var anonymous = host.CreateClient();

        foreach (var caller in new[] { ordinaryUser, tenantKey })
        {
            (await AttestUser(caller, user.Id)).StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized);
            (await AttestTenant(caller, tenantId)).StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized);
        }
        (await AttestUser(anonymous, user.Id)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await IdentityGatePasses(host, user.Id)).Should().BeFalse();
        (await BusinessGatePasses(host, tenantId)).Should().BeFalse();
    }

    [Fact]
    public async Task Switch_off_hides_every_route_and_ignores_attestations_but_still_allows_withdrawal()
    {
        var user = await SeedUserAsync();
        using var on = Enabled();
        using var onOperator = OperatorOn(on);
        (await AttestUser(onOperator, user.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await IdentityGatePasses(on, user.Id)).Should().BeTrue();

        using var off = _factory.WithWebHostBuilder(_ => { });
        using var offOperator = OperatorOn(off);
        var missing = Guid.NewGuid();
        (await AttestUser(offOperator, missing)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await IdentityGatePasses(off, user.Id)).Should().BeFalse("a disabled node honours no attestation");
        (await offOperator.GetAsync($"api/operator/users/{user.Id}/kyc-attestation")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await offOperator.GetAsync("api/operator/verification-attestations")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await offOperator.GetAsync("api/operator/verification-attestations/audit")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // A refusal on a disabled feature is not an auditable decision: nothing is written for an arbitrary id.
        (await AuditFor(onOperator, missing)).GetArrayLength().Should().Be(0);

        // Withdrawal still works while off, so the row cannot revive on re-enable.
        (await WithdrawUser(offOperator, user.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        using var reEnabled = Enabled();
        (await IdentityGatePasses(reEnabled, user.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Real_value_posture_refuses_creation_and_does_not_honour_an_existing_attestation()
    {
        var user = await SeedUserAsync();
        var other = await SeedUserAsync();
        using var test = Enabled();
        using var testOperator = OperatorOn(test);
        (await AttestUser(testOperator, user.Id)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var armed = RealValueArmed();
        using var armedOperator = OperatorOn(armed);
        (await AttestUser(armedOperator, other.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await IdentityGatePasses(armed, user.Id)).Should().BeFalse("flipping the node live must not carry test attestations into production");
        (await IdentityGatePasses(armed, other.Id)).Should().BeFalse();

        var refusal = (await AuditFor(armedOperator, other.Id)).EnumerateArray().Single();
        refusal.GetProperty("outcome").GetString().Should().Be("refused");
        refusal.GetProperty("refusalCode").GetString().Should().Be("OPERATOR_ATTESTATION_REAL_VALUE_POSTURE");
        refusal.GetProperty("posture").GetString().Should().StartWith("real-value:");

        (await IdentityGatePasses(test, user.Id)).Should().BeTrue("the row itself is untouched; only the posture changed");
    }

    [Fact]
    public async Task Expired_attestation_is_not_honoured_even_though_no_sweep_ran()
    {
        var user = await SeedUserAsync();
        using var host = Enabled();
        using var op = OperatorOn(host);
        (await AttestUser(op, user.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await IdentityGatePasses(host, user.Id)).Should().BeTrue();

        await ExecuteSurrealSqlAsync(
            "UPDATE operator_verification_attestation SET expires_at = time::now() - 1h WHERE subject_id = $subject;",
            new { subject = user.Id.ToString("N") });

        (await IdentityGatePasses(host, user.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Withdrawing_a_tenant_attestation_leaves_a_genuine_vendor_approval_untouched()
    {
        var (tenantId, _) = await SeedTenantAsync();
        using var host = Enabled();
        using var op = OperatorOn(host);

        KybVerification vendor;
        using (var scope = host.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IKybVerificationStore>();
            var provider = scope.ServiceProvider.GetRequiredService<IdentomatKybProvider>();
            var evidence = new KybBusinessEvidence("Vendor Verified Holdings Ltd", "REG-4471-X", "GB",
                [new KybBeneficiaryLink("provider-participant-1", "person", ["director"], ["session-1"])]);
            vendor = (await store.TryStartAsync(null, new KybVerification
            {
                Id = tenantId.ToString("N"),
                AttemptId = Guid.NewGuid().ToString("N"),
                AdmissionKey = $"kyb:{tenantId:N}:vendor",
                RequestKeyHash = "hash",
                AuthorityRevision = provider.AuthorityRevision,
                Status = "APPROVED",
                BusinessEvidenceJson = JsonSerializer.Serialize(evidence),
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(200),
                ReviewedAt = DateTimeOffset.UtcNow,
            }))!;
        }
        (await BusinessGatePasses(host, tenantId)).Should().BeTrue("the vendor approval stands on its own");

        (await AttestTenant(op, tenantId)).StatusCode.Should().Be(HttpStatusCode.OK);
        var withdrawn = await Send(op, HttpMethod.Delete, $"api/operator/tenants/{tenantId}/kyb-attestation", new { reason = "no longer needed" });
        withdrawn.StatusCode.Should().Be(HttpStatusCode.OK);

        (await BusinessGatePasses(host, tenantId)).Should().BeTrue("withdrawing an attestation never downgrades a vendor result");
        using var check = host.Services.CreateScope();
        var after = await check.ServiceProvider.GetRequiredService<IKybVerificationStore>().GetAsync(tenantId);
        after!.Version.Should().Be(vendor.Version);
        after.Status.Should().Be("APPROVED");
    }

    [Fact]
    public async Task Invalid_subjects_and_requests_are_refused_and_audited()
    {
        var user = await SeedUserAsync();
        var plainUser = await SeedUserAsync();
        var (tenantId, _) = await SeedTenantAsync();
        using var host = Enabled();
        using var op = OperatorOn(host);

        (await AttestUser(op, NodeOperatorIdentity.UserId)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AttestUser(op, Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AttestTenant(op, plainUser.Id)).StatusCode.Should().Be(HttpStatusCode.Conflict, "a user without a provisioning key is not a tenant");
        (await AttestUser(op, user.Id, reason: "   ")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AttestUser(op, user.Id, expiresAt: DateTimeOffset.UtcNow.AddDays(400))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AttestUser(op, user.Id, expiresAt: DateTimeOffset.UtcNow.AddDays(-1))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await ExecuteSurrealSqlAsync("UPDATE user SET is_active = false WHERE id = type::record('user', $tenant);", new { tenant = tenantId.ToString("N") });
        (await AttestTenant(op, tenantId)).StatusCode.Should().Be(HttpStatusCode.Conflict, "a suspended tenant cannot be attested");

        var refusals = (await AuditFor(op, user.Id)).EnumerateArray().Select(row => row.GetProperty("refusalCode").GetString()).ToArray();
        refusals.Should().BeEquivalentTo("INVALID_REASON", "INVALID_EXPIRY", "INVALID_EXPIRY");
        (await AuditFor(op, NodeOperatorIdentity.UserId)).EnumerateArray().Single()
            .GetProperty("refusalCode").GetString().Should().Be("OPERATOR_ATTESTATION_OPERATOR_IDENTITY");
    }

    [Fact]
    public async Task Default_expiry_is_thirty_days()
    {
        var user = await SeedUserAsync();
        using var host = Enabled();
        using var op = OperatorOn(host);
        var view = (await Json(await AttestUser(op, user.Id))).GetProperty("result");
        var lifetime = view.GetProperty("expiresAt").GetDateTimeOffset() - view.GetProperty("attestedAt").GetDateTimeOffset();
        lifetime.TotalDays.Should().BeInRange(29.9, 30.1);
    }
}
