using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.Services.StepUp;
using FluentAssertions;

namespace AZOA.WebAPI.IntegrationTests.StepUp;

/// <summary>AZOA's own hold route asks the person's device first; the signed detail is rebuilt server-side from the hold itself.</summary>
public sealed class HoldStepUpTests(StepUpTestFactory factory) : IClassFixture<StepUpTestFactory>, IAsyncLifetime
{
    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Task.CompletedTask;

    private static object StartBody(Guid person, string quantity, string? requestKey = null) => new
    {
        intent = new
        {
            version = 1, requestKey = requestKey ?? "rk-" + quantity, kind = "Start", holdId = "hold-1", actorUserId = person, ownerUserId = person,
            tenantId = (Guid?)null, custodyTenantId = (Guid?)null,
            asset = new { chainType = "Algorand", network = "TestNet", protocolIdentity = "algorand", assetId = "ALGO", holdingAddress = "ADDR" },
            definition = new
            {
                asset = new { chainType = "Algorand", network = "TestNet", protocolIdentity = "algorand", assetId = "ALGO", holdingAddress = "ADDR" },
                quantityBaseUnits = quantity, fundingSource = "Wallet", beneficiaryUserId = person, funderUserId = person,
                reservePartition = (string?)null, releaseNotBefore = (DateTimeOffset?)null, autoRelease = false, purpose = (string?)null,
            },
        },
    };

    private static async Task<JsonElement> BodyOf(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    [Fact]
    public async Task HoldStart_NeedsADeviceApproval_ForTheExactQuantity_ThenProceedsPastTheGuard()
    {
        var s = await StepUpScenario.CreateAsync(factory);

        using var first = await s.Person.PostAsJsonAsync("api/hold-commands", StartBody(s.PersonId, "1000"));
        first.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var challenge = await BodyOf(first);
        challenge.GetProperty("code").GetString().Should().Be(StepUpErrorCodes.StepUpRequired);
        var approvalId = challenge.GetProperty("approvalId").GetString()!;

        var pending = await s.PendingRequestAsync(factory, approvalId);
        pending.GetProperty("action").GetProperty("detail").TryGetProperty("quantityBaseUnits", out _)
            .Should().BeFalse("amounts travel as the signed amountMinor string");
        pending.GetProperty("action").GetProperty("detail").GetProperty("amountMinor").GetString().Should().Be("1000");
        pending.GetProperty("action").GetProperty("detail").GetProperty("tenant").GetString().Should().Be("platform");
        using (var decided = await s.DecideAsync(factory, approvalId, s.Device.Sign(pending))) decided.EnsureSuccessStatusCode();

        using var otherQuantity = new HttpRequestMessage(HttpMethod.Post, "api/hold-commands") { Content = JsonContent.Create(StartBody(s.PersonId, "999999")) };
        otherQuantity.Headers.Add(StepUpErrorCodes.ApprovalHeader, approvalId);
        using var swapped = await s.Person.SendAsync(otherQuantity);
        swapped.StatusCode.Should().Be(HttpStatusCode.Forbidden, "an approval for 1000 never executes a hold for 999999");

        using var exact = new HttpRequestMessage(HttpMethod.Post, "api/hold-commands") { Content = JsonContent.Create(StartBody(s.PersonId, "1000")) };
        exact.Headers.Add(StepUpErrorCodes.ApprovalHeader, approvalId);
        using var proceeded = await s.Person.SendAsync(exact);
        (proceeded.StatusCode == HttpStatusCode.Forbidden && (await BodyOf(proceeded)).TryGetProperty("code", out var code) && code.GetString() == StepUpErrorCodes.StepUpRequired)
            .Should().BeFalse("the matching approval satisfies the guard; whatever the hold service answers next is its own business");
    }

    [Fact]
    public async Task HoldStart_RetriedAfterExecuting_ReplaysTheSameHold_AndAConsumedApprovalNeverAuthorisesAnotherRequest()
    {
        var s = await StepUpScenario.CreateAsync(factory);
        using var challenged = await s.Person.PostAsJsonAsync("api/hold-commands", StartBody(s.PersonId, "2000"));
        var approvalId = (await BodyOf(challenged)).GetProperty("approvalId").GetString()!;
        var pending = await s.PendingRequestAsync(factory, approvalId);
        using (var decided = await s.DecideAsync(factory, approvalId, s.Device.Sign(pending))) decided.EnsureSuccessStatusCode();

        async Task<(HttpStatusCode Status, JsonElement Body)> StartAsync(string requestKey)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/hold-commands") { Content = JsonContent.Create(StartBody(s.PersonId, "2000", requestKey)) };
            request.Headers.Add(StepUpErrorCodes.ApprovalHeader, approvalId);
            using var response = await s.Person.SendAsync(request);
            return (response.StatusCode, await BodyOf(response));
        }

        var executed = await StartAsync("rk-2000");
        var retried = await StartAsync("rk-2000");
        var otherRequest = await StartAsync("rk-2000-other");

        executed.Status.Should().NotBe(HttpStatusCode.Forbidden, "the approval releases the first execution");
        retried.Status.Should().Be(executed.Status, "the retry passes the guard and the idempotent admission replays the first result");
        retried.Body.GetRawText().Should().Be(executed.Body.GetRawText(), "no second hold is created for the same request key");
        otherRequest.Status.Should().Be(HttpStatusCode.Forbidden, "a consumed approval cannot be reused by a different request");
        otherRequest.Body.GetProperty("code").GetString().Should().Be(StepUpErrorCodes.StepUpRequired);
    }
}
