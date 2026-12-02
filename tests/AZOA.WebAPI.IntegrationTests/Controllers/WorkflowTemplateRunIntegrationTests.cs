using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Services.Actions.Templates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AZOA.WebAPI.IntegrationTests.Controllers;

/// <summary>
/// Every built-in workflow template, seeded the way the node seeds it and run by an ordinary member
/// (dapp:user, not the owner) through preview, consent, start, and the saga processor.
/// Asserts the ledger and record outcomes each template promises. See Services/Actions/Templates/AGENTS.md.
/// </summary>
public class WorkflowTemplateRunIntegrationTests : IntegrationTestBase
{
    public WorkflowTemplateRunIntegrationTests(AZOATestWebApplicationFactory factory) : base(factory) { }

    protected override bool SeedsDefaultPrincipalUser => true;

    private HttpClient MemberClient()
    {
        var client = Factory.CreateAuthenticatedClient();
        client.DefaultRequestHeaders.Remove(TestAuthHandler.DappRoleHeaderName);
        client.DefaultRequestHeaders.Add(TestAuthHandler.DappRoleHeaderName, "dapp:user");
        return client;
    }

    private Task SeedTemplatesAsync() => new WorkflowTemplateSeedHostedService(
        Factory.Services.GetRequiredService<IServiceScopeFactory>(),
        Factory.Services.GetRequiredService<IConfiguration>(),
        NullLogger<WorkflowTemplateSeedHostedService>.Instance).SeedAsync(CancellationToken.None);

    /// <summary>Per template: the final run status and, per step, its final state plus a fragment its output must contain.</summary>
    public static readonly Dictionary<string, (ActionRunStatus Status, (string Step, ActionNodeState State, string? Output)[] Steps)> Expected = new()
    {
        ["invoice-and-payment"] = (ActionRunStatus.Succeeded, [("Check_balance", ActionNodeState.Succeeded, "\"outstanding\":\"7000\"")]),
        ["paid-in-full-receipt"] = (ActionRunStatus.Succeeded, [("Issue_receipt", ActionNodeState.Succeeded, null), ("Flag_unpaid", ActionNodeState.Skipped, null)]),
        ["instalment-plan"] = (ActionRunStatus.Succeeded, [("Check_balance", ActionNodeState.Succeeded, "\"outstanding\":\"0\""), ("Close_plan", ActionNodeState.Succeeded, null)]),
        ["milestone-payout"] = (ActionRunStatus.Succeeded, [("Pay_tranche_2", ActionNodeState.Succeeded, "\"outstanding\":\"30000\""), ("Pay_tranche_3", ActionNodeState.Skipped, null), ("Hold_back_tranche_3", ActionNodeState.Succeeded, null)]),
        ["revenue-split"] = (ActionRunStatus.Succeeded, [("Check_balance", ActionNodeState.Succeeded, "\"outstanding\":\"0\""), ("Fully_shared", ActionNodeState.Succeeded, null)]),
        ["escrow-confirmation"] = (ActionRunStatus.Succeeded, [("Check_balance", ActionNodeState.Succeeded, "\"outstanding\":\"0\"")]),
        ["contributor-payroll"] = (ActionRunStatus.Succeeded, [("Pay_B", ActionNodeState.Succeeded, "\"outstanding\":\"30000\""), ("Pay_C", ActionNodeState.Skipped, null), ("Hold_C_for_review", ActionNodeState.Succeeded, null)]),
        ["crowdfunding-threshold"] = (ActionRunStatus.Succeeded, [("Check_balance", ActionNodeState.Succeeded, "\"outstanding\":\"0\""), ("Mark_funded", ActionNodeState.Succeeded, null), ("Mark_returned", ActionNodeState.Skipped, null)]),
    };

    public static IEnumerable<object[]> TemplateIds() => WorkflowTemplateCatalog.All.Select(t => new object[] { t.Id });

    [Fact]
    public async Task Members_SeeSeededTemplatesAsPublicActive_AndAuthorTheirOwn()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        await SeedTemplatesAsync();
        await SeedTemplatesAsync(); // idempotent

        var member = MemberClient();
        var catalog = (await ReadResultAsync<List<ActionDefinition>>(await member.GetAsync("api/action/public")))!.Result!;
        var seeded = catalog.Where(a => a.Metadata.ContainsKey(WorkflowTemplateCatalog.MetadataTemplateId)).ToList();

        seeded.Select(a => a.Metadata[WorkflowTemplateCatalog.MetadataTemplateId]).Should().BeEquivalentTo(WorkflowTemplateCatalog.All.Select(t => t.Id));
        seeded.Should().OnlyContain(a => a.Status == ActionStatus.Active && a.IsPublic);

