using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.IntegrationTests.Oidc;
using AZOA.WebAPI.IntegrationTests.Persistence.Surreal;
using FluentAssertions;
using Microsoft.IdentityModel.Tokens;

namespace AZOA.WebAPI.IntegrationTests.StepUp;

/// <summary>Hybrid-signature approvals end to end: enrol, request as a relying party, sign as a device, receive the webhook.</summary>
public sealed class StepUpApprovalFlowTests(StepUpTestFactory factory) : IClassFixture<StepUpTestFactory>, IAsyncLifetime
{
    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        foreach (var name in new[] { "code", "error", "errorCode" })
            if (body.TryGetProperty(name, out var code) && code.ValueKind == JsonValueKind.String) return code.GetString()!;
        return body.ToString();
    }

    private async Task ExpireAsync(string requestId)
    {
        using var surreal = new HttpClient { BaseAddress = new Uri(SurrealTestDefaults.Endpoint) };
        surreal.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{SurrealTestDefaults.User}:{SurrealTestDefaults.Password}")));
        surreal.DefaultRequestHeaders.Add("Surreal-NS", factory.TestNamespace);
        surreal.DefaultRequestHeaders.Add("Surreal-DB", OidcTestFactory.TestDatabase);
        using var response = await surreal.PostAsync("/sql", new StringContent(
            $"UPDATE step_up_approval:⟨{requestId}⟩ SET expires_at = time::now() - 1m;", Encoding.UTF8, "text/plain"));
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task StepUpFlow_Create_SignHybrid_Verify_Webhook()
    {
        var s = await StepUpScenario.CreateAsync(factory, webhookUrl: StepUpTestFactory.WebhookUrl);
        var requestId = await s.CreateApprovalAsync();
        (await s.StatusAsync(requestId)).Should().Be("pending");

        var request = await s.PendingRequestAsync(factory, requestId);
        request.GetProperty("context").GetString().Should().Be("AZOA-APPROVE-v2");
        request.GetProperty("keySetDigest").GetString().Should().StartWith("sha3-256:");
        request.GetProperty("audience").GetString().Should().Be(s.ClientId);
        request.GetProperty("subject").GetString().Should().NotBe(s.Sub, "the device sees the AZOA user id, the RP only the pairwise sub");
        using var decided = await s.DecideAsync(factory, requestId, s.Device.Sign(request));

        decided.StatusCode.Should().Be(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
        var polled = await s.Rp.GetFromJsonAsync<JsonElement>($"api/stepup/approvals/{requestId}");
        polled.GetProperty("status").GetString().Should().Be("approved");
        polled.GetProperty("keySetDigest").GetString().Should().Be(request.GetProperty("keySetDigest").GetString());
        polled.GetProperty("requestCanonical").GetString().Should().Contain("\"context\":\"AZOA-APPROVE-v2\"");
        polled.GetProperty("signatures").GetArrayLength().Should().Be(2);

        var delivery = await WaitForAsync(() => factory.Deliveries.FirstOrDefault(d => PayloadOf(d.Body).Contains(requestId, StringComparison.Ordinal)));
        delivery.ContentType.Should().Be("application/jwt");
        var jwks = new JsonWebKeySet(await factory.CreateProtocolClient().GetStringAsync(".well-known/jwks.json"));
        new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ValidateToken(delivery.Body, new TokenValidationParameters
        {
            ValidIssuer = OidcTestFactory.Issuer,
            ValidAudience = s.ClientId,
            IssuerSigningKeys = jwks.GetSigningKeys(),
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            ValidTypes = ["azoa-webhook+jwt"],
        }, out var token);
        var claims = ((System.IdentityModel.Tokens.Jwt.JwtSecurityToken)token).Claims.ToDictionary(c => c.Type, c => c.Value);
        claims["request_id"].Should().Be(requestId);
        claims["status"].Should().Be("approved");
        claims["sub"].Should().Be(s.Sub);
    }

    [Fact]
    public async Task Decision_RefusalMatrix()
    {
        var s = await StepUpScenario.CreateAsync(factory);

        var onlyEs256 = await s.CreateApprovalAsync();
        using var missing = await s.DecideAsync(factory, onlyEs256, s.Device.Sign(await s.PendingRequestAsync(factory, onlyEs256), es256Only: true));
        missing.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ErrorCodeAsync(missing)).Should().Be("MISSING_SIGNATURE");

        var other = await s.CreateApprovalAsync(s.ApprovalBody(resourceId: "po-2"));
        var otherRequest = await s.PendingRequestAsync(factory, other);
        var target = await s.CreateApprovalAsync(s.ApprovalBody(resourceId: "po-3"));
        using var wrongPayload = await s.DecideAsync(factory, target, s.Device.Sign(otherRequest));
        wrongPayload.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ErrorCodeAsync(wrongPayload)).Should().Be("BAD_SIGNATURE");

        var decidedTwice = await s.CreateApprovalAsync(s.ApprovalBody(resourceId: "po-4"));
        var request = await s.PendingRequestAsync(factory, decidedTwice);
        using var first = await s.DecideAsync(factory, decidedTwice, s.Device.Sign(request));
        using var second = await s.DecideAsync(factory, decidedTwice, s.Device.Sign(request));
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var expiring = await s.CreateApprovalAsync(s.ApprovalBody(resourceId: "po-5"));
        var expiringRequest = await s.PendingRequestAsync(factory, expiring);
        await ExpireAsync(expiring);
        using var late = await s.DecideAsync(factory, expiring, s.Device.Sign(expiringRequest));
        late.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await s.StatusAsync(expiring)).Should().Be("expired");
    }

    [Fact]
    public async Task Enrolment_FirstKeyOnlyFromFirstPartySession()
    {
        var s = await StepUpScenario.CreateAsync(factory, enrolDevice: false);

        using var viaApiKey = await s.Rp.PostAsJsonAsync("api/stepup/enrolment-tokens", new { });
        using var viaOperator = await factory.CreateOperatorClient().PostAsJsonAsync("api/stepup/enrolment-tokens", new { });

        viaApiKey.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        viaOperator.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var viaSession = await s.Person.PostAsJsonAsync("api/stepup/enrolment-tokens", new { });
        viaSession.IsSuccessStatusCode.Should().BeTrue();
    }

    [Fact]
    public async Task Enrolment_SecondDeviceNeedsApprovalFromFirst()
    {
        var s = await StepUpScenario.CreateAsync(factory);
        var second = new SimulatedDevice();

        using var tokenResponse = await s.Person.PostAsJsonAsync("api/stepup/enrolment-tokens", new { });
        var issued = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();
        var token = StepUpScenario.Pick(issued, "token", "enrolmentToken");
        var approvalId = StepUpScenario.Pick(issued, "approvalId");
        using var anonymous = factory.CreateClient();

        using var early = await anonymous.PostAsJsonAsync("api/stepup/devices", new { enrolmentToken = token, label = "second", keys = second.EnrolmentKeys() });
        var pending = await s.PendingRequestAsync(factory, approvalId);
        pending.GetProperty("action").GetProperty("kind").GetString().Should().Be("device.enrol");
        pending.GetProperty("action").GetProperty("detail").TryGetProperty("tokenFingerprint", out _).Should().BeTrue();
        using var approved = await s.DecideAsync(factory, approvalId, s.Device.Sign(pending));
        using var late = await anonymous.PostAsJsonAsync("api/stepup/devices", new { enrolmentToken = token, label = "second", keys = second.EnrolmentKeys() });

        early.IsSuccessStatusCode.Should().BeFalse("the token is unusable until the first device approves its fingerprint");
        approved.StatusCode.Should().Be(HttpStatusCode.OK);
        late.IsSuccessStatusCode.Should().BeTrue(await late.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task CreateApproval_ForOtherTenantsClient_IsNotFound()
    {
        var mine = await StepUpScenario.CreateAsync(factory);
        var theirs = await StepUpScenario.CreateAsync(factory);
        var body = new { clientId = theirs.ClientId, sub = theirs.Sub, actionKind = "order.refund", summary = "x", resourceType = "payout", resourceId = "r", detail = new { } };

        using var request = new HttpRequestMessage(HttpMethod.Post, "api/stepup/approvals") { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await mine.Rp.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, "a foreign client and an unknown pair look identical");
    }

    [Fact]
    public async Task CreateApproval_WithoutStepUpScope_IsRefused()
    {
        var s = await StepUpScenario.CreateAsync(factory, apiKeyScopes: "kyc:read");

        var act = async () => await s.CreateApprovalAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().MatchRegex("40[13]");
    }

    [Fact]
    public async Task Webhook_RetriesThenDelivers()
    {
        factory.ScriptedStatuses.Enqueue(HttpStatusCode.InternalServerError);
        factory.ScriptedStatuses.Enqueue(HttpStatusCode.BadGateway);
        var s = await StepUpScenario.CreateAsync(factory, webhookUrl: StepUpTestFactory.WebhookUrl);
        var before = factory.Deliveries.Count;
        var requestId = await s.CreateApprovalAsync();
        using var rejected = await RejectAsync(s, requestId);

        await WaitForAsync(() => factory.Deliveries.Count >= before + 3 ? factory.Deliveries.Count : 0, TimeSpan.FromSeconds(45));

        rejected.StatusCode.Should().Be(HttpStatusCode.OK);
        factory.Deliveries.Count.Should().Be(before + 3, "two failures are retried, the third attempt is the 2xx and is not repeated");
        (await s.StatusAsync(requestId)).Should().Be("rejected", "the pollable status is truth regardless of webhook outcome");
    }

    private static string PayloadOf(string compactJws)
    {
        var parts = compactJws.Split('.');
        return parts.Length != 3 ? "" : Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(parts[1]));
    }

    private async Task<HttpResponseMessage> RejectAsync(StepUpScenario s, string requestId)
    {
        using var device = s.DeviceClient(factory);
        return await device.PostAsync($"api/stepup/approvals/{requestId}/reject", null);
    }

    /// <summary>Polls until <paramref name="probe"/> returns something other than <c>default</c>.</summary>
    private static async Task<T> WaitForAsync<T>(Func<T> probe, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (DateTime.UtcNow < deadline)
        {
            var found = probe();
            if (!EqualityComparer<T>.Default.Equals(found, default!)) return found;
            await Task.Delay(250);
        }
        throw new TimeoutException("webhook was not delivered in time");
    }
}
