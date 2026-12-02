using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.DeveloperAccess;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Admin;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace AZOA.WebAPI.IntegrationTests.Controllers;

/// <summary>
/// Citizen-developer flows through the real host, auth and SurrealDB: any member authors and publishes their own
/// workflows, and self-serves developer access to API keys. See Managers/AGENTS.md §member-authoring and
/// Services/DeveloperAccess/AGENTS.md.
/// </summary>
public class CitizenDeveloperFlowTests : IntegrationTestBase
{
    private readonly AZOATestWebApplicationFactory _factory;

    public CitizenDeveloperFlowTests(AZOATestWebApplicationFactory factory) : base(factory) => _factory = factory;

    private WebApplicationFactory<Program> Host(params (string Key, string Value)[] settings)
        => _factory.WithWebHostBuilder(host =>
        {
            foreach (var (key, value) in settings)
                host.UseSetting(key, value);
        });

    private static HttpClient MemberOn(WebApplicationFactory<Program> host, Guid userId)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, userId.ToString());
        client.DefaultRequestHeaders.Add(TestAuthHandler.DappRoleHeaderName, AzoaDappRoles.User);
        return client;
    }

    private static HttpClient OperatorOn(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.OperatorHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, NodeOperatorIdentity.UserId.ToString());
        return client;
    }

    private static HttpClient KeyOn(WebApplicationFactory<Program> host, string rawKey)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", rawKey);
        return client;
    }

    /// <summary>A minimal valid Tier-1 workflow (no wallet, no operator-registered resource).</summary>
    private static ActionCreateModel Workflow(string name, bool isPublic = false) => new()
    {
        Name = name,
        Description = "citizen-developer flow",
        IsPublic = isPublic,
        Nodes =
        [
            new ActionNodeCreateModel { Name = "Gate", NodeType = ActionNodeType.HolonGet, Config = JsonSerializer.Serialize(new { Id = Guid.NewGuid() }), IsEntry = true },
            new ActionNodeCreateModel { Name = "Finish", NodeType = ActionNodeType.Emit, Config = JsonSerializer.Serialize(new { payload = new { done = true } }), IsTerminal = true },
        ],
        Edges = [new ActionEdgeCreateModel { SourceNodeId = 0, TargetNodeId = 1, EdgeType = ActionEdgeType.Control }],
    };

    private async Task<ActionDefinition> CreateAsync(HttpClient client, string name, bool isPublic = false)
    {
        var response = await client.PostAsJsonAsync("api/action", Workflow(name, isPublic), JsonOptions);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await ReadResultAsync<ActionDefinition>(response))!.Result!;
    }

    private async Task<ActionDefinition> PublishAsync(HttpClient client, Guid actionId)
    {
        var response = await client.PostAsync($"api/action/{actionId}/publish", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await ReadResultAsync<ActionDefinition>(response))!.Result!;
    }

    private async Task<List<ActionDefinition>> PublicListAsync(HttpClient client)
        => (await ReadResultAsync<List<ActionDefinition>>(await client.GetAsync("api/action/public")))!.Result!;

    private async Task<DeveloperAccessStatusView> StatusAsync(HttpClient client)
        => (await ReadResultAsync<DeveloperAccessStatusView>(await client.GetAsync("api/developer-access")))!.Result!;

    private static Task<HttpResponseMessage> RequestAccessAsync(HttpClient client, string purpose = "A rota app for our co-op")
        => client.PostAsJsonAsync("api/developer-access/requests", new DeveloperAccessRequestBody { Purpose = purpose });

    private static Task<HttpResponseMessage> DecideAsync(HttpClient op, Guid memberId, bool approve, string? reason = null)
        => op.PostAsJsonAsync($"api/operator/developer-access/{memberId}/decision", new DeveloperAccessDecisionBody { Approve = approve, Reason = reason });

    private async Task<string> CreateKeyAsync(HttpClient member, string scopes)
    {
        var response = await member.PostAsJsonAsync("api/apikey", new CreateApiKeyRequest { Name = "citizen-key", Scopes = scopes }, JsonOptions);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await ReadResultAsync<CreateApiKeyResponse>(response))!.Result!.Key;
    }

    private async Task<string> PreviewHashAsync(HttpClient client, Guid actionId)
    {
        var response = await client.GetAsync($"api/action/{actionId}/preview");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await ReadResultAsync<ActionEconomicManifest>(response))!.Result!.PublishedVersionHash!;
    }

    private static Task<HttpResponseMessage> StartAsync(HttpClient client, Guid actionId, string? hash, bool acknowledge = false)
        => PostWithRequestKeyAsync(client,
            $"api/action/{actionId}/start-workflow?acknowledgeEconomicEffects={acknowledge.ToString().ToLowerInvariant()}" + (hash is null ? "" : $"&expectedPublishedHash={hash}"));

    private async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<AZOAResult<object>>(JsonOptions))?.Code;

    // ── Authoring ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Member_publishes_a_workflow_and_another_member_sees_it_labelled_and_runs_it()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var author = await SeedUserAsync();
        var runner = await SeedUserAsync();
        using var authorClient = MemberOn(_factory, author.Id);
        using var runnerClient = MemberOn(_factory, runner.Id);

        var created = await CreateAsync(authorClient, "Community roster", isPublic: true);
        var published = await PublishAsync(authorClient, created.Id);
        published.Status.Should().Be(ActionStatus.Active, "a test posture publishes a member's workflow at once");

        var listed = (await PublicListAsync(runnerClient)).Single(a => a.Id == created.Id);
        listed.Metadata[CommunityMetadataKeys.Label].Should().Be("Community");
        listed.Metadata[CommunityMetadataKeys.Author].Should().Be(author.Username);

        var reviewed = await PreviewHashAsync(runnerClient, created.Id);
        var run = await PostWithRequestKeyAsync(runnerClient, $"api/action/{created.Id}/execute?expectedPublishedHash={reviewed}");
        run.StatusCode.Should().Be(HttpStatusCode.OK, await run.Content.ReadAsStringAsync());
        var started = (await ReadResultAsync<ActionRun>(run))!.Result!;
        started.UserId.Should().Be(runner.Id, "a non-owner runs a published workflow under their own identity");
    }

    [Fact]
    public async Task A_member_cannot_read_edit_publish_or_delete_another_members_draft()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var owner = await SeedUserAsync();
        var intruder = await SeedUserAsync();
        using var ownerClient = MemberOn(_factory, owner.Id);
        using var intruderClient = MemberOn(_factory, intruder.Id);
        // IsPublic with Draft status is the leak case: a public draft is still private.
        var draft = await CreateAsync(ownerClient, "Owner draft", isPublic: true);

        (await intruderClient.GetAsync($"api/action/{draft.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await intruderClient.PutAsJsonAsync($"api/action/{draft.Id}", new ActionUpdateModel { Name = "hijacked" }, JsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await intruderClient.PostAsync($"api/action/{draft.Id}/validate", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await intruderClient.PostAsync($"api/action/{draft.Id}/publish", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await intruderClient.GetAsync($"api/action/{draft.Id}/nodes")).StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await intruderClient.DeleteAsync($"api/action/{draft.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await intruderClient.GetAsync($"api/action/user/{owner.Id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var intact = (await ReadResultAsync<ActionDefinition>(await ownerClient.GetAsync($"api/action/{draft.Id}")))!.Result!;
        intact.Name.Should().Be("Owner draft");
    }

    [Fact]
    public async Task Outside_a_test_posture_publish_waits_for_the_operator_and_takedown_bars_republish()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var author = await SeedUserAsync();
        var reader = await SeedUserAsync();
        var armed = Host(("Blockchain:Bridge:RealValueEnabled", "true"));
        using var authorClient = MemberOn(armed, author.Id);
        using var readerClient = MemberOn(armed, reader.Id);
        using var operatorClient = OperatorOn(armed);

        var created = await CreateAsync(authorClient, "Needs approval", isPublic: true);
        var staged = await PublishAsync(authorClient, created.Id);
        staged.Status.Should().Be(ActionStatus.Draft);
        staged.Metadata[PublishApprovalMetadataKeys.Status].Should().Be(ActionPublishApprovalStatuses.PendingApproval);
        (await PublicListAsync(readerClient)).Should().NotContain(a => a.Id == created.Id);

        var approve = await operatorClient.PostAsJsonAsync(
            $"api/operator/action-recovery/publish-approvals/{created.Id}/decision", new ActionPublishApprovalDecisionRequest { Approve = true });
        approve.StatusCode.Should().Be(HttpStatusCode.OK, await approve.Content.ReadAsStringAsync());
        (await PublicListAsync(readerClient)).Should().Contain(a => a.Id == created.Id);

        var takedown = await operatorClient.PostAsJsonAsync(
            $"api/operator/action-recovery/publish-approvals/{created.Id}/takedown", new ActionTakedownRequest { Reason = "misleading description" });
        takedown.StatusCode.Should().Be(HttpStatusCode.OK, await takedown.Content.ReadAsStringAsync());
        (await PublicListAsync(readerClient)).Should().NotContain(a => a.Id == created.Id);

        var republish = await authorClient.PostAsync($"api/action/{created.Id}/publish", null);
        republish.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await republish.Content.ReadAsStringAsync()).Should().Contain("taken down");
    }

    [Fact]
    public async Task Member_limits_cap_how_many_workflows_and_publishes_a_member_makes()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var member = await SeedUserAsync();
        using var client = MemberOn(Host(("ActionDefinition:MaxWorkflowsPerMember", "3"), ("ActionDefinition:MaxPublishesPerMemberPerDay", "1")), member.Id);

        var first = await CreateAsync(client, "one");
        var second = await CreateAsync(client, "two");
        await CreateAsync(client, "three");
        var fourth = await client.PostAsJsonAsync("api/action", Workflow("four"), JsonOptions);
        fourth.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await fourth.Content.ReadAsStringAsync()).Should().Contain("up to 3 workflows");

        (await PublishAsync(client, first.Id)).Status.Should().Be(ActionStatus.Active);
        var overAllowance = await client.PostAsync($"api/action/{second.Id}/publish", null);
        overAllowance.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await overAllowance.Content.ReadAsStringAsync()).Should().Contain("a day");
    }

    // ── Developer access ───────────────────────────────────────────────────────

    [Fact]
    public async Task Auto_approved_in_a_test_posture_the_member_creates_a_key_and_calls_the_api_with_it()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var member = await SeedUserAsync();
        var host = Host(("DeveloperAccess:AutoApprove", "true"));
        using var client = MemberOn(host, member.Id);

        (await StatusAsync(client)).CanCreateKeys.Should().BeFalse();
        var early = await client.PostAsJsonAsync("api/apikey", new CreateApiKeyRequest { Name = "early", Scopes = AzoaScopes.DappDevelop }, JsonOptions);
        early.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await early.Content.ReadAsStringAsync()).Should().Contain(DeveloperAccessCodes.Required);

        var request = await RequestAccessAsync(client);
        request.StatusCode.Should().Be(HttpStatusCode.OK, await request.Content.ReadAsStringAsync());
        var status = await StatusAsync(client);
        status.CanCreateKeys.Should().BeTrue();
        status.Request!.Status.Should().Be(DeveloperAccessStatuses.Approved);

        var rawKey = await CreateKeyAsync(client, AzoaScopes.DappDevelop);
        using var keyClient = KeyOn(host, rawKey);
        var authored = await keyClient.PostAsJsonAsync("api/action", Workflow("made with a key"), JsonOptions);
        authored.StatusCode.Should().Be(HttpStatusCode.OK, await authored.Content.ReadAsStringAsync());

        var listing = await (await client.GetAsync("api/apikey")).Content.ReadAsStringAsync();
        listing.Should().NotContain(rawKey, "the key secret is shown once, at creation");
    }

    [Fact]
    public async Task Without_auto_approve_the_request_queues_and_an_operator_approval_grants_keys_and_nothing_wider()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var member = await SeedUserAsync();
        var host = Host();
        using var client = MemberOn(host, member.Id);
        using var operatorClient = OperatorOn(host);

        (await RequestAccessAsync(client, "")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RequestAccessAsync(client)).StatusCode.Should().Be(HttpStatusCode.OK);
        var waiting = await StatusAsync(client);
        waiting.CanCreateKeys.Should().BeFalse();
        waiting.Request!.Status.Should().Be(DeveloperAccessStatuses.Pending);
        (await RequestAccessAsync(client)).StatusCode.Should().Be(HttpStatusCode.Conflict, "one open request per member");

        var queue = (await ReadResultAsync<List<DeveloperAccessQueueItem>>(await operatorClient.GetAsync("api/operator/developer-access?status=pending")))!.Result!;
        queue.Should().Contain(item => item.UserId == member.Id && item.Purpose == "A rota app for our co-op");

        (await DecideAsync(operatorClient, member.Id, approve: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StatusAsync(client)).CanCreateKeys.Should().BeTrue();

        var rawKey = await CreateKeyAsync(client, AzoaScopes.DappDevelop);
        using var keyClient = KeyOn(host, rawKey);
        (await keyClient.PostAsJsonAsync("api/action", Workflow("keyed"), JsonOptions)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Approval reaches the developer role only: no operator authority through the session or the key.
        (await client.GetAsync("api/operator/developer-access")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await keyClient.GetAsync("api/operator/developer-access")).IsSuccessStatusCode.Should().BeFalse();
    }

    [Fact]
    public async Task A_declined_member_cannot_create_keys_sees_the_reason_and_may_ask_again_after_the_cooldown()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var member = await SeedUserAsync();
        var host = Host();
        using var client = MemberOn(host, member.Id);
        using var operatorClient = OperatorOn(host);

        (await RequestAccessAsync(client)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await DecideAsync(operatorClient, member.Id, approve: false)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "a decline needs a reason");
        (await DecideAsync(operatorClient, member.Id, approve: false, reason: "Please describe the integration")).StatusCode.Should().Be(HttpStatusCode.OK);

        var declined = await StatusAsync(client);
        declined.CanCreateKeys.Should().BeFalse();
        declined.Request!.Status.Should().Be(DeveloperAccessStatuses.Declined);
        declined.Request.DecisionReason.Should().Be("Please describe the integration");
        declined.Request.RetryAfter.Should().NotBeNull();
        (await RequestAccessAsync(client)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "inside the cooldown");
        (await client.PostAsJsonAsync("api/apikey", new CreateApiKeyRequest { Name = "nope", Scopes = AzoaScopes.WalletManage }, JsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var afterCooldown = MemberOn(Host(("DeveloperAccess:DeclineCooldownHours", "0")), member.Id);
        (await RequestAccessAsync(afterCooldown, "Now with a clearer description")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StatusAsync(afterCooldown)).Request!.Status.Should().Be(DeveloperAccessStatuses.Pending);
    }

    // ── Revision-bound runs, account effects, caps, edits after approval ───────

    [Fact]
    public async Task A_runner_starts_only_the_revision_they_reviewed()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var author = await SeedUserAsync();
        var runner = await SeedUserAsync();
        using var authorClient = MemberOn(_factory, author.Id);
        using var runnerClient = MemberOn(_factory, runner.Id);
        var created = await CreateAsync(authorClient, "Benign at review time", isPublic: true);
        await PublishAsync(authorClient, created.Id);
        var reviewed = await PreviewHashAsync(runnerClient, created.Id);

        // The author swaps the graph after the preview: unpublish, change a step, publish again at once.
        (await authorClient.PostAsync($"api/action/{created.Id}/unpublish", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var nodes = (await ReadResultAsync<List<ActionNode>>(await authorClient.GetAsync($"api/action/{created.Id}/nodes")))!.Result!;
        var finish = nodes.Single(node => node.Name == "Finish");
        (await authorClient.PutAsJsonAsync($"api/action/{created.Id}/nodes/{finish.Id}",
            new ActionNodeUpdateModel { Config = JsonSerializer.Serialize(new { payload = new { done = "changed" } }) }, JsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await PublishAsync(authorClient, created.Id);

        var stale = await StartAsync(runnerClient, created.Id, reviewed);
        stale.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(stale)).Should().Be(ActionRunCodes.WorkflowChanged);

        var blind = await StartAsync(runnerClient, created.Id, hash: null);
        blind.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(blind)).Should().Be(ActionRunCodes.ReviewRequired);

        (await StartAsync(runnerClient, created.Id, await PreviewHashAsync(runnerClient, created.Id))).StatusCode
            .Should().Be(HttpStatusCode.OK, "reviewing the new revision lets the run start");
        (await StartAsync(authorClient, created.Id, hash: null)).StatusCode.Should().Be(HttpStatusCode.OK, "the owner is unaffected");
    }

    [Fact]
    public async Task A_workflow_that_changes_the_runners_account_is_disclosed_and_needs_the_acknowledgement()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var developer = await SeedUserAsync();
        await _factory.GrantStoredRoleAsync(developer.Id, AzoaDappRoles.Developer);
        var runner = await SeedUserAsync();
        using var developerClient = MemberOn(_factory, developer.Id);
        using var runnerClient = MemberOn(_factory, runner.Id);
        var model = Workflow("Tidy records", isPublic: true);
        model.Nodes[0] = new ActionNodeCreateModel { Name = "Remove", NodeType = ActionNodeType.HolonDelete, Config = JsonSerializer.Serialize(new { Id = Guid.NewGuid() }), IsEntry = true };
        var created = await developerClient.PostAsJsonAsync("api/action", model, JsonOptions);
        var action = (await ReadResultAsync<ActionDefinition>(created))!.Result!;
        (await PublishAsync(developerClient, action.Id)).Status.Should().Be(ActionStatus.Active, "a developer keeps the power; the runner is told instead");

        var manifest = (await ReadResultAsync<ActionEconomicManifest>(await runnerClient.GetAsync($"api/action/{action.Id}/preview")))!.Result!;
        manifest.HasAccountEffects.Should().BeTrue();
        manifest.AccountEffectsSummary.Should().Contain("delete 1 record");

        var withoutAck = await StartAsync(runnerClient, action.Id, manifest.PublishedVersionHash);
        withoutAck.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await withoutAck.Content.ReadAsStringAsync()).Should().Contain("delete 1 record");
        (await StartAsync(runnerClient, action.Id, manifest.PublishedVersionHash, acknowledge: true)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_member_cannot_publish_a_shared_workflow_that_deletes_things_it_did_not_create()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var member = await SeedUserAsync();
        using var client = MemberOn(_factory, member.Id);
        var model = Workflow("Wallet cleaner", isPublic: true);
        model.Nodes[0] = new ActionNodeCreateModel { Name = "Drop", NodeType = ActionNodeType.WalletDelete, Config = JsonSerializer.Serialize(new { Id = Guid.NewGuid() }), IsEntry = true };
        var created = (await ReadResultAsync<ActionDefinition>(await client.PostAsJsonAsync("api/action", model, JsonOptions)))!.Result!;

        var publish = await client.PostAsync($"api/action/{created.Id}/publish", null);

        publish.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(publish)).Should().Be(ActionRunCodes.SharedChangesExisting);
        (await publish.Content.ReadAsStringAsync()).Should().Contain("Shared workflows can create records but cannot change or delete existing ones yet.");
    }

    [Fact]
    public async Task A_shared_update_bound_to_an_earlier_creator_is_refused_but_the_same_workflow_kept_private_publishes()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var member = await SeedUserAsync();
        using var client = MemberOn(_factory, member.Id);
        ActionCreateModel Bound(bool isPublic) => new()
        {
            Name = "Make then update", IsPublic = isPublic,
            Nodes =
            [
                new ActionNodeCreateModel { Name = "Make", NodeType = ActionNodeType.HolonCreate, Config = JsonSerializer.Serialize(new { Name = "r", Description = "d", ProviderName = "SurrealDb" }), IsEntry = true },
                new ActionNodeCreateModel { Name = "Change", NodeType = ActionNodeType.HolonUpdate, Config = "{\"HolonId\":{\"$from\":\"upstream.Make.result.id\"},\"Model\":{}}", IsTerminal = true },
            ],
            Edges = [new ActionEdgeCreateModel { SourceNodeId = 0, TargetNodeId = 1, EdgeType = ActionEdgeType.Control }],
        };
        var shared = (await ReadResultAsync<ActionDefinition>(await client.PostAsJsonAsync("api/action", Bound(true), JsonOptions)))!.Result!;
        var priv = (await ReadResultAsync<ActionDefinition>(await client.PostAsJsonAsync("api/action", Bound(false), JsonOptions)))!.Result!;

        var refused = await client.PostAsync($"api/action/{shared.Id}/publish", null);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
        (await ErrorCodeAsync(refused)).Should().Be(ActionRunCodes.SharedChangesExisting, await refused.Content.ReadAsStringAsync());

        (await PublishAsync(client, priv.Id)).Status.Should().Be(ActionStatus.Active, "a private workflow is run only by its author");
    }

    [Fact]
    public async Task Two_step_names_that_differ_only_by_case_are_refused_at_publish()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var member = await SeedUserAsync();
        using var client = MemberOn(_factory, member.Id);
        var model = Workflow("Case twins");
        model.Nodes[1].Name = "gate";
        var created = (await ReadResultAsync<ActionDefinition>(await client.PostAsJsonAsync("api/action", model, JsonOptions)))!.Result!;

        var publish = await client.PostAsync($"api/action/{created.Id}/publish", null);

        publish.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await publish.Content.ReadAsStringAsync()).Should().Contain("Duplicate node name");
    }

    [Fact]
    public async Task Deleting_and_recreating_does_not_reset_the_publish_allowance_and_parallel_publishes_stay_within_it()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var member = await SeedUserAsync();
        using var client = MemberOn(Host(("ActionDefinition:MaxPublishesPerMemberPerDay", "3"), ("ActionDefinition:MaxWorkflowsPerMember", "8")), member.Id);

        var first = await CreateAsync(client, "first");
        await PublishAsync(client, first.Id);
        (await client.DeleteAsync($"api/action/{first.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var ids = new List<Guid>();
        for (var index = 0; index < 6; index++)
            ids.Add((await CreateAsync(client, $"racer {index}")).Id);
        var responses = await Task.WhenAll(ids.Select(id => client.PostAsync($"api/action/{id}/publish", null)));

        responses.Count(response => response.StatusCode == HttpStatusCode.OK).Should().Be(2,
            "one slot went to the deleted workflow, so only two of the six parallel publishes fit in the allowance of three");
    }

    [Fact]
    public async Task The_workflow_cap_counts_live_workflows_and_gives_a_slot_back_on_delete()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var member = await SeedUserAsync();
        using var client = MemberOn(Host(("ActionDefinition:MaxWorkflowsPerMember", "2")), member.Id);

        var one = await CreateAsync(client, "one");
        await CreateAsync(client, "two");
        (await client.PostAsJsonAsync("api/action", Workflow("three"), JsonOptions)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.DeleteAsync($"api/action/{one.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        await CreateAsync(client, "three, after making room");
    }

    [Fact]
    public async Task Members_keep_blueprints_and_step_presets_private_and_capped_while_developers_may_share()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var member = await SeedUserAsync();
        var developer = await SeedUserAsync();
        await _factory.GrantStoredRoleAsync(developer.Id, AzoaDappRoles.Developer);
        var host = Host(("ActionDefinition:MaxTemplatesPerMember", "1"));
        using var memberClient = MemberOn(host, member.Id);
        using var developerClient = MemberOn(host, developer.Id);

        var publicBlueprint = await memberClient.PostAsJsonAsync("api/action/templates", new ActionTemplateCreateModel { Name = "shared", IsPublic = true }, JsonOptions);
        publicBlueprint.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(publicBlueprint)).Should().Be(ActionRunCodes.TemplatePublicNeedsDeveloper);
        var publicPreset = await memberClient.PostAsJsonAsync("api/action/node-templates",
            new ActionNodeTemplateCreateModel { Name = "shared preset", NodeType = ActionNodeType.Emit, IsPublic = true }, JsonOptions);
        publicPreset.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await memberClient.PostAsJsonAsync("api/action/templates", new ActionTemplateCreateModel { Name = "mine" }, JsonOptions)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await memberClient.PostAsJsonAsync("api/action/templates", new ActionTemplateCreateModel { Name = "one too many" }, JsonOptions)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await developerClient.PostAsJsonAsync("api/action/templates", new ActionTemplateCreateModel { Name = "dev shared", IsPublic = true }, JsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_published_or_pending_workflow_cannot_be_edited_until_it_is_taken_back()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var author = await SeedUserAsync();
        var armed = Host(("Blockchain:Bridge:RealValueEnabled", "true"));
        using var client = MemberOn(armed, author.Id);
        var created = await CreateAsync(client, "As reviewed");
        var staged = await PublishAsync(client, created.Id);
        staged.Metadata[PublishApprovalMetadataKeys.Status].Should().Be(ActionPublishApprovalStatuses.PendingApproval);

        var rename = await client.PutAsJsonAsync($"api/action/{created.Id}", new ActionUpdateModel { Name = "Bait and switch", IsPublic = true }, JsonOptions);
        rename.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a request awaiting approval describes this exact workflow");
        var nodes = (await ReadResultAsync<List<ActionNode>>(await client.GetAsync($"api/action/{created.Id}/nodes")))!.Result!;
        (await client.PutAsJsonAsync($"api/action/{created.Id}/nodes/{nodes[0].Id}", new ActionNodeUpdateModel { Name = "Sneaky" }, JsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await client.PostAsync($"api/action/{created.Id}/unpublish", null)).StatusCode.Should().Be(HttpStatusCode.OK, "unpublish withdraws a pending request");
        (await client.PutAsJsonAsync($"api/action/{created.Id}", new ActionUpdateModel { Name = "Now editable" }, JsonOptions)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var testPostureClient = MemberOn(_factory, author.Id);
        var active = await CreateAsync(testPostureClient, "Live");
        await PublishAsync(testPostureClient, active.Id);
        (await testPostureClient.PutAsJsonAsync($"api/action/{active.Id}", new ActionUpdateModel { Description = "changed after publish" }, JsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
