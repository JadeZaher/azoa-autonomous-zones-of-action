// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.StepUp;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>Persistence of enrolled approval devices.</summary>
public interface IStepUpDeviceStore
{
    /// <summary>Creates a device row.</summary>
    Task CreateAsync(StepUpDevice device, CancellationToken ct);

    /// <summary>Keyed read by device id; null when absent.</summary>
    Task<StepUpDevice?> GetAsync(string deviceId, CancellationToken ct);

    /// <summary>Every non-removed device of a user, oldest first.</summary>
    Task<IReadOnlyList<StepUpDevice>> ListForUserAsync(string userId, CancellationToken ct);

    /// <summary>Version-CAS change of <see cref="StepUpDevice.State"/>; false when the version moved.</summary>
    Task<bool> TryChangeStateAsync(StepUpDevice device, string newState, DateTimeOffset? removalEffectiveAt, CancellationToken ct);
}

/// <summary>Persistence of single-use enrolment tokens.</summary>
public interface IStepUpEnrolmentTokenStore
{
    /// <summary>Creates a token row keyed by its digest hex.</summary>
    Task CreateAsync(StepUpEnrolmentToken token, CancellationToken ct);

    /// <summary>Keyed read by digest hex; null when absent.</summary>
    Task<StepUpEnrolmentToken?> GetAsync(string digestHex, CancellationToken ct);

    /// <summary>Single-use CAS on <c>consumed_at = NONE</c> and expiry; true for exactly one caller.</summary>
    Task<bool> TryConsumeAsync(string digestHex, DateTimeOffset now, CancellationToken ct);
}

/// <summary>Persistence of approvals.</summary>
public interface IStepUpApprovalStore
{
    /// <summary>Creates an approval; false when the (scope, idempotency digest) pair already exists.</summary>
    Task<bool> TryCreateAsync(StepUpApproval approval, CancellationToken ct);

    /// <summary>Keyed read by request id; null when absent.</summary>
    Task<StepUpApproval?> GetAsync(string requestId, CancellationToken ct);

    /// <summary>Finds the row an idempotent retry must reuse.</summary>
    Task<StepUpApproval?> FindByIdempotencyAsync(string scope, string digest, CancellationToken ct);

    /// <summary>Pending, unexpired approvals addressed to a device.</summary>
    Task<IReadOnlyList<StepUpApproval>> ListPendingForDeviceAsync(string deviceId, DateTimeOffset now, CancellationToken ct);

    /// <summary>Approval status/version CAS; returns the saved row or null when another writer won.</summary>
    Task<StepUpApproval?> TryTransitionAsync(StepUpApproval current, string newStatus, string? signaturesJson,
        DateTimeOffset now, CancellationToken ct);
}

/// <summary>Outbox of signed decision webhooks.</summary>
public interface IStepUpWebhookStore
{
    /// <summary>Enqueues one delivery per approval (unique); duplicates are ignored.</summary>
    Task EnqueueAsync(StepUpWebhookDelivery delivery, CancellationToken ct);

    /// <summary>Leases up to <paramref name="batch"/> due deliveries.</summary>
    Task<IReadOnlyList<StepUpWebhookDelivery>> ClaimDueAsync(DateTimeOffset now, TimeSpan lease, int batch, CancellationToken ct);

    /// <summary>Completes a leased delivery; false when the lease was lost.</summary>
    Task<bool> CompleteAsync(StepUpWebhookDelivery leased, string state, DateTimeOffset nextAttemptAt, CancellationToken ct);
}
