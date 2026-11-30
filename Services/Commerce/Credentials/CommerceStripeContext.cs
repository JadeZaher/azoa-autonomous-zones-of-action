// SPDX-License-Identifier: UNLICENSED
// Resolved credentials and refusals; see Services/Commerce/Credentials/AGENTS.md §secrets.

using System.Text.Json;
using System.Text.Json.Serialization;
using AZOA.WebAPI.Providers.Fiat;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>One resolved binding: account, environment, mode and the key. Only the resolver constructs it.</summary>
[JsonConverter(typeof(CommerceStripeContextRefusesSerialization))]
public sealed class CommerceStripeContext
{
    /// <summary>Binding id used for node commands, which have no binding row.</summary>
    public const string NodeBindingId = "node";

    private readonly StripeCredentials _credentials;
    private readonly CommerceNodeKeyBreaker _breaker;
    private readonly CommerceAccountCheckCache _accountChecks;

    internal CommerceStripeContext(string bindingId, string mode, string stripeAccountId, string environment, StripeCredentials credentials,
        CommerceNodeKeyBreaker breaker, CommerceAccountCheckCache accountChecks)
    {
        _breaker = breaker;
        _accountChecks = accountChecks;
        BindingId = bindingId;
        Mode = mode;
        StripeAccountId = stripeAccountId;
        Environment = environment;
        _credentials = credentials;
    }

    public string BindingId { get; }

    public string Mode { get; }

    /// <summary>The pinned account every Stripe response must belong to.</summary>
    public string StripeAccountId { get; }

    public string Environment { get; }

    /// <summary>Credentials for one gateway call. Only the commerce gateway wrapper may call this (AGENTS.md §gateway-wrapper).</summary>
    public StripeCredentials GatewayCredentials() => _credentials;

    /// <summary>Per-response account pin (§8.0): a Stripe object from any other account is a refusal, never a warning.</summary>
    public CommerceCredentialRefusal? CheckResponseAccount(string? observedAccountId) =>
        string.Equals(observedAccountId, StripeAccountId, StringComparison.Ordinal)
            ? null
            : new CommerceCredentialRefusal(CommerceCredentialRefusalCode.AccountMismatch,
                "The Stripe response belongs to a different account than the binding pins.");

    /// <summary>
    /// The one call the gateway wrapper makes after every Stripe response: 401/403 (not a permission error) trips the breaker and
    /// forgets this binding's account check; a 403 permission error refuses without tripping; a 2xx naming another account refuses.
    /// Pass <paramref name="responseAccountId"/> when the response names an account (<c>account</c>, <c>Stripe-Account</c>).
    /// </summary>
    public CommerceCredentialRefusal? ObserveResponse(int statusCode, string? responseAccountId, bool permissionError = false)
    {
        if (statusCode == 403 && permissionError)
            return new(CommerceCredentialRefusalCode.KeyLacksPermission, "The key lacks a Stripe permission this call needs (RUNBOOK §commerce-keys).");
        if (statusCode is 401 or 403)
        {
            _breaker.ReportAuthFailure(this);
            _accountChecks.Forget(BindingId);
            return new(CommerceCredentialRefusalCode.CredentialsRejected, "Stripe rejected the binding's key.");
        }

        return statusCode is >= 200 and < 300 && responseAccountId is not null ? CheckResponseAccount(responseAccountId) : null;
    }

    public override string ToString() => $"CommerceStripeContext({BindingId}, {Mode}, {StripeAccountId}, {Environment})";
}

/// <summary>Either a context or a refusal; never both.</summary>
public sealed class CommerceCredentialResolution
{
    private CommerceCredentialResolution(CommerceStripeContext? context, CommerceCredentialRefusal? refusal)
    {
        Context = context;
        Refusal = refusal;
    }

    public CommerceStripeContext? Context { get; }

    public CommerceCredentialRefusal? Refusal { get; }

    public bool Resolved => Context is not null;

    internal static CommerceCredentialResolution Of(CommerceStripeContext context) => new(context, null);

    internal static CommerceCredentialResolution Refused(CommerceCredentialRefusalCode code, string message) => new(null, new(code, message));

    internal static CommerceCredentialResolution Refused(CommerceCredentialRefusal refusal) => new(null, refusal);

    public override string ToString() => Resolved ? Context!.ToString() : Refusal!.ToString();
}

/// <summary>Why a resolve refused. Messages name config paths and states, never key material.</summary>
public sealed record CommerceCredentialRefusal(CommerceCredentialRefusalCode Code, string Message)
{
    /// <summary>True when a refund should park in <c>awaiting_credentials</c> rather than fail (§8.9, O35/O35a).</summary>
    public bool AwaitsCredentials => Code is CommerceCredentialRefusalCode.KeyNotConfigured
        or CommerceCredentialRefusalCode.CredentialsRejected
        or CommerceCredentialRefusalCode.KeyCompromised
        or CommerceCredentialRefusalCode.CircuitOpen;
}

public enum CommerceCredentialRefusalCode
{
    InvalidRequest,
    Misconfigured,
    TailKindNotAllowed,
    KeyLacksPermission,
    BindingNotFound,
    BindingMismatch,
    BindingNotActive,
    BindingRevoked,
    TailParentMissing,
    TailParentMismatch,
    KeyCompromised,
    BrokerAccountUnknown,
    BrokerPinMismatch,
    OwnKeysPinsBrokerAccount,
    OwnKeysUnavailable,
    KeyRefInvalid,
    KeyNotConfigured,
    KeyEnvironmentMismatch,
    CircuitOpen,
    CredentialsRejected,
    AccountMismatch,
    StripeUnavailable,
}

/// <summary>Writing a context to JSON throws: it must never reach a response, log scope or row.</summary>
internal sealed class CommerceStripeContextRefusesSerialization : JsonConverter<CommerceStripeContext>
{
    public override CommerceStripeContext Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("CommerceStripeContext is not deserializable.");

    public override void Write(Utf8JsonWriter writer, CommerceStripeContext value, JsonSerializerOptions options) =>
        throw new NotSupportedException("CommerceStripeContext is not serializable.");
}
