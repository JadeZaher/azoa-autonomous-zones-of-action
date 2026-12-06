using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.IntegrationTests.McpConnector;
using AZOA.WebAPI.IntegrationTests.Oidc;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AZOA.WebAPI.IntegrationTests.MemberApprovals;

/// <summary>
/// F6: a device added to an account that is not being onboarded cannot approve Device-tier steps until
/// <c>StepUp:NewDeviceApprovalDelay</c> has passed, and enrolling it emails the member. This host sets the onboarding window to
/// zero so every account counts as existing (the exemption is what lets <see cref="MemberApprovalFlowTests"/> approve at once).
/// </summary>
public sealed class NewDeviceDelayTests : IntegrationTestBase, IDisposable
{
    private readonly McpConnectorHost _host;

    public NewDeviceDelayTests(AZOATestWebApplicationFactory factory) : base(factory)
        => _host = new McpConnectorHost(factory,
            services => services.AddSingleton<AZOA.WebAPI.Services.Auth.IOutboundEmailSender, MemberApprovalFlowTests.CapturingMail>(), false,
            ("RateLimiting:Global:PermitLimit", "100000"), ("StepUp:OnboardingWindow", "00:00:00"));

    public void Dispose() => _host.Dispose();

    private static JsonElement Json(CallToolResult result)
        => JsonDocument.Parse(string.Join("", result.Content.OfType<TextContentBlock>().Select(block => block.Text))).RootElement.Clone();

    [Fact]
    public async Task A_device_added_to_an_existing_account_cannot_approve_custody_steps_yet_and_the_member_is_emailed()
        => await AssertDelayAppliesAsync(_host, null);

    /// <summary>R4c: an account that was handed off to the member (someone else held its first session) gets no onboarding
    /// exemption, even with the default 30-minute window and a device enrolled seconds after the account was created.</summary>
    [Fact]
    public async Task A_handed_off_account_gets_no_onboarding_exemption()
    {
        using var defaults = new McpConnectorHost(Factory, null, false, ("RateLimiting:Global:PermitLimit", "100000"));
        await AssertDelayAppliesAsync(defaults, async (services, member) =>
        {
            using var scope = services.CreateScope();
            (await scope.ServiceProvider.GetRequiredService<SurrealForge.Client.Query.ISurrealExecutor>().ExecuteAsync(SurrealForge.Client.Query.SurrealWriter.Create(
                new AZOA.WebAPI.Persistence.SurrealDb.Models.MemberHandoff
                {
                    Id = Guid.NewGuid().ToString("N"), TenantId = "user:" + Guid.NewGuid().ToString("N"), TargetUserId = "user:" + member.ToString("N"),
                    ExternalSubject = "ext-1", Descriptor = "d", DeliveryEmailDigest = "x", ProtectedDelivery = "x", Status = "accepted",
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), UpdatedAt = DateTimeOffset.UtcNow,
                }), CancellationToken.None)).EnsureAllOk();
        });
    }

    private async Task AssertDelayAppliesAsync(McpConnectorHost host, Func<IServiceProvider, Guid, Task>? arrange)
    {
        var _host = host;
        var member = await OidcFlow.SeedUserAsync(_host.Services);
        if (arrange is not null) await arrange(_host.Services, member);
        using (var scope = _host.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IUserStore>().TryAssignDappRoleAsync(member, AzoaDappRoles.User, AzoaDappRoles.Developer)).IsError.Should().BeFalse();
        var access = (await _host.ConnectAsync(member, "mcp:read dapp:develop action:execute", grantExecute: true)).GetProperty("access_token").GetString()!;
        await using var client = await _host.McpClientAsync(access);
        using var created = await _host.Session(member).PostAsJsonAsync("api/wallet", new { chainType = "Simulated", address = $"sim{Guid.NewGuid():N}", label = "Keep" });
        var wallet = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("id").GetGuid();
        var body = new
        {
            name = "Tidy",
            nodes = new[] { new { name = "Delete", nodeType = "WalletDelete", config = JsonSerializer.Serialize(new { id = wallet }), isEntry = true, isTerminal = true } },
            edges = Array.Empty<object>(),
        };
        var published = Json(await client.CallToolAsync("publish_workflow", new Dictionary<string, object?> { ["body"] = JsonSerializer.SerializeToElement(body), ["agreed"] = true }));
        var run = Json(await client.CallToolAsync("run_workflow", new Dictionary<string, object?>
        {
            ["actionId"] = published.GetProperty("actionId").GetGuid(), ["previewHash"] = published.GetProperty("publishedVersionHash").GetString(), ["agreed"] = true,
        }));
        var runId = run.GetProperty("run").GetProperty("runId").GetGuid();
        (await SettleRunAsync(_host.Session(member), runId, _host.Services)).Status.Should().Be(ActionRunStatus.AwaitingReconciliation);
        var step = (await _host.Session(member).GetFromJsonAsync<JsonElement>($"api/approvals/runs/{runId}")).GetProperty("waitingForYou")[0];

        await MemberDevice.EnrolAsync(_host.Server, _host.Session(member));

        string email;
        using (var scope = _host.Services.CreateScope())
            email = (await scope.ServiceProvider.GetRequiredService<IUserStore>().GetByIdAsync(member, CancellationToken.None)).Result!.Email;
        if (arrange is null) MemberApprovalFlowTests.CapturingMail.Sent.Should().Contain(mail => mail.Kind == "device.enrolled" && mail.To == email && mail.Text.Contains("phone"));
        using var asked = await _host.Session(member).PostAsJsonAsync($"api/approvals/runs/{runId}/steps/{step.GetProperty("executionId").GetGuid()}/device-request",
            new { digest = step.GetProperty("digest").GetString() });
        var answer = await asked.Content.ReadFromJsonAsync<JsonElement>();
        answer.GetProperty("state").GetString().Should().Be("DEVICE_NOT_YET_USABLE");
        answer.GetProperty("message").GetString().Should().Contain("can approve this from");
        (await _host.Session(member).GetAsync($"api/wallet/{wallet}")).StatusCode.Should().Be(HttpStatusCode.OK, "the step stays parked");
    }
}
