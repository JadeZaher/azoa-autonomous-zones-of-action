using System.Text.Json;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Signing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AZOA.WebAPI.Services.NodeAdmin;

namespace AZOA.WebAPI.Controllers.Admin;

/// <summary>Explicit operator consent and recovery for the original platform genesis operation.</summary>
[ApiController, Authorize(Policy = "Operator"), Route("api/admin/platform-token/creation/{id}")]
public sealed class PlatformGenesisRecoveryController(IFungibleCreationStore store, IFungibleCreationService lifecycle,
    SigningAdmissionAuthorityFactory credentials) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(string id)
        => await OwnsGenesisAsync(id) is { } actor ? Render(await lifecycle.GetAsync(id, actor, null, HttpContext.RequestAborted)) : NotFound();

    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh(string id)
        => await OwnsGenesisAsync(id) is { } actor ? Render(await lifecycle.RefreshAsync(id, actor, null, HttpContext.RequestAborted)) : NotFound();

    /// <summary>Dry run of the frozen genesis on the bound provider (exact fields, fee, reserved balance, validity); writes nothing.</summary>
    [HttpGet("preview")]
    public async Task<IActionResult> Preview(string id)
    {
        if (await OwnsGenesisAsync(id) is not { } actor) return NotFound();
        var preview = await lifecycle.PreviewGenesisAsync(id, actor, HttpContext.RequestAborted);
        return preview.IsError ? BadRequest(preview) : Ok(preview);
    }

    /// <summary>Single irreversible genesis consent: dedupe, quote, prepare, submit, bounded wait and verify; see Services/Fungible/AGENTS.md §genesis-single-confirm.</summary>
    [HttpPost("confirm"), Authorize(Policy = "RecentNodeOperatorSession")]
    public async Task<IActionResult> Confirm(string id, [FromBody] FungibleGenesisConfirmRequest request)
    {
        if (await OwnsGenesisAsync(id) is null) return NotFound();
        var captured = await credentials.CaptureCredentialAsync(User, HttpContext.RequestAborted);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        return Render(await lifecycle.ConfirmGenesisAsync(id, request, captured.Result, HttpContext.RequestAborted));
    }

    // Follow-up: quote, accept-quote, authorize-and-accept and continue are superseded by confirm and leave the operator UI; remove once no client calls them.
    [HttpPost("quote"), Authorize(Policy = "RecentNodeOperatorSession")]
    public async Task<IActionResult> Quote(string id)
        => await OwnsGenesisAsync(id) is { } actor ? Render(await lifecycle.OfferQuoteAsync(id, actor, null, HttpContext.RequestAborted)) : NotFound();

    [HttpPost("accept-quote"), Authorize(Policy = "RecentNodeOperatorSession")]
    public async Task<IActionResult> Accept(string id, [FromBody] FungibleQuoteAcceptance request)
        => await OwnsGenesisAsync(id) is { } actor
            ? Render(await lifecycle.AcceptQuoteAsync(id, actor, null, request.Version, request.QuoteId, HttpContext.RequestAborted)) : NotFound();

    /// <summary>One-call consent: re-binds this fresh operator credential, offers a fresh quote and accepts it within the supplied caps. Never signs or broadcasts.</summary>
    [HttpPost("authorize-and-accept"), Authorize(Policy = "RecentNodeOperatorSession")]
    public async Task<IActionResult> AuthorizeAndAccept(string id, [FromBody] FungibleAuthorizeAcceptRequest request)
    {
        if (await OwnsGenesisAsync(id) is not { } actor) return NotFound();
        var captured = await credentials.CaptureCredentialAsync(User, HttpContext.RequestAborted);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        return Render(await lifecycle.AuthorizeAndAcceptAsync(id, actor, null, captured.Result, request, HttpContext.RequestAborted));
    }

    [HttpPost("continue"), Authorize(Policy = "RecentNodeOperatorSession")]
    public async Task<IActionResult> Continue(string id, [FromBody] FungibleContinuationRequest request)
    {
        if (await OwnsGenesisAsync(id) is not { } actor) return NotFound();
        var captured = await credentials.CaptureCredentialAsync(User, HttpContext.RequestAborted);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        return Render(await lifecycle.ContinueAsync(id, actor, null, HttpContext.RequestAborted, captured.Result, request));
    }

    /// <summary>Discards a genesis claim that never reached the chain so a corrected definition can be claimed; see Services/Fungible/AGENTS.md §genesis-discard.</summary>
    [HttpPost("discard"), Authorize(Policy = "RecentNodeOperatorSession")]
    public async Task<IActionResult> Discard(string id, [FromBody] FungibleGenesisDiscardRequest request)
    {
        if (await OwnsGenesisAsync(id) is null) return NotFound();
        var captured = await credentials.CaptureCredentialAsync(User, HttpContext.RequestAborted);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        return Render(await lifecycle.DiscardGenesisAsync(id, request, captured.Result, HttpContext.RequestAborted));
    }

    [HttpPost("replace"), Authorize(Policy = "RecentNodeOperatorSession")]
    public async Task<IActionResult> Replace(string id, [FromBody] FungibleContinuationRequest request)
    {
        if (await OwnsGenesisAsync(id) is null) return NotFound();
        var captured = await credentials.CaptureCredentialAsync(User, HttpContext.RequestAborted);
        if (captured.IsError || captured.Result is null) return BadRequest(captured);
        return Render(await lifecycle.ReplaceAsync(id, request, captured.Result, HttpContext.RequestAborted));
    }

    private async Task<Guid?> OwnsGenesisAsync(string id)
    {
        if (!HttpContext.TryGetOperatorActor(out var operatorActor)) return null;
        var actor = operatorActor.SubjectUserId;
        var row = await store.GetAsync(id, HttpContext.RequestAborted);
        return row?.ActorUserId == actor.ToString("N") && row.TenantId is null
            && JsonSerializer.Deserialize<FungibleCreationCommand>(row.RequestJson)?.GenesisAuthority is not null ? actor : null;
    }

    private IActionResult Render(AZOAResult<FungibleCreationView> result)
        => result.IsError ? BadRequest(result) : result.Result?.State is "Completed" or "Cancelled" or "FailedNoEffect" ? Ok(result) : Accepted(result);
}
