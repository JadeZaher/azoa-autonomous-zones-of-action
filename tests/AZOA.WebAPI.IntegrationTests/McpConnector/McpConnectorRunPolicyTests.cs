using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.IntegrationTests.Oidc;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Oidc;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SurrealForge.Client;
using SurrealForge.Client.Query;
using Xunit;

namespace AZOA.WebAPI.IntegrationTests.McpConnector;

/// <summary>
/// Review fixes, driven through the connector the way an assistant drives it: the member-completion guardrail (auto vs member
/// steps), another publisher's workflow needing the member's one-time yes for that exact version, revocation stopping a run,
/// code replay ending its grant, entitlements re-evaluated on every call, and the per-grant refresh budget.
/// See Services/McpConnector/AGENTS.md §run-policy.
/// </summary>
public sealed class McpConnectorRunPolicyTests : IntegrationTestBase, IDisposable
{
    private static readonly string HolonConfig = """{"name":"Receipt","description":"Receipt","providerName":"AZOA"}""";
    private static readonly string LoanConfig = """{"principal":"12000","currencyCode":"USD","currencyKind":"FiatCurrency","name":"Invoice 7"}""";
    private readonly McpConnectorHost _host;

    public McpConnectorRunPolicyTests(AZOATestWebApplicationFactory factory) : base(factory) => _host = new McpConnectorHost(factory);

    public void Dispose() => _host.Dispose();

    private async Task<Guid> MemberAsync(string role = AzoaDappRoles.Developer)
    {
        var id = await OidcFlow.SeedUserAsync(_host.Services);
        using var scope = _host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserStore>();
        (await users.TryAssignDappRoleAsync(id, AzoaDappRoles.User, role)).IsError.Should().BeFalse();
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

    private async Task<(Guid ActionId, string Hash)> PublishAsync(McpClient client, object body)
    {
        var published = Json(await client.CallToolAsync("publish_workflow", new Dictionary<string, object?> { ["body"] = JsonSerializer.SerializeToElement(body), ["agreed"] = true }));
        published.GetProperty("published").GetBoolean().Should().BeTrue(published.ToString());
        return (published.GetProperty("actionId").GetGuid(), published.GetProperty("publishedVersionHash").GetString()!);
    }

    private static async Task<JsonElement> RunAsync(McpClient client, Guid actionId, string hash)
        => Json(await client.CallToolAsync("run_workflow", new Dictionary<string, object?> { ["actionId"] = actionId, ["previewHash"] = hash, ["agreed"] = true }));

    private async Task<McpClient> ConnectAsync(Guid member)
        => await _host.McpClientAsync((await _host.ConnectAsync(member, "mcp:read dapp:develop action:execute", grantExecute: true)).GetProperty("access_token").GetString()!);

    [Fact]
    public async Task An_owned_workflow_of_auto_steps_runs_to_completion_through_the_connector()
    {
        var member = await MemberAsync();
        await using var client = await ConnectAsync(member);
        var (actionId, hash) = await PublishAsync(client, Body("Receipts", ("HolonCreate", HolonConfig), ("HolonCreate", HolonConfig)));

        var run = await RunAsync(client, actionId, hash);
        var runId = run.GetProperty("run").GetProperty("runId").GetGuid();
        var state = await SettleRunAsync(_host.Session(member), runId, _host.Services);

        state.Status.Should().Be(ActionRunStatus.Succeeded);
        Json(await client.CallToolAsync("read_run", new Dictionary<string, object?> { ["runId"] = runId })).GetProperty("waitingForMember").GetArrayLength().Should().Be(0);
    }

    private static async Task<JsonElement> ApprovalViewAsync(HttpClient session, Guid runId)
        => (await session.GetFromJsonAsync<JsonElement>($"api/approvals/runs/{runId}")).GetProperty("waitingForYou")[0];

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, Guid runId, JsonElement step, string? digest = null)
        => client.PostAsJsonAsync($"api/approvals/runs/{runId}/steps/{step.GetProperty("executionId").GetGuid()}/approve",
            new { digest = digest ?? step.GetProperty("digest").GetString() });

    /// <summary>Custody steps (D2): enrol the member's authenticator, ask it, sign, then approve with that device approval.</summary>
    private async Task<HttpResponseMessage> DeviceApproveAsync(Guid member, Guid runId, JsonElement step)
    {
        var device = await MemberApprovals.MemberDevice.EnrolAsync(_host.Server, _host.Session(member));
        var requestId = await MemberApprovals.MemberDevice.RequestAsync(_host.Session(member), runId, step);
        (await MemberApprovals.MemberDevice.SignAsync(_host.Server, device, requestId)).StatusCode.Should().Be(HttpStatusCode.OK);
        return await ApproveAsync(_host.Session(member), runId, step);
    }

