using System.Net;
using System.Net.Http.Headers;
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
using Xunit;

namespace AZOA.WebAPI.IntegrationTests.MemberApprovals;

/// <summary>
/// RBAC Phase 1 flows through the public seams: an assistant drives a run over the real connector, the engine gate parks member
/// steps, and the member answers on the node (session or a real enrolled authenticator). Only the clock is stepped.
/// See Services/Actions/Approvals/AGENTS.md.
/// </summary>
public sealed class MemberApprovalFlowTests : IntegrationTestBase, IDisposable
{
    private const string HolonConfig = """{"name":"Receipt","description":"Receipt","providerName":"AZOA"}""";
    private const string LoanConfig = """{"principal":"12000","currencyCode":"USD","currencyKind":"FiatCurrency","name":"Invoice 7"}""";

    private sealed class SteppedClock : TimeProvider
    {
        private TimeSpan _offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;
        public void Advance(TimeSpan by) => _offset += by;
    }

    private readonly SteppedClock _clock = new();

    /// <summary>The mail edge (the only third-party seam faked here): captures what a real provider would be handed.</summary>
    internal sealed class CapturingMail(Microsoft.AspNetCore.DataProtection.IDataProtectionProvider provider) : AZOA.WebAPI.Services.Auth.IOutboundEmailSender
    {
        public static readonly System.Collections.Concurrent.ConcurrentQueue<AZOA.WebAPI.Services.Auth.OutboundEmail> Sent = new();
        private readonly AZOA.WebAPI.Services.Auth.ProtectedStubEmailSender _inner = new(provider);
        public string Prepare(AZOA.WebAPI.Models.MemberHandoffDelivery message) => _inner.Prepare(message);
        public AZOA.WebAPI.Models.MemberHandoffDelivery Read(string protectedMessage) => _inner.Read(protectedMessage);
        public bool SendsMail => true;
        public string ProviderName => "capture";
        public Task<AZOA.WebAPI.Services.Auth.EmailDispatchResult> SendAsync(AZOA.WebAPI.Services.Auth.OutboundEmail email, CancellationToken ct)
        {
            Sent.Enqueue(email);
            return Task.FromResult(new AZOA.WebAPI.Services.Auth.EmailDispatchResult(AZOA.WebAPI.Services.Auth.EmailDispatchStatus.Sent, ProviderName, "m1"));
        }
    }
    private readonly McpConnectorHost _host;

