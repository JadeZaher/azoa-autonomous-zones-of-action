// SPDX-License-Identifier: UNLICENSED

using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Managers;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Services.Reserve;
using AZOA.WebAPI.Services.Signing;
using AZOA.WebAPI.Services.NodeAdmin;

namespace AZOA.WebAPI.Controllers;

/// <summary>
/// The sponsorship moment: a consumer that has already decided the amounts and the rate calls
/// this, the sponsor's funds reach the project on chain, and the sponsor's units are either
/// theirs immediately or held for a window — all in one atomic group.
/// </summary>
/// <remarks>
/// <para><b>Consent is checked twice, on purpose.</b> Once here, before any side effect, and
/// again inside <c>KeyCustodyService</c> immediately before the key decrypt. The deep seam
/// alone only fires if something actually reaches custody, so a short-circuiting rail would
/// slip past it; the edge check alone cannot see what is ultimately signed. Both, or neither is
/// a control. This is the same arrangement <c>AllocationController</c> uses, for the same
/// reason.</para>
/// <para><b>IDOR:</b> the person an exchange is for is the route value. No body field can
/// redirect a sponsorship to a different account.</para>
/// </remarks>
[ApiController]
[Route("api/exchange")]
[Authorize]
public sealed class ExchangeController : ControllerBase
{
    /// <summary>Longest idempotency key this route will look up. Bounds the path segment.</summary>
    private const int MaxIdempotencyKeyLength = 128;

    private readonly IReserveExchangeManager _exchange;
    private readonly ITenantConsentGate? _consentGate;
    private readonly SigningAdmissionAuthorityFactory? _signing;
    private readonly ExchangeRetiredRowService? _retiredRows;
    private readonly IProjectTreasury? _projectTreasuries;
    private readonly IWalletStore? _wallets;
    private readonly IBlockchainProviderFactory? _providers;
    private readonly IPlatformTokenGenesis? _platformToken;

    /// <param name="consentGate">
    /// The live consent check (registered in <c>Program.cs</c>). Optional only so the type still
    /// constructs without a container; a request that reaches the exchange with no gate is
    /// REFUSED, never waved through.
    /// </param>
    /// <param name="signing">Captures the authenticated API-key credential an effectful exchange is journaled under.</param>
    /// <param name="retiredRows">Operator resolution of retired exchange rows; absent, those routes answer 503.</param>
    /// <param name="projectTreasuries">Tenant-scoped project treasury lookup for balance reconciliation.</param>
    /// <param name="wallets">Custodial wallet lookup for consented tenant holdings reads.</param>
    /// <param name="providers">Blockchain provider factory for live holdings balance reads.</param>
    /// <param name="platformToken">Platform token genesis reader for verified platform unit metadata.</param>
    public ExchangeController(IReserveExchangeManager exchange, ITenantConsentGate? consentGate = null,
        SigningAdmissionAuthorityFactory? signing = null, ExchangeRetiredRowService? retiredRows = null,
        IProjectTreasury? projectTreasuries = null, IWalletStore? wallets = null,
        IBlockchainProviderFactory? providers = null, IPlatformTokenGenesis? platformToken = null)
    {
        _exchange = exchange ?? throw new ArgumentNullException(nameof(exchange));
        _consentGate = consentGate;
        _signing = signing;
        _retiredRows = retiredRows;
        _projectTreasuries = projectTreasuries;
        _wallets = wallets;
        _providers = providers;
        _platformToken = platformToken;
    }

    /// <summary>Operator list of retired exchange rows that reconciliation will not close from the row alone.</summary>
    [HttpGet("operator/retired-rows")]
    [Authorize(Policy = "Operator")]
    public async Task<ActionResult<AZOAResult<IReadOnlyList<RetiredExchangeRowView>>>> ListRetiredRows(
        [FromQuery] int limit = 50, CancellationToken ct = default)
    {
        if (_retiredRows is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, AZOAResult<IReadOnlyList<RetiredExchangeRowView>>.FailureWithCode(
                "Retired exchange resolution is not wired on this node.", AzoaErrorCodes.DependencyUnavailable));
        return Ok(await _retiredRows.ListAsync(limit, ct));
    }

