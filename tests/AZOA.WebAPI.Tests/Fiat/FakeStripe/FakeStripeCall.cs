namespace AZOA.WebAPI.Tests.Fiat.FakeStripe;

/// <summary>Transport-level failure the fake can inject for a matching request.</summary>
public enum FakeStripeFault
{
    /// <summary>Connection fails before Stripe sees the request; no effect is applied (HttpRequestException).</summary>
    FailBeforeApply,

    /// <summary>The request times out before Stripe sees it; no effect is applied (TaskCanceledException).</summary>
    TimeoutBeforeApply,

    /// <summary>Stripe applies the effect, then the connection drops before the response arrives (HttpRequestException).</summary>
    DropResponseAfterApply,

    /// <summary>Stripe applies the effect, then the caller times out waiting (TaskCanceledException).</summary>
    TimeoutAfterApply,

    /// <summary>Stripe answers HTTP 500 without applying anything.</summary>
    ServerErrorBeforeApply,
}

/// <summary>What the fake did with one request.</summary>
public enum FakeStripeOutcome
{
    /// <summary>A GET that succeeded.</summary>
    Read,

    /// <summary>A POST whose effect was applied now.</summary>
    Applied,

    /// <summary>A POST answered from the idempotency store; no second effect.</summary>
    Replayed,

    /// <summary>Same idempotency key, different parameters: HTTP 400 idempotency_error.</summary>
    IdempotencyMismatch,

    /// <summary>The idempotency key is held by an in-flight request: HTTP 409.</summary>
    KeyInFlight,

    /// <summary>A 4xx refusal; nothing was applied.</summary>
    Rejected,

    /// <summary>A 5xx answer; nothing was applied.</summary>
    ServerError,

    /// <summary>An injected fault stopped the request before it reached Stripe's state.</summary>
    NotApplied,
}

/// <summary>One recorded request: what the gateway sent and what the fake did with it.</summary>
public sealed record FakeStripeCall(
    int Sequence,
    HttpMethod Method,
    string Path,
    IReadOnlyDictionary<string, string> Query,
    IReadOnlyList<KeyValuePair<string, string>> Form,
    string? IdempotencyKey,
    string? StripeAccount,
    string? StripeVersion,
    FakeStripeOutcome Outcome,
    int? StatusCode,
    bool ResponseDelivered,
    FakeStripeFault? Fault)
{
    /// <summary>First decoded form value named <paramref name="name"/>, e.g. <c>metadata[azoa_intent_id]</c>.</summary>
    public string? FormValue(string name) => Form.FirstOrDefault(pair => pair.Key == name).Value;
}
