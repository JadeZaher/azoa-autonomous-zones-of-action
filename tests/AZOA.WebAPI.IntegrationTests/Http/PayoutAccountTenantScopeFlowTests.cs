using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.Builders;
using AZOA.WebAPI.IntegrationTests.Http.Infrastructure;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using FluentAssertions;

namespace AZOA.WebAPI.IntegrationTests.Http;

/// <summary>F-R5-1: a consented tenant reads payout readiness only; the holder reads everything; tenant setup stays refused (F-H8).</summary>
public sealed class PayoutAccountTenantScopeFlowTests(HttpFlowWebApplicationFactory factory) : HttpFlowTestBase(factory)
{
    private static readonly string[] ReadinessFields = ["available", "accountOpened", "readyToReceive", "statusMessage"];

    [Fact]
    public async Task A_consented_tenant_sees_readiness_only_while_the_holder_still_sees_the_full_status_and_tenant_setup_stays_refused()
    {
        using var tenant = await OnboardTenantAsync();
        await TestDataBuilders.KybApprovedTenant(tenant.TenantId).SeedAsync(Factory.Services);
        var member = await SeedUserAsync();
        using var holder = Factory.CreateAuthenticatedClientForUser(member.Id);
        using var granted = await holder.PostAsJsonAsync("api/user/consent", new GrantConsentRequest
        {
            RequestId = Guid.NewGuid(),
            TenantId = tenant.TenantId,
            Scopes = [AzoaScopes.TransferSign],
            Origin = "UserExplicit",
        }, JsonOptions);
        await ShouldReturnAsync(granted, HttpStatusCode.OK);

        // The holder opens the account; the partner then asks about it.
        await ShouldReturnAsync(await holder.PostAsync($"api/fiat/payouts/{member.Id}/account", content: null), HttpStatusCode.OK);

        using var partnerRead = await tenant.Client.GetAsync($"api/fiat/payouts/{member.Id}/account");
        await ShouldReturnAsync(partnerRead, HttpStatusCode.OK);
        var partnerFields = (await ResultElementAsync(partnerRead)).EnumerateObject().Select(property => property.Name);
        partnerFields.Should().BeEquivalentTo(ReadinessFields);
        partnerFields.Should().NotContain(["detailsSubmitted", "outstandingRequirementCount", "setupUrl", "setupUrlExpiresAt"]);
        (await ResultElementAsync(await tenant.Client.GetAsync($"api/fiat/payouts/{member.Id}/account")))
            .GetProperty("accountOpened").GetBoolean().Should().BeTrue();

        using var holderRead = await holder.GetAsync($"api/fiat/payouts/{member.Id}/account");
        var holderFields = (await ResultElementAsync(holderRead)).EnumerateObject().Select(property => property.Name);
        holderFields.Should().BeEquivalentTo(
            "available", "accountOpened", "readyToReceive", "detailsSubmitted", "outstandingRequirementCount",
            "setupUrl", "setupUrlExpiresAt", "statusMessage");

        using var partnerSetup = await tenant.Client.PostAsync($"api/fiat/payouts/{member.Id}/account", content: null);
        await ShouldReturnAsync(partnerSetup, HttpStatusCode.Forbidden);
        JsonDocument.Parse(await partnerSetup.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString()
            .Should().Be(AzoaErrorCodes.Forbidden);
    }
}
