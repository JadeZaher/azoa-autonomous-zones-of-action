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
    private static readonly ITenantRoleDirectory NoRoles = new RoleDirectory(null);
    private static readonly Guid Person = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private sealed class RoleDirectory(IReadOnlyList<string>? roles) : ITenantRoleDirectory
    {
        public Task<IReadOnlyList<string>?> GetActiveRolesAsync(Guid tenantId, Guid userId, CancellationToken ct)
            => Task.FromResult(tenantId == Tenant && userId == Person ? roles : null);
    }

    private static ClaimsPrincipal LoginOf(Guid user, params Claim[] extra)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user.ToString()), new("UserId", user.ToString()), new(AzoaClaims.TokenUse, AzoaClaims.TokenUseLogin) };
        claims.AddRange(extra);
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestLogin"));
    }

    [Theory]
    [InlineData(TenantRoles.Owner, new[] { TenantRoles.Owner }, true)]
    [InlineData(TenantRoles.FinanceApprover, new[] { TenantRoles.Owner }, false)]
    [InlineData(TenantRoles.Owner, new[] { TenantRoles.FinanceApprover }, false)]
    [InlineData(TenantRoles.FinanceApprover, new[] { TenantRoles.Owner, TenantRoles.FinanceApprover }, true)]
    [InlineData(TenantRoles.Member, new string[0], true)]
    [InlineData(TenantRoles.Owner, new string[0], false)]
    public async Task Roles_never_imply_each_other_and_an_active_membership_is_always_member(string required, string[] held, bool granted)
    {
        var resolver = new TenantAuthorityResolver(new RoleDirectory(held));

        var decision = await resolver.ResolveRoleAsync(LoginOf(Person), Tenant, required);

        decision.IsGranted.Should().Be(granted);
        if (granted) decision.Should().Be(new TenantAuthorityDecision.TenantRole(Tenant, required));
    }

    [Fact]
    public async Task A_role_is_denied_without_an_active_membership_for_the_named_tenant_or_for_a_machine_principal()
    {
        var holder = new TenantAuthorityResolver(new RoleDirectory([TenantRoles.Owner]));

        (await holder.ResolveRoleAsync(LoginOf(Person), OtherTenant, TenantRoles.Owner)).IsGranted.Should().BeFalse("membership is per explicit tenant");
        (await holder.ResolveRoleAsync(LoginOf(Guid.NewGuid()), Tenant, TenantRoles.Owner)).IsGranted.Should().BeFalse("another person holds no role");
        (await holder.ResolveRoleAsync(PrincipalWith(Person, AzoaScopes.TenantProvision), Tenant, TenantRoles.Owner)).IsGranted
            .Should().BeFalse("a tenant API key is a machine principal and never holds a human role");
        (await holder.ResolveRoleAsync(LoginOf(Person, new Claim("act_as_tenant", Tenant.ToString())), Tenant, TenantRoles.Owner)).IsGranted
            .Should().BeFalse("a delegated child credential never holds a human role");
    }

    [Fact]
    public async Task Owner_is_granted_for_the_explicit_subject_only_when_the_principal_carries_the_scope()
    {
        var principal = PrincipalWith(Tenant, AzoaScopes.TenantProvision);

        var decision = await new TenantAuthorityResolver(NoRoles).ResolveAsync(principal, Tenant, AzoaScopes.TenantProvision);

        decision.Should().Be(new TenantAuthorityDecision.Owner(Tenant));
        decision.IsGranted.Should().BeTrue();
    }

    [Fact]
    public async Task Owner_key_of_one_tenant_asked_about_another_tenant_is_denied()
    {
        var principal = PrincipalWith(Tenant, AzoaScopes.TenantProvision);

        var decision = await new TenantAuthorityResolver(NoRoles).ResolveAsync(principal, OtherTenant, AzoaScopes.TenantProvision);

        decision.Should().Be(new TenantAuthorityDecision.Denied(AzoaScopes.TenantProvision));
    }

    [Theory]
    [InlineData(AzoaScopes.DappDevelop)]
    [InlineData(AzoaScopes.WalletManage)]
    public async Task Missing_scope_is_denied_with_the_required_scope(string heldScope)
    {
        var decision = await new TenantAuthorityResolver(NoRoles)
            .ResolveAsync(PrincipalWith(Tenant, heldScope), Tenant, AzoaScopes.TenantProvision);

        decision.Should().Be(new TenantAuthorityDecision.Denied(AzoaScopes.TenantProvision));
        decision.IsGranted.Should().BeFalse();
        ProvisioningScopeGate.HasProvisioningScope(PrincipalWith(Tenant, heldScope)).Should().BeFalse();
    }

    [Fact]
    public async Task Child_credential_acting_for_the_subject_resolves_to_ChildCredential()
    {
        var principal = PrincipalWith(Tenant, AzoaScopes.TenantProvision, new Claim("act_as_tenant", Tenant.ToString()));

        var decision = await new TenantAuthorityResolver(NoRoles).ResolveAsync(principal, Tenant, AzoaScopes.TenantProvision);

        decision.Should().Be(new TenantAuthorityDecision.ChildCredential(Tenant));
        decision.IsGranted.Should().BeTrue();
    }

    [Fact]
    public async Task Child_credential_acting_for_another_tenant_is_denied()
    {
        var principal = PrincipalWith(Tenant, AzoaScopes.TenantProvision, new Claim("act_as_tenant", OtherTenant.ToString()));

        var decision = await new TenantAuthorityResolver(NoRoles).ResolveAsync(principal, Tenant, AzoaScopes.TenantProvision);

        decision.Should().Be(new TenantAuthorityDecision.Denied(AzoaScopes.TenantProvision));
        decision.IsGranted.Should().BeFalse();
    }

    [Fact]
    public async Task Child_credential_acting_for_one_tenant_asked_about_a_second_tenant_is_denied_even_if_its_subject_is_the_second()
    {
        var principal = PrincipalWith(OtherTenant, AzoaScopes.TenantProvision, new Claim("act_as_tenant", Tenant.ToString()));

        (await new TenantAuthorityResolver(NoRoles).ResolveAsync(principal, OtherTenant, AzoaScopes.TenantProvision))
            .Should().Be(new TenantAuthorityDecision.Denied(AzoaScopes.TenantProvision));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Child_token_with_a_missing_or_unparseable_acting_tenant_never_resolves_to_Owner(string? actingClaim)
    {
        var extra = new List<Claim> { new(AzoaClaims.TokenUse, AzoaClaims.TokenUseChild) };
        if (actingClaim is not null) extra.Add(new Claim("act_as_tenant", actingClaim));
        var principal = PrincipalWith(Tenant, AzoaScopes.TenantProvision, extra.ToArray());

        (await new TenantAuthorityResolver(NoRoles).ResolveAsync(principal, Tenant, AzoaScopes.TenantProvision))
            .Should().Be(new TenantAuthorityDecision.Denied(AzoaScopes.TenantProvision));
    }

    [Fact]
    public async Task Child_credential_without_the_required_scope_is_denied()
    {
        var principal = PrincipalWith(Tenant, AzoaScopes.DappManage, new Claim("act_as_tenant", Tenant.ToString()));

        var decision = await new TenantAuthorityResolver(NoRoles).ResolveAsync(principal, Tenant, AzoaScopes.TenantProvision);

        decision.Should().Be(new TenantAuthorityDecision.Denied(AzoaScopes.TenantProvision));
    }

    [Fact]
    public void Scope_gate_ignores_the_acting_tenant_claim()
    {
        var principal = PrincipalWith(Tenant, AzoaScopes.TenantProvision, new Claim("act_as_tenant", OtherTenant.ToString()));

        ProvisioningScopeGate.HasProvisioningScope(principal).Should().BeTrue();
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
