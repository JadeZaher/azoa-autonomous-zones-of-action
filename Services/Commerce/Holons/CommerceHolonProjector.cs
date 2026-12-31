// SPDX-License-Identifier: UNLICENSED

using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.Commerce.Credentials;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;
using HolonRecord = AZOA.WebAPI.Persistence.SurrealDb.Models.Holon;

namespace AZOA.WebAPI.Services.Commerce.Holons;

public sealed record CommerceBrokerProjection(
    string BrokerId,
    string Environment,
    string? StripeAccountId = null,
    string? DisplayName = null);

public sealed record CommerceSubProductProjection(
    string BrokerId,
    string SubProductId,
    string Environment,
    string? DisplayName = null,
    string? Slug = null,
    string? LifecycleState = null,
    string? IdentityTenantId = null,
    string? StatementDescriptorSuffix = null);

public sealed record CommercePayeeProjection(
    string BrokerId,
    string PayeeId,
    string Environment,
    string? SubProductId = null,
    string? Subject = null,
    string? Kind = null,
    string? Status = null,
    string? ConnectedAccountId = null,
    bool HangUnderSubProduct = false,
    IReadOnlyList<Guid>? PeerHolonIds = null);

public sealed record CommerceEscrowHoldProjection(
    string BrokerId,
    string SubProductId,
    string Environment,
    string HoldId,
    string PaymentIntentId,
    string ExternalReferenceId,
    long AmountMinor,
    string Currency,
    string Status,
    string? PayeeId = null,
    long CapturedMinor = 0,
    long RefundedMinor = 0,
    long TransferredMinor = 0);

public sealed record CommerceSubscriptionProjection(
    string BrokerId,
    string SubProductId,
    string Environment,
    string SubscriptionId,
    string ExternalReferenceId,
    long AmountMinor,
    string Currency,
    string Status,
    string? StripeSubscriptionId = null,
    string? StripeCheckoutSessionId = null,
    string? PayeeId = null,
    bool CancelAtPeriodEnd = false);

public sealed record CommerceHolonProjectionResult(
    Guid HolonId,
    string HolonType,
    Guid? ParentHolonId,
    CommerceHolonLink Link);

/// <summary>Writes idempotent native SurrealDB <c>commerce_relates_holon</c> edges between projected holons.</summary>
public interface ICommerceHolonRelationWriter
{
    Task EnsureRelationAsync(Guid fromHolonId, Guid toHolonId, string kind, DateTimeOffset createdAt, CancellationToken ct = default);
}

/// <summary>SurrealDB implementation of <see cref="ICommerceHolonRelationWriter"/> using native <c>RELATE</c>.</summary>
public sealed class SurrealCommerceHolonRelationWriter(ISurrealExecutor executor) : ICommerceHolonRelationWriter
{
    private const string ExistsStatement =
        "SELECT VALUE kind FROM commerce_relates_holon WHERE in = $_in AND out = $_out AND kind = $_kind LIMIT 1";

    private readonly ISurrealExecutor _executor = executor ?? throw new ArgumentNullException(nameof(executor));

    /// <inheritdoc />
    public async Task EnsureRelationAsync(Guid fromHolonId, Guid toHolonId, string kind, DateTimeOffset createdAt, CancellationToken ct = default)
    {
        if (fromHolonId == Guid.Empty)
            throw new ArgumentException("Source holon id must be non-empty.", nameof(fromHolonId));
        if (toHolonId == Guid.Empty)
            throw new ArgumentException("Target holon id must be non-empty.", nameof(toHolonId));
        if (string.IsNullOrWhiteSpace(kind))
            throw new ArgumentException("Relation kind is required.", nameof(kind));

        var fromRecord = SurrealRecordId.Create(HolonRecord.SchemaNameConst, SurrealId.ToSurrealId(fromHolonId));
        var toRecord = SurrealRecordId.Create(HolonRecord.SchemaNameConst, SurrealId.ToSurrealId(toHolonId));
        var trimmedKind = kind.Trim();

        var existsQuery = SurrealQuery.Of(ExistsStatement)
            .WithParam("_in", fromRecord)
            .WithParam("_out", toRecord)
            .WithParam("_kind", trimmedKind);
        if ((await _executor.QueryAsync<string>(existsQuery, ct)).Any())
            return;

        try
        {
            var relate = SurrealQuery.Relate(fromRecord, CommerceRelatesHolon.SchemaNameConst, toRecord)
                .WithContent(new { kind = trimmedKind, created_at = createdAt });
            var response = await _executor.ExecuteAsync(relate, ct);
            response.EnsureAllOk();
        }
        catch (SurrealStatementException ex) when (SurrealIdempotencyLedger.IsUniqueViolation(ex.Message))
        {
            // Concurrent projection already created this exact edge.
        }
    }
}

