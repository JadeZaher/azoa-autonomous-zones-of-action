// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Providers.Fiat;

namespace AZOA.WebAPI.Providers.Stripe.Commerce;

/// <summary>The three things a Stripe call can mean to a money path.</summary>
public enum StripeOutcomeKind
{
    /// <summary>Stripe applied the request and the answer was read.</summary>
    Succeeded = 0,

    /// <summary>Stripe definitively did not apply the request; safe to record as refused.</summary>
    Refused = 1,

    /// <summary>Unknown whether Stripe applied it; resolve by replaying the same key or find-first, never by assuming.</summary>
    Ambiguous = 2,
}

/// <summary>Why Stripe definitively refused.</summary>
public enum StripeRefusalReason
{
    None = 0,

    /// <summary>The platform balance cannot cover a transfer.</summary>
    PlatformBalanceInsufficient = 1,

    /// <summary>The connected account's balance cannot cover a transfer reversal (Stripe-managed-risk accounts).</summary>
    ConnectedBalanceInsufficient = 2,

    /// <summary>The object named does not exist.</summary>
    NotFound = 3,

    /// <summary>Any other definite 4xx: a request this node built wrongly or credentials Stripe will not accept.</summary>
    Rejected = 4,
}

/// <summary>Why the outcome is unknown.</summary>
public enum StripeAmbiguity
{
    None = 0,
    Timeout = 1,
    ConnectionFailure = 2,
    ServerError = 3,
    RateLimited = 4,

    /// <summary>HTTP 409: a request under the same key is, or was, in flight.</summary>
    KeyInFlight = 5,

    /// <summary>Stripe saw this key with different parameters, so the first request may have applied.</summary>
    IdempotencyConflict = 6,

    /// <summary>A 2xx whose body could not be read: the object exists but this node does not know which.</summary>
    UnreadableResponse = 7,
}

/// <summary>One Stripe call's outcome. <see cref="Value"/> is set only when <see cref="Kind"/> is <see cref="StripeOutcomeKind.Succeeded"/>.</summary>
public sealed record StripeCommerceOutcome<T>(
    StripeOutcomeKind Kind,
    T? Value,
    StripeRefusalReason Refusal,
    StripeAmbiguity Ambiguity,
    StripeErrorDetail Detail,
    int? HttpStatusCode = null,
    string? ResponseAccountId = null) where T : class
{
    private static readonly StripeErrorDetail NoDetail = new("none", "none", "none", "none");

    public bool Succeeded => Kind == StripeOutcomeKind.Succeeded;

    /// <summary>Only a success or a refusal is final; an ambiguous outcome is never reported as definite.</summary>
    public bool IsDefinite => Kind != StripeOutcomeKind.Ambiguous;

    public static StripeCommerceOutcome<T> Success(T value, int? httpStatusCode = null, string? responseAccountId = null)
        => new(StripeOutcomeKind.Succeeded, value, StripeRefusalReason.None, StripeAmbiguity.None, NoDetail, httpStatusCode, responseAccountId);

    public static StripeCommerceOutcome<T> Refused(StripeRefusalReason reason, StripeErrorDetail detail, int? httpStatusCode = null, string? responseAccountId = null)
        => new(StripeOutcomeKind.Refused, null, reason, StripeAmbiguity.None, detail, httpStatusCode, responseAccountId);

    public static StripeCommerceOutcome<T> Unknown(StripeAmbiguity reason, StripeErrorDetail? detail = null, int? httpStatusCode = null, string? responseAccountId = null)
        => new(StripeOutcomeKind.Ambiguous, null, StripeRefusalReason.None, reason, detail ?? NoDetail, httpStatusCode, responseAccountId);
}
