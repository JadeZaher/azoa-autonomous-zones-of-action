using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.IntegrationTests.StepUp;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;

namespace AZOA.WebAPI.IntegrationTests.MemberApprovals;

/// <summary>
/// The member's AZOA Authenticator in a member-approval flow: real ES256 + ML-DSA-65 keys (<see cref="SimulatedDevice"/>), enrolled through
/// the public step-up routes, signing the exact request the node stored. Mirrors authenticator-approval-contract.md.
/// </summary>
public static class MemberDevice
{
    public static async Task<SimulatedDevice> EnrolAsync(WebApplicationFactory<Program> server, HttpClient session)
    {
        var device = new SimulatedDevice();
        using var tokenResponse = await session.PostAsJsonAsync("api/stepup/enrolment-tokens", new { });
        tokenResponse.IsSuccessStatusCode.Should().BeTrue(await tokenResponse.Content.ReadAsStringAsync());
        var token = StepUpScenario.Pick(await tokenResponse.Content.ReadFromJsonAsync<JsonElement>(), "token", "enrolmentToken");
        using var anonymous = server.CreateClient();
        using var enrolled = await anonymous.PostAsJsonAsync("api/stepup/devices", new { enrolmentToken = token, label = "phone", keys = device.EnrolmentKeys() });
        enrolled.IsSuccessStatusCode.Should().BeTrue(await enrolled.Content.ReadAsStringAsync());
        var body = await enrolled.Content.ReadFromJsonAsync<JsonElement>();
        device.DeviceId = StepUpScenario.Pick(body, "deviceId");
        device.DeviceToken = StepUpScenario.Pick(body, "deviceToken");
        return device;
    }

    /// <summary>The member asks the node to send this step to their authenticator; returns the step-up request id.</summary>
    public static async Task<string> RequestAsync(HttpClient session, Guid runId, JsonElement step)
    {
        using var response = await session.PostAsJsonAsync($"api/approvals/runs/{runId}/steps/{step.GetProperty("executionId").GetGuid()}/device-request",
            new { digest = step.GetProperty("digest").GetString() });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        response.IsSuccessStatusCode.Should().BeTrue(body.ToString());
        body.GetProperty("state").GetString().Should().Be("requested", body.ToString());
        return body.GetProperty("deviceApprovalId").GetString()!;
    }

    /// <summary>What the authenticator lists for <paramref name="requestId"/>: the node-authored request it will sign.</summary>
    public static async Task<JsonElement> PendingAsync(WebApplicationFactory<Program> server, SimulatedDevice device, string requestId)
    {
        using var client = DeviceClient(server, device);
        var list = await client.GetFromJsonAsync<JsonElement>($"api/stepup/devices/{device.DeviceId}/approvals");
        var items = list.ValueKind == JsonValueKind.Array ? list : list.GetProperty("result");
        return items.EnumerateArray().Single(item => item.GetProperty("requestId").GetString() == requestId).Clone();
    }

    public static async Task<HttpResponseMessage> SignAsync(WebApplicationFactory<Program> server, SimulatedDevice device, string requestId)
    {
        var request = await PendingAsync(server, device, requestId);
        using var client = DeviceClient(server, device);
        return await client.PostAsJsonAsync($"api/stepup/approvals/{requestId}/decision", new { signatures = device.Sign(request) });
    }

    public static async Task<HttpResponseMessage> RejectAsync(WebApplicationFactory<Program> server, SimulatedDevice device, string requestId)
    {
        using var client = DeviceClient(server, device);
        return await client.PostAsync($"api/stepup/approvals/{requestId}/reject", null);
    }

    private static HttpClient DeviceClient(WebApplicationFactory<Program> server, SimulatedDevice device)
    {
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add("X-Azoa-Device-Token", device.DeviceToken);
        return client;
    }
}
