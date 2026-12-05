using System.Security.Claims;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.Responses;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace AZOA.WebAPI.Tests.Controllers;

/// <summary>
/// Summary scope (Controllers/AGENTS.md §kyc-summary): a first-party read gets the full money-route verdict; a delegated read (acting
/// tenant or API key) gets the KYC verdict within its own scope, never a user-global reversal flag or (for a tenant) node-scope screening.
/// </summary>
public sealed class KycSummaryScopeTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid TenantId = Guid.NewGuid();

    public static TheoryData<string, bool, string, bool?> Callers() => new()
    {
        // caller, expected isVerified, expected status, expected includeNodeScopeHolds (null: diagnostics not consulted)
        { "first-party", false, "IN_REVIEW", null },
        { "acting-tenant", true, "APPROVED", false },
        { "api-key", true, "APPROVED", true },
    };

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task A_global_hold_shows_only_to_the_first_party_caller(string caller, bool verified, string status, bool? nodeScope)
    {
        var manager = new Mock<IKycManager>();
        var vendor = AZOAResult<KycSubmissionModel>.Success(new KycSubmissionModel { UserId = UserId, Status = KycStatus.APPROVED, SubmittedAt = DateTime.UtcNow });
        manager.Setup(m => m.GetStatusAsync(UserId, It.IsAny<CancellationToken>())).ReturnsAsync(vendor);
        manager.Setup(m => m.GetStatusAsync(UserId, TenantId, It.IsAny<CancellationToken>())).ReturnsAsync(vendor);
        // The wrapped money gate refuses (e.g. a reversal flag raised under another tenant).
        var valueGate = new Mock<IRealValueKycGate>();
        valueGate.Setup(g => g.RequireCurrentApprovalAsync(UserId, It.IsAny<CancellationToken>())).ReturnsAsync(AZOAResult<bool>.Failure("held"));
        var diagnostics = new Mock<IKycGateDiagnostics>();
        diagnostics.Setup(d => d.DiagnoseKycAsync(UserId, It.IsAny<Guid?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(KycGateDiagnosis.Kyc(true, KycGateFactors.VendorApproved));

        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, UserId.ToString()), new("scope", AzoaScopes.KycRead) };
        if (caller == "acting-tenant") claims.Add(new Claim("act_as_tenant", TenantId.ToString()));
        if (caller == "api-key") claims.Add(new Claim("AuthMethod", "ApiKey"));
        var controller = new KycController(manager.Object, valueGate: valueGate.Object, diagnostics: diagnostics.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) } },
        };

        var summary = ((await controller.GetStatusSummary(CancellationToken.None)).Result as OkObjectResult)!
            .Value.Should().BeOfType<AZOAResult<KycStatusSummaryResponse>>().Subject.Result!;

        summary.IsVerified.Should().Be(verified);
        summary.Status.Should().Be(status);
        if (nodeScope is { } includeNode)
            diagnostics.Verify(d => d.DiagnoseKycAsync(UserId, caller == "acting-tenant" ? TenantId : null, includeNode, It.IsAny<CancellationToken>()));
        else
            diagnostics.VerifyNoOtherCalls();
    }
}
