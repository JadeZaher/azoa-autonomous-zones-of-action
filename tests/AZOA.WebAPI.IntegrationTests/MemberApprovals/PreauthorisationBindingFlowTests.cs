using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services.Actions.Approvals;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AZOA.WebAPI.IntegrationTests.MemberApprovals;

/// <summary>
/// "Don't ask again" covers exactly the step and values the member saw: the same node with the same values runs on, a different target, a
/// different node of the same kind, a republished version or an old kind-wide row all park again; system records are never changed by an assistant.
/// See Services/Actions/Approvals/AGENTS.md §preauthorisation.
/// </summary>
public sealed class PreauthorisationBindingFlowTests(AZOATestWebApplicationFactory factory)
    : MemberApprovalFlowBase(factory, null, ("RateLimiting:Global:PermitLimit", "100000"), ("AZOA:DebugErrors", "true"))
{
    private async Task<string> MoveAsync(Guid member, string holonName) => JsonSerializer.Serialize(new { holonId = await HolonAsync(member, holonName), newParentId = await HolonAsync(member, holonName + " archive") });

    private async Task ApproveAlwaysAsync(Guid member, Guid runId)
    {
        var waiting = await WaitingAsync(member, runId);
        if (waiting is null)
        {
            var state = await SettleRunAsync(_host.Session(member), runId, _host.Services);
            throw new InvalidOperationException(string.Join("; ", state.NodeExecutions.Select(node => $"{node.State}/{node.RecoveryState}/{node.Error}")));
        }
        var step = waiting.Value;
        step.GetProperty("canPreAuthorise").GetBoolean().Should().BeTrue();
        (await ApproveAsync(_host.Session(member), runId, step, alsoAllow: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        await SettleRunAsync(_host.Session(member), runId, _host.Services);
    }

    [Fact]
    public async Task The_same_node_with_the_same_values_runs_without_asking_and_the_list_names_the_step()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body("Archive", ("HolonMoveSubtree", await MoveAsync(member, "Project"))));
        await ApproveAlwaysAsync(member, await RunToParkAsync(client, member, actionId, hash));

        var second = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();

        (await SettleRunAsync(_host.Session(member), second, _host.Services)).Status.Should().Be(ActionRunStatus.Succeeded);
        var listed = (await _host.Session(member).GetFromJsonAsync<JsonElement>("api/approvals/preauthorisations")).EnumerateArray().Single();
        listed.GetProperty("stepKind").GetString().Should().Be("HolonMoveSubtree");
        listed.GetProperty("title").GetString().Should().StartWith("Move record", "the list shows the step the member approved, not only its kind");
    }

    [Fact]
    public async Task The_same_node_aimed_at_a_different_record_parks_again()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var archive = await HolonAsync(member, "Archive");
        // Step_0 creates a new record on every run; Step_1 moves whatever it created, so the target differs each run.
        var (actionId, hash) = await PublishAsync(client, Body("Tidy new", ("HolonCreate", HolonConfig),
            ("HolonMoveSubtree", JsonSerializer.Serialize(new Dictionary<string, object> { ["holonId"] = new Dictionary<string, string> { ["$from"] = "upstream.Step_0.Result.Id" }, ["newParentId"] = archive }))));
        await ApproveAlwaysAsync(member, await RunToParkAsync(client, member, actionId, hash));

        var second = await RunToParkAsync(client, member, actionId, hash);

        (await WaitingAsync(member, second)).Should().NotBeNull("a different target is a different step");
    }

    [Fact]
    public async Task A_different_node_of_the_same_kind_is_not_covered()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body("Two moves", ("HolonMoveSubtree", await MoveAsync(member, "First")), ("HolonMoveSubtree", await MoveAsync(member, "Second"))));
        var first = await RunToParkAsync(client, member, actionId, hash);
        await ApproveAlwaysAsync(member, first);
        var second = (await WaitingAsync(member, first))!.Value;
        (await ApproveAsync(_host.Session(member), first, second)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SettleRunAsync(_host.Session(member), first, _host.Services)).Status.Should().Be(ActionRunStatus.Succeeded);

        var again = await RunToParkAsync(client, member, actionId, hash);

        (await WaitingAsync(member, again))!.Value.GetProperty("authorStepName").GetString().Should().Be("Step_1", "only the node the member ticked runs on");
    }

    [Fact]
    public async Task An_old_kind_wide_row_matches_nothing()
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        var (actionId, hash) = await PublishAsync(client, Body("Archive", ("HolonMoveSubtree", await MoveAsync(member, "Project"))));
        var grantId = (await _host.Session(member).GetFromJsonAsync<JsonElement>("connect/account/connectors"))[0].GetProperty("grantId").GetString()!;
        static string Hex32(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
        using (var scope = _host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IMemberApprovalStore>().UpsertPreauthorisationAsync(new AZOA.WebAPI.Persistence.SurrealDb.Models.MemberStepPreauthorisation
            {
                // The Phase 1 key: member|grant|action|version|kind, no node and no values.
                Id = Hex32(string.Join('|', member.ToString("N"), grantId, actionId.ToString("N"), hash, "HolonMoveSubtree")),
                UserId = member.ToString("N"), GrantId = grantId, ActionId = actionId.ToString("N"), ActionName = "Archive", PublishedVersionHash = hash,
                StepKind = "HolonMoveSubtree", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
            }, CancellationToken.None);

        var runId = await RunToParkAsync(client, member, actionId, hash);

        (await WaitingAsync(member, runId)).Should().NotBeNull("the kind-wide row no longer covers anything");
        (await _host.Session(member).GetFromJsonAsync<JsonElement>("api/approvals/preauthorisations")).GetArrayLength().Should().Be(0, "and it is not listed as a standing yes");
    }

    [Theory]
    [InlineData("HolonUpdate")]
    [InlineData("HolonDelete")]
    public async Task An_assistant_run_cannot_change_or_delete_a_system_record(string kind)
    {
        var member = await MemberAsync();
        var (client, _) = await ConnectAsync(member);
        await using var _ = client;
        Guid loan;
        using (var scope = _host.Services.CreateScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<IHolonManager>().CreateAsync(new AZOA.WebAPI.Models.HolonCreateModel
            {
                Name = "Invoice 7", Description = "loan", ProviderName = "AZOA", AssetType = AZOA.WebAPI.Services.Lending.LoanHolonTypes.LoanTracker,
                Metadata = new() { ["principal"] = "12000", ["currency_kind"] = "FiatCurrency", ["currency_code"] = "USD", ["status"] = "Open" },
            }, member);
            created.IsError.Should().BeFalse(created.Message);
            loan = created.Result!.Id;
        }
        var config = kind == "HolonUpdate" ? JsonSerializer.Serialize(new { holonId = loan, model = new { name = "Renamed" } }) : JsonSerializer.Serialize(new { id = loan });
        var (actionId, hash) = await PublishAsync(client, Body("Touch ledger", (kind, config)));

        var runId = (await RunAsync(client, actionId, hash)).GetProperty("run").GetProperty("runId").GetGuid();
        var state = await SettleRunAsync(_host.Session(member), runId, _host.Services);

        state.Status.Should().NotBe(ActionRunStatus.Succeeded);
        (await WaitingAsync(member, runId)).Should().BeNull("it does not even park: the engine refuses system records for connector runs");
        string.Join(";", state.NodeExecutions.Select(node => node.Error)).Should().Contain("system records");
        using var read = _host.Services.CreateScope();
        (await read.ServiceProvider.GetRequiredService<IHolonManager>().GetAsync(loan, member)).Result!.Name.Should().Be("Invoice 7");
    }
}