        var create = await member.PostAsJsonAsync("api/action", new ActionCreateModel { Name = "mine" }, JsonOptions);
        create.StatusCode.Should().Be(HttpStatusCode.OK, "every signed-in member may author; ownership, not role, gates writes");
    }

    [Fact]
    public async Task Seeding_NeverTouchesAWorkflowOwnedBySomeoneElse()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var template = WorkflowTemplateCatalog.All[0];
        var squatter = WorkflowTemplateBuilder.Build(template);
        squatter.UserId = Guid.Parse("a1111111-1111-1111-1111-111111111111");
        squatter.Name = "Someone else's workflow";
        squatter.Status = ActionStatus.Draft;
        using (var scope = Factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<AZOA.WebAPI.Interfaces.Stores.IActionStore>().UpsertActionAsync(squatter)).IsError.Should().BeFalse();

        await SeedTemplatesAsync();

        using var check = Factory.Services.CreateScope();
        var after = (await check.ServiceProvider.GetRequiredService<AZOA.WebAPI.Interfaces.Stores.IActionStore>().GetActionAsync(squatter.Id)).Result!;
        after.UserId.Should().Be(squatter.UserId);
        after.Name.Should().Be("Someone else's workflow");
        after.Status.Should().Be(ActionStatus.Draft);
    }

    [Theory]
    [MemberData(nameof(TemplateIds))]
    public async Task MemberRunsTemplate_EndToEnd_WithTheOutcomeItPromises(string templateId)
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        await SeedTemplatesAsync();
        var member = MemberClient();
        var actionId = WorkflowTemplateBuilder.StableId(templateId);

        var hash = AZOA.WebAPI.Services.Actions.ActionPublishedVersion.ComputeHash(WorkflowTemplateBuilder.Build(WorkflowTemplateCatalog.All.Single(t => t.Id == templateId)));

        var requestKey = Guid.NewGuid().ToString("N");
        HttpResponseMessage start;
        for (var attempt = 0; ; attempt++)
        {
            start = await PostWithRequestKeyAsync(member, $"api/action/{actionId}/start-workflow?acknowledgeEconomicEffects=true&expectedPublishedHash={hash}", requestKey);
            if (start.StatusCode != HttpStatusCode.TooManyRequests || attempt >= 10) break;
            await Task.Delay(3000);
        }
        start.StatusCode.Should().Be(HttpStatusCode.OK, await start.Content.ReadAsStringAsync());
        var run = (await ReadResultAsync<ActionRun>(start))!.Result!;

        var state = await DriveToEndAsync(member, run.Id, templateId);

        var expected = Expected[templateId];
        state.Status.Should().Be(expected.Status, string.Join("; ", state.NodeExecutions.Select(n => $"{n.NodeId}:{n.State}:{n.Error}")));
        foreach (var (step, nodeState, output) in expected.Steps)
        {
            var execution = state.NodeExecutions.Single(n => n.NodeId == WorkflowTemplateBuilder.StableId($"{templateId}:{step}"));
            execution.State.Should().Be(nodeState, $"{step}: {execution.Error}");
            if (output is not null) execution.Output.Should().Contain(output, step);
        }
    }

    /// <summary>Like SettleRunAsync but polls slowly (the read route is rate limited) and reports every step's state on timeout.</summary>
    private async Task<ActionExecutionState> SettleGentlyAsync(HttpClient client, Guid runId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(120);
        ActionExecutionState? last = null;
        while (DateTime.UtcNow < deadline)
        {
            using (var scope = Factory.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<AZOA.WebAPI.Sagas.ISagaProcessor>().ProcessDueStepsAsync(CancellationToken.None);
            var response = await client.GetAsync($"api/action/runs/{runId}/execution-state");
            if (response.StatusCode == HttpStatusCode.TooManyRequests) { await Task.Delay(1500); continue; }
            last = (await ReadResultAsync<ActionExecutionState>(response))!.Result!;
            if (last.Status is not (ActionRunStatus.Pending or ActionRunStatus.Running)) return last;
            await Task.Delay(400);
        }
        var steps = await (await SurrealClient.PostAsync("/sql", new StringContent("SELECT * FROM saga_steps;", System.Text.Encoding.UTF8, "text/plain"))).Content.ReadAsStringAsync();
        throw new TimeoutException($"STEPS {steps[..Math.Min(steps.Length, 6000)]} Run {runId} still {last?.Status}: " + string.Join("; ", last?.NodeExecutions.Select(n => $"{n.NodeId.ToString()[..8]}:{n.State}:{n.Error}") ?? []));
    }

    /// <summary>Plays the member: press Continue on manual waits, send the delivery signal, until the run ends.</summary>
    private async Task<ActionExecutionState> DriveToEndAsync(HttpClient member, Guid runId, string templateId)
    {
        var template = WorkflowTemplateCatalog.All.Single(t => t.Id == templateId);
        for (var turn = 0; turn < 40; turn++)
        {
            var state = await SettleGentlyAsync(member, runId);
            if (state.Status == ActionRunStatus.Suspended)
            {
                // The wait that holds the run is the manual one that succeeded while its successor has not started.
                var held = template.Steps.Where(s => s.Wait?.Mode == WorkflowWait.Manual).Select(s => s.Key).SingleOrDefault(key =>
                {
                    var wait = state.NodeExecutions.Single(n => n.NodeId == WorkflowTemplateBuilder.StableId($"{templateId}:{key}"));
                    var next = template.Edges.Single(e => e.From == key && e.Type == ActionEdgeType.Control).To;
                    return wait.State == ActionNodeState.Succeeded
                        && state.NodeExecutions.Single(n => n.NodeId == WorkflowTemplateBuilder.StableId($"{templateId}:{next}")).State == ActionNodeState.Pending;
                });
                if (held is null) { await Task.Delay(500); continue; }
                var advance = await member.PostAsJsonAsync($"api/action/runs/{runId}/advance", new { fromNodeId = WorkflowTemplateBuilder.StableId($"{templateId}:{held}") }, JsonOptions);
                advance.StatusCode.Should().Be(HttpStatusCode.OK, await advance.Content.ReadAsStringAsync());
            }
            else if (state.Status == ActionRunStatus.AwaitingSignal)
            {
                var gate = template.Steps.Single(s => s.Wait?.Mode == WorkflowWait.Signal).Wait!.GateId;
                var signal = await member.PostAsJsonAsync($"api/action/runs/{runId}/signal", new { gateId = gate }, JsonOptions);
                signal.StatusCode.Should().Be(HttpStatusCode.OK, await signal.Content.ReadAsStringAsync());
            }
            else return state;
        }
        throw new TimeoutException($"Template {templateId} did not finish in 40 turns.");
    }
}
