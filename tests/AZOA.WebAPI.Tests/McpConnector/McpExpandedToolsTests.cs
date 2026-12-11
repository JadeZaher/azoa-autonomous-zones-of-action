// SPDX-License-Identifier: UNLICENSED

using System.Security.Claims;
using System.Text.Json;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Mcp.Tools;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.McpConnector;
using AZOA.WebAPI.Services.Notifications;
using AZOA.WebAPI.Tests.Notifications;
using FluentAssertions;
using ModelContextProtocol.Protocol;

namespace AZOA.WebAPI.Tests.McpConnector;

public sealed class McpExpandedToolsTests
{
    private static McpCaller CreateCaller(Guid userId, params string[] scopes)
    {
        var claims = new List<Claim>
        {
            new("sub", userId.ToString("N")),
            new(McpClaims.PairwiseSubject, "pairwise-subject-1"),
            new(McpClaims.GrantId, "grant-1"),
            new(McpClaims.ClientId, "https://claude.ai/oauth-client.json"),
        };
        foreach (var s in scopes)
            claims.Add(new Claim("scope", s));
        return new McpCaller(
            userId,
            "grant-1",
            "https://claude.ai/oauth-client.json",
            scopes.ToHashSet(StringComparer.Ordinal),
            DateTimeOffset.UtcNow.AddMinutes(10),
            new ClaimsPrincipal(new ClaimsIdentity(claims, "test")));
    }

    private static string WitnessForGrant(string grantId, Guid userId)
        => JsonSerializer.Serialize(new AZOA.WebAPI.Models.Signing.SigningCredentialWitness(
            1, "mcp", userId, null, null, null, null, null, null, [], false, McpGrantId: grantId));

    private static string Text(CallToolResult result)
        => string.Join("", result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    [Fact]
    public async Task ListMyWorkflows_enforces_scope_clamps_limit_and_wraps_untrusted_text()
    {
        var userId = Guid.NewGuid();
        var store = new StubActionStore(
            Enumerable.Range(1, 60).Select(i => new ActionDefinition
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Name = $"Workflow {i}",
                Description = $"Description {i}",
                Status = ActionStatus.Active,
                CreatedDate = DateTime.UtcNow.AddMinutes(-i),
            }).ToList());

        var noScope = await AzoaConnectorTools.ListMyWorkflowsCoreAsync(CreateCaller(userId), store, 10, CancellationToken.None);
        noScope.IsError.Should().BeTrue();
        Text(noScope).Should().Contain(McpClaims.ScopeRead);

        var ok = await AzoaConnectorTools.ListMyWorkflowsCoreAsync(CreateCaller(userId, McpClaims.ScopeRead), store, 999, CancellationToken.None);
        ok.IsError.Should().BeFalse();
        using var doc = JsonDocument.Parse(Text(ok));
        doc.RootElement.GetProperty("count").GetInt32().Should().Be(50);
        var first = doc.RootElement.GetProperty("workflows")[0];
        first.GetProperty("untrusted_server_text").GetProperty("name").GetString().Should().Be("Workflow 1");
    }

    [Fact]
    public async Task ListMyRuns_filters_out_tenant_delegated_runs_and_filters_by_actionId()
    {
        var userId = Guid.NewGuid();
        var targetAction = Guid.NewGuid();
        var otherAction = Guid.NewGuid();
        var store = new StubActionRunStore([
            new ActionRun { Id = Guid.NewGuid(), UserId = userId, ActionId = targetAction, Status = ActionRunStatus.Succeeded, StartedAt = DateTime.UtcNow, AuthenticationWitnessJson = WitnessForGrant("grant-1", userId) },
            new ActionRun { Id = Guid.NewGuid(), UserId = userId, ActionId = targetAction, ActingTenantId = Guid.NewGuid(), Status = ActionRunStatus.Failed, FailReason = "secret tenant", StartedAt = DateTime.UtcNow, AuthenticationWitnessJson = WitnessForGrant("grant-1", userId) },
            new ActionRun { Id = Guid.NewGuid(), UserId = userId, ActionId = otherAction, Status = ActionRunStatus.Failed, FailReason = "boom", StartedAt = DateTime.UtcNow, AuthenticationWitnessJson = WitnessForGrant("grant-1", userId) },
        ]);

        var res = await AzoaConnectorTools.ListMyRunsCoreAsync(CreateCaller(userId, McpClaims.ScopeRead), store, targetAction, 20, CancellationToken.None);
        res.IsError.Should().BeFalse();
        using var doc = JsonDocument.Parse(Text(res));
        doc.RootElement.GetProperty("count").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("runs")[0].GetProperty("run").GetProperty("workflowId").GetGuid().Should().Be(targetAction);
    }

