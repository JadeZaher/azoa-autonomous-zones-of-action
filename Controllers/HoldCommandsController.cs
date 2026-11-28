using System.Security.Claims;
using System.Text.Json.Nodes;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Hold;
using AZOA.WebAPI.Services.Signing;
using AZOA.WebAPI.Services.StepUp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

/// <summary>Authenticated hold quote, participant consent and exact-operation recovery.</summary>
[ApiController, Authorize, Route("api/hold-commands")]
public sealed class HoldCommandsController(HoldCommandService commands, SigningAdmissionAuthorityFactory authority,
    HoldLiabilityReadService liabilities, IStepUpGuard stepUp) : ControllerBase
{
    /// <summary>Lists liabilities the caller owns, receives, or holds in custody as a tenant.</summary>
    [HttpGet("liabilities")]
    public async Task<IActionResult> ListLiabilities([FromQuery] int offset = 0, [FromQuery] int limit = 25, CancellationToken ct = default)
    {
        if (Actor() is not { } actor) return Unauthorized();
        var result = await liabilities.ListAsync(actor, User.GetActingTenantId(), offset, limit, ct);
        return result.IsError ? BadRequest(result) : Ok(result);
    }

    /// <summary>Reads one visible liability; an invisible one is indistinguishable from a missing one.</summary>
    [HttpGet("liabilities/{holdRecordId}")]
    public async Task<IActionResult> GetLiability(string holdRecordId, CancellationToken ct)
    {
        if (Actor() is not { } actor) return Unauthorized();
        var result = await liabilities.GetAsync(holdRecordId, actor, User.GetActingTenantId(), ct);
        return result.IsError ? NotFound(result) : Ok(result);
    }

    /// <summary>Lists reserve assets and partitions an <c>Open</c> by this caller could draw.</summary>
    [HttpGet("reserve-assets")]
    public async Task<IActionResult> ListReserveAssets(CancellationToken ct)
    {
        if (Actor() is not { } actor) return Unauthorized();
        var tenant = User.GetActingTenantId();
        var isNodeOperator = AzoaClaims.IsNodeOperator(User) && User.HasScope(AzoaScopes.Operator) && tenant is null;
        var result = await liabilities.ListReserveAssetsAsync(actor, tenant, isNodeOperator, ct);
        return result.IsError ? BadRequest(result) : Ok(result);
    }

    [HttpPost, EnableRateLimiting("financial")]
    public async Task<IActionResult> Start([FromBody] HoldStartRequest request, CancellationToken ct)
    {
        if (request?.Intent is null) return BadRequest("An exact hold command is required.");
        var captured = await authority.CaptureCredentialAsync(User, ct);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        var intent = request.Intent;
        var denied = await RequireStepUpAsync("hold.start", intent.HoldId, StepUpTenant(intent.TenantId ?? intent.CustodyTenantId), intent.Asset, intent.Definition?.QuantityBaseUnits,
            $"hold.start:{intent.RequestKey}", StartDetail(intent), ct);
        if (denied is not null) return denied;
        return Render(await commands.AdmitAsync(request.Intent, request.SenderWalletId, request.RecipientWalletId, captured.Result, ct));
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int offset = 0, [FromQuery] int limit = 25, CancellationToken ct = default)
    {
        if (Actor() is not { } actor) return Unauthorized();
        var result = await commands.ListAsync(actor, User.GetActingTenantId(), offset, limit, ct);
        return result.IsError ? BadRequest(result) : Ok(result);
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken ct)
        => Actor() is { } actor ? Render(await commands.GetAsync(id, actor, User.GetActingTenantId(), ct)) : Unauthorized();

    [HttpPost("{id}/refresh")]
    public async Task<IActionResult> Refresh(string id, CancellationToken ct)
        => Actor() is { } actor ? Render(await commands.RefreshAsync(id, actor, User.GetActingTenantId(), ct)) : Unauthorized();

    [HttpPost("{id}/reconcile-request")]
    public async Task<IActionResult> ReconcileRequest(string id, [FromBody] HoldCommandRequestLookup request, CancellationToken ct)
    {
        if (Actor() is not { } actor) return Unauthorized();
        var result = await commands.ReconcileRequestAsync(id, request, actor, User.GetActingTenantId(), ct);
        return result.IsError ? BadRequest(result) : Ok(result);
    }

    [HttpPost("{id}/continue"), EnableRateLimiting("financial")]
    public async Task<IActionResult> Continue(string id, [FromBody] HoldContinuationRequest request, CancellationToken ct)
    {
        var captured = await authority.CaptureCredentialAsync(User, ct);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        return Render(await commands.ContinueAsync(id, request, captured.Result, ct));
    }

    [HttpPost("{id}/accept"), EnableRateLimiting("financial")]
    public async Task<IActionResult> Accept(string id, [FromBody] HoldContinuationRequest request, CancellationToken ct)
    {
        var captured = await authority.CaptureCredentialAsync(User, ct);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        var denied = await RequireStepUpForExistingAsync("hold.accept", id, request.RequestId, new JsonObject
        {
            ["version"] = request.Version,
            ["quoteId"] = request.QuoteId,
            ["maximumNetworkFeeBaseUnits"] = request.MaximumNetworkFeeBaseUnits,
        }, ct);
        if (denied is not null) return denied;
        return Render(await commands.AcceptAsync(id, request, captured.Result, ct));
    }

    [HttpPost("{id}/accept-opening"), EnableRateLimiting("financial")]
    public async Task<IActionResult> AcceptOpening(string id, [FromBody] HoldWorkflowOpeningAcceptance request, CancellationToken ct)
    {
        var captured = await authority.CaptureCredentialAsync(User, ct);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        return Render(await commands.AcceptWorkflowOpeningAsync(id, request, captured.Result, ct));
    }

    [HttpPost("{id}/reconcile-opening")]
    public async Task<IActionResult> ReconcileOpening(string id, [FromBody] HoldWorkflowOpeningAcceptance request, CancellationToken ct)
    {
        if (Actor() is not { } actor) return Unauthorized();
        var result = await commands.ReconcileWorkflowOpeningAsync(id, request, actor, User.GetActingTenantId(), ct);
        return result.IsError ? BadRequest(result) : Ok(result);
    }

    [HttpPost("{id}/replace-opening"), EnableRateLimiting("financial")]
    public async Task<IActionResult> ReplaceOpening(string id, [FromBody] HoldRecoveryRequest request, CancellationToken ct)
    {
        var captured = await authority.CaptureCredentialAsync(User, ct);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        return Render(await commands.ReplaceWorkflowOpeningAsync(id, request, captured.Result, ct));
    }

    [HttpPost("{id}/reconcile-opening-recovery")]
    public async Task<IActionResult> ReconcileOpeningRecovery(string id, [FromBody] HoldWorkflowOpeningRecoveryLookup request, CancellationToken ct)
    {
        var captured = await authority.CaptureCredentialAsync(User, ct);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        var result = await commands.ReconcileWorkflowRecoveryAsync(id, request, captured.Result, ct);
        return result.IsError ? BadRequest(result) : Ok(result);
    }

    [HttpPost("{id}/withdraw-opening"), EnableRateLimiting("financial")]
    public async Task<IActionResult> WithdrawOpening(string id, [FromBody] HoldRecoveryRequest request, CancellationToken ct)
    {
        var captured = await authority.CaptureCredentialAsync(User, ct);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        return Render(await commands.WithdrawWorkflowOpeningAsync(id, request, captured.Result, ct));
    }

    [HttpPost("{id}/replace"), EnableRateLimiting("financial")]
    public async Task<IActionResult> Replace(string id, [FromBody] HoldRecoveryRequest request, CancellationToken ct)
    {
        var captured = await authority.CaptureCredentialAsync(User, ct);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        return Render(await commands.ReplaceAsync(id, request, captured.Result, ct));
    }

    [HttpPost("{id}/cancel"), EnableRateLimiting("financial")]
    public async Task<IActionResult> Cancel(string id, [FromBody] HoldRecoveryRequest request, CancellationToken ct)
    {
        var captured = await authority.CaptureCredentialAsync(User, ct);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        var denied = await RequireStepUpForExistingAsync("hold.cancel", id, request.RequestId, new JsonObject
        {
            ["version"] = request.Version,
            ["reason"] = request.Reason,
        }, ct);
        if (denied is not null) return denied;
        return Render(await commands.CancelAsync(id, request, captured.Result, ct));
    }

    /// <summary>Accept/cancel act on a stored hold: its asset, amount and ids are read from the server, never from the request body.</summary>
    private async Task<IActionResult?> RequireStepUpForExistingAsync(string actionKind, string commandId, Guid requestId,
        JsonObject requestDetail, CancellationToken ct)
    {
        if (Actor() is not { } actor) return Unauthorized();
        var current = await commands.GetAsync(commandId, actor, User.GetActingTenantId(), ct);
        if (current.IsError || current.Result is not { } view) return NotFound(current);
        requestDetail["operationId"] = view.OperationId;
        requestDetail["holdRecordId"] = view.HoldRecordId;
        requestDetail["beneficiaryUserId"] = view.BeneficiaryUserId.ToString("N");
        return await RequireStepUpAsync(actionKind, view.HoldRecordId, StepUpTenant(view.TenantId ?? view.CustodyTenantId), view.Asset, view.QuantityBaseUnits,
            $"{actionKind}:{view.OperationId}:{requestId:N}", requestDetail, ct);
    }

    /// <summary>
    /// Server-side step-up gate: the signed detail is rebuilt here from the hold being executed, so the approval the person
    /// saw on the device is the exact hold that runs. Null means proceed; otherwise the 403 <c>STEP_UP_REQUIRED</c> answer.
    /// </summary>
    private async Task<IActionResult?> RequireStepUpAsync(string actionKind, string holdId, string tenant, HoldAssetIdentity asset,
        string? quantityBaseUnits, string idempotencyKey, JsonObject detail, CancellationToken ct)
    {
        if (Actor() is not { } actor) return Unauthorized();
        detail["chainType"] = asset.ChainType;
        detail["network"] = asset.Network.ToString();
        detail["assetId"] = asset.AssetId;
        detail["protocolIdentity"] = asset.ProtocolIdentity;
        detail["holdingAddress"] = asset.HoldingAddress;
        var approval = Request.Headers[StepUpErrorCodes.ApprovalHeader].FirstOrDefault();
        var decision = await stepUp.RequireAsync(new StepUpRequirement(actor, tenant, actionKind, "hold", holdId, quantityBaseUnits,
            asset.AssetId, $"{actionKind.Replace('.', ' ')} {holdId}", detail, idempotencyKey), approval, ct);
        return decision.IsAllowed ? null : StatusCode(StatusCodes.Status403Forbidden, decision.ToBody());
    }

    /// <summary>The tenant the hold belongs to; a hold with no tenant is signed as the explicit <c>platform</c> scope, never left blank.</summary>
    private static string StepUpTenant(Guid? tenantId) => tenantId?.ToString("N") ?? ApprovalEnvelope.PlatformTenant;

    private static JsonObject StartDetail(HoldCommandIntent intent) => new()
    {
        ["kind"] = intent.Kind,
        ["requestKey"] = intent.RequestKey,
        ["ownerUserId"] = intent.OwnerUserId.ToString("N"),
        ["tenantId"] = intent.TenantId?.ToString("N"),
        ["custodyTenantId"] = intent.CustodyTenantId?.ToString("N"),
        ["beneficiaryUserId"] = intent.Definition?.BeneficiaryUserId.ToString("N"),
        ["fundingSource"] = intent.Definition?.FundingSource,
        ["releaseNotBefore"] = intent.Definition?.ReleaseNotBefore?.ToUnixTimeSeconds(),
        ["autoRelease"] = intent.Definition?.AutoRelease,
    };

    private Guid? Actor() => Guid.TryParse(User.FindFirstValue("UserId") ?? User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? User.FindFirstValue("sub"), out var id) && id != Guid.Empty ? id : null;

    private IActionResult Render(AZOAResult<HoldCommandView> result)
        => result.IsError ? BadRequest(result) : result.Result?.State is "Completed" or "Cancelled" or "FailedNoEffect" ? Ok(result) : Accepted(result);
}