    public MemberApprovalFlowTests(AZOATestWebApplicationFactory factory) : base(factory)
        => _host = new McpConnectorHost(factory, services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<AZOA.WebAPI.Services.Auth.IOutboundEmailSender, CapturingMail>();
        }, false, ("RateLimiting:Global:PermitLimit", "100000"), ("AZOA:DebugErrors", "true"));

    public void Dispose() => _host.Dispose();

    private async Task<Guid> MemberAsync(string role = AzoaDappRoles.Developer)
    {
        var id = await OidcFlow.SeedUserAsync(_host.Services);
        using var scope = _host.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IUserStore>().TryAssignDappRoleAsync(id, AzoaDappRoles.User, role)).IsError.Should().BeFalse();
        return id;
    }

    private static object Body(string name, params (string Kind, string Config)[] steps) => new
    {
        name,
        nodes = steps.Select((step, index) => new { name = $"Step_{index}", nodeType = step.Kind, config = step.Config, isEntry = index == 0, isTerminal = index == steps.Length - 1 }),
        edges = steps.Skip(1).Select((_, index) => new { sourceNodeId = index, targetNodeId = index + 1 }),
    };

    private static JsonElement Json(CallToolResult result)
        => JsonDocument.Parse(string.Join("", result.Content.OfType<TextContentBlock>().Select(block => block.Text))).RootElement.Clone();

    private async Task<(McpClient Client, string Access)> ConnectAsync(Guid member)
    {
        var access = (await _host.ConnectAsync(member, "mcp:read dapp:develop action:execute", grantExecute: true)).GetProperty("access_token").GetString()!;
        return (await _host.McpClientAsync(access), access);
    }

    private static async Task<(Guid ActionId, string Hash)> PublishAsync(McpClient client, object body)
    {
        var published = Json(await client.CallToolAsync("publish_workflow", new Dictionary<string, object?> { ["body"] = JsonSerializer.SerializeToElement(body), ["agreed"] = true }));
        published.GetProperty("published").GetBoolean().Should().BeTrue(published.ToString());
        return (published.GetProperty("actionId").GetGuid(), published.GetProperty("publishedVersionHash").GetString()!);
    }

    private static async Task<JsonElement> RunAsync(McpClient client, Guid actionId, string hash)
        => Json(await client.CallToolAsync("run_workflow", new Dictionary<string, object?> { ["actionId"] = actionId, ["previewHash"] = hash, ["agreed"] = true }));

    private async Task<Guid> RunToParkAsync(McpClient client, Guid member, Guid actionId, string hash)
    {
        var runId = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();
        (await SettleRunAsync(_host.Session(member), runId, _host.Services)).Status.Should().Be(ActionRunStatus.AwaitingReconciliation);
        return runId;
    }

    private async Task<JsonElement?> WaitingAsync(Guid member, Guid runId)
    {
        var waiting = (await _host.Session(member).GetFromJsonAsync<JsonElement>($"api/approvals/runs/{runId}")).GetProperty("waitingForYou");
        return waiting.GetArrayLength() == 0 ? null : waiting[0].Clone();
    }

    private Task<HttpResponseMessage> ApproveAsync(HttpClient client, Guid runId, JsonElement step, string? deviceApprovalId = null, bool alsoAllow = false)
        => client.PostAsJsonAsync($"api/approvals/runs/{runId}/steps/{step.GetProperty("executionId").GetGuid()}/approve",
            new { digest = step.GetProperty("digest").GetString(), deviceApprovalId, alsoAllowThisKind = alsoAllow });

    private async Task<Guid> WalletAsync(Guid member, string label)
    {
        using var created = await _host.Session(member).PostAsJsonAsync("api/wallet", new { chainType = "Simulated", address = $"sim{Guid.NewGuid():N}", label });
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("id").GetGuid();
    }

    private async Task<string> RowStatusAsync(string approvalId)
    {
        using var scope = _host.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IMemberApprovalStore>().GetApprovalAsync(approvalId, CancellationToken.None))!.Status;
    }

    [Fact]
    public async Task A_session_tier_step_is_listed_as_action_required_and_a_recent_login_bound_to_the_digest_completes_it()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body("Archive", ("HolonMoveSubtree", await MoveConfigAsync(member)), ("HolonCreate", HolonConfig)));
        var runId = await RunToParkAsync(client, member, actionId, hash);

        var listed = (await _host.Session(member).GetFromJsonAsync<JsonElement>("api/approvals")).EnumerateArray().Single(item => item.GetProperty("runId").GetGuid() == runId);
        listed.GetProperty("tier").GetString().Should().Be("session");
        var step = (await WaitingAsync(member, runId))!.Value;
        step.GetProperty("canPreAuthorise").GetBoolean().Should().BeTrue();

        (await _host.Session(member).PostAsJsonAsync($"api/approvals/runs/{runId}/steps/{step.GetProperty("executionId").GetGuid()}/approve",
            new { digest = new string('0', 64) })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the approval is bound to the digest the page showed");
        using var approved = await ApproveAsync(_host.Session(member), runId, step);
        approved.StatusCode.Should().Be(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());
        (await SettleRunAsync(_host.Session(member), runId, _host.Services)).Status.Should().Be(ActionRunStatus.Succeeded);
        (await RowStatusAsync(step.GetProperty("approvalId").GetString()!)).Should().Be("approved", "every decision is recorded");
    }

    [Fact]
    public async Task A_session_tier_approval_needs_a_recent_login()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body("Archive", ("HolonMoveSubtree", await MoveConfigAsync(member))));
        var runId = await RunToParkAsync(client, member, actionId, hash);
        var step = (await WaitingAsync(member, runId))!.Value;

        _clock.Advance(TimeSpan.FromMinutes(20));
        using var stale = await ApproveAsync(_host.Session(member), runId, step);
        stale.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await stale.Content.ReadAsStringAsync()).Should().Contain("FRESH_LOGIN_REQUIRED");
    }

    [Fact]
    public async Task A_custody_step_needs_a_device_signed_approval_for_exactly_its_inputs_used_once_before_it_expires()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var first = await WalletAsync(member, "Savings");
        var second = await WalletAsync(member, "Spare");
        var (deleteFirst, hashFirst) = await PublishAsync(client, Body("Tidy one", ("WalletDelete", JsonSerializer.Serialize(new { id = first }))));
        var (deleteSecond, hashSecond) = await PublishAsync(client, Body("Tidy two", ("WalletDelete", JsonSerializer.Serialize(new { id = second }))));
        var runFirst = await RunToParkAsync(client, member, deleteFirst, hashFirst);
        var runSecond = await RunToParkAsync(client, member, deleteSecond, hashSecond);
        var stepFirst = (await WaitingAsync(member, runFirst))!.Value;
        var stepSecond = (await WaitingAsync(member, runSecond))!.Value;
        stepFirst.GetProperty("tier").GetString().Should().Be("device");

        // No enrolled device: the step stays parked with the enrol message; no weaker tier is offered.
        using (var noDevice = await _host.Session(member).PostAsJsonAsync($"api/approvals/runs/{runFirst}/steps/{stepFirst.GetProperty("executionId").GetGuid()}/device-request",
                   new { digest = stepFirst.GetProperty("digest").GetString() }))
        {
            var body = await noDevice.Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("state").GetString().Should().Be("DEVICE_REQUIRED");
            body.GetProperty("message").GetString().Should().Contain("Enrol the AZOA Authenticator");
        }
        (await ApproveAsync(_host.Session(member), runFirst, stepFirst)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "a session alone is refused");
        (await WaitingAsync(member, runFirst)).Should().NotBeNull();

        var device = await MemberDevice.EnrolAsync(_host.Server, _host.Session(member));
        var requestFirst = await MemberDevice.RequestAsync(_host.Session(member), runFirst, stepFirst);
        var signed = await MemberDevice.PendingAsync(_host.Server, device, requestFirst);
        var detail = signed.GetProperty("action").GetProperty("detail");
        detail.GetProperty("runId").GetString().Should().Be(runFirst.ToString("N"));
        detail.GetProperty("frozenInputHash").GetString().Should().Be(stepFirst.GetProperty("intentHash").GetString());
        detail.GetProperty("publishedVersionHash").GetString().Should().Be(hashFirst);
        signed.GetProperty("action").GetProperty("summary").GetString().Should().StartWith("Delete empty wallet Savings");
        (await MemberDevice.SignAsync(_host.Server, device, requestFirst)).StatusCode.Should().Be(HttpStatusCode.OK);

        // A device approval for different inputs (the other wallet's step) is refused.
        (await ApproveAsync(_host.Session(member), runSecond, stepSecond, requestFirst)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // An expired device approval is refused.
        var requestSecond = await MemberDevice.RequestAsync(_host.Session(member), runSecond, stepSecond);
        (await MemberDevice.SignAsync(_host.Server, device, requestSecond)).StatusCode.Should().Be(HttpStatusCode.OK);
        _clock.Advance(TimeSpan.FromMinutes(11));
        (await ApproveAsync(_host.Session(member), runSecond, stepSecond)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _clock.Advance(-TimeSpan.FromMinutes(11));

        // The valid one completes the step, once.
        using var approved = await ApproveAsync(_host.Session(member), runFirst, stepFirst);
        approved.StatusCode.Should().Be(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());
        (await SettleRunAsync(_host.Session(member), runFirst, _host.Services)).Status.Should().Be(ActionRunStatus.Succeeded);
        (await _host.Session(member).GetAsync($"api/wallet/{first}")).IsSuccessStatusCode.Should().BeFalse();
        (await _host.Session(member).GetAsync($"api/wallet/{second}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowStatusAsync(stepFirst.GetProperty("approvalId").GetString()!)).Should().Be("approved");
    }

    /// <summary>F2 pinned: TODAY an API-key run is not gated; a member-class step executes without the member. Changing this is an owner decision.</summary>
    [Fact]
    public async Task Pinned_today_an_api_key_run_executes_member_steps_ungated()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var (actionId, _) = await PublishAsync(client, Body("Invoice", ("HolonCreate", HolonConfig), ("HolonCreate", HolonConfig)));
        using var minted = await _host.Session(member).PostAsJsonAsync("api/apikey", new { name = "backend", scopes = "action:execute" });
        var key = JsonDocument.Parse(await minted.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("key").GetString()!;
        var withKey = _host.Server.CreateClient();
        withKey.DefaultRequestHeaders.Add("X-Api-Key", key);
        var holon = await HolonAsync(member, "Old notes");
        var (deleteId, _) = await PublishAsync(client, Body("Tidy notes", ("HolonDelete", JsonSerializer.Serialize(new { id = holon }))));

        using var started = await PostWithRequestKeyAsync(withKey, $"api/action/{deleteId}/start-workflow");
        started.IsSuccessStatusCode.Should().BeTrue(await started.Content.ReadAsStringAsync());
        var runId = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("id").GetGuid();

        (await SettleRunAsync(_host.Session(member), runId, _host.Services)).Status.Should().Be(ActionRunStatus.Succeeded,
            "ActionStepPolicy.Gated is ConnectorGrant only (Services/Actions/Approvals/AGENTS.md §credential-rule)");
        (await WaitingAsync(member, runId)).Should().BeNull();
    }

    /// <summary>R1: a stop after an earlier step already ran says which step ran (never "no step ran"); the parked step does not run.</summary>
    [Fact]
    public async Task Stopping_after_a_step_already_ran_names_that_step()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var wallet = await WalletAsync(member, "Keep");
        var (actionId, hash) = await PublishAsync(client, Body("Receipt then tidy", ("HolonCreate", HolonConfig), ("WalletDelete", JsonSerializer.Serialize(new { id = wallet }))));
        var runId = await RunToParkAsync(client, member, actionId, hash);

        using var stopped = await _host.Session(member).PostAsync($"api/approvals/runs/{runId}/stop", null);

        stopped.StatusCode.Should().Be(HttpStatusCode.OK, "a step had already run, so this is not a clean 204");
        var body = await stopped.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("stepsAlreadyRan").GetBoolean().Should().BeTrue();
        body.GetProperty("message").GetString().Should().Contain("HolonCreate \"Step_0\"").And.NotContain("WalletDelete");
        (await _host.Session(member).GetAsync($"api/wallet/{wallet}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _host.Session(member).PostAsync($"api/approvals/runs/{runId}/stop", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    /// <summary>A new published version voids both the step pre-authorisation and a standing start confirmation for the old hash.</summary>
    [Fact]
    public async Task Republishing_voids_pre_authorisations_and_start_confirmations_for_the_old_hash()
    {
        var owner = await MemberAsync();
        var (client, _) = await ConnectAsync(owner);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body("Archive", ("HolonMoveSubtree", await MoveConfigAsync(owner))));
        var first = await RunToParkAsync(client, owner, actionId, hash);
        (await ApproveAsync(_host.Session(owner), first, (await WaitingAsync(owner, first))!.Value, alsoAllow: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        await SettleRunAsync(_host.Session(owner), first, _host.Services);

        // Another member always-allows the old version for their connection.
        await MakePublicAsync(actionId);
        var runner = await MemberAsync(AzoaDappRoles.User);
        var runnerAccess = (await _host.ConnectAsync(runner, "mcp:read action:execute", grantExecute: true)).GetProperty("access_token").GetString()!;
        await using var runnerClient = await _host.McpClientAsync(runnerAccess);
        var asked = await RunAsync(runnerClient, actionId, hash);
        var confirmation = asked.GetProperty("completeAt").GetString()!.Split('/')[^1];
        (await _host.Session(runner).PostAsJsonAsync($"api/approvals/start/{confirmation}/confirm", new { always = true })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // The owner publishes a new version (new published hash).
        string newHash;
        using (var scope = _host.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IActionStore>();
            var action = (await store.GetActionAsync(actionId)).Result!;
            action.PublishedVersionHash = new string('e', 64);
            (await store.UpsertActionAsync(action)).IsError.Should().BeFalse();
            newHash = action.PublishedVersionHash;
        }

        await RunToParkAsync(client, owner, actionId, newHash);
        (await RunAsync(runnerClient, actionId, newHash)).GetProperty("status").GetString().Should().Be("MEMBER_CONFIRMATION_REQUIRED");
    }

    /// <summary>A pre-authorisation belongs to one connection: reconnecting (a new grant) asks again.</summary>
    [Fact]
    public async Task A_pre_authorisation_does_not_survive_its_connection()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        var holonA = await HolonAsync(member, "A");
        var (actionId, hash) = await PublishAsync(client, Body("Tidy", ("HolonMoveSubtree", JsonSerializer.Serialize(new { holonId = holonA, newParentId = await HolonAsync(member, "Archive") }))));
        var first = await RunToParkAsync(client, member, actionId, hash);
        (await ApproveAsync(_host.Session(member), first, (await WaitingAsync(member, first))!.Value, alsoAllow: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        var grantId = (await _host.Session(member).GetFromJsonAsync<JsonElement>("connect/account/connectors"))[0].GetProperty("grantId").GetString();
        await client.DisposeAsync();
        (await _host.Session(member).DeleteAsync($"connect/account/connectors/{grantId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await _host.Session(member).GetFromJsonAsync<JsonElement>("api/approvals/preauthorisations")).GetArrayLength().Should().Be(0);
        var (again, _) = await ConnectAsync(member);
        await using var __ = again;
        await RunToParkAsync(again, member, actionId, hash);
    }

    /// <summary>A session-tier, describable, pre-authorisable member step: move a record under another.</summary>
    private async Task<string> MoveConfigAsync(Guid member)
        => JsonSerializer.Serialize(new { holonId = await HolonAsync(member, "Project"), newParentId = await HolonAsync(member, "Archive") });

    private async Task<Guid> HolonAsync(Guid member, string name)
    {
        using var scope = _host.Services.CreateScope();
        var created = await scope.ServiceProvider.GetRequiredService<AZOA.WebAPI.Interfaces.Managers.IHolonManager>()
            .CreateAsync(new AZOA.WebAPI.Models.HolonCreateModel { Name = name, Description = name, ProviderName = "AZOA" }, member);
        created.IsError.Should().BeFalse(created.Message);
        return created.Result!.Id;
    }

    [Fact]
    public async Task Rejecting_on_the_authenticator_stops_the_run_and_is_recorded()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var wallet = await WalletAsync(member, "Keep");
        var (actionId, hash) = await PublishAsync(client, Body("Tidy", ("WalletDelete", JsonSerializer.Serialize(new { id = wallet }))));
        var runId = await RunToParkAsync(client, member, actionId, hash);
        var step = (await WaitingAsync(member, runId))!.Value;
        var device = await MemberDevice.EnrolAsync(_host.Server, _host.Session(member));
        var request = await MemberDevice.RequestAsync(_host.Session(member), runId, step);

        (await MemberDevice.RejectAsync(_host.Server, device, request)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await WaitingAsync(member, runId)).Should().BeNull();
        (await RowStatusAsync(step.GetProperty("approvalId").GetString()!)).Should().Be("rejected");
        (await _host.Session(member).GetFromJsonAsync<JsonElement>($"api/approvals/runs/{runId}")).GetProperty("status").GetString().Should().Be(nameof(ActionRunStatus.Failed));
        (await _host.Session(member).GetAsync($"api/wallet/{wallet}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>The page's "Stop the run" (POST api/approvals/runs/{id}/stop) reaches the gate and the parked step never executes.</summary>
    [Fact]
    public async Task Stopping_from_the_approval_page_fails_the_run_and_the_parked_step_never_runs()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var wallet = await WalletAsync(member, "Keep");
        var (actionId, hash) = await PublishAsync(client, Body("Tidy", ("WalletDelete", JsonSerializer.Serialize(new { id = wallet }))));
        var runId = await RunToParkAsync(client, member, actionId, hash);
        var step = (await WaitingAsync(member, runId))!.Value;

        (await _host.Session(member).PostAsync($"api/approvals/runs/{runId}/stop", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await RowStatusAsync(step.GetProperty("approvalId").GetString()!)).Should().Be("rejected");
        var state = await SettleRunAsync(_host.Session(member), runId, _host.Services);
        state.Status.Should().Be(ActionRunStatus.Failed);
        state.NodeExecutions.Should().NotContain(node => node.State == ActionNodeState.Succeeded);
        (await _host.Session(member).GetAsync($"api/wallet/{wallet}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_unanswered_member_step_expires_after_two_days_and_fails_the_run()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body("Archive", ("HolonMoveSubtree", await MoveConfigAsync(member))));
        var runId = await RunToParkAsync(client, member, actionId, hash);
        var step = (await WaitingAsync(member, runId))!.Value;
        DateTimeOffset.Parse(step.GetProperty("expiresAt").GetString()!).Should().BeCloseTo(_clock.GetUtcNow().AddDays(2), TimeSpan.FromMinutes(5));

        _clock.Advance(TimeSpan.FromDays(2) + TimeSpan.FromMinutes(1));

        (await WaitingAsync(member, runId)).Should().BeNull();
        (await RowStatusAsync(step.GetProperty("approvalId").GetString()!)).Should().Be("expired");
        (await _host.Session(member).GetFromJsonAsync<JsonElement>($"api/approvals/runs/{runId}")).GetProperty("status").GetString().Should().Be(nameof(ActionRunStatus.Failed));
        (await ApproveAsync(_host.Session(member), runId, step)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Connector_tokens_api_keys_and_other_members_cannot_approve()
    {
        var member = await MemberAsync();
        var other = await MemberAsync();
        var (client, access) = await ConnectAsync(member);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body("Archive", ("HolonMoveSubtree", await MoveConfigAsync(member))));
        var runId = await RunToParkAsync(client, member, actionId, hash);
        var step = (await WaitingAsync(member, runId))!.Value;

        var asConnector = _host.Server.CreateClient();
        asConnector.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var minted = await _host.Session(member).PostAsJsonAsync("api/apikey", new { name = "script", scopes = "action:execute" });
        var key = JsonDocument.Parse(await minted.Content.ReadAsStringAsync()).RootElement.GetProperty("result").GetProperty("key").GetString()!;
        var withKey = _host.Server.CreateClient();
        withKey.DefaultRequestHeaders.Add("X-Api-Key", key);

        foreach (var caller in new[] { asConnector, withKey, _host.Session(other) })
            (await ApproveAsync(caller, runId, step)).IsSuccessStatusCode.Should().BeFalse();
        (await _host.Session(other).GetAsync($"api/approvals/runs/{runId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await WaitingAsync(member, runId)).Should().NotBeNull("still waiting for the member");
    }

    [Fact]
    public async Task A_pre_authorised_step_kind_runs_without_parking_until_withdrawn_and_custody_kinds_cannot_be_pre_authorised()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body("Archive", ("HolonMoveSubtree", await MoveConfigAsync(member)), ("HolonCreate", HolonConfig)));
        var firstRun = await RunToParkAsync(client, member, actionId, hash);
        (await ApproveAsync(_host.Session(member), firstRun, (await WaitingAsync(member, firstRun))!.Value, alsoAllow: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SettleRunAsync(_host.Session(member), firstRun, _host.Services)).Status.Should().Be(ActionRunStatus.Succeeded);

        var secondRun = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();
        (await SettleRunAsync(_host.Session(member), secondRun, _host.Services)).Status.Should().Be(ActionRunStatus.Succeeded, "HolonMoveSubtree is pre-authorised for this version and connection");
        var preauthorised = (await _host.Session(member).GetFromJsonAsync<JsonElement>("api/approvals/preauthorisations")).EnumerateArray().Single();
        preauthorised.GetProperty("stepKind").GetString().Should().Be("HolonMoveSubtree");
        preauthorised.GetProperty("versionHash").GetString().Should().Be(hash);

        (await _host.Session(member).DeleteAsync($"api/approvals/preauthorisations/{preauthorised.GetProperty("id").GetString()}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await RunToParkAsync(client, member, actionId, hash);

        // Never-list: a custody kind (and every Economic kind, cap zero in Phase 1) is refused outright and stays parked.
        var wallet = await WalletAsync(member, "Keep");
        var (deleteId, deleteHash) = await PublishAsync(client, Body("Tidy", ("WalletDelete", JsonSerializer.Serialize(new { id = wallet }))));
        var deleteRun = await RunToParkAsync(client, member, deleteId, deleteHash);
        var custody = (await WaitingAsync(member, deleteRun))!.Value;
        custody.GetProperty("canPreAuthorise").GetBoolean().Should().BeFalse();
        using var refused = await ApproveAsync(_host.Session(member), deleteRun, custody, alsoAllow: true);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("never be pre-authorised");
        (await WaitingAsync(member, deleteRun)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_grandfathered_public_workflow_stays_runnable_by_any_member_and_revoking_the_visible_grant_stops_new_runs_only()
    {
        var owner = await MemberAsync();
        var runner = await MemberAsync(AzoaDappRoles.User);
        var (client, _) = await ConnectAsync(owner);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body("Shared receipts", ("HolonCreate", HolonConfig), ("HolonCreate", HolonConfig)));
        await MakePublicAsync(actionId);
        Task<HttpResponseMessage> StartAsRunner() => PostWithRequestKeyAsync(_host.Session(runner), $"api/action/{actionId}/start-workflow?ExpectedPublishedHash={hash}&acknowledgeEconomicEffects=true");

        using var before = await StartAsRunner();
        before.IsSuccessStatusCode.Should().BeTrue(await before.Content.ReadAsStringAsync());
        var inFlight = (await before.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("id").GetGuid();

        var grant = (await _host.Session(owner).GetFromJsonAsync<JsonElement>($"api/approvals/workflows/{actionId}/run-grants")).EnumerateArray().Single();
        grant.GetProperty("subject").GetString().Should().Be(WorkflowAccessGrants.AnyMember);
        grant.GetProperty("source").GetString().Should().Be("grandfathered");
        (await _host.Session(runner).GetAsync($"api/approvals/workflows/{actionId}/run-grants")).StatusCode.Should().Be(HttpStatusCode.NotFound, "only the owner manages grants");

        using (var revoked = await _host.Session(owner).PutAsJsonAsync($"api/approvals/workflows/{actionId}/run-grants", new { subject = WorkflowAccessGrants.AnyMember, live = false }))
            revoked.StatusCode.Should().Be(HttpStatusCode.NoContent, await revoked.Content.ReadAsStringAsync());
        using (var after = await StartAsRunner())
            (await after.Content.ReadAsStringAsync()).Should().Contain("requires an invitation");
        (await SettleRunAsync(_host.Session(runner), inFlight, _host.Services)).Status.Should().Be(ActionRunStatus.Succeeded, "a run admitted before the revocation continues");

        (await _host.Session(owner).PutAsJsonAsync($"api/approvals/workflows/{actionId}/run-grants", new { subject = WorkflowAccessGrants.MemberSubject(runner), live = true }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var named = await StartAsRunner();
        named.IsSuccessStatusCode.Should().BeTrue("a named member grant lets this member run it again");
    }

    [Fact]
    public async Task The_migration_writes_visible_grants_for_published_open_workflows_and_invite_lists_and_keeps_revocations()
    {
        var owner = await MemberAsync();
        var invited = await MemberAsync(AzoaDappRoles.User);
        var stranger = await MemberAsync(AzoaDappRoles.User);
        var (client, _) = await ConnectAsync(owner);
        await using var _ = client;
        var (open, openHash) = await PublishAsync(client, Body("Open one", ("HolonCreate", HolonConfig), ("HolonCreate", HolonConfig)));
        var (invite, inviteHash) = await PublishAsync(client, Body("Invite one", ("HolonCreate", HolonConfig), ("HolonCreate", HolonConfig)));
        await MakePublicAsync(open);
        await MakePublicAsync(invite, ActionRunAccess.InviteOnly, invited);

        // Through the deploy path's own migration engine (surrealforge's MigrationRunner), never the app's lenient raw helper.
        var schemas = Path.Combine(RepoRoot(), "Persistence", "SurrealDb", "Generated", "Schemas");
        var migrations = Directory.CreateTempSubdirectory("azoa-grant-migration").FullName;
        File.Copy(Path.Combine(RepoRoot(), "Persistence", "SurrealDb", "Migrations", "20261206_090000__grandfather_workflow_run_grants.surql"),
            Path.Combine(migrations, "20261206_090000__grandfather_workflow_run_grants.surql"));

        // A fresh database with an empty action table (the CI schema job's case) applies cleanly and re-runs as a no-op.
        var empty = new SchemaJob(SurrealTestDefaults.Endpoint, TestNamespace, "empty_" + Guid.NewGuid().ToString("N")[..8]);
        foreach (var table in new[] { "action.surql", "workflow_access_grant.surql" })
            (await empty.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(schemas, table)), CancellationToken.None)).IsOk.Should().BeTrue();
        (await empty.UpAsync(migrations)).Should().Be(1);
        (await empty.UpAsync(migrations)).Should().Be(0);

        var job = new SchemaJob(SurrealTestDefaults.Endpoint, TestNamespace, "test");
        (await job.UpAsync(migrations)).Should().Be(1);

        using (var scope = _host.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IMemberApprovalStore>();
            var openRows = await store.ListGrantsAsync(open.ToString("N"), CancellationToken.None);
            openRows.Should().ContainSingle(row => row.Subject == WorkflowAccessGrants.AnyMember && row.Source == "grandfathered"
                && row.Id == WorkflowAccessGrants.GrantId(open, WorkflowAccessGrants.AnyMember) && row.RevokedAt == null);
            (await store.ListGrantsAsync(invite.ToString("N"), CancellationToken.None)).Should().ContainSingle(row =>
                row.Subject == WorkflowAccessGrants.MemberSubject(invited) && row.Source == "invite" && row.Id == WorkflowAccessGrants.GrantId(invite, WorkflowAccessGrants.MemberSubject(invited)));
        }

        // Same people as before: anyone runs the open one; only the invited member runs the invite-only one.
        (await PostWithRequestKeyAsync(_host.Session(stranger), $"api/action/{open}/start-workflow?ExpectedPublishedHash={openHash}&acknowledgeEconomicEffects=true")).IsSuccessStatusCode.Should().BeTrue();
        (await PostWithRequestKeyAsync(_host.Session(invited), $"api/action/{invite}/start-workflow?ExpectedPublishedHash={inviteHash}&acknowledgeEconomicEffects=true")).IsSuccessStatusCode.Should().BeTrue();
        (await PostWithRequestKeyAsync(_host.Session(stranger), $"api/action/{invite}/start-workflow?ExpectedPublishedHash={inviteHash}&acknowledgeEconomicEffects=true")).IsSuccessStatusCode.Should().BeFalse();

        // Re-applying never undoes an owner's revocation.
        (await _host.Session(owner).PutAsJsonAsync($"api/approvals/workflows/{open}/run-grants", new { subject = WorkflowAccessGrants.AnyMember, live = false })).EnsureSuccessStatusCode();
        (await job.UpAsync(migrations)).Should().Be(0, "the ledger makes a re-run a no-op");
        (await PostWithRequestKeyAsync(_host.Session(stranger), $"api/action/{open}/start-workflow?ExpectedPublishedHash={openHash}&acknowledgeEconomicEffects=true")).IsSuccessStatusCode.Should().BeFalse();
    }

    private async Task MakePublicAsync(Guid actionId, ActionRunAccess access = ActionRunAccess.Open, params Guid[] invited)
    {
        using var scope = _host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IActionStore>();
        var action = (await store.GetActionAsync(actionId)).Result!;
        action.IsPublic = true;
        action.RunAccess = access;
        action.InvitedUserIds = [.. invited];
        (await store.UpsertActionAsync(action)).IsError.Should().BeFalse();
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AZOA.WebAPI.csproj"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