    [Fact]
    public async Task ListMyRuns_lists_only_runs_started_under_the_callers_own_grant()
    {
        var userId = Guid.NewGuid();
        var actionId = Guid.NewGuid();
        var runUnderGrantA = Guid.NewGuid();
        var store = new StubActionRunStore([
            new ActionRun { Id = runUnderGrantA, UserId = userId, ActionId = actionId, Status = ActionRunStatus.Succeeded, StartedAt = DateTime.UtcNow, AuthenticationWitnessJson = WitnessForGrant("grant-1", userId) },
            new ActionRun { Id = Guid.NewGuid(), UserId = userId, ActionId = actionId, Status = ActionRunStatus.Succeeded, StartedAt = DateTime.UtcNow, AuthenticationWitnessJson = WitnessForGrant("grant-B", userId) },
            new ActionRun { Id = Guid.NewGuid(), UserId = userId, ActionId = actionId, Status = ActionRunStatus.Succeeded, StartedAt = DateTime.UtcNow },
        ]);

        var asGrantA = await AzoaConnectorTools.ListMyRunsCoreAsync(CreateCaller(userId, McpClaims.ScopeRead), store, null, 20, CancellationToken.None);
        using var docA = JsonDocument.Parse(Text(asGrantA));
        docA.RootElement.GetProperty("count").GetInt32().Should().Be(1);
        docA.RootElement.GetProperty("runs")[0].GetProperty("run").GetProperty("runId").GetGuid().Should().Be(runUnderGrantA);

        var otherGrantCaller = CreateCaller(userId, McpClaims.ScopeRead) with { GrantId = "grant-C" };
        var asGrantC = await AzoaConnectorTools.ListMyRunsCoreAsync(otherGrantCaller, store, null, 20, CancellationToken.None);
        using var docC = JsonDocument.Parse(Text(asGrantC));
        docC.RootElement.GetProperty("count").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task GetNotificationChannels_returns_device_count_and_omits_push_endpoints_or_secrets()
    {
        var userId = Guid.NewGuid();
        var store = new WebPushDeliveryTests.InMemoryNotificationChannelStore();
        await store.UpsertPushSubscriptionAsync(
            userId,
            "https://fcm.googleapis.com/fcm/send/secret-endpoint-token-abc",
            "p256dh-secret",
            "auth-secret",
            "Chrome",
            CancellationToken.None);

        var res = await AzoaConnectorTools.GetNotificationChannelsCoreAsync(
            CreateCaller(userId, McpClaims.ScopeRead),
            store,
            new StubEmailSender(),
            new WebPushOptions(),
            CancellationToken.None);

        res.IsError.Should().BeFalse();
        var json = Text(res);
        json.Should().Contain("\"registeredPushDeviceCount\": 1");
        json.Should().NotContain("secret-endpoint-token-abc");
        json.Should().NotContain("p256dh-secret");
        json.Should().NotContain("auth-secret");
    }

    private sealed class StubEmailSender : IOutboundEmailSender
    {
        public string Prepare(MemberHandoffDelivery message) => string.Empty;
        public MemberHandoffDelivery Read(string protectedMessage) => throw new NotSupportedException();
        public bool SendsMail => true;
        public string ProviderName => "resend";
        public Task<EmailDispatchResult> SendAsync(OutboundEmail email, CancellationToken ct)
            => Task.FromResult(new EmailDispatchResult(EmailDispatchStatus.Sent, ProviderName));
    }

    private sealed class StubActionStore(IReadOnlyList<ActionDefinition> rows) : IActionStore
    {
        public Task<AZOAResult<ActionDefinition>> GetActionAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IEnumerable<ActionDefinition>>> GetActionsByUserAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult(new AZOAResult<IEnumerable<ActionDefinition>> { Result = rows.Where(r => r.UserId == userId).ToList() });
        public Task<AZOAResult<IEnumerable<ActionDefinition>>> GetPublicActionsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IEnumerable<ActionDefinition>>> GetActionsByDappSeriesAsync(Guid dappSeriesId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<ActionDefinition>> UpsertActionAsync(ActionDefinition action, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<bool>> DeleteActionAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> TryTransitionActionStatusAsync(Guid id, ActionStatus expected, ActionStatus next, long expectedVersion, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> TryConfirmActionStateAsync(Guid id, ActionStatus expected, long expectedVersion, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<ActionTemplate>> GetActionTemplateAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IEnumerable<ActionTemplate>>> GetAllActionTemplatesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<ActionTemplate>> UpsertActionTemplateAsync(ActionTemplate template, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<bool>> DeleteActionTemplateAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<ActionNodeTemplate>> GetNodeTemplateAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IEnumerable<ActionNodeTemplate>>> GetAllActionNodeTemplatesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<ActionNodeTemplate>> UpsertActionNodeTemplateAsync(ActionNodeTemplate template, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubActionRunStore(IReadOnlyList<ActionRun> rows) : IActionRunStore
    {
        public Task<AZOAResult<ActionRun>> CreateAsync(ActionRun run, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<ActionRun>> GetByIdAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<ActionRun>> UpdateAsync(ActionRun run, ActionRunStatus? expectedStatus = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IEnumerable<ActionRun>>> GetByActionIdAsync(Guid actionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IEnumerable<ActionRun>>> GetByUserIdAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult(new AZOAResult<IEnumerable<ActionRun>> { Result = rows.Where(r => r.UserId == userId).ToList() });
        public Task<AZOAResult<IEnumerable<ActionRun>>> GetByStatusAsync(ActionRunStatus status, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IEnumerable<ActionRun>>> GetLineageAsync(Guid runId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