    /// <summary>
    /// Records an operator's audited resolution of one retired exchange row. It moves no value and no counter:
    /// reconciliation closes the row only when the observed chain outcome agrees.
    /// </summary>
    [HttpPost("operator/retired-rows/{operationId:guid}/resolve")]
    [Authorize(Policy = "Operator")]
    [Authorize(Policy = "RecentNodeOperatorSession")]
    [EnableRateLimiting("financial")]
    public async Task<ActionResult<AZOAResult<RetiredExchangeRowView>>> ResolveRetiredRow(
        Guid operationId, [FromBody] RetiredExchangeResolutionRequest request, CancellationToken ct)
    {
        if (_retiredRows is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, AZOAResult<RetiredExchangeRowView>.FailureWithCode(
                "Retired exchange resolution is not wired on this node.", AzoaErrorCodes.DependencyUnavailable));
        if (!HttpContext.TryGetOperatorActor(out var operatorActor))
            return Unauthorized(AZOAResult<RetiredExchangeRowView>.FailureWithCode("Invalid token.", AzoaErrorCodes.Forbidden));
        var result = await _retiredRows.ResolveAsync(operationId, request, operatorActor.SubjectUserId, ct);
        if (!result.IsError) return Ok(result);
        return result.Code switch
        {
            AzoaErrorCodes.NotFound => NotFound(result),
            AzoaErrorCodes.Conflict => Conflict(result),
            _ => BadRequest(result),
        };
    }

    /// <summary>
    /// Runs one exchange for the person named by the route. Idempotent on the
    /// <c>Idempotency-Key</c> header, partitioned by the caller's API key, so a redelivered
    /// request never sponsors twice. An optional <c>Admit-Before</c> header (RFC 3339 UTC) bounds
    /// when a new exchange may still be admitted; a replay is answered regardless of it.
    /// </summary>
    [HttpPost("{userId:guid}")]
    [EnableRateLimiting("financial")]
    public async Task<ActionResult<AZOAResult<ExchangeReceipt>>> Exchange(
        Guid userId,
        [FromBody] ExchangeRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        [FromHeader(Name = AdmitBeforeHeader.Name)] string? admitBefore,
        CancellationToken ct)
    {
        if (request is null)
        {
            return BadRequest(AZOAResult<ExchangeReceipt>.FailureWithCode(
                "An exchange request is required.", AzoaErrorCodes.InvalidRequest));
        }

        var identity = ResolveCaller(userId, idempotencyKey, admitBefore);
        if (identity.Error is not null)
            return identity.Error!;

        var caller = identity.Caller!;

        // Every preview is gated too: it reads the participant's identity readiness (and, with a
        // release mandate, their wallet), so an ungated quote is a per-person status oracle.
        var consentRefusal = await RequireLiveConsentAsync(userId, caller.ActingTenantId, ct);
        if (consentRefusal is not null)
            return consentRefusal;

        if (!request.PreviewOnly)
        {
            var captured = _signing is null ? null : await _signing.CaptureCredentialAsync(User, ct);
            if (captured is null || captured.IsError || captured.Result is null)
            {
                return StatusCode(StatusCodes.Status403Forbidden, AZOAResult<ExchangeReceipt>.FailureWithCode(
                    "The authenticated API-key credential could not be captured.", AzoaErrorCodes.Forbidden));
            }

            caller = new ExchangeCallerContext
            {
                ApiKeyId = caller.ApiKeyId,
                CallerUserId = caller.CallerUserId,
                ActingTenantId = caller.ActingTenantId,
                TargetUserId = caller.TargetUserId,
                ClientIdempotencyKey = caller.ClientIdempotencyKey,
                AdmitBefore = caller.AdmitBefore,
                Credential = captured.Result,
            };
        }

        var result = await _exchange.ExchangeAsync(request, caller, ct);
        return Translate(result);
    }

    /// <summary>
    /// The receipt for one exchange — the read surface a consumer reconciles against. Scoped to
    /// the API key and the identity that ran it.
    /// </summary>
    [HttpGet("receipt/{idempotencyKey}")]
    [EnableRateLimiting("financial")]
    public async Task<ActionResult<AZOAResult<ExchangeReceipt>>> GetReceipt(
        string idempotencyKey, CancellationToken ct)
    {
        var principal = ReadPrincipal();
        if (principal.Error is not null)
            return principal.Error!;

        if (!IsAcceptableIdempotencyKey(idempotencyKey))
        {
            return BadRequest(AZOAResult<ExchangeReceipt>.FailureWithCode(
                $"An idempotency key of 1-{MaxIdempotencyKeyLength} characters is required.",
                AzoaErrorCodes.InvalidRequest));
        }

        var result = await _exchange.GetReceiptAsync(
            new ExchangeReceiptQuery
            {
                ApiKeyId = principal.ApiKeyId,
                CallerUserId = principal.CallerUserId,
                ClientIdempotencyKey = idempotencyKey.Trim(),
            },
            ct);

        return Translate(result);
    }

