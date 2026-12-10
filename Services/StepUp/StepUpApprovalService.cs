// SPDX-License-Identifier: UNLICENSED

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.StepUp;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.StepUp;

/// <inheritdoc/>
public sealed partial class StepUpApprovalService(
    IStepUpApprovalStore approvals,
    IStepUpDeviceStore devices,
    IStepUpWebhookStore webhooks,
    IStepUpOidcDirectory oidc,
    ApprovalVerifier verifier,
    IOptions<StepUpOptions> options,
    IConfiguration configuration,
    TimeProvider clock) : IStepUpApprovalService
{
    // The payload is stored at enqueue and signed at each delivery attempt, so exp must outlast the worker's retry horizon.
    private static readonly TimeSpan WebhookValidity = TimeSpan.FromHours(24);
    private const int MaxDetailBytes = 4096;
    private const int MaxSignatures = 8;
    private const int MaxSignatureLength = 8192;

    [GeneratedRegex("^(0|[1-9][0-9]{0,37})$")]
    private static partial Regex MinorUnitsPattern();

    [GeneratedRegex("^[A-Z0-9]{2,12}$")]
    private static partial Regex CurrencyPattern();

    /// <inheritdoc/>
    public async Task<AZOAResult<ApprovalCreatedResponse>> CreateForClientAsync(Guid tenantId, CreateApprovalRequest request,
        string? idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 200)
            return Fail<ApprovalCreatedResponse>("An Idempotency-Key header is required.", StepUpErrorCodes.InvalidRequest);
        if (!TryValidate(request, out var detail, out var amountMinor, out var currency))
            return Fail<ApprovalCreatedResponse>("The approval request is not valid.", StepUpErrorCodes.InvalidRequest);

        // Unknown client, retired client, foreign tenant and unknown subject are one answer: nothing is confirmed to a caller.
        var client = await oidc.GetActiveClientAsync(request.ClientId, ct);
        // A client with no tenant cannot request money-bearing approvals: the signed detail must name a tenant.
        if (client is null || string.IsNullOrEmpty(client.TenantId) || client.TenantId != tenantId.ToString("N"))
            return Fail<ApprovalCreatedResponse>("No such subject.", StepUpErrorCodes.NotFound);
        var userId = await oidc.ResolveUserAsync(client.ClientId, request.Sub, ct);
        // Left the site or revoked consent: same answer as an unknown subject, so the RP learns nothing about devices.
        if (userId is null || !await oidc.HasLiveRelationshipAsync(client.ClientId, client.TenantId, userId, ct))
            return Fail<ApprovalCreatedResponse>("No such subject.", StepUpErrorCodes.NotFound);

        var device = await FindActiveDeviceAsync(userId, ct);
        if (device is null) return Fail<ApprovalCreatedResponse>("The subject has no enrolled device.", StepUpErrorCodes.NoEnrolledDevice);

        var scope = "client:" + client.ClientId;
        var digest = Sha256Hex(idempotencyKey);
        var existing = await approvals.FindByIdempotencyAsync(scope, digest, ct);
        if (existing is not null && !SameIntent(existing, userId, request, amountMinor, currency))
            return Fail<ApprovalCreatedResponse>("The Idempotency-Key was used for a different request.", AzoaErrorCodes.Conflict);

        var row = existing ?? await CreateAsync(new ApprovalSpec(userId, device.Id, "client", client.ClientId, client.TenantId,
            request.ActionKind, request.Summary, request.ResourceType, request.ResourceId, amountMinor, currency,
            detail, RequesterDetail(client), scope, digest), ct);
        return AZOAResult<ApprovalCreatedResponse>.Success(new ApprovalCreatedResponse(row.Id, row.ExpiresAt, row.Status));
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<ApprovalStatusResponse>> GetForClientAsync(Guid tenantId, string requestId, CancellationToken ct)
    {
        var row = await approvals.GetAsync(requestId, ct);
        if (row is null || row.RequesterKind != "client" || row.TenantId != tenantId.ToString("N"))
            return Fail<ApprovalStatusResponse>("No such approval.", StepUpErrorCodes.NotFound);
        row = await ExpireIfDueAsync(row, ct);
        return AZOAResult<ApprovalStatusResponse>.Success(Status(row));
    }

    /// <inheritdoc/>
    public async Task<StepUpApproval> CreateAsync(ApprovalSpec spec, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(spec.TenantId))
            throw new InvalidOperationException("A step-up approval must name the tenant it acts for.");
        var issuer = configuration["Oidc:Issuer"]
            ?? throw new InvalidOperationException("Oidc:Issuer is required to issue step-up approvals.");
        var now = Now();
        var requestId = Guid.NewGuid().ToString("N");
        var expiresAt = now + options.Value.ClampedApprovalTtl;
        var detail = ApprovalEnvelope.MergeDetail(spec.RelyingPartyDetail, spec.TenantId, spec.ResourceType, spec.ResourceId,
            spec.AmountMinor, spec.Currency, spec.ExtraDetail);
        var device = await devices.GetAsync(spec.DeviceId, ct);
        var built = device is not null
            ? ApprovalEnvelope.BuildV2(requestId, issuer, spec.UserId, spec.DeviceId,
                ApprovalEnvelope.ComputeKeySetDigest(StepUpDeviceRules.ParseKeys(device)),
                spec.ActionKind, spec.Summary, detail, now, expiresAt, spec.ClientId)
            : ApprovalEnvelope.Build(requestId, issuer, spec.UserId, spec.DeviceId,
                spec.ActionKind, spec.Summary, detail, now, expiresAt);
        var row = new StepUpApproval
        {
            Id = requestId,
            UserId = spec.UserId,
            DeviceId = spec.DeviceId,
            RequesterKind = spec.RequesterKind,
            ClientId = spec.ClientId,
            TenantId = spec.TenantId,
            ActionKind = spec.ActionKind,
            ResourceType = spec.ResourceType,
            ResourceId = spec.ResourceId,
            AmountMinor = spec.AmountMinor,
            Currency = spec.Currency,
            RequestCanonical = built.Canonical,
            Digest = built.Digest,
            Status = "pending",
            IdempotencyScope = spec.IdempotencyScope,
            IdempotencyDigest = spec.IdempotencyDigest,
            IssuedAt = now,
            ExpiresAt = expiresAt,
        };
        if (await approvals.TryCreateAsync(row, ct)) return row;
        // Lost the unique (scope, digest) race: the winner's row is the idempotent answer.
        return await approvals.FindByIdempotencyAsync(spec.IdempotencyScope, spec.IdempotencyDigest, ct)
            ?? throw new InvalidOperationException("Approval creation conflicted without a stored row.");
    }

    /// <inheritdoc/>
    public async Task<StepUpDevice?> FindActiveDeviceAsync(string userId, CancellationToken ct)
        => (await devices.ListForUserAsync(userId, ct)).LastOrDefault(device => StepUpDeviceRules.IsUsable(device, clock.GetUtcNow()));

    /// <inheritdoc/>
    public async Task<AZOAResult<IReadOnlyList<DevicePendingApproval>>> ListForDeviceAsync(string deviceId, string? deviceToken, CancellationToken ct)
    {
        if (await AuthenticateAsync(deviceId, deviceToken, ct) is null)
            return Fail<IReadOnlyList<DevicePendingApproval>>("Device not authenticated.", StepUpErrorCodes.Unauthorized);
        var rows = await approvals.ListPendingForDeviceAsync(deviceId, clock.GetUtcNow(), ct);
        IReadOnlyList<DevicePendingApproval> list = rows
            .Select(row => new DevicePendingApproval(row.Id, JsonDocument.Parse(row.RequestCanonical).RootElement.Clone()))
            .ToList();
        return AZOAResult<IReadOnlyList<DevicePendingApproval>>.Success(list);
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<ApprovalStatusResponse>> DecideAsync(string deviceId, string? deviceToken, string requestId,
        IReadOnlyList<SignatureEntryDto> signatures, CancellationToken ct)
    {
        var device = await AuthenticateAsync(deviceId, deviceToken, ct);
        if (device is null) return Fail<ApprovalStatusResponse>("Device not authenticated.", StepUpErrorCodes.Unauthorized);
        if (signatures.Count is 0 or > MaxSignatures || signatures.Any(entry => entry.Sig is null || entry.Sig.Length > MaxSignatureLength))
            return Fail<ApprovalStatusResponse>("Signatures are required.", StepUpErrorCodes.InvalidRequest);

        var gate = await LoadDecidableAsync(deviceId, requestId, ct);
        if (gate.Failure is not null) return gate.Failure;
        var row = gate.Row!;

        var enrolled = StepUpDeviceRules.ParseKeys(device);
        var expectedAudience = ExtractStringField(row.RequestCanonical, "context") == ApprovalEnvelope.ContextV2 ? row.ClientId : null;
        var failure = verifier.Verify(row.RequestCanonical, enrolled, options.Value.RequiredAlgorithms, signatures,
            clock.GetUtcNow().ToUnixTimeSeconds(), expectedAudience);
        if (failure == "EXPIRED") return await ExpireAsync(row, ct);
        if (failure is not null) return Fail<ApprovalStatusResponse>("The approval could not be verified.", failure);

        var saved = await approvals.TryTransitionAsync(row, "approved", JsonSerializer.Serialize(signatures), Now(), ct);
        if (saved is null) return Fail<ApprovalStatusResponse>("The approval was already decided.", StepUpErrorCodes.AlreadyDecided);
        await PublishAsync(saved, ct);
        return AZOAResult<ApprovalStatusResponse>.Success(Status(saved));
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<ApprovalStatusResponse>> RejectAsync(string deviceId, string? deviceToken, string requestId, CancellationToken ct)
    {
        if (await AuthenticateAsync(deviceId, deviceToken, ct) is null)
            return Fail<ApprovalStatusResponse>("Device not authenticated.", StepUpErrorCodes.Unauthorized);
        var gate = await LoadDecidableAsync(deviceId, requestId, ct);
        if (gate.Failure is not null) return gate.Failure;
        var saved = await approvals.TryTransitionAsync(gate.Row!, "rejected", null, Now(), ct);
        if (saved is null) return Fail<ApprovalStatusResponse>("The approval was already decided.", StepUpErrorCodes.AlreadyDecided);
        await PublishAsync(saved, ct);
        return AZOAResult<ApprovalStatusResponse>.Success(Status(saved));
    }

    // Status codes mirror home-node: unknown 404, decided 409, expired 410 (flipping to expired).
    private async Task<(StepUpApproval? Row, AZOAResult<ApprovalStatusResponse>? Failure)> LoadDecidableAsync(
        string deviceId, string requestId, CancellationToken ct)
    {
        var row = await approvals.GetAsync(requestId, ct);
        if (row is null || row.DeviceId != deviceId)
            return (null, Fail<ApprovalStatusResponse>("No such approval.", StepUpErrorCodes.NotFound));
        if (row.Status == "expired") return (null, Fail<ApprovalStatusResponse>("The approval expired.", StepUpErrorCodes.Expired));
        if (row.Status != "pending") return (null, Fail<ApprovalStatusResponse>("The approval was already decided.", StepUpErrorCodes.AlreadyDecided));
        if (clock.GetUtcNow() >= row.ExpiresAt) return (null, await ExpireAsync(row, ct));
        return (row, null);
    }

    private async Task<AZOAResult<ApprovalStatusResponse>> ExpireAsync(StepUpApproval row, CancellationToken ct)
    {
        var expired = await approvals.TryTransitionAsync(row, "expired", null, Now(), ct);
        if (expired is not null) await PublishAsync(expired, ct);
        return Fail<ApprovalStatusResponse>("The approval expired.", StepUpErrorCodes.Expired);
    }

    private async Task<StepUpApproval> ExpireIfDueAsync(StepUpApproval row, CancellationToken ct)
    {
        if (row.Status != "pending" || clock.GetUtcNow() < row.ExpiresAt) return row;
        var expired = await approvals.TryTransitionAsync(row, "expired", null, Now(), ct);
        if (expired is null) return await approvals.GetAsync(row.Id, ct) ?? row;
        await PublishAsync(expired, ct);
        return expired;
    }

    private async Task<StepUpDevice?> AuthenticateAsync(string deviceId, string? deviceToken, CancellationToken ct)
    {
        var device = string.IsNullOrWhiteSpace(deviceId) ? null : await devices.GetAsync(deviceId, ct);
        return device is not null && OpaqueTokenDigest.Matches(device.TokenDigest, deviceToken)
            && StepUpDeviceRules.IsUsable(device, clock.GetUtcNow()) ? device : null;
    }

    /// <summary>Terminal transition outbox: only client-requested approvals whose client registered a webhook URL.</summary>
    private async Task PublishAsync(StepUpApproval row, CancellationToken ct)
    {
        if (row.RequesterKind != "client" || row.ClientId is null) return;
        var client = await oidc.GetActiveClientAsync(row.ClientId, ct);
        var sub = await oidc.GetPairwiseSubAsync(row.ClientId, row.UserId, ct);
        if (client?.WebhookUrl is not { Length: > 0 } url || sub is null) return;
        var now = Now();
        var id = Guid.NewGuid().ToString("N");
        var payload = new Dictionary<string, object?>
        {
            ["iss"] = configuration["Oidc:Issuer"],
            ["aud"] = row.ClientId,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.Add(WebhookValidity).ToUnixTimeSeconds(),
            ["jti"] = id,
            ["type"] = "stepup.approval.decided",
            ["request_id"] = row.Id,
            ["status"] = row.Status,
            ["action_kind"] = row.ActionKind,
            ["resource_type"] = row.ResourceType,
            ["resource_id"] = row.ResourceId,
            ["sub"] = sub,
            ["digest"] = row.Digest,
        };
        await webhooks.EnqueueAsync(new StepUpWebhookDelivery
        {
            Id = id,
            ApprovalId = row.Id,
            ClientId = row.ClientId,
            Url = url,
            PayloadJson = JsonSerializer.Serialize(payload),
            NextAttemptAt = now,
            CreatedAt = now,
        }, ct);
    }

    private bool TryValidate(CreateApprovalRequest request, out System.Text.Json.Nodes.JsonObject? detail,
        out string? amountMinor, out string? currency)
    {
        detail = null;
        amountMinor = request.Amount?.MinorUnits;
        currency = request.Amount?.Currency;
        if (Blank(request.ClientId, 128) || Blank(request.Sub, 128) || Blank(request.ActionKind, 64)
            || Blank(request.Summary, 200) || Blank(request.ResourceType, 64) || Blank(request.ResourceId, 128))
            return false;
        if (IsReservedActionKind(request.ActionKind)) return false;
        if (request.Amount is not null
            && (!MinorUnitsPattern().IsMatch(request.Amount.MinorUnits ?? string.Empty)
                || !CurrencyPattern().IsMatch(request.Amount.Currency ?? string.Empty)))
            return false;
        if (request.Detail is not { } element) return true;
        return element.GetRawText().Length <= MaxDetailBytes && StepUpCanonicalJson.TryParseObject(element, out detail);
    }

    // Server-authored requester identity: signed into the envelope, and it overrides any RP detail key of the same name.
    private static JsonObject RequesterDetail(StepUpClient client) => new()
    {
        ["requester"] = new JsonObject
        {
            ["kind"] = "client",
            ["clientId"] = client.ClientId,
            ["name"] = client.DisplayName,
            ["verifiedDomain"] = client.VerifiedDomain,
        },
    };

    // AZOA-internal action kinds are never creatable by a relying party.
    private static bool IsReservedActionKind(string kind)
        => ReservedActionPrefixes.Any(prefix => kind.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] ReservedActionPrefixes = ["device.", "hold.", "payout.", "azoa."];

    private static bool Blank(string? value, int max) => string.IsNullOrWhiteSpace(value) || value.Length > max;

    private static bool SameIntent(StepUpApproval row, string userId, CreateApprovalRequest request, string? amountMinor, string? currency)
        => row.UserId == userId && row.ActionKind == request.ActionKind && row.ResourceType == request.ResourceType
           && row.ResourceId == request.ResourceId && row.AmountMinor == amountMinor && row.Currency == currency;

    private static readonly JsonSerializerOptions StoredSignatureJson = new() { PropertyNameCaseInsensitive = true };

    private static ApprovalStatusResponse Status(StepUpApproval row)
        => new(
            row.Id,
            row.Status,
            row.DecidedAt,
            row.Digest,
            string.IsNullOrEmpty(row.RequestCanonical) ? null : row.RequestCanonical,
            ParseSignatures(row.SignaturesJson),
            ExtractStringField(row.RequestCanonical, "keySetDigest"));

    private static IReadOnlyList<SignatureEntryDto>? ParseSignatures(string? signaturesJson)
    {
        if (string.IsNullOrWhiteSpace(signaturesJson)) return null;
        try { return JsonSerializer.Deserialize<List<SignatureEntryDto>>(signaturesJson, StoredSignatureJson); }
        catch (JsonException) { return null; }
    }

    private static string? ExtractStringField(string? requestCanonical, string field)
    {
        if (string.IsNullOrWhiteSpace(requestCanonical)) return null;
        try { return JsonNode.Parse(requestCanonical)?[field]?.GetValue<string>(); }
        catch (JsonException) { return null; }
    }

    private static AZOAResult<T> Fail<T>(string message, string code) => AZOAResult<T>.FailureWithCode(message, code);

    private static string Sha256Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // Whole seconds, so the stored timestamps equal the unix seconds inside the signed request.
    private DateTimeOffset Now() => DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().ToUnixTimeSeconds());
}
