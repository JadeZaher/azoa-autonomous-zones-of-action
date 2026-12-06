using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.IntegrationTests.McpConnector;
using AZOA.WebAPI.IntegrationTests.Oidc;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services.Actions.Approvals;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AZOA.WebAPI.IntegrationTests.MemberApprovals;

/// <summary>
/// Shared harness for RBAC flows: one connector host with a stepped clock, an assistant over the real connector, and the member's own
/// first-party session. Only the clock (and whatever the subclass passes) is faked. See Services/Actions/Approvals/AGENTS.md.
/// </summary>
public abstract class MemberApprovalFlowBase : IntegrationTestBase, IDisposable
{
    protected const string HolonConfig = """{"name":"Receipt","description":"Receipt","providerName":"AZOA"}""";

    protected sealed class SteppedClock : TimeProvider
    {
        private TimeSpan _offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;
        public void Advance(TimeSpan by) => _offset += by;
    }

    protected readonly SteppedClock _clock = new();

    protected readonly McpConnectorHost _host;

    protected MemberApprovalFlowBase(AZOATestWebApplicationFactory factory, Action<IServiceCollection>? configureServices = null, params (string Key, string Value)[] settings) : base(factory)
        => _host = new McpConnectorHost(factory, services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            configureServices?.Invoke(services);
        }, false, settings);

    public void Dispose() => _host.Dispose();

    protected async Task<Guid> MemberAsync(string role = AzoaDappRoles.Developer)
    {
        var id = await OidcFlow.SeedUserAsync(_host.Services);
        using var scope = _host.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IUserStore>().TryAssignDappRoleAsync(id, AzoaDappRoles.User, role)).IsError.Should().BeFalse();
        return id;
    }

    protected static object Body(string name, params (string Kind, string Config)[] steps) => new
    {
        name,
        nodes = steps.Select((step, index) => new { name = $"Step_{index}", nodeType = step.Kind, config = step.Config, isEntry = index == 0, isTerminal = index == steps.Length - 1 }),
        edges = steps.Skip(1).Select((_, index) => new { sourceNodeId = index, targetNodeId = index + 1 }),
    };

    protected static JsonElement Json(CallToolResult result)
        => JsonDocument.Parse(string.Join("", result.Content.OfType<TextContentBlock>().Select(block => block.Text))).RootElement.Clone();

    protected async Task<(McpClient Client, string Access)> ConnectAsync(Guid member)
    {
        var access = (await _host.ConnectAsync(member, "mcp:read dapp:develop action:execute", grantExecute: true)).GetProperty("access_token").GetString()!;
        return (await _host.McpClientAsync(access), access);
    }

    protected static async Task<(Guid ActionId, string Hash)> PublishAsync(McpClient client, object body)
    {
        var published = Json(await client.CallToolAsync("publish_workflow", new Dictionary<string, object?> { ["body"] = JsonSerializer.SerializeToElement(body), ["agreed"] = true }));
        published.GetProperty("published").GetBoolean().Should().BeTrue(published.ToString());
        return (published.GetProperty("actionId").GetGuid(), published.GetProperty("publishedVersionHash").GetString()!);
    }

    protected static async Task<JsonElement> RunAsync(McpClient client, Guid actionId, string hash)
        => Json(await client.CallToolAsync("run_workflow", new Dictionary<string, object?> { ["actionId"] = actionId, ["previewHash"] = hash, ["agreed"] = true }));

    protected async Task<Guid> RunToParkAsync(McpClient client, Guid member, Guid actionId, string hash)
    {
        var runId = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();
        (await SettleRunAsync(_host.Session(member), runId, _host.Services)).Status.Should().Be(ActionRunStatus.AwaitingReconciliation);
        return runId;
    }

    protected async Task<JsonElement?> WaitingAsync(Guid member, Guid runId)
    {
        var waiting = (await _host.Session(member).GetFromJsonAsync<JsonElement>($"api/approvals/runs/{runId}")).GetProperty("waitingForYou");
        return waiting.GetArrayLength() == 0 ? null : waiting[0].Clone();
    }

    protected Task<HttpResponseMessage> ApproveAsync(HttpClient client, Guid runId, JsonElement step, string? deviceApprovalId = null, bool alsoAllow = false)
        => client.PostAsJsonAsync($"api/approvals/runs/{runId}/steps/{step.GetProperty("executionId").GetGuid()}/approve",
            new { digest = step.GetProperty("digest").GetString(), deviceApprovalId, alsoAllowThisKind = alsoAllow });

    protected async Task<Guid> WalletAsync(Guid member, string label)
    {
        using var created = await _host.Session(member).PostAsJsonAsync("api/wallet", new { chainType = "Simulated", address = $"sim{Guid.NewGuid():N}", label });
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("id").GetGuid();
    }

    protected async Task<string> RowStatusAsync(string approvalId)
    {
        using var scope = _host.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IMemberApprovalStore>().GetApprovalAsync(approvalId, CancellationToken.None))!.Status;
    }

    protected async Task<Guid> HolonAsync(Guid member, string name)
    {
        using var scope = _host.Services.CreateScope();
        var created = await scope.ServiceProvider.GetRequiredService<AZOA.WebAPI.Interfaces.Managers.IHolonManager>()
            .CreateAsync(new AZOA.WebAPI.Models.HolonCreateModel { Name = name, Description = name, ProviderName = "AZOA" }, member);
        created.IsError.Should().BeFalse(created.Message);
        return created.Result!.Id;
    }
}