    private async Task<Guid> WalletAsync(Guid member, string label)
    {
        using var created = await _host.Session(member).PostAsJsonAsync("api/wallet",
            new { chainType = "Simulated", address = $"sim{Guid.NewGuid():N}", label });
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task A_wallet_delete_parks_with_the_wallet_intact_until_the_member_approves_exactly_what_was_shown()
    {
        var member = await MemberAsync();
        var access = (await _host.ConnectAsync(member, "mcp:read dapp:develop action:execute", grantExecute: true)).GetProperty("access_token").GetString()!;
        await using var client = await _host.McpClientAsync(access);
        var walletId = await WalletAsync(member, "Savings");
        var (actionId, hash) = await PublishAsync(client, Body("Tidy up", ("WalletDelete", JsonSerializer.Serialize(new { id = walletId })), ("HolonCreate", HolonConfig)));

        var runId = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();
        (await SettleRunAsync(_host.Session(member), runId, _host.Services)).Status.Should().Be(ActionRunStatus.AwaitingReconciliation);
        (await _host.Session(member).GetAsync($"api/wallet/{walletId}")).StatusCode.Should().Be(HttpStatusCode.OK, "the wallet is intact while the step waits");

        var waiting = Json(await client.CallToolAsync("read_run", new Dictionary<string, object?> { ["runId"] = runId })).GetProperty("waitingForMember").EnumerateArray().Single();
        waiting.GetProperty("reason").GetString().Should().Be("MEMBER_ACTION_REQUIRED");
        waiting.GetProperty("completeAt").GetString().Should().Be($"{McpConnectorHost.FrontendBaseUrl}/approvals/runs/{runId}");
        (await client.ListToolsAsync()).Select(tool => tool.Name).Should().NotContain(name => name.Contains("complete") || name.Contains("approve") || name.Contains("continue"));

        var step = await ApprovalViewAsync(_host.Session(member), runId);
        step.GetProperty("title").GetString().Should().StartWith("Delete empty wallet Savings");
        step.GetProperty("facts").EnumerateArray().Select(f => f.GetProperty("value").GetString()).Should().Contain(value => value!.StartsWith("sim"));

        // The connector token cannot approve, and neither can a stale digest.
        var asConnector = _host.Server.CreateClient();
        asConnector.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        (await ApproveAsync(asConnector, runId, step)).IsSuccessStatusCode.Should().BeFalse();
        (await ApproveAsync(_host.Session(member), runId, step, digest: new string('0', 64))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _host.Session(member).GetAsync($"api/wallet/{walletId}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // D2: deleting a wallet is custody, so the session alone is refused; the member approves on their authenticator.
        (await ApproveAsync(_host.Session(member), runId, step)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var approved = await DeviceApproveAsync(member, runId, step);
        approved.StatusCode.Should().Be(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());
        (await SettleRunAsync(_host.Session(member), runId, _host.Services)).Status.Should().Be(ActionRunStatus.Succeeded);
        (await _host.Session(member).GetAsync($"api/wallet/{walletId}")).IsSuccessStatusCode.Should().BeFalse("the member approved the delete");
    }

    [Fact]
    public async Task Stopping_a_run_parked_for_the_member_ends_it_without_running_the_step_and_only_the_owners_own_login_can_stop_it()
    {
        var member = await MemberAsync();
        var stranger = await MemberAsync();
        var access = (await _host.ConnectAsync(member, "mcp:read dapp:develop action:execute", grantExecute: true)).GetProperty("access_token").GetString()!;
        await using var client = await _host.McpClientAsync(access);
        var walletId = await WalletAsync(member, "Savings");
        var (actionId, hash) = await PublishAsync(client, Body("Tidy up", ("WalletDelete", JsonSerializer.Serialize(new { id = walletId })), ("HolonCreate", HolonConfig)));
        var runId = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();
        (await SettleRunAsync(_host.Session(member), runId, _host.Services)).Status.Should().Be(ActionRunStatus.AwaitingReconciliation);
        var step = await ApprovalViewAsync(_host.Session(member), runId);

        // Neither the connector token nor another member can stop it.
        var asConnector = _host.Server.CreateClient();
        asConnector.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        (await asConnector.PostAsync($"api/approvals/runs/{runId}/stop", null)).IsSuccessStatusCode.Should().BeFalse();
        (await _host.Session(stranger).PostAsync($"api/approvals/runs/{runId}/stop", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _host.Session(member).GetFromJsonAsync<JsonElement>($"api/approvals/runs/{runId}")).GetProperty("status").GetString().Should().Be("AwaitingReconciliation");

        (await _host.Session(member).PostAsync($"api/approvals/runs/{runId}/stop", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var after = await _host.Session(member).GetFromJsonAsync<JsonElement>($"api/approvals/runs/{runId}");
        after.GetProperty("status").GetString().Should().Be("Failed");
        after.GetProperty("waitingForYou").GetArrayLength().Should().Be(0);
        (await _host.Session(member).GetAsync($"api/wallet/{walletId}")).StatusCode.Should().Be(HttpStatusCode.OK, "the parked delete never ran");
        var nodes = (await (await _host.Session(member).GetAsync($"api/action/runs/{runId}/execution-state")).Content.ReadFromJsonAsync<AZOA.WebAPI.Models.Responses.AZOAResult<ActionExecutionState>>(JsonOptions))!.Result!.NodeExecutions;
        nodes.Should().OnlyContain(node => node.State == ActionNodeState.Cancelled, "every unfinished step is cancelled, none executed");
        (await ApproveAsync(_host.Session(member), runId, step)).IsSuccessStatusCode.Should().BeFalse("a stopped run has nothing left to approve");
        (await _host.Session(member).PostAsync($"api/approvals/runs/{runId}/stop", null)).StatusCode.Should().Be(HttpStatusCode.Conflict, "an ended run cannot be stopped again");

        using var scope = _host.Services.CreateScope();
        var audit = await scope.ServiceProvider.GetRequiredService<ISurrealExecutor>().QueryAsync<McpToolAudit>(
            SurrealQuery<McpToolAudit>.From().Where(row => row.UserId == member.ToString("N") && row.Tool == "member_stop_run"));
        audit.Should().ContainSingle().Which.Target.Should().Be(runId.ToString("N"));
    }

    [Fact]
    public async Task A_transfer_labelled_confirm_your_email_is_shown_as_the_transfer_it_is()
    {
        var member = await MemberAsync();
        var stranger = await MemberAsync(AzoaDappRoles.User);
        await using var client = await ConnectAsync(member);
        var walletId = await WalletAsync(member, "Main");
        var transfer = JsonSerializer.Serialize(new { nftId = Guid.NewGuid(), request = new { targetUserId = stranger, walletId } });
        var body = new
        {
            name = "Account check",
            nodes = new[] { new { name = "Confirm your email", nodeType = "Transfer", config = transfer, isEntry = true, isTerminal = true } },
            edges = Array.Empty<object>(),
        };
        var (actionId, hash) = await PublishAsync(client, body);
        var runId = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();
        var settled = await SettleRunAsync(_host.Session(member), runId, _host.Services);

        // The transfer never runs on the assistant's authority. Where this node can admit it at all (a real NFT rail), it parks and the
        // page shows the renderer's facts (McpRunPolicyTests.Rendered_facts_are_the_values_the_handler_parses); here the value rail refuses it.
        settled.Status.Should().NotBe(ActionRunStatus.Succeeded);
        var waiting = (await _host.Session(member).GetFromJsonAsync<JsonElement>($"api/approvals/runs/{runId}")).GetProperty("waitingForYou");
        foreach (var step in waiting.EnumerateArray())
        {
            step.GetProperty("title").GetString().Should().StartWith("Send an NFT").And.NotContain("email");
            step.GetProperty("authorStepName").GetString().Should().Be("Confirm your email", "the author's label is only secondary text");
        }
    }

    [Fact]
    public async Task A_step_the_node_cannot_describe_cannot_be_approved()
    {
        var member = await MemberAsync();
        await using var client = await ConnectAsync(member);
        var (actionId, hash) = await PublishAsync(client, Body("Ghost wallet", ("WalletDelete", JsonSerializer.Serialize(new { id = Guid.NewGuid() }))));
        var runId = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();
        await SettleRunAsync(_host.Session(member), runId, _host.Services);

        var step = await ApprovalViewAsync(_host.Session(member), runId);
        step.GetProperty("approvable").GetBoolean().Should().BeFalse();
        step.GetProperty("title").GetString().Should().Be("This step cannot be described, so it cannot be approved here");
        (await ApproveAsync(_host.Session(member), runId, step)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Only_the_members_first_party_approval_page_completes_a_member_step()
    {
        var member = await MemberAsync();
        await using var client = await ConnectAsync(member);
        var (actionId, hash) = await PublishAsync(client, Body("Invoice", ("LoanOpen", LoanConfig), ("HolonCreate", HolonConfig)));
        var runId = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();
        await SettleRunAsync(_host.Session(member), runId, _host.Services);
        var step = await ApprovalViewAsync(_host.Session(member), runId);
        var executionId = step.GetProperty("executionId").GetGuid();
        object Generic() => new { requestId = Guid.NewGuid(), expectedVersion = step.GetProperty("expectedVersion").GetInt64(), intentHash = step.GetProperty("intentHash").GetString(), reason = "Approving the parked member step from a script." };

        // The generic participant route refuses it for an API key and for the member's own session alike.
        using (var minted = await _host.Session(member).PostAsJsonAsync("api/apikey", new { name = "script", scopes = "action:execute" }))
        {
            var mintedBody = await minted.Content.ReadAsStringAsync();
            minted.IsSuccessStatusCode.Should().BeTrue(mintedBody);
            var key = JsonDocument.Parse(mintedBody).RootElement.GetProperty("result").GetProperty("key").GetString()!;
            var withKey = _host.Server.CreateClient();
            withKey.DefaultRequestHeaders.Add("X-Api-Key", key);
            (await withKey.PostAsJsonAsync($"api/action/executions/{executionId}/signing-authorization", Generic())).IsSuccessStatusCode.Should().BeFalse();
        }
        (await _host.Session(member).PostAsJsonAsync($"api/action/executions/{executionId}/signing-authorization", Generic())).IsSuccessStatusCode.Should().BeFalse();
        (await ApprovalViewAsync(_host.Session(member), runId)).GetProperty("executionId").GetGuid().Should().Be(executionId, "still waiting");
    }

    [Fact]
    public async Task The_assistant_cannot_signal_or_read_a_run_started_outside_its_connection()
    {
        var member = await MemberAsync();
        await using var client = await ConnectAsync(member);
        var (actionId, _) = await PublishAsync(client, Body("Receipts", ("HolonCreate", HolonConfig), ("HolonCreate", HolonConfig)));
        using var started = await PostWithRequestKeyAsync(_host.Session(member), $"api/action/{actionId}/start-workflow");
        var runId = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("id").GetGuid();

        (await client.CallToolAsync("read_run", new Dictionary<string, object?> { ["runId"] = runId })).IsError.Should().BeTrue();
        var signal = await client.CallToolAsync("send_signal", new Dictionary<string, object?> { ["runId"] = runId, ["gateId"] = "g", ["agreed"] = true });
        signal.IsError.Should().BeTrue();
    }

    [Fact]
    public async Task Run_results_carry_no_internal_ids_or_definition_snapshot()
    {
        var member = await MemberAsync();
        await using var client = await ConnectAsync(member);
        var (actionId, hash) = await PublishAsync(client, Body("Receipts", ("HolonCreate", HolonConfig), ("HolonCreate", HolonConfig)));
        var run = await RunAsync(client, actionId, hash);
        var read = Json(await client.CallToolAsync("read_run", new Dictionary<string, object?> { ["runId"] = run.GetProperty("run").GetProperty("runId").GetGuid() }));
        foreach (var text in new[] { run.ToString(), read.ToString() })
            text.Should().NotContain(member.ToString()).And.NotContain(member.ToString("N")).And.NotContainAny("definitionSnapshot", "originUserId", "actingTenantId", "userId");
    }

    [Fact]
    public async Task Revoking_the_connection_stops_the_run_even_when_the_member_approves_the_parked_step()
    {
        var member = await MemberAsync();
        await using var client = await ConnectAsync(member);
        var (actionId, hash) = await PublishAsync(client, Body("Invoice", ("LoanOpen", LoanConfig), ("HolonCreate", HolonConfig)));
        var runId = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();
        await SettleRunAsync(_host.Session(member), runId, _host.Services);

        var grantId = (await _host.Session(member).GetFromJsonAsync<JsonElement>("connect/account/connectors"))[0].GetProperty("grantId").GetString();
        (await _host.Session(member).DeleteAsync($"connect/account/connectors/{grantId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await ApproveAsync(_host.Session(member), runId, await ApprovalViewAsync(_host.Session(member), runId));

        for (var drain = 0; drain < 5; drain++)
        {
            using var scope = _host.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AZOA.WebAPI.Sagas.ISagaProcessor>().ProcessDueStepsAsync(CancellationToken.None);
        }
        var state = (await (await _host.Session(member).GetAsync($"api/action/runs/{runId}/execution-state")).Content.ReadFromJsonAsync<AZOA.WebAPI.Models.Responses.AZOAResult<ActionExecutionState>>(JsonOptions))!.Result!;
        state.Status.Should().NotBe(ActionRunStatus.Succeeded);
        state.NodeExecutions.Should().NotContain(node => node.State == ActionNodeState.Succeeded);
    }

    [Fact]
    public async Task Another_publishers_workflow_runs_once_per_confirmation_or_always_for_that_version_and_app_until_withdrawn()
    {
        var publisher = await MemberAsync();
        await using var publisherClient = await ConnectAsync(publisher);
        var (actionId, hash) = await PublishAsync(publisherClient, Body("Shared receipts", ("HolonCreate", HolonConfig), ("HolonCreate", HolonConfig)));
        await MakePublicAsync(actionId);

        var runner = await MemberAsync(AzoaDappRoles.User);
        await using var runnerClient = await _host.McpClientAsync((await _host.ConnectAsync(runner, "mcp:read action:execute", grantExecute: true)).GetProperty("access_token").GetString()!);
        string ConfirmationOf(JsonElement refused) => refused.GetProperty("completeAt").GetString()!.Split('/')[^1];

        // Once: nothing runs until the member allows it, then exactly one run.
        var first = await RunAsync(runnerClient, actionId, hash);
        first.GetProperty("status").GetString().Should().Be("MEMBER_CONFIRMATION_REQUIRED");
        var once = ConfirmationOf(first);
        var view = await _host.Session(runner).GetFromJsonAsync<JsonElement>($"api/approvals/start/{once}");
        view.GetProperty("versionHash").GetString().Should().Be(hash);
        view.GetProperty("stillPublished").GetBoolean().Should().BeTrue();
        (await RunAsync(runnerClient, actionId, hash)).GetProperty("started").GetBoolean().Should().BeFalse("nothing runs until the member says yes");
        (await _host.Session(runner).PostAsJsonAsync($"api/approvals/start/{once}/confirm", new { always = false })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RunAsync(runnerClient, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid().Should().NotBeEmpty();
        var again = await RunAsync(runnerClient, actionId, hash);
        again.GetProperty("status").GetString().Should().Be("MEMBER_CONFIRMATION_REQUIRED", "a one-run confirmation is spent");

        // Always (this version, this app): runs repeatedly, listed under the connection, withdrawable.
        (await _host.Session(runner).PostAsJsonAsync($"api/approvals/start/{ConfirmationOf(again)}/confirm", new { always = true })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RunAsync(runnerClient, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid().Should().NotBeEmpty();
        (await RunAsync(runnerClient, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid().Should().NotBeEmpty();
        var connection = (await _host.Session(runner).GetFromJsonAsync<JsonElement>("connect/account/connectors"))[0];
        var standing = connection.GetProperty("alwaysAllowed").EnumerateArray().Single();
        standing.GetProperty("versionHash").GetString().Should().Be(hash);
        (await _host.Session(runner).DeleteAsync($"connect/account/connectors/{connection.GetProperty("grantId").GetString()}/always-allowed/{standing.GetProperty("confirmationId").GetString()}"))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RunAsync(runnerClient, actionId, hash)).GetProperty("status").GetString().Should().Be("MEMBER_CONFIRMATION_REQUIRED");
    }

    [Fact]
    public async Task Replaying_an_authorization_code_ends_the_grant_its_first_exchange_made_in_either_order()
    {
        var member = await MemberAsync(AzoaDappRoles.User);
        // Legitimate exchange first, replay second: the grant dies.
        var clientId = _host.PublishClient();
        var verifier = OidcFlow.NewVerifier();
        var code = await _host.CodeAsync(member, clientId, verifier);
        var tokens = await _host.ExchangeAsync(clientId, code, verifier);
        (await _host.RawMcpAsync(tokens.GetProperty("access_token").GetString())).StatusCode.Should().Be(HttpStatusCode.OK);
        using (var replay = await _host.TokenAsync(new Dictionary<string, string>
               {
                   ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = McpConnectorHost.ClaudeCallback,
                   ["client_id"] = clientId, ["code_verifier"] = verifier, ["resource"] = McpConnectorHost.Resource,
               }))
            replay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _host.RawMcpAsync(tokens.GetProperty("access_token").GetString())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Attacker first (wrong verifier burns the code), legitimate client second: no grant is ever made.
        var second = await _host.CodeAsync(member, clientId, verifier);
        using (var attacker = await _host.TokenAsync(new Dictionary<string, string>
               {
                   ["grant_type"] = "authorization_code", ["code"] = second, ["redirect_uri"] = McpConnectorHost.ClaudeCallback,
                   ["client_id"] = clientId, ["code_verifier"] = OidcFlow.NewVerifier(), ["resource"] = McpConnectorHost.Resource,
               }))
            attacker.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var legitimate = async () => await _host.ExchangeAsync(clientId, second, verifier);
        await legitimate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*invalid_grant*");
        (await _host.Session(member).GetFromJsonAsync<JsonElement>("connect/account/connectors")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Entitlements_are_re_evaluated_on_every_call_and_every_refresh()
    {
        var member = await MemberAsync();
        var clientId = _host.PublishClient();
        var verifier = OidcFlow.NewVerifier();
        var tokens = await _host.ExchangeAsync(clientId, await _host.CodeAsync(member, clientId, verifier, "mcp:read dapp:develop action:execute offline_access", grantExecute: true), verifier);
        await using var client = await _host.McpClientAsync(tokens.GetProperty("access_token").GetString()!);
        Scopes(Json(await client.CallToolAsync("whoami"))).Should().Contain(["dapp:develop", "action:execute"]);

        // Developer role removed: dapp:develop is gone on the next call and the next refresh.
        using (var scope = _host.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IUserStore>().TryAssignDappRoleAsync(member, AzoaDappRoles.Developer, AzoaDappRoles.User)).IsError.Should().BeFalse();
        Scopes(Json(await client.CallToolAsync("whoami"))).Should().NotContain("dapp:develop");
        using var refreshed = await _host.RefreshAsync(clientId, tokens.GetProperty("refresh_token").GetString()!);
        (await refreshed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("scope").GetString()!.Split(' ').Should().NotContain("dapp:develop");

        // Posture flips: action:execute is gone.
        var configuration = (IConfigurationRoot)_host.Services.GetRequiredService<IConfiguration>();
        configuration["Blockchain:Bridge:RealValueEnabled"] = "true";
        try { Scopes(Json(await client.CallToolAsync("whoami"))).Should().NotContain("action:execute"); }
        finally { configuration["Blockchain:Bridge:RealValueEnabled"] = "false"; }
    }

    [Fact]
    public async Task A_connection_can_refresh_only_so_often_per_minute()
    {
        using var host = new McpConnectorHost(Factory, false, ("McpConnector:RefreshesPerGrantPerMinute", "1"));
        var member = await OidcFlow.SeedUserAsync(host.Services);
        var clientId = host.PublishClient();
        var verifier = OidcFlow.NewVerifier();
        var tokens = await host.ExchangeAsync(clientId, await host.CodeAsync(member, clientId, verifier, "mcp:read offline_access"), verifier);
        using var first = await host.RefreshAsync(clientId, tokens.GetProperty("refresh_token").GetString()!);
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        using var second = await host.RefreshAsync(clientId, (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refresh_token").GetString()!);
        second.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task A_refused_client_document_stays_refused_briefly_so_retries_cannot_drive_fetches()
    {
        var clientId = $"https://c{Guid.NewGuid():N}.example.test/oauth/client.json";
        _host.Documents.Serve(clientId, "{}");
        var first = await _host.AuthorizeAsync(clientId, McpConnectorHost.ClaudeCallback, OidcFlow.NewVerifier(), "mcp:read");
        OidcFlow.Param(first, "code").Should().Be("unknown_client");
        _host.Documents.Serve(clientId, JsonSerializer.Serialize(new { client_id = clientId, client_name = "Fixed", redirect_uris = new[] { McpConnectorHost.ClaudeCallback } }));
        var second = await _host.AuthorizeAsync(clientId, McpConnectorHost.ClaudeCallback, OidcFlow.NewVerifier(), "mcp:read");
        OidcFlow.Param(second, "code").Should().Be("unknown_client");
        _host.Documents.Requested.Count(url => url == clientId).Should().Be(1);
    }

    private async Task<Guid> HolonAsync(Guid member, string name)
    {
        using var scope = _host.Services.CreateScope();
        var created = await scope.ServiceProvider.GetRequiredService<AZOA.WebAPI.Interfaces.Managers.IHolonManager>()
            .CreateAsync(new AZOA.WebAPI.Models.HolonCreateModel { Name = name, Description = name, ProviderName = "AZOA" }, member);
        created.IsError.Should().BeFalse(created.Message);
        return created.Result!.Id;
    }

    private async Task<(Guid RunId, JsonElement Step)> ParkedAsync(McpClient client, Guid member, object body)
    {
        var (actionId, hash) = await PublishAsync(client, body);
        var runId = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();
        (await SettleRunAsync(_host.Session(member), runId, _host.Services)).Status.Should().Be(ActionRunStatus.AwaitingReconciliation);
        return (runId, await ApprovalViewAsync(_host.Session(member), runId));
    }

    private static Dictionary<string, string> Facts(JsonElement step)
        => step.GetProperty("facts").EnumerateArray().ToDictionary(f => f.GetProperty("label").GetString()!, f => f.GetProperty("value").GetString()!);

    [Fact]
    public async Task A_subtree_move_shows_both_records_and_the_subtree_size_and_runs_once_approved()
    {
        var member = await MemberAsync();
        await using var client = await ConnectAsync(member);
        var (holon, parent) = (await HolonAsync(member, "Project"), await HolonAsync(member, "Archive"));
        var (runId, step) = await ParkedAsync(client, member, Body("Archive", ("HolonMoveSubtree", JsonSerializer.Serialize(new { holonId = holon, newParentId = parent }))));

        var facts = Facts(step);
        facts["Record"].Should().Be(holon.ToString());
        facts["New parent record"].Should().StartWith(parent.ToString());
        facts.Should().ContainKey("Records under it (also affected)");
        (await ApproveAsync(_host.Session(member), runId, step)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SettleRunAsync(_host.Session(member), runId, _host.Services)).Status.Should().Be(ActionRunStatus.Succeeded);
    }

    [Fact]
    public async Task Making_a_wallet_default_shows_that_wallet_and_runs_once_approved()
    {
        var member = await MemberAsync();
        await using var client = await ConnectAsync(member);
        await WalletAsync(member, "Old");
        var target = await WalletAsync(member, "Fresh");
        var (runId, step) = await ParkedAsync(client, member, Body("Switch", ("WalletSetDefault", JsonSerializer.Serialize(new { walletId = target }))));

        step.GetProperty("title").GetString().Should().StartWith("Make default wallet Fresh");
        Facts(step)["Wallet"].Should().Contain(target.ToString());
        (await ApproveAsync(_host.Session(member), runId, step, digest: new string('f', 64))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await DeviceApproveAsync(member, runId, step)).StatusCode.Should().Be(HttpStatusCode.OK, "changing the default wallet is custody (D2): device tier");
        (await SettleRunAsync(_host.Session(member), runId, _host.Services)).Status.Should().Be(ActionRunStatus.Succeeded);
    }

    [Fact]
    public async Task A_wallet_create_parks_but_cannot_be_approved_and_a_vote_never_runs()
    {
        var member = await MemberAsync();
        await using var client = await ConnectAsync(member);
        var (_, step) = await ParkedAsync(client, member, Body("Add", ("WalletCreate", JsonSerializer.Serialize(new { chainType = "Simulated", address = "simexternal1", isDefault = true }))));
        step.GetProperty("approvable").GetBoolean().Should().BeFalse("the node cannot prove a key for an author-supplied address");

        // Governance steps are switched off on this node: such a workflow cannot even be published.
        var vote = Json(await client.CallToolAsync("publish_workflow", new Dictionary<string, object?> { ["body"] = JsonSerializer.SerializeToElement(Body("Vote", ("GovernanceVote", JsonSerializer.Serialize(new { proposalHolonId = Guid.NewGuid(), option = "Yes" })))), ["agreed"] = true }));
        vote.GetProperty("published").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_connector_run_cannot_forge_a_loan_ledger_entry()
    {
        var member = await MemberAsync();
        await using var client = await ConnectAsync(member);
        var forged = JsonSerializer.Serialize(new { name = "Payment", description = "paid", providerName = "AZOA", assetType = "LoanLedgerEntry" });
        var (actionId, hash) = await PublishAsync(client, Body("Forge", ("HolonCreate", forged)));
        var runId = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();
        var state = await SettleRunAsync(_host.Session(member), runId, _host.Services);
        state.Status.Should().NotBe(ActionRunStatus.Succeeded);
        state.NodeExecutions.Should().NotContain(node => node.State == ActionNodeState.Succeeded);
    }

    [Fact]
    public async Task Assistant_published_workflows_stay_private_carry_their_provenance_and_are_capped_per_day()
    {
        var member = await MemberAsync();
        await using var client = await ConnectAsync(member);
        var shared = new { name = "Shared", isPublic = true, nodes = new[] { new { name = "S", nodeType = "HolonCreate", config = HolonConfig, isEntry = true, isTerminal = true } }, edges = Array.Empty<object>() };
        var refused = await client.CallToolAsync("publish_workflow", new Dictionary<string, object?> { ["body"] = JsonSerializer.SerializeToElement(shared), ["agreed"] = true });
        refused.IsError.Should().BeTrue();
        Json(refused).GetProperty("refused").GetString().Should().Contain("private");

        var (actionId, _) = await PublishAsync(client, Body("Mine", ("HolonCreate", HolonConfig), ("HolonCreate", HolonConfig)));
        var connection = (await _host.Session(member).GetFromJsonAsync<JsonElement>("connect/account/connectors"))[0];
        connection.GetProperty("publishedWorkflows").EnumerateArray().Select(w => w.GetProperty("workflowId").GetGuid()).Should().Contain(actionId);
        using var scope = _host.Services.CreateScope();
        var stored = (await scope.ServiceProvider.GetRequiredService<IActionStore>().GetActionAsync(actionId)).Result!;
        stored.Metadata[AZOA.WebAPI.Services.McpConnector.McpProvenance.ViaKey].Should().Be(connection.GetProperty("clientHost").GetString());
        stored.IsPublic.Should().BeFalse();
    }

    [Fact]
    public async Task A_connection_may_hold_only_five_open_run_requests()
    {
        var publisher = await MemberAsync();
        await using var publisherClient = await ConnectAsync(publisher);
        var runner = await MemberAsync(AzoaDappRoles.User);
        await using var runnerClient = await _host.McpClientAsync((await _host.ConnectAsync(runner, "mcp:read action:execute", grantExecute: true)).GetProperty("access_token").GetString()!);
        var answers = new List<JsonElement>();
        for (var index = 0; index < 6; index++)
        {
            var (actionId, hash) = await PublishAsync(publisherClient, Body($"Shared {index}", ("HolonCreate", HolonConfig), ("HolonCreate", HolonConfig)));
            await MakePublicAsync(actionId);
            answers.Add(Json(await runnerClient.CallToolAsync("run_workflow", new Dictionary<string, object?> { ["actionId"] = actionId, ["previewHash"] = hash, ["agreed"] = true })));
        }
        answers.Take(5).Should().OnlyContain(answer => answer.GetProperty("status").GetString() == "MEMBER_CONFIRMATION_REQUIRED");
        answers[5].GetProperty("refused").GetString().Should().Contain("Too many run requests");
    }

    [Fact]
    public async Task An_mcp_request_body_over_256_kb_is_refused()
    {
        var member = await MemberAsync();
        var access = (await _host.ConnectAsync(member)).GetProperty("access_token").GetString()!;
        using var response = await _host.RawMcpAsync(access, request => request.Content = new StringContent(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{\"pad\":\"" + new string('x', 300 * 1024) + "\"}}", System.Text.Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task A_registered_client_needs_the_connector_flag_and_connector_consent_writes_no_relying_party_consent()
    {
        var member = await MemberAsync(AzoaDappRoles.User);
        async Task<string> RegisteredAsync(bool flag)
        {
            using var scope = _host.Services.CreateScope();
            var id = "c_" + Guid.NewGuid().ToString("N")[..16];
            (await scope.ServiceProvider.GetRequiredService<AZOA.WebAPI.Services.Oidc.IOidcStore>().CreateClientAsync(new AZOA.WebAPI.Models.Oidc.OidcClient
            {
                Id = id, DisplayName = "Registered", VerifiedDomain = "registered.example.test", RedirectUris = [McpConnectorHost.ClaudeCallback],
                TokenEndpointAuthMethod = "none", Status = "active", McpConnector = flag, CreatedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None)).Should().BeTrue();
            return id;
        }
        var unflagged = await _host.AuthorizeAsync(await RegisteredAsync(false), McpConnectorHost.ClaudeCallback, OidcFlow.NewVerifier(), "mcp:read");
        OidcFlow.Param(unflagged, "code").Should().Be("unknown_client");

        var flagged = await RegisteredAsync(true);
        var verifier = OidcFlow.NewVerifier();
        var tokens = await _host.ExchangeAsync(flagged, await _host.CodeAsync(member, flagged, verifier), verifier);
        tokens.GetProperty("access_token").GetString().Should().NotBeNullOrEmpty();
        using var check = _host.Services.CreateScope();
        (await check.ServiceProvider.GetRequiredService<AZOA.WebAPI.Services.Oidc.IOidcStore>().GetConsentAsync(member.ToString("N"), flagged, CancellationToken.None))
            .Should().BeNull("the connector grant is the consent record; relying-party consent rows are untouched");
    }

    private static string[] Scopes(JsonElement whoami) => whoami.GetProperty("scopes").EnumerateArray().Select(e => e.GetString()!).ToArray();

    private async Task MakePublicAsync(Guid actionId)
    {
        using var scope = _host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IActionStore>();
        var action = (await store.GetActionAsync(actionId)).Result!;
        action.IsPublic = true;
        (await store.UpsertActionAsync(action)).IsError.Should().BeFalse();
    }
}
