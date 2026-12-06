using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.IntegrationTests.Factories;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AZOA.WebAPI.IntegrationTests.MemberApprovals;

/// <summary>
/// The approval page polls while the authenticator decides: reads must not draw on the 10-per-minute <c>financial</c> budget that
/// guards approvals (the page showed "failed with HTTP 429" while waiting). Real limiter, default budgets.
/// </summary>
public sealed class ApprovalReadLimitTests(AZOATestWebApplicationFactory factory)
    : MemberApprovalFlowBase(factory, null, ("RateLimiting:Financial:PermitLimit", "10"), ("AZOA:DebugErrors", "true"))
{
    [Fact]
    public async Task Thirty_status_reads_in_a_minute_succeed_while_the_eleventh_approval_attempt_is_still_limited()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body("Archive", ("HolonMoveSubtree", JsonSerializer.Serialize(new { holonId = await HolonAsync(member, "A"), newParentId = await HolonAsync(member, "B") }))));
        var runId = await RunToParkAsync(client, member, actionId, hash);
        var step = (await WaitingAsync(member, runId))!.Value;
        var session = _host.Session(member);

        for (var read = 0; read < 15; read++)
        {
            (await session.GetAsync($"api/approvals/runs/{runId}")).StatusCode.Should().Be(HttpStatusCode.OK, $"run read {read}");
            (await session.GetAsync("api/approvals")).StatusCode.Should().Be(HttpStatusCode.OK, $"list read {read}");
        }

        // Setting the run up (connecting the assistant) already drew from the same per-member budget, so the limit lands on or before the 11th attempt.
        var wrongDigest = new { digest = new string('0', 64) };
        var url = $"api/approvals/runs/{runId}/steps/{step.GetProperty("executionId").GetGuid()}/approve";
        var attempts = new List<HttpResponseMessage>();
        for (var attempt = 1; attempt <= 11; attempt++) attempts.Add(await session.PostAsJsonAsync(url, wrongDigest));
        attempts.Take(8).Select(response => response.StatusCode).Should().OnlyContain(status => status == HttpStatusCode.BadRequest, "the first approvals are answered (and refused for their digest)");
        var limited = attempts.Last();
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "approving stays on the financial limiter");
        limited.Headers.RetryAfter.Should().NotBeNull("a client can honour Retry-After");
        (await session.GetAsync($"api/approvals/runs/{runId}")).StatusCode.Should().Be(HttpStatusCode.OK, "reading is still allowed while approving is limited");
    }
}

/// <summary>
/// The member's own device activity (step_up_device_audit surfaced): added, removal requested, removed, each with the mail outcome.
/// The onboarding window is zero so a new device counts as added to an existing account and carries a "can approve from" time.
/// </summary>
public sealed class DeviceActivityFlowTests(AZOATestWebApplicationFactory factory)
    : MemberApprovalFlowBase(factory, services => services.AddSingleton<AZOA.WebAPI.Services.Auth.IOutboundEmailSender, MemberApprovalFlowTests.CapturingMail>(),
        ("RateLimiting:Global:PermitLimit", "100000"), ("StepUp:OnboardingWindow", "00:00:00"))
{
    [Fact]
    public async Task Enrolling_then_removing_a_device_is_listed_for_that_member_only()
    {
        var member = await MemberAsync();
        var other = await MemberAsync();
        var session = _host.Session(member);

        await MemberDevice.EnrolAsync(_host.Server, session);
        var devices = await session.GetFromJsonAsync<JsonElement>("api/stepup/devices");
        var device = devices.EnumerateArray().Single();
        var enrolledAt = device.GetProperty("enrolledAt").GetDateTimeOffset();
        device.GetProperty("canApproveFrom").GetDateTimeOffset().Should().BeCloseTo(enrolledAt.AddHours(24), TimeSpan.FromMinutes(1), "the new-device delay");
        var added = (await session.GetFromJsonAsync<JsonElement>("api/stepup/devices/events")).EnumerateArray().Single();
        added.GetProperty("event").GetString().Should().Be("added");
        added.GetProperty("deviceLabel").GetString().Should().Be("phone");
        added.GetProperty("notification").GetString().Should().Be("sent");

        (await session.PostAsync($"api/stepup/devices/{device.GetProperty("deviceId").GetString()}/removal", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        _clock.Advance(TimeSpan.FromHours(73));

        var events = (await session.GetFromJsonAsync<JsonElement>("api/stepup/devices/events")).EnumerateArray().Select(entry => entry.GetProperty("event").GetString()).ToList();
        events.Should().Equal("removed", "removal_requested", "added");
        (await _host.Session(other).GetFromJsonAsync<JsonElement>("api/stepup/devices/events")).GetArrayLength().Should().Be(0, "another member's activity is not visible");
        (await _host.Server.CreateClient().GetAsync("api/stepup/devices/events")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
