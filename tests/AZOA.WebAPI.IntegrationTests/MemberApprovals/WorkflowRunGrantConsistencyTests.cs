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
using Xunit;

namespace AZOA.WebAPI.IntegrationTests.MemberApprovals;

/// <summary>
/// Run grants never widen run access (Services/Actions/Approvals/AGENTS.md §run-grants): the owner's run-access controls, the
/// grants API and unpublish all go through the HTTP seam, and after every step the grant rows agree with who may actually start.
/// </summary>
public sealed class WorkflowRunGrantConsistencyTests : IntegrationTestBase, IDisposable
{
    private const string HolonConfig = """{"name":"Receipt","description":"Receipt","providerName":"AZOA"}""";
    private readonly McpConnectorHost _host;

    public WorkflowRunGrantConsistencyTests(AZOATestWebApplicationFactory factory) : base(factory)
        => _host = new McpConnectorHost(factory, null, false, ("RateLimiting:Global:PermitLimit", "100000"));

    public void Dispose() => _host.Dispose();

    private async Task<Guid> MemberAsync(string role)
    {
        var id = await OidcFlow.SeedUserAsync(_host.Services);
        using var scope = _host.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IUserStore>().TryAssignDappRoleAsync(id, AzoaDappRoles.User, role)).IsError.Should().BeFalse();
        return id;
    }

    /// <summary>A published, public, Open workflow owned by <paramref name="owner"/>, created through the HTTP API.</summary>
    private async Task<(Guid Id, string Hash)> PublishedAsync(Guid owner)
    {
        using var created = await _host.Session(owner).PostAsJsonAsync("api/action", new
        {
            name = "Shared receipts", isPublic = true,
            nodes = new[] { new { name = "A", nodeType = "HolonCreate", config = HolonConfig, isEntry = true, isTerminal = true } },
            edges = Array.Empty<object>(),
        });
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("id").GetGuid();
        using var published = await _host.Session(owner).PostAsync($"api/action/{id}/publish", null);
        published.IsSuccessStatusCode.Should().BeTrue(await published.Content.ReadAsStringAsync());
        return (id, (await published.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("publishedVersionHash").GetString()!);
    }

    /// <summary>The run-start gate without minting a run: preview passes the same LoadStartableActionAsync check (so the per-member
    /// run quota cannot mask a decision). One real start opens the test.</summary>
    private async Task<bool> CanStartAsync(Guid member, Guid actionId, string hash)
    {
        using var response = await _host.Session(member).GetAsync($"api/action/{actionId}/preview");
        return response.IsSuccessStatusCode
            && (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("publishedVersionHash").GetString() == hash;
    }

    /// <summary>Property: for every member, a live grant row (any-member or theirs) exists exactly when they may start.</summary>
    private async Task AssertConsistentAsync(Guid actionId, string hash, params Guid[] members)
    {
        using var scope = _host.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<IMemberApprovalStore>().ListGrantsAsync(actionId.ToString("N"), CancellationToken.None);
        var action = (await scope.ServiceProvider.GetRequiredService<IActionStore>().GetActionAsync(actionId)).Result!;
        foreach (var member in members)
        {
            var mine = rows.FirstOrDefault(row => row.Subject == WorkflowAccessGrants.MemberSubject(member));
            var claimed = mine is { RevokedAt: null } || mine is not { RevokedAt: not null, Source: "owner" } && rows.Any(row => row.RevokedAt is null && row.Subject == WorkflowAccessGrants.AnyMember);
            var mayStart = await CanStartAsync(member, actionId, hash);
            if (action.IsPublic && action.Status == ActionStatus.Active && claimed) mayStart.Should().BeTrue($"a live grant row for {member} must mean they can start");
            if (mayStart) WorkflowAccessGrants.FieldsAllow(action, member).Should().BeTrue("a start is never allowed beyond run access");
        }
    }

    [Fact]
    public async Task Restricting_run_access_by_any_owner_control_refuses_new_starts_and_the_rows_follow()
    {
        var owner = await MemberAsync(AzoaDappRoles.Developer);
        var (invited, outsider) = (await MemberAsync(AzoaDappRoles.User), await MemberAsync(AzoaDappRoles.User));
        var (actionId, hash) = await PublishedAsync(owner);
        var everyone = new[] { invited, outsider };
        using (var started = await PostWithRequestKeyAsync(_host.Session(outsider), $"api/action/{actionId}/start-workflow?ExpectedPublishedHash={hash}&acknowledgeEconomicEffects=true"))
            started.IsSuccessStatusCode.Should().BeTrue("public and Open: a real start");
        (await CanStartAsync(outsider, actionId, hash)).Should().BeTrue();
        await AssertConsistentAsync(actionId, hash, everyone);

        // Owner switches to InviteOnly naming only one member: the previously allowed outsider is refused.
        (await _host.Session(owner).PutAsJsonAsync($"api/action/{actionId}/run-access", new { runAccess = "InviteOnly", invitedUserIds = new[] { invited } })).EnsureSuccessStatusCode();
        (await CanStartAsync(outsider, actionId, hash)).Should().BeFalse();
        (await CanStartAsync(invited, actionId, hash)).Should().BeTrue();
        await AssertConsistentAsync(actionId, hash, everyone);

        // Removing the invited member refuses them.
        (await _host.Session(owner).DeleteAsync($"api/action/{actionId}/invite/{invited}")).EnsureSuccessStatusCode();
        (await CanStartAsync(invited, actionId, hash)).Should().BeFalse();
        await AssertConsistentAsync(actionId, hash, everyone);

        // Grants API: re-open to any member, then revoke any-member while one member is named: only that member runs.
        (await _host.Session(owner).PutAsJsonAsync($"api/approvals/workflows/{actionId}/run-grants", new { subject = WorkflowAccessGrants.AnyMember, live = true })).EnsureSuccessStatusCode();
        (await CanStartAsync(outsider, actionId, hash)).Should().BeTrue();
        (await _host.Session(owner).PutAsJsonAsync($"api/approvals/workflows/{actionId}/run-grants", new { subject = WorkflowAccessGrants.MemberSubject(invited), live = true })).EnsureSuccessStatusCode();
        (await _host.Session(owner).PutAsJsonAsync($"api/approvals/workflows/{actionId}/run-grants", new { subject = WorkflowAccessGrants.AnyMember, live = false })).EnsureSuccessStatusCode();
        (await CanStartAsync(outsider, actionId, hash)).Should().BeFalse();
        (await CanStartAsync(invited, actionId, hash)).Should().BeTrue("invited members keep running after any-member is revoked: " + await (await _host.Session(invited).GetAsync($"api/action/{actionId}/preview")).Content.ReadAsStringAsync() + await _host.Session(owner).GetStringAsync($"api/approvals/workflows/{actionId}/run-grants"));
        await AssertConsistentAsync(actionId, hash, everyone);

        // An explicit owner revocation of a member holds even if the workflow is opened to any member again.
        (await _host.Session(owner).PutAsJsonAsync($"api/approvals/workflows/{actionId}/run-grants", new { subject = WorkflowAccessGrants.MemberSubject(outsider), live = false })).EnsureSuccessStatusCode();
        (await _host.Session(owner).PutAsJsonAsync($"api/approvals/workflows/{actionId}/run-grants", new { subject = WorkflowAccessGrants.AnyMember, live = true })).EnsureSuccessStatusCode();
        (await CanStartAsync(outsider, actionId, hash)).Should().BeFalse();
        (await CanStartAsync(invited, actionId, hash)).Should().BeTrue();

        // Unpublish refuses every non-owner start.
        (await _host.Session(owner).PostAsync($"api/action/{actionId}/unpublish", null)).EnsureSuccessStatusCode();
        (await CanStartAsync(invited, actionId, hash)).Should().BeFalse();
        await AssertConsistentAsync(actionId, hash, everyone);
    }
}