/// <summary>Idempotently projects commerce domain entities into protected <c>Commerce*</c> holons, links, and edges.</summary>
public interface ICommerceHolonProjector
{
    Task<CommerceHolonProjectionResult> ProjectBrokerAsync(CommerceBrokerProjection input, CancellationToken ct = default);
    Task<CommerceHolonProjectionResult> ProjectSubProductAsync(CommerceSubProductProjection input, CancellationToken ct = default);
    Task<CommerceHolonProjectionResult> ProjectPayeeAsync(CommercePayeeProjection input, CancellationToken ct = default);
    Task<CommerceHolonProjectionResult> ProjectEscrowHoldAsync(CommerceEscrowHoldProjection input, CancellationToken ct = default);
    Task<CommerceHolonProjectionResult> ProjectSubscriptionAsync(CommerceSubscriptionProjection input, CancellationToken ct = default);
}

/// <summary>Default implementation of <see cref="ICommerceHolonProjector"/>.</summary>
public sealed class CommerceHolonProjector(
    IHolonStore holons,
    ICommerceMoneyStore moneyStore,
    ICommerceHolonRelationWriter relationWriter,
    TimeProvider? clock = null) : ICommerceHolonProjector
{
    private static readonly HashSet<string> ForbiddenMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "secret",
        "client_secret",
        "clientSecret",
        "claim_token",
        "claimToken",
        "token",
        "password",
        "api_key",
        "apiKey",
        "webhook_secret",
        "webhookSecret",
        "authorization",
        "private_key",
        "privateKey",
    };

    private readonly IHolonStore _holons = holons ?? throw new ArgumentNullException(nameof(holons));
    private readonly ICommerceMoneyStore _moneyStore = moneyStore ?? throw new ArgumentNullException(nameof(moneyStore));
    private readonly ICommerceHolonRelationWriter _relationWriter = relationWriter ?? throw new ArgumentNullException(nameof(relationWriter));
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<CommerceHolonProjectionResult> ProjectBrokerAsync(
        CommerceBrokerProjection input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var brokerId = Require(input.BrokerId, nameof(input.BrokerId));
        var env = NormalizeEnv(input.Environment);

        var metadata = BuildMetadata(
            ("brokerId", brokerId),
            ("environment", env),
            ("stripeAccountId", input.StripeAccountId));

        return await ProjectCoreAsync(
            entityKind: CommerceHolonTypes.EntityKinds.Broker,
            entityId: brokerId,
            brokerId: brokerId,
            subProductId: null,
            environment: env,
            holonType: CommerceHolonTypes.Broker,
            name: string.IsNullOrWhiteSpace(input.DisplayName) ? $"Commerce Broker ({env})" : input.DisplayName.Trim(),
            description: $"Commerce broker root for {env}.",
            parentHolonId: null,
            peerHolonIds: null,
            metadata: metadata,
            extraRelations: null,
            ct: ct);
    }

    /// <inheritdoc />
    public async Task<CommerceHolonProjectionResult> ProjectSubProductAsync(
        CommerceSubProductProjection input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var brokerId = Require(input.BrokerId, nameof(input.BrokerId));
        var subProductId = Require(input.SubProductId, nameof(input.SubProductId));
        var env = NormalizeEnv(input.Environment);

        var brokerHolonId = await ResolveOrDeterministicHolonIdAsync(
            CommerceHolonTypes.EntityKinds.Broker, brokerId, env, ct);

        var metadata = BuildMetadata(
            ("brokerId", brokerId),
            ("subProductId", subProductId),
            ("environment", env),
            ("slug", input.Slug),
            ("lifecycle", input.LifecycleState),
            ("identityTenantId", input.IdentityTenantId),
            ("descriptorSuffix", input.StatementDescriptorSuffix));

        return await ProjectCoreAsync(
            entityKind: CommerceHolonTypes.EntityKinds.SubProduct,
            entityId: subProductId,
            brokerId: brokerId,
            subProductId: subProductId,
            environment: env,
            holonType: CommerceHolonTypes.SubProduct,
            name: string.IsNullOrWhiteSpace(input.DisplayName) ? $"Sub-Product {subProductId}" : input.DisplayName.Trim(),
            description: $"Commerce sub-product projection ({env}).",
            parentHolonId: brokerHolonId,
            peerHolonIds: null,
            metadata: metadata,
            extraRelations: null,
            ct: ct);
    }

    /// <inheritdoc />
    public async Task<CommerceHolonProjectionResult> ProjectPayeeAsync(
        CommercePayeeProjection input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var brokerId = Require(input.BrokerId, nameof(input.BrokerId));
        var payeeId = Require(input.PayeeId, nameof(input.PayeeId));
        var env = NormalizeEnv(input.Environment);
        var subProductId = TrimOrNull(input.SubProductId);

        var brokerHolonId = await ResolveOrDeterministicHolonIdAsync(
            CommerceHolonTypes.EntityKinds.Broker, brokerId, env, ct);

        Guid? subProductHolonId = subProductId is null
            ? null
            : await ResolveOrDeterministicHolonIdAsync(
                CommerceHolonTypes.EntityKinds.SubProduct, subProductId, env, ct);

        var parentHolonId = input.HangUnderSubProduct && subProductHolonId.HasValue
            ? subProductHolonId.Value
            : brokerHolonId;

        var peers = new HashSet<Guid>();
        if (input.PeerHolonIds is not null)
        {
            foreach (var peer in input.PeerHolonIds)
            {
                if (peer != Guid.Empty)
                    peers.Add(peer);
            }
        }

        // In broker mode, sub-product membership is represented as peer links rather than parent ownership.
        if (!input.HangUnderSubProduct && subProductHolonId.HasValue)
            peers.Add(subProductHolonId.Value);

        var metadata = BuildMetadata(
            ("brokerId", brokerId),
            ("payeeId", payeeId),
            ("environment", env),
            ("subProductId", subProductId),
            ("subject", input.Subject),
            ("kind", input.Kind),
            ("status", input.Status),
            ("connectedAccountId", input.ConnectedAccountId));

        var extraRelations = peers
            .Select(peer => (FromPeer: true, Target: peer, Kind: CommerceHolonTypes.RelationKinds.PeerOf))
            .ToList();

        return await ProjectCoreAsync(
            entityKind: CommerceHolonTypes.EntityKinds.Payee,
            entityId: payeeId,
            brokerId: brokerId,
            subProductId: subProductId,
            environment: env,
            holonType: CommerceHolonTypes.Payee,
            name: $"Payee {payeeId}",
            description: $"Commerce payee projection ({env}).",
            parentHolonId: parentHolonId,
            peerHolonIds: peers.Count == 0 ? null : peers.Order().ToList(),
            metadata: metadata,
            extraRelations: extraRelations,
            ct: ct);
    }

    /// <inheritdoc />
    public async Task<CommerceHolonProjectionResult> ProjectEscrowHoldAsync(
        CommerceEscrowHoldProjection input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var brokerId = Require(input.BrokerId, nameof(input.BrokerId));
        var subProductId = Require(input.SubProductId, nameof(input.SubProductId));
        var env = NormalizeEnv(input.Environment);
        var holdId = Require(input.HoldId, nameof(input.HoldId));
        var paymentIntentId = Require(input.PaymentIntentId, nameof(input.PaymentIntentId));
        var externalRef = Require(input.ExternalReferenceId, nameof(input.ExternalReferenceId));
        var currency = Require(input.Currency, nameof(input.Currency)).ToLowerInvariant();
        var status = Require(input.Status, nameof(input.Status));

        var subProductHolonId = await ResolveOrDeterministicHolonIdAsync(
            CommerceHolonTypes.EntityKinds.SubProduct, subProductId, env, ct);

        Guid? payeeHolonId = null;
        var payeeId = TrimOrNull(input.PayeeId);
        if (payeeId is not null)
            payeeHolonId = await ResolveOrDeterministicHolonIdAsync(CommerceHolonTypes.EntityKinds.Payee, payeeId, env, ct);

        var metadata = BuildMetadata(
            ("brokerId", brokerId),
            ("subProductId", subProductId),
            ("environment", env),
            ("holdId", holdId),
            ("paymentIntentId", paymentIntentId),
            ("externalReferenceId", externalRef),
            ("amountMinor", input.AmountMinor.ToString()),
            ("capturedMinor", input.CapturedMinor.ToString()),
            ("refundedMinor", input.RefundedMinor.ToString()),
            ("transferredMinor", input.TransferredMinor.ToString()),
            ("currency", currency),
            ("status", status),
            ("payeeId", payeeId));

        var extraRelations = payeeHolonId.HasValue
            ? new List<(bool FromPeer, Guid Target, string Kind)>
            {
                (true, payeeHolonId.Value, CommerceHolonTypes.RelationKinds.HoldForPayee),
            }
            : null;

        return await ProjectCoreAsync(
            entityKind: CommerceHolonTypes.EntityKinds.Hold,
            entityId: holdId,
            brokerId: brokerId,
            subProductId: subProductId,
            environment: env,
            holonType: CommerceHolonTypes.EscrowHold,
            name: $"Escrow Hold {externalRef}",
            description: $"Commerce escrow hold projection ({env}).",
            parentHolonId: subProductHolonId,
            peerHolonIds: payeeHolonId.HasValue ? [payeeHolonId.Value] : null,
            metadata: metadata,
            extraRelations: extraRelations,
            ct: ct);
    }

    /// <inheritdoc />
    public async Task<CommerceHolonProjectionResult> ProjectSubscriptionAsync(
        CommerceSubscriptionProjection input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var brokerId = Require(input.BrokerId, nameof(input.BrokerId));
        var subProductId = Require(input.SubProductId, nameof(input.SubProductId));
        var env = NormalizeEnv(input.Environment);
        var subscriptionId = Require(input.SubscriptionId, nameof(input.SubscriptionId));
        var externalRef = Require(input.ExternalReferenceId, nameof(input.ExternalReferenceId));
        var currency = Require(input.Currency, nameof(input.Currency)).ToLowerInvariant();
        var status = Require(input.Status, nameof(input.Status));

        var subProductHolonId = await ResolveOrDeterministicHolonIdAsync(
            CommerceHolonTypes.EntityKinds.SubProduct, subProductId, env, ct);

        Guid? payeeHolonId = null;
        var payeeId = TrimOrNull(input.PayeeId);
        if (payeeId is not null)
            payeeHolonId = await ResolveOrDeterministicHolonIdAsync(CommerceHolonTypes.EntityKinds.Payee, payeeId, env, ct);

        var metadata = BuildMetadata(
            ("brokerId", brokerId),
            ("subProductId", subProductId),
            ("environment", env),
            ("subscriptionId", subscriptionId),
            ("externalReferenceId", externalRef),
            ("stripeSubscriptionId", input.StripeSubscriptionId),
            ("stripeCheckoutSessionId", input.StripeCheckoutSessionId),
            ("amountMinor", input.AmountMinor.ToString()),
            ("currency", currency),
            ("status", status),
            ("cancelAtPeriodEnd", input.CancelAtPeriodEnd ? "true" : "false"),
            ("payeeId", payeeId));

        var extraRelations = payeeHolonId.HasValue
            ? new List<(bool FromPeer, Guid Target, string Kind)>
            {
                (true, payeeHolonId.Value, CommerceHolonTypes.RelationKinds.SubscriptionForPayee),
            }
            : null;

        return await ProjectCoreAsync(
            entityKind: CommerceHolonTypes.EntityKinds.Subscription,
            entityId: subscriptionId,
            brokerId: brokerId,
            subProductId: subProductId,
            environment: env,
            holonType: CommerceHolonTypes.Subscription,
            name: $"Subscription {externalRef}",
            description: $"Commerce subscription projection ({env}).",
            parentHolonId: subProductHolonId,
            peerHolonIds: payeeHolonId.HasValue ? [payeeHolonId.Value] : null,
            metadata: metadata,
            extraRelations: extraRelations,
            ct: ct);
    }

    public static Guid DeterministicHolonId(string entityKind, string entityId, string environment)
    {
        var canonical = $"azoa:commerce:holon:v1|{entityKind.Trim().ToLowerInvariant()}|{environment.Trim().ToLowerInvariant()}|{entityId.Trim()}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    public static string LinkRecordId(string entityKind, string entityId, string environment)
    {
        var canonical = $"{entityKind.Trim().ToLowerInvariant()}|{environment.Trim().ToLowerInvariant()}|{entityId.Trim()}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private async Task<Guid> ResolveOrDeterministicHolonIdAsync(
        string entityKind, string entityId, string env, CancellationToken ct)
    {
        var existing = await _moneyStore.GetHolonLinkByEntityAsync(entityKind, entityId, env, ct);
        if (existing is not null && !string.IsNullOrWhiteSpace(existing.HolonId))
        {
            var raw = SurrealLink.FromLink(existing.HolonId) ?? existing.HolonId;
            return SurrealId.FromSurrealId(raw);
        }

        return DeterministicHolonId(entityKind, entityId, env);
    }

    private async Task<CommerceHolonProjectionResult> ProjectCoreAsync(
        string entityKind,
        string entityId,
        string brokerId,
        string? subProductId,
        string environment,
        string holonType,
        string name,
        string description,
        Guid? parentHolonId,
        IReadOnlyList<Guid>? peerHolonIds,
        Dictionary<string, string> metadata,
        IReadOnlyList<(bool FromPeer, Guid Target, string Kind)>? extraRelations,
        CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var existingLink = await _moneyStore.GetHolonLinkByEntityAsync(entityKind, entityId, environment, ct);
        var holonId = existingLink is not null && !string.IsNullOrWhiteSpace(existingLink.HolonId)
            ? SurrealId.FromSurrealId(SurrealLink.FromLink(existingLink.HolonId) ?? existingLink.HolonId)
            : DeterministicHolonId(entityKind, entityId, environment);

        using (CommerceHolonWriteScope.Enter())
        {
            var existingHolonResult = await _holons.GetByIdAsync(holonId, ct);
            var existingHolon = existingHolonResult.IsError ? null : existingHolonResult.Result;

            var mergedPeers = new SortedSet<Guid>();
            if (existingHolon?.PeerHolonIds is not null)
            {
                foreach (var p in existingHolon.PeerHolonIds)
                {
                    if (p != Guid.Empty)
                        mergedPeers.Add(p);
                }
            }

            if (peerHolonIds is not null)
            {
                foreach (var p in peerHolonIds)
                {
                    if (p != Guid.Empty)
                        mergedPeers.Add(p);
                }
            }

            var holon = new Holon
            {
                Id = holonId,
                Name = name,
                Description = description,
                ParentHolonId = parentHolonId,
                UserId = NodeOperatorIdentity.UserId,
                ProviderName = CommerceHolonTypes.ProviderName,
                AssetType = holonType,
                Metadata = metadata,
                PeerHolonIds = mergedPeers.ToList(),
                CreatedDate = existingHolon?.CreatedDate ?? now.UtcDateTime,
                ModifiedDate = now.UtcDateTime,
                IsActive = existingHolon?.IsActive ?? true,
                IsPublic = false,
            };

            var saved = await _holons.UpsertAsync(holon, ct);
            if (saved.IsError)
                throw new InvalidOperationException($"Failed to project {holonType} holon '{holonId}': {saved.Message}");

            var link = new CommerceHolonLink
            {
                Id = existingLink?.Id ?? LinkRecordId(entityKind, entityId, environment),
                EntityKind = entityKind,
                EntityId = entityId,
                BrokerId = brokerId,
                SubProductId = subProductId,
                Environment = environment,
                HolonId = SurrealLink.ToLink(HolonRecord.SchemaNameConst, SurrealId.ToSurrealId(holonId))
                    ?? throw new InvalidOperationException("Failed to format holon link id."),
                HolonType = holonType,
                ParentHolonId = parentHolonId.HasValue
                    ? SurrealLink.ToLink(HolonRecord.SchemaNameConst, SurrealId.ToSurrealId(parentHolonId.Value))
                    : null,
                CreatedAt = existingLink?.CreatedAt ?? now,
                UpdatedAt = now,
            };

            await _moneyStore.UpsertHolonLinkAsync(link, ct);

            if (parentHolonId.HasValue)
                await _relationWriter.EnsureRelationAsync(parentHolonId.Value, holonId, CommerceHolonTypes.RelationKinds.ParentOf, now, ct);

            if (extraRelations is not null)
            {
                foreach (var (_, target, kind) in extraRelations)
                {
                    if (target != Guid.Empty && target != holonId)
                        await _relationWriter.EnsureRelationAsync(holonId, target, kind, now, ct);
                }
            }

            return new CommerceHolonProjectionResult(holonId, holonType, parentHolonId, link);
        }
    }

    private static Dictionary<string, string> BuildMetadata(params (string Key, string? Value)[] entries)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            if (string.IsNullOrWhiteSpace(key) || ForbiddenMetadataKeys.Contains(key))
                continue;
            var trimmed = value?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                result[key] = trimmed;
        }

        return result;
    }

    private static string Require(string? value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"{paramName} is required.", paramName);
        return value.Trim();
    }

    private static string NormalizeEnv(string? raw)
    {
        var env = raw?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            throw new ArgumentException("Environment must be 'test' or 'live'.", nameof(raw));
        return env;
    }

    private static string? TrimOrNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
