// SPDX-License-Identifier: UNLICENSED

using System.Security.Claims;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Reserve;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace AZOA.WebAPI.Tests.Helpers;

/// <summary>Caller authority resolves to Owner or Denied, and the real controllers keep their refusal text and status.</summary>
public sealed class TenantAuthorityResolverTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherTenant = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public async Task Owner_is_granted_for_the_explicit_subject_only_when_the_principal_carries_the_scope()
    {
        var principal = PrincipalWith(Tenant, AzoaScopes.TenantProvision);

        var decision = await new TenantAuthorityResolver().ResolveAsync(principal, Tenant, AzoaScopes.TenantProvision);

        decision.Should().Be(new TenantAuthorityDecision.Owner(Tenant));
        decision.IsGranted.Should().BeTrue();
    }

    [Fact]
    public async Task Decision_names_the_subject_it_was_asked_about_not_the_token_subject()
    {
        var principal = PrincipalWith(Tenant, AzoaScopes.TenantProvision);

        var decision = await new TenantAuthorityResolver().ResolveAsync(principal, OtherTenant, AzoaScopes.TenantProvision);

        decision.Should().BeOfType<TenantAuthorityDecision.Owner>().Which.TenantId.Should().Be(OtherTenant);
    }

    [Theory]
    [InlineData(AzoaScopes.DappDevelop)]
    [InlineData(AzoaScopes.WalletManage)]
    public async Task Missing_scope_is_denied_with_the_required_scope(string heldScope)
    {
        var decision = await new TenantAuthorityResolver()
            .ResolveAsync(PrincipalWith(Tenant, heldScope), Tenant, AzoaScopes.TenantProvision);

        decision.Should().Be(new TenantAuthorityDecision.Denied(AzoaScopes.TenantProvision));
        decision.IsGranted.Should().BeFalse();
        TenantAuthorityResolver.IsTenant(PrincipalWith(Tenant, heldScope)).Should().BeFalse();
    }

    [Fact]
    public async Task Child_credential_acting_for_the_subject_resolves_to_ChildCredential()
    {
        var principal = PrincipalWith(Tenant, AzoaScopes.TenantProvision, new Claim("act_as_tenant", Tenant.ToString()));

        var decision = await new TenantAuthorityResolver().ResolveAsync(principal, Tenant, AzoaScopes.TenantProvision);

        decision.Should().Be(new TenantAuthorityDecision.ChildCredential(Tenant));
        decision.IsGranted.Should().BeTrue();
    }

    [Fact]
    public async Task Child_credential_acting_for_another_tenant_is_denied()
    {
        var principal = PrincipalWith(Tenant, AzoaScopes.TenantProvision, new Claim("act_as_tenant", OtherTenant.ToString()));

        var decision = await new TenantAuthorityResolver().ResolveAsync(principal, Tenant, AzoaScopes.TenantProvision);

        decision.Should().Be(new TenantAuthorityDecision.Denied(AzoaScopes.TenantProvision));
        decision.IsGranted.Should().BeFalse();
    }

    [Fact]
    public async Task Child_credential_without_the_required_scope_is_denied()
    {
        var principal = PrincipalWith(Tenant, AzoaScopes.DappManage, new Claim("act_as_tenant", Tenant.ToString()));

        var decision = await new TenantAuthorityResolver().ResolveAsync(principal, Tenant, AzoaScopes.TenantProvision);

        decision.Should().Be(new TenantAuthorityDecision.Denied(AzoaScopes.TenantProvision));
    }

    [Fact]
    public void Owner_key_path_still_grants_when_an_acting_tenant_names_another_tenant()
    {
        var principal = PrincipalWith(Tenant, AzoaScopes.TenantProvision, new Claim("act_as_tenant", OtherTenant.ToString()));

        TenantAuthorityResolver.ResolveTenant(principal, Tenant).Should().Be(new TenantAuthorityDecision.Owner(Tenant));
        TenantAuthorityResolver.IsTenant(principal).Should().BeTrue();
    }

    [Fact]
    public async Task Controller_refuses_a_key_without_the_scope_with_the_original_403_text()
    {
        var treasury = new Mock<IProjectTreasury>(MockBehavior.Strict);
        var controller = ControllerFor(treasury.Object, PrincipalWith(Tenant, AzoaScopes.DappDevelop));

        var result = await controller.Resolve(
            new TenantProjectTreasuryResolveRequest { ChainType = "Algorand", ProjectReference = "p" }, CancellationToken.None);

        var refusal = result.Result.Should().BeOfType<ObjectResult>().Subject;
        refusal.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        var body = refusal.Value.Should().BeOfType<AZOAResult<TenantProjectTreasuryResponse>>().Subject;
        body.Code.Should().Be(AzoaErrorCodes.Forbidden);
        body.Message.Should().Be("Caller lacks the 'tenant:provision' scope required to set up a project.");
    }

    [Fact]
    public async Task Controller_refuses_a_principal_naming_another_acting_tenant()
    {
        var treasury = new Mock<IProjectTreasury>(MockBehavior.Strict);
        var principal = PrincipalWith(Tenant, AzoaScopes.TenantProvision, new Claim("act_as_tenant", OtherTenant.ToString()));
        var controller = ControllerFor(treasury.Object, principal);

        var result = await controller.Resolve(
            new TenantProjectTreasuryResolveRequest { ChainType = "Algorand", ProjectReference = "p" }, CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    private static ClaimsPrincipal PrincipalWith(Guid subject, string scope, params Claim[] extra)
    {
        var claims = new List<Claim>
        {
            new("AuthMethod", "ApiKey"),
            new(ClaimTypes.NameIdentifier, subject.ToString()),
            new("UserId", subject.ToString()),
            new("scope", scope),
        };
        claims.AddRange(extra);
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestApiKey"));
    }

    private static ProjectTreasuryTenantController ControllerFor(IProjectTreasury treasury, ClaimsPrincipal principal) =>
        new(treasury)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } },
        };
}