    // ── Tenant-scoped read surfaces (OI-unblock for API-key consumers) ────────

    /// <summary>
    /// Verified platform-unit metadata (asset id, unit name, decimals, rail) for API-key exchange
    /// consumers. Reserve address and supply internals stay on the operator surface.
    /// </summary>
    [HttpGet("platform-unit")]
    [EnableRateLimiting("financial")]
    [ProducesResponseType(typeof(AZOAResult<ExchangePlatformUnitResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(AZOAResult<ExchangePlatformUnitResponse>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(AZOAResult<ExchangePlatformUnitResponse>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(AZOAResult<ExchangePlatformUnitResponse>), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AZOAResult<ExchangePlatformUnitResponse>>> GetPlatformUnit(
        CancellationToken ct)
    {
        var principal = TryResolveTenantPrincipal<ExchangePlatformUnitResponse>();
        if (principal.Error is not null)
            return principal.Error;

        if (_platformToken is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                AZOAResult<ExchangePlatformUnitResponse>.FailureWithCode(
                    "Platform token genesis state is not available on this node.",
                    AzoaErrorCodes.DependencyUnavailable));
        }

        var state = await _platformToken.GetStateAsync(ct);
        if (state.IsError || state.Result is null)
        {
            return state.Code switch
            {
                PlatformTokenGenesisCodes.NotGenesised => NotFound(
                    AZOAResult<ExchangePlatformUnitResponse>.FailureWithCode(
                        state.Message, AzoaErrorCodes.NotFound)),
                PlatformTokenGenesisCodes.SupplyUnavailable => StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    AZOAResult<ExchangePlatformUnitResponse>.FailureWithCode(
                        state.Message, AzoaErrorCodes.DependencyUnavailable)),
                _ => BadRequest(AZOAResult<ExchangePlatformUnitResponse>.FailureWithCode(
                    state.Message, state.Code ?? AzoaErrorCodes.InvalidRequest)),
            };
        }

        var def = state.Result.Definition;
        return Ok(AZOAResult<ExchangePlatformUnitResponse>.Success(
            new ExchangePlatformUnitResponse(
                def.AssetId,
                def.UnitName,
                def.Decimals,
                def.ChainType,
                def.Network,
                def.ActivatedAt),
            state.Message));
    }

    /// <summary>
    /// Reads the live on-chain balance for one of the calling tenant's own project treasuries.
    /// The tenant identity is derived strictly from the API-key principal; foreign or unowned
    /// treasuries return 404 rather than confirming existence.
    /// </summary>
    [HttpGet("treasuries/{chainType}/{projectReference}/balance")]
    [HttpGet("treasuries/{chainType}/{projectReference}/balance/{assetId}")]
    [EnableRateLimiting("financial")]
    [ProducesResponseType(typeof(AZOAResult<ExchangeProjectTreasuryBalanceResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(AZOAResult<ExchangeProjectTreasuryBalanceResponse>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(AZOAResult<ExchangeProjectTreasuryBalanceResponse>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(AZOAResult<ExchangeProjectTreasuryBalanceResponse>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(AZOAResult<ExchangeProjectTreasuryBalanceResponse>), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AZOAResult<ExchangeProjectTreasuryBalanceResponse>>> GetProjectTreasuryBalance(
        string chainType,
        string projectReference,
        string? assetId = null,
        CancellationToken ct = default)
    {
        var principal = TryResolveTenantPrincipal<ExchangeProjectTreasuryBalanceResponse>();
        if (principal.Error is not null)
            return principal.Error;

        if (string.IsNullOrWhiteSpace(chainType) || string.IsNullOrWhiteSpace(projectReference))
        {
            return BadRequest(AZOAResult<ExchangeProjectTreasuryBalanceResponse>.FailureWithCode(
                "A chainType and projectReference are required.", AzoaErrorCodes.InvalidRequest));
        }

        if (_projectTreasuries is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                AZOAResult<ExchangeProjectTreasuryBalanceResponse>.FailureWithCode(
                    "Project treasury balance reads are not wired on this node.",
                    AzoaErrorCodes.DependencyUnavailable));
        }

        var normalizedAssetId = string.IsNullOrWhiteSpace(assetId) ? null : assetId.Trim();
        var reference = new ProjectTreasuryReference(chainType.Trim(), principal.TenantId, projectReference.Trim());

        var account = await _projectTreasuries.FindAsync(reference, ct);
        if (account.IsError || account.Result is null || account.Result.TenantId != principal.TenantId)
        {
            return NotFound(AZOAResult<ExchangeProjectTreasuryBalanceResponse>.FailureWithCode(
                "No project treasury exists for that tenant and project reference.",
                AzoaErrorCodes.NotFound));
        }

        var balance = await _projectTreasuries.GetBalanceAsync(reference, normalizedAssetId, ct);
        if (balance.IsError || string.IsNullOrWhiteSpace(balance.Result))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                AZOAResult<ExchangeProjectTreasuryBalanceResponse>.FailureWithCode(
                    string.IsNullOrWhiteSpace(balance.Message)
                        ? "The chain balance for this project treasury is currently unavailable."
                        : balance.Message,
                    AzoaErrorCodes.DependencyUnavailable));
        }

        return Ok(AZOAResult<ExchangeProjectTreasuryBalanceResponse>.Success(
            new ExchangeProjectTreasuryBalanceResponse(
                account.Result.ProjectReference,
                account.Result.ChainType,
                account.Result.Address,
                normalizedAssetId,
                balance.Result.Trim(),
                DateTimeOffset.UtcNow),
            "Success"));
    }

    /// <summary>
    /// Reads one live asset holding from a consented participant's wallet on <paramref name="chainType"/>.
    /// Enforces the exact same <see cref="ITenantConsentGate"/> check as an exchange so a tenant can
    /// read holdings only while live consent covers <see cref="ReserveExchangeManager.ExchangeSigningScope"/>.
    /// </summary>
    [HttpGet("holdings/{userId:guid}/{chainType}/{assetId}")]
    [EnableRateLimiting("financial")]
    [ProducesResponseType(typeof(AZOAResult<ExchangeParticipantHoldingResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(AZOAResult<ExchangeParticipantHoldingResponse>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(AZOAResult<ExchangeParticipantHoldingResponse>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(AZOAResult<ExchangeParticipantHoldingResponse>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(AZOAResult<ExchangeParticipantHoldingResponse>), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AZOAResult<ExchangeParticipantHoldingResponse>>> GetParticipantHolding(
        Guid userId,
        string chainType,
        string assetId,
        CancellationToken ct = default)
    {
        var principal = TryResolveTenantPrincipal<ExchangeParticipantHoldingResponse>();
        if (principal.Error is not null)
            return principal.Error;

        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(chainType) || string.IsNullOrWhiteSpace(assetId))
        {
            return BadRequest(AZOAResult<ExchangeParticipantHoldingResponse>.FailureWithCode(
                "userId, chainType, and assetId are required.", AzoaErrorCodes.InvalidRequest));
        }

        var consentRefusal = await RequireLiveConsentAsync<ExchangeParticipantHoldingResponse>(userId, principal.TenantId, ct);
        if (consentRefusal is not null)
            return consentRefusal;

        if (_wallets is null || _providers is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                AZOAResult<ExchangeParticipantHoldingResponse>.FailureWithCode(
                    "Holdings reads are not wired on this node.",
                    AzoaErrorCodes.DependencyUnavailable));
        }

        var walletsResult = await _wallets.GetByUserAsync(userId, ct);
        if (walletsResult.IsError)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                AZOAResult<ExchangeParticipantHoldingResponse>.FailureWithCode(
                    "Unable to inspect participant wallets on this node.",
                    AzoaErrorCodes.DependencyUnavailable));
        }

        var requestedChain = chainType.Trim();
        var wallet = (walletsResult.Result ?? [])
            .Where(w => string.Equals(w.ChainType, requestedChain, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(w => w.IsDefault)
            .FirstOrDefault();

        if (wallet is null || string.IsNullOrWhiteSpace(wallet.Address))
        {
            return NotFound(AZOAResult<ExchangeParticipantHoldingResponse>.FailureWithCode(
                "No wallet exists for this participant on the requested chain.",
                AzoaErrorCodes.NotFound));
        }

        IBlockchainProvider provider;
        try
        {
            provider = _providers.GetProvider(wallet.ChainType, _providers.DefaultNetwork);
        }
        catch (BlockchainProviderNotFoundException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                AZOAResult<ExchangeParticipantHoldingResponse>.FailureWithCode(
                    $"No blockchain provider is registered for chain '{wallet.ChainType}'.",
                    AzoaErrorCodes.DependencyUnavailable));
        }

        var normalizedAssetId = assetId.Trim();
        var balance = await provider.GetBalanceAsync(wallet.Address, normalizedAssetId, ct);
        if (balance.IsError || string.IsNullOrWhiteSpace(balance.Result))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                AZOAResult<ExchangeParticipantHoldingResponse>.FailureWithCode(
                    string.IsNullOrWhiteSpace(balance.Message)
                        ? "The live holding balance could not be read from the chain."
                        : balance.Message,
                    AzoaErrorCodes.DependencyUnavailable));
        }

        return Ok(AZOAResult<ExchangeParticipantHoldingResponse>.Success(
            new ExchangeParticipantHoldingResponse(
                userId,
                wallet.ChainType,
                normalizedAssetId,
                wallet.Address,
                balance.Result.Trim(),
                DateTimeOffset.UtcNow),
            "Success"));
    }

    // ── Principal ─────────────────────────────────────────────────────────────

    private (Guid TenantId, ActionResult<AZOAResult<T>>? Error) TryResolveTenantPrincipal<T>()
    {
        var principal = ReadPrincipal<T>();
        if (principal.Error is not null)
            return (Guid.Empty, principal.Error);

        var claimedTenantId = User.GetActingTenantId();
        if (claimedTenantId is { } fromClaim && fromClaim != principal.CallerUserId)
        {
            return (Guid.Empty, StatusCode(StatusCodes.Status403Forbidden,
                AZOAResult<T>.FailureWithCode(
                    "The exchange principal names two different acting tenants.",
                    AzoaErrorCodes.Forbidden)));
        }

        return (principal.CallerUserId, null);
    }

    /// <summary>
    /// The caller context an exchange runs under, or the refusal that stopped it. Every field
    /// comes from the authenticated principal and the route; none comes from the body.
    /// </summary>
    private (ExchangeCallerContext? Caller, ActionResult<AZOAResult<ExchangeReceipt>>? Error) ResolveCaller(
        Guid userId, string? idempotencyKey, string? admitBefore)
    {
        var principal = ReadPrincipal();
        if (principal.Error is not null)
            return (null, principal.Error);

        if (!IsAcceptableIdempotencyKey(idempotencyKey))
        {
            return (null, BadRequest(AZOAResult<ExchangeReceipt>.FailureWithCode(
                "An Idempotency-Key header of 1-" + MaxIdempotencyKeyLength + " characters is required. "
                + "Two identical sponsorships are a normal thing to want, so the node will not guess "
                + "whether a repeat is a retry or a second one.",
                AzoaErrorCodes.InvalidRequest)));
        }

        // Refused, never ignored: dropping a malformed deadline would silently remove the bound the caller relies on.
        if (!AdmitBeforeHeader.TryParse(admitBefore, out var deadline))
        {
            return (null, BadRequest(AZOAResult<ExchangeReceipt>.FailureWithCode(
                "The Admit-Before header must be an RFC 3339 UTC timestamp, for example 2026-10-28T12:00:00Z.",
                AzoaErrorCodes.InvalidRequest)));
        }

        // The acting tenant comes from the principal alone; no request field participates. An
        // API key is a machine credential acting on somebody else's account, so it is ALWAYS
        // treated as acting for the route-supplied person and the consent check can never be
        // skipped by a principal that merely lacks a claim.
        var claimedTenantId = User.GetActingTenantId();
        if (claimedTenantId is { } fromClaim && fromClaim != principal.CallerUserId)
        {
            return (null, StatusCode(StatusCodes.Status403Forbidden,
                AZOAResult<ExchangeReceipt>.FailureWithCode(
                    "The exchange principal names two different acting tenants.",
                    AzoaErrorCodes.Forbidden)));
        }

        return (new ExchangeCallerContext
        {
            ApiKeyId = principal.ApiKeyId,
            CallerUserId = principal.CallerUserId,
            ActingTenantId = principal.CallerUserId,
            TargetUserId = userId,
            ClientIdempotencyKey = idempotencyKey!.Trim(),
            AdmitBefore = deadline,
        }, null);
    }

    /// <summary>
    /// The API-key identity behind this call, or the refusal. An exchange moves a person's
    /// funds on a consumer's instruction, so only an API-key principal carrying the exchange
    /// scope reaches the manager.
    /// </summary>
    private (Guid ApiKeyId, Guid CallerUserId, ActionResult<AZOAResult<ExchangeReceipt>>? Error) ReadPrincipal()
        => ReadPrincipal<ExchangeReceipt>();

    private (Guid ApiKeyId, Guid CallerUserId, ActionResult<AZOAResult<T>>? Error) ReadPrincipal<T>()
    {
        if (User.Identity?.IsAuthenticated != true)
        {
            return (Guid.Empty, Guid.Empty, Unauthorized(
                AZOAResult<T>.FailureWithCode("Invalid token.", AzoaErrorCodes.Forbidden)));
        }

        if (!string.Equals(User.FindFirst("AuthMethod")?.Value, "ApiKey", StringComparison.OrdinalIgnoreCase))
        {
            return (Guid.Empty, Guid.Empty, StatusCode(StatusCodes.Status403Forbidden,
                AZOAResult<T>.FailureWithCode(
                    "An exchange requires an API-key principal.", AzoaErrorCodes.Forbidden)));
        }

        if (!User.HasScope(ReserveExchangeManager.ExchangeSigningScope))
        {
            return (Guid.Empty, Guid.Empty, StatusCode(StatusCodes.Status403Forbidden,
                AZOAResult<T>.FailureWithCode(
                    $"Caller lacks the '{ReserveExchangeManager.ExchangeSigningScope}' scope required to exchange.",
                    AzoaErrorCodes.Forbidden)));
        }

        if (!Guid.TryParse(User.FindFirst("ApiKeyId")?.Value, out var apiKeyId) || apiKeyId == Guid.Empty
            || !TryGetUserId(out var callerUserId))
        {
            return (Guid.Empty, Guid.Empty, Unauthorized(
                AZOAResult<T>.FailureWithCode(
                    "Invalid API-key identity.", AzoaErrorCodes.Forbidden)));
        }

        return (apiKeyId, callerUserId, null);
    }

    /// <summary>
    /// Refuses the exchange unless the person has a LIVE consent grant to this tenant covering
    /// the scope the exchange will sign under.
    /// </summary>
    /// <remarks>
    /// The probe is the very same <see cref="ITenantConsentGate"/> the custody seam calls, fed
    /// the same <see cref="SigningContext"/> shape, so the two checks cannot disagree about what
    /// "consented" means and the refusal lands in the same consent audit trail.
    /// </remarks>
    private Task<ActionResult<AZOAResult<ExchangeReceipt>>?> RequireLiveConsentAsync(
        Guid targetUserId, Guid actingTenantId, CancellationToken ct)
        => RequireLiveConsentAsync<ExchangeReceipt>(targetUserId, actingTenantId, ct);

    private async Task<ActionResult<AZOAResult<T>>?> RequireLiveConsentAsync<T>(
        Guid targetUserId, Guid actingTenantId, CancellationToken ct)
    {
        var scope = ReserveExchangeManager.ExchangeSigningScope;
        if (!AzoaScopes.IsScopeValidForOperation(ReserveExchangeManager.ChainOperationType, scope))
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                AZOAResult<T>.FailureWithCode(
                    "An exchange has no consent-checkable signing scope on this node.",
                    AzoaErrorCodes.Forbidden));
        }

        if (_consentGate is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                AZOAResult<T>.FailureWithCode(
                    "Consent cannot be verified; the exchange was refused.",
                    AzoaErrorCodes.DependencyUnavailable));
        }

        var probe = new SigningContext(targetUserId, Guid.Empty, IsPlatform: false)
            .ActingAs(actingTenantId, scope, targetUserId);

        var consent = await _consentGate.EnsureAllowedAsync(probe, ct);

        // Deliberately NOT a conditional expression. Its natural type would be bare
        // ActionResult, so the null arm reached ActionResult<T>'s implicit operator as a null
        // ActionResult and threw ArgumentNullException - meaning every consent-ALLOWED exchange
        // 500'd, while the refusal path this method was written for worked. Returning null from
        // its own statement types it as the nullable ActionResult<T>? and never converts.
        if (!consent.IsError)
            return null;

        return StatusCode(StatusCodes.Status403Forbidden,
            AZOAResult<T>.FailureWithCode(consent.Message, AzoaErrorCodes.Forbidden));
    }

    private static bool IsAcceptableIdempotencyKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;

        var trimmed = key.Trim();
        if (trimmed.Length > MaxIdempotencyKeyLength)
            return false;

        foreach (var character in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(character)
                && character is not ('-' or '_' or ':' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    private ActionResult<AZOAResult<ExchangeReceipt>> Translate(AZOAResult<ExchangeReceipt> result)
    {
        if (!result.IsError)
            return Ok(result);

        // Fail-closed identity readiness surfaces a KYC_FORBIDDEN: prefix.
        if (result.Message?.StartsWith(KycAuthorizationError.Forbidden, StringComparison.Ordinal) == true)
            return StatusCode(StatusCodes.Status403Forbidden, result);

        return result.Code switch
        {
            AzoaErrorCodes.NotFound => NotFound(result),
            AzoaErrorCodes.Forbidden => StatusCode(StatusCodes.Status403Forbidden, result),
            AzoaErrorCodes.OperationNotAllowed => StatusCode(StatusCodes.Status409Conflict, result),
            // 409 by contract, but its code is the proof: nothing was admitted under this request (Services/Reserve/AGENTS.md §admission-deadline).
            ConsumerSafeErrorCodes.AdmissionDeadlinePassed => StatusCode(StatusCodes.Status409Conflict, result),
            // A refusal that provably moved nothing is NOT a conflict. 409 says "this may
            // already have happened" and a consumer holding the seller's units must keep them
            // locked on it; 422 says "we read it and said no", which is safe to unlock on.
            ConsumerSafeErrorCodes.Declined =>
                StatusCode(StatusCodes.Status422UnprocessableEntity, result),
            AzoaErrorCodes.DependencyUnavailable => StatusCode(StatusCodes.Status503ServiceUnavailable, result),
            ConsumerSafeErrorCodes.RailUnavailable => StatusCode(StatusCodes.Status503ServiceUnavailable, result),
            ConsumerSafeErrorCodes.RailBusy => StatusCode(StatusCodes.Status503ServiceUnavailable, result),
            ConsumerSafeErrorCodes.SettlementPending => Accepted(result),
            // A place in the buy-back queue is an ACCEPTANCE, not a refusal. Nothing moved and
            // the units must STAY set aside, so this must never be 422 — that is the one status
            // a consumer may release a seller's units on, and releasing them destroys the place.
            BuyBackLiquidityPolicy.QueuedForFillCode => Accepted(result),
            _ => BadRequest(result),
        };
    }

    private bool TryGetUserId(out Guid userId)
    {
        var value = User.FindFirst("UserId")?.Value
                    ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                    ?? User.FindFirst("sub")?.Value;
        return Guid.TryParse(value, out userId) && userId != Guid.Empty;
    }
}

/// <summary>Verified platform-unit metadata surfaced to exchange API-key consumers.</summary>
public sealed record ExchangePlatformUnitResponse(
    string AssetId,
    string UnitName,
    int Decimals,
    string ChainType,
    string Network,
    DateTimeOffset? ActivatedAt);

/// <summary>Live on-chain balance of one tenant-owned project treasury.</summary>
public sealed record ExchangeProjectTreasuryBalanceResponse(
    string ProjectReference,
    string ChainType,
    string Address,
    string? AssetId,
    string BalanceBaseUnits,
    DateTimeOffset ObservedAt);

/// <summary>Live on-chain asset holding of a consented participant wallet.</summary>
public sealed record ExchangeParticipantHoldingResponse(
    Guid UserId,
    string ChainType,
    string AssetId,
    string WalletAddress,
    string BalanceBaseUnits,
    DateTimeOffset ObservedAt);
