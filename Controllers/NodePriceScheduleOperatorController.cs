// SPDX-License-Identifier: UNLICENSED

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Models.HostedSessions;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Fiat;
using AZOA.WebAPI.Services.Fiat;
using AZOA.WebAPI.Services.NodeAdmin;

namespace AZOA.WebAPI.Controllers;

/// <summary>What an operator sees when asking whether this node can take and credit a card payment.</summary>
public sealed record OperatorCheckoutCapabilities(HostedSessionCapabilities Rail, FiatCreditCapability NodeCredit);

/// <summary>
/// Operator-family routes for the NODE-WIDE price schedule and the on-ramp readiness read. The
/// tenant routes (<c>/api/fiat/price-schedule</c>, <c>/api/fiat/checkout/capabilities</c>) carry a bare
/// <c>[Authorize]</c>, which the node-operator token gate refuses by design, so the operator and named
/// node admins reach the same service through these. Scope is fixed to the node: there is no tenant
/// input, and the tenant routes still refuse a tenant credential writing the node default.
/// See <c>Services/NodeAdmin/AGENTS.md</c> §node-price-schedule.
/// </summary>
[ApiController]
[Route("api/operator/fiat")]
public sealed class NodePriceScheduleOperatorController : ControllerBase
{
    private const int MaxHistoryPageSize = 100;

    private readonly ITenantPriceScheduleStore _schedules;
    private readonly IValueRailProviderFactory _railFactory;
    private readonly FiatOptions _options;
    private readonly ILogger<NodePriceScheduleOperatorController> _logger;

