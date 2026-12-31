// SPDX-License-Identifier: UNLICENSED
// The one commerce credential seam (spec §8.0, I17); see Services/Commerce/Credentials/AGENTS.md.

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>The only way commerce code obtains Stripe credentials: a binding row in, a context or a refusal out.</summary>
public interface ICommerceCredentialResolver
{
    /// <summary>New order, Checkout Session, lot or payee: the single <c>active</c> binding of (sub-product, environment).</summary>
    Task<CommerceCredentialResolution> ResolveForNewWorkAsync(string subProductId, string environment, CancellationToken ct = default);

    /// <summary>A call on a durable row created under its binding (capture, transfer, re-fetch); <c>active</c> only.</summary>
    Task<CommerceCredentialResolution> ResolveForRowAsync(CommerceBindingRow row, CancellationToken ct = default);

    /// <summary>
    /// A tail row (§8.0): <c>active</c>, <c>draining</c> or <c>retiring</c>. The resolver re-reads <paramref name="parent"/> from the
    /// database; it must exist, carry the tail's binding, sub-product and environment, and be a table <paramref name="kind"/> permits.
    /// </summary>
    Task<CommerceCredentialResolution> ResolveForTailAsync(CommerceBindingRow tail, CommerceParentRow parent, CommerceTailKind kind, CancellationToken ct = default);

    /// <summary>The node (broker) account context, for the node commands listed in §8.0 only.</summary>
    Task<CommerceCredentialResolution> ResolveNodeAsync(string environment, CommerceNodeCommand command, CancellationToken ct = default);

    /// <summary>Signing secrets (current, then previous during a roll) of a broker endpoint; empty = not configured, verify fails closed.</summary>
    IReadOnlyList<string> BrokerWebhookSecrets(string environment, CommerceBrokerEndpoint endpoint);
}

/// <summary>The two broker webhook endpoints (§8.3).</summary>
public enum CommerceBrokerEndpoint
{
    Account,
    Connect,
}

/// <summary>What a durable commerce row says about its binding; read from the row, never from ambient state.</summary>
public sealed record CommerceBindingRow(string BindingId, string SubProductId, string Environment);

/// <summary>The parent a tail row was created from, named by table and record id; never trusted, always re-read.</summary>
public sealed record CommerceParentRow(string Table, string RecordId, string? ExpectedStripeId = null);

/// <summary>Which parent tables each tail kind may hang from (AGENTS.md §tail-parents).</summary>
public static class CommerceTailParents
{
    public static readonly IReadOnlyDictionary<CommerceTailKind, IReadOnlySet<string>> Allowed = new Dictionary<CommerceTailKind, IReadOnlySet<string>>
    {
        [CommerceTailKind.Refund] = new HashSet<string>(StringComparer.Ordinal) { "commerce_payment", "commerce_order", "commerce_hold" },
        [CommerceTailKind.Dispute] = new HashSet<string>(StringComparer.Ordinal) { "commerce_payment", "commerce_order", "commerce_hold" },
        [CommerceTailKind.TransferReversal] = new HashSet<string>(StringComparer.Ordinal) { "payout_instruction" },
        [CommerceTailKind.Debt] = new HashSet<string>(StringComparer.Ordinal) { "commerce_refund", "payout_instruction" },
        [CommerceTailKind.SetOffUndo] = new HashSet<string>(StringComparer.Ordinal) { "commerce_ledger_event" },
    };
}

/// <summary>Tail operations that may still resolve on a draining or retiring binding (§8.0, §8.9 step 4).</summary>
public enum CommerceTailKind
{
    Refund,
    Dispute,
    TransferReversal,
    Debt,
    SetOffUndo,
}

/// <summary>The node commands allowed to use <see cref="ICommerceCredentialResolver.ResolveNodeAsync"/> (§8.0 list).</summary>
public enum CommerceNodeCommand
{
    WebhookRefetchBeforeOwnership,
    EventsReconciliation,
    StaleCursorSweep,
    BrokerWithdraw,
    BalanceCheck,
    OperatorReplay,
}
