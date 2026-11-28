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

    private static object StartBody(Guid person, string quantity) => new
    {
        intent = new
        {
            version = 1, requestKey = "rk-" + quantity, kind = "Start", holdId = "hold-1", actorUserId = person, ownerUserId = person,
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
}
