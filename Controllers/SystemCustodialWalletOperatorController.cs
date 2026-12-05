using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Custody;
using AZOA.WebAPI.Services.NodeAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AZOA.WebAPI.Controllers;

/// <summary>System custodial wallets: platform-held wallets operators create and manage (no signing here); see <c>Services/Custody/AGENTS.md</c> §system-wallets.</summary>
[ApiController]
[Route("api/operator/custody")]
[Authorize(Policy = "Operator")]
public sealed class SystemCustodialWalletOperatorController(SystemCustodialWalletService custody) : NodeAdminControllerBase
{
    [HttpGet("status")]
    public ActionResult<AZOAResult<CustodyStatusView>> Status()
        => Respond(AZOAResult<CustodyStatusView>.Success(custody.Status()));

    [HttpGet("wallets")]
    public async Task<ActionResult<AZOAResult<SystemCustodialWalletList>>> List([FromQuery] string? status, CancellationToken ct)
        => Respond(await custody.ListAsync(status, ct));

    [HttpPost("wallets")]
    public async Task<ActionResult<AZOAResult<SystemCustodialWalletView>>> Create([FromBody] SystemCustodialWalletCreateRequest request, CancellationToken ct)
    {
        if (AuditContext() is not { } context) return Denied<SystemCustodialWalletView>();
        var result = await custody.CreateAsync(request, context, ct);
        return result.IsError ? Respond(result) : StatusCode(StatusCodes.Status201Created, NoStore(result));
    }

    [HttpPatch("wallets/{id:guid}")]
    public async Task<ActionResult<AZOAResult<SystemCustodialWalletView>>> Relabel(Guid id, [FromBody] SystemCustodialWalletUpdateRequest request, CancellationToken ct)
        => AuditContext() is { } context ? Respond(await custody.RelabelAsync(id, request, context, ct)) : Denied<SystemCustodialWalletView>();

    [HttpPost("wallets/{id:guid}/archive")]
    public async Task<ActionResult<AZOAResult<SystemCustodialWalletArchived>>> Archive(Guid id, CancellationToken ct)
        => AuditContext() is { } context ? Respond(await custody.ArchiveAsync(id, context, ct)) : Denied<SystemCustodialWalletArchived>();

    [HttpPost("wallets/{id:guid}/transfer-custodian")]
    public async Task<ActionResult<AZOAResult<SystemCustodialWalletView>>> TransferCustodian(Guid id,
        [FromBody] SystemCustodialWalletTransferRequest request, CancellationToken ct)
        => AuditContext() is { } context ? Respond(await custody.TransferCustodianAsync(id, request, context, ct)) : Denied<SystemCustodialWalletView>();

    /// <summary>The actor and request metadata a custody audit row names; null when no operator actor resolves.</summary>
    private CustodyAuditContext? AuditContext()
    {
        if (!HttpContext.TryGetOperatorActor(out var actor)) return null;
        var info = NodeAdminRequestInfo.From(HttpContext);
        return new CustodyAuditContext(actor, NodeAdminCaller.From(HttpContext)?.Amr ?? [], info.Ip, info.RequestId);
    }

    private ActionResult<AZOAResult<T>> Denied<T>()
        => Respond(NodeAdminResults.Fail<T>(NodeAdminErrorCodes.PermissionDenied, "No operator actor resolved for this request."));

    private AZOAResult<T> NoStore<T>(AZOAResult<T> result)
    {
        Response.Headers.CacheControl = "no-store";
        return result;
    }
}
