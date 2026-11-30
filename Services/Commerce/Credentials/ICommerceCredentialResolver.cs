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

    /// <summary>A tail row (§8.0): <c>active</c>, <c>draining</c> or <c>retiring</c>, and only when its parent carries the same binding.</summary>
    Task<CommerceCredentialResolution> ResolveForTailAsync(CommerceBindingRow tail, string? parentBindingId, CommerceTailKind kind, CancellationToken ct = default);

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
    KeyHealthProbe,
    OperatorReplay,
}