    public NodePriceScheduleOperatorController(
        ITenantPriceScheduleStore schedules,
        IValueRailProviderFactory railFactory,
        FiatOptions options,
        ILogger<NodePriceScheduleOperatorController> logger)
    {
        _schedules = schedules ?? throw new ArgumentNullException(nameof(schedules));
        _railFactory = railFactory ?? throw new ArgumentNullException(nameof(railFactory));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Appends the next node-wide price version (or retires the price when <c>Retire</c> is set).</summary>
    [HttpPost("price-schedule")]
    [Authorize(Policy = "RecentNodeOperatorSession")]
    [EnableRateLimiting("financial")]
    [ProducesResponseType(typeof(AZOAResult<PriceScheduleResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<AZOAResult<PriceScheduleResponse>>> Register(
        [FromBody] PriceScheduleRegisterRequest request, CancellationToken ct)
    {
        if (request is null)
            return BadRequest(AZOAResult<PriceScheduleResponse>.FailureWithCode(
                "A price registration is required.", AzoaErrorCodes.InvalidRequest));

        if (!HttpContext.TryGetOperatorActor(out var actor))
            return Unauthorized(AZOAResult<PriceScheduleResponse>.FailureWithCode(
                "Invalid token.", AzoaErrorCodes.Forbidden));

        // Old price for the audit line; a failed read must not block a correction, the append-only
        // history still holds the previous row.
        var previous = (await _schedules.GetLatestAsync(
            PriceScheduleScope.Node, request.ChainType ?? string.Empty, request.AssetId ?? string.Empty, ct)).Result;

        var result = await _schedules.RegisterAsync(
            new PriceScheduleRegistration
            {
                ChainType = request.ChainType ?? string.Empty,
                AssetId = request.AssetId ?? string.Empty,
                CurrencyCode = request.CurrencyCode,
                UnitsPerMinorUnit = request.UnitsPerMinorUnit,
                Source = request.Source,
                Note = AttributeNote(request.Note, actor.AuditActor),
                DeclaredAt = request.DeclaredAt,
                ExpectedCurrentVersion = request.ExpectedCurrentVersion,
                Retire = request.Retire,
            },
            PriceScheduleScope.Node,
            tenantId: null,
            actor.SubjectUserId,
            ct);

        if (result.IsError || result.Result is null)
        {
            var failure = new AZOAResult<PriceScheduleResponse>
            {
                IsError = true,
                Message = result.Message,
                Code = result.Code,
            };

            return result.Code switch
            {
                AzoaErrorCodes.Conflict => Conflict(failure),
                AzoaErrorCodes.Forbidden => StatusCode(StatusCodes.Status403Forbidden, failure),
                _ => BadRequest(failure),
            };
        }

        var created = result.Result;
        _logger.LogWarning(
            "NodePriceRegistered by {Actor}: {ChainType}/{AssetId} v{PreviousVersion} ({PreviousRate}, {PreviousStatus}) -> "
            + "v{NewVersion} ({NewRate}, {NewStatus}); declared {DeclaredAt:o}, registered {RegisteredAt:o}.",
            actor.AuditActor,
            created.ChainType,
            created.AssetId,
            previous?.Version ?? 0,
            previous is null ? "none" : PriceScheduleMath.FormatRate(previous.UnitsPerMinorUnit),
            previous?.Status ?? "none",
            created.Version,
            PriceScheduleMath.FormatRate(created.UnitsPerMinorUnit),
            created.Status,
            created.DeclaredAt,
            created.RegisteredAt);

        return Ok(AZOAResult<PriceScheduleResponse>.Success(PriceScheduleResponse.From(created), result.Message));
    }

    /// <summary>The current node-wide price version, whatever its status.</summary>
    [HttpGet("price-schedule/{chainType}/{assetId}")]
    [Authorize(Policy = "Operator")]
    [ProducesResponseType(typeof(AZOAResult<PriceScheduleResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(AZOAResult<PriceScheduleResponse>), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AZOAResult<PriceScheduleResponse>>> GetCurrent(
        string chainType, string assetId, CancellationToken ct)
    {
        var result = await _schedules.GetLatestAsync(PriceScheduleScope.Node, chainType, assetId, ct);
        if (result.IsError)
            return BadRequest(new AZOAResult<PriceScheduleResponse>
            {
                IsError = true,
                Message = result.Message,
                Code = result.Code,
            });

        if (result.Result is null)
            return NotFound(AZOAResult<PriceScheduleResponse>.FailureWithCode(
                "No node-wide price is registered for that asset.", AzoaErrorCodes.NotFound));

        return Ok(AZOAResult<PriceScheduleResponse>.Success(PriceScheduleResponse.From(result.Result), "Success"));
    }

    /// <summary>Node-wide price history, newest first.</summary>
    [HttpGet("price-schedule/{chainType}/{assetId}/versions")]
    [Authorize(Policy = "Operator")]
    [ProducesResponseType(typeof(AZOAResult<IReadOnlyList<PriceScheduleResponse>>), StatusCodes.Status200OK)]
    public async Task<ActionResult<AZOAResult<IReadOnlyList<PriceScheduleResponse>>>> GetVersions(
        string chainType, string assetId, [FromQuery] int limit, CancellationToken ct)
    {
        var page = limit <= 0 ? MaxHistoryPageSize : Math.Min(limit, MaxHistoryPageSize);
        var result = await _schedules.ListVersionsAsync(PriceScheduleScope.Node, chainType, assetId, page, ct);
        if (result.IsError)
            return BadRequest(new AZOAResult<IReadOnlyList<PriceScheduleResponse>>
            {
                IsError = true,
                Message = result.Message,
                Code = result.Code,
            });

        return Ok(AZOAResult<IReadOnlyList<PriceScheduleResponse>>.Success(
            (result.Result ?? Array.Empty<RegisteredPriceSchedule>()).Select(PriceScheduleResponse.From).ToList(),
            "Success"));
    }

    /// <summary>Rail configuration plus whether this node can credit a direct (node-priced) payment right now, with the reason.</summary>
    [HttpGet("checkout-capabilities")]
    [Authorize(Policy = "Operator")]
    [ProducesResponseType(typeof(AZOAResult<OperatorCheckoutCapabilities>), StatusCodes.Status200OK)]
    public async Task<ActionResult<AZOAResult<OperatorCheckoutCapabilities>>> Capabilities(CancellationToken ct)
    {
        HostedSessionCapabilities rail;
        if (_railFactory.TryGetRailProvider(FiatRailIds.UsdRail, _options.ActiveEnvironment, out IValueRailProvider? provider)
            && provider is IFiatOnRampRail onRamp)
        {
            rail = onRamp.GetCapabilities();
        }
        else
        {
            rail = new HostedSessionCapabilities
            {
                ProviderKey = FiatRailIds.StripeProviderKey,
                FlowKind = HostedSessionFlowKinds.FiatCheckout,
                Available = false,
                MissingConfigurationKeys = _options.MissingKeysFor(_options.ActiveEnvironment),
                UnavailableReason = "Adding funds is not configured on this node.",
            };
        }

        var clock = HttpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var credit = await FiatCreditCapabilityProbe.ProbeAsync(
            HttpContext.RequestServices, clock.GetUtcNow(), tenantId: null, ct, forPayment: true);

        return Ok(AZOAResult<OperatorCheckoutCapabilities>.Success(
            new OperatorCheckoutCapabilities(rail, credit), "Success"));
    }

    /// <summary>Stamps who registered the price into the row's own note, so the append-only history names the actor.</summary>
    private static string AttributeNote(string? note, string actor)
    {
        var suffix = $" [by {actor}]";
        if (note?.Trim().Length > PriceScheduleLimits.MaxNoteLength)
            return note;
        var room = PriceScheduleLimits.MaxNoteLength - suffix.Length;
        var trimmed = note?.Trim() ?? string.Empty;
        if (trimmed.Length > room)
            trimmed = trimmed[..Math.Max(0, room)];
        return (trimmed + suffix).Trim();
    }
}
