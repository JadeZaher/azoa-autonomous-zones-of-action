// SPDX-License-Identifier: UNLICENSED
// Resolved credentials and refusals; see Services/Commerce/Credentials/AGENTS.md §secrets.

using System.Text.Json;
using System.Text.Json.Serialization;
using AZOA.WebAPI.Providers.Stripe;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>Why a context was resolved; fixes which Stripe operations it permits.</summary>
public enum CommerceCredentialPurpose
{
    NewWork,
    Row,
    Tail,
    Node,
}

/// <summary>Stripe operations the commerce gateway wrapper performs; each is checked with <see cref="CommerceStripeContext.Permits"/>.</summary>
public enum CommerceStripeOperation
{
    RetrieveObject,
    CreateCheckoutSession,
    CreatePaymentIntent,
    CreateConnectedAccount,
    UpdateConnectedAccount,
    CreateAccountLink,
    CapturePayment,
    CancelPayment,
    CreateTransfer,
    CreateRefund,
    SubmitDisputeEvidence,
    UploadDisputeFile,
    ReverseTransfer,
    ListEvents,
    RetrieveBalance,
    ListBalanceTransactions,
    CreatePayout,
    CreateCustomer,
    ManageSubscription,
    CreateBillingPortalSession,
}

/// <summary>One resolved binding: account, environment, mode, purpose and the key. Immutable; only the resolver constructs it.</summary>
[JsonConverter(typeof(CommerceStripeContextRefusesSerialization))]
public sealed class CommerceStripeContext
{
    /// <summary>Binding id used for node commands, which have no binding row.</summary>
    public const string NodeBindingId = "node";

    private readonly StripeCredentials _credentials;
    private readonly CommerceNodeKeyBreaker _breaker;
    private readonly CommerceAccountCheckCache _accountChecks;

    internal CommerceStripeContext(string bindingId, string mode, string stripeAccountId, string environment, StripeCredentials credentials,
        CommerceCredentialPurpose purpose, CommerceTailKind? tailKind, CommerceParentRow? parent,
        CommerceNodeKeyBreaker breaker, CommerceAccountCheckCache accountChecks)
    {
        _breaker = breaker;
        _accountChecks = accountChecks;
        BindingId = bindingId;
        Mode = mode;
        StripeAccountId = stripeAccountId;
        Environment = environment;
        Purpose = purpose;
        TailKind = tailKind;
        Parent = parent;
        _credentials = credentials;
    }

    public CommerceCredentialPurpose Purpose { get; }

    /// <summary>Tail contexts only: the tail kind.</summary>
    public CommerceTailKind? TailKind { get; }

    /// <summary>Tail contexts only: the re-read parent; the wrapper confines calls to the payment/transfer it names.</summary>
    public CommerceParentRow? Parent { get; }

    /// <summary>Whether this context may perform <paramref name="operation"/> (table: AGENTS.md §operations).</summary>
    public bool Permits(CommerceStripeOperation operation) => CommerceStripeOperations.Permitted(Purpose, TailKind).Contains(operation);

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
    /// The one call the gateway wrapper makes after every Stripe response. A 401/403 never opens the node circuit by itself:
    /// a 401 on a broker context is confirmed by one single-flight platform probe, and only a rejected probe opens it. Errors the
    /// probe does not confirm, and 403 <c>account_invalid</c>, come back as <c>ConnectedAccountRejected</c> for this call only.
    /// Classification uses status and <c>error.code</c>, never the message (AGENTS.md §stripe-errors).
    /// </summary>
    public async Task<CommerceCredentialRefusal?> ObserveResponseAsync(int statusCode, string? errorCode, string? responseAccountId)
    {
        switch (CommerceStripeErrors.Classify(statusCode, errorCode))
        {
            case CommerceStripeErrorKind.PermissionDenied:
                return new(CommerceCredentialRefusalCode.KeyLacksPermission, "The key lacks a Stripe permission this call needs (RUNBOOK §commerce-keys).");
            case CommerceStripeErrorKind.ConnectedAccountRejected:
                _accountChecks.Forget(BindingId);
                return ConnectedAccountRejected();
            case CommerceStripeErrorKind.KeyRejected:
                _accountChecks.Forget(BindingId);
                if (Mode != CommerceModes.Broker)
                    return new(CommerceCredentialRefusalCode.CredentialsRejected, "Stripe rejected the binding's key.");
                // The probe is platform scope (no Stripe-Account header), so it tests the key, not the connected account.
                return await _breaker.ConfirmBrokerRejectionAsync(Environment, _credentials)
                    ? new(CommerceCredentialRefusalCode.CredentialsRejected, "Stripe rejected the broker key.")
                    : ConnectedAccountRejected();
        }

        return statusCode is >= 200 and < 300 && responseAccountId is not null ? CheckResponseAccount(responseAccountId) : null;
    }

    private static CommerceCredentialRefusal ConnectedAccountRejected() =>
        new(CommerceCredentialRefusalCode.ConnectedAccountRejected, "Stripe refused this call for the account it targets; the platform key is unaffected.");

    public override string ToString() => $"CommerceStripeContext({BindingId}, {Mode}, {StripeAccountId}, {Environment}, {Purpose})";
}

/// <summary>Operation table per purpose and tail kind (AGENTS.md §operations).</summary>
public static class CommerceStripeOperations
{
    private static readonly IReadOnlySet<CommerceStripeOperation> NewWork = Set(
        CommerceStripeOperation.CreateCheckoutSession, CommerceStripeOperation.CreatePaymentIntent, CommerceStripeOperation.CreateConnectedAccount,
        CommerceStripeOperation.CreateAccountLink, CommerceStripeOperation.RetrieveObject,
        CommerceStripeOperation.CreateCustomer, CommerceStripeOperation.ManageSubscription, CommerceStripeOperation.CreateBillingPortalSession);

    private static readonly IReadOnlySet<CommerceStripeOperation> Row = Set(
        CommerceStripeOperation.CapturePayment, CommerceStripeOperation.CancelPayment, CommerceStripeOperation.CreateTransfer,
        CommerceStripeOperation.ReverseTransfer,
        CommerceStripeOperation.CreateRefund, CommerceStripeOperation.UpdateConnectedAccount, CommerceStripeOperation.CreateAccountLink,
        CommerceStripeOperation.RetrieveObject, CommerceStripeOperation.ManageSubscription, CommerceStripeOperation.CreateBillingPortalSession);

    private static readonly IReadOnlySet<CommerceStripeOperation> Node = Set(
        CommerceStripeOperation.RetrieveObject, CommerceStripeOperation.ListEvents, CommerceStripeOperation.RetrieveBalance,
        CommerceStripeOperation.ListBalanceTransactions, CommerceStripeOperation.CreatePayout);

    private static readonly IReadOnlyDictionary<CommerceTailKind, IReadOnlySet<CommerceStripeOperation>> Tail =
        new Dictionary<CommerceTailKind, IReadOnlySet<CommerceStripeOperation>>
        {
            [CommerceTailKind.Refund] = Set(CommerceStripeOperation.CreateRefund, CommerceStripeOperation.RetrieveObject),
            [CommerceTailKind.Dispute] = Set(CommerceStripeOperation.SubmitDisputeEvidence, CommerceStripeOperation.UploadDisputeFile, CommerceStripeOperation.RetrieveObject),
            [CommerceTailKind.TransferReversal] = Set(CommerceStripeOperation.ReverseTransfer, CommerceStripeOperation.RetrieveObject),
            [CommerceTailKind.Debt] = Set(CommerceStripeOperation.RetrieveObject),
            [CommerceTailKind.SetOffUndo] = Set(CommerceStripeOperation.RetrieveObject),
        };

    public static IReadOnlySet<CommerceStripeOperation> Permitted(CommerceCredentialPurpose purpose, CommerceTailKind? kind) => purpose switch
    {
        CommerceCredentialPurpose.NewWork => NewWork,
        CommerceCredentialPurpose.Row => Row,
        CommerceCredentialPurpose.Node => Node,
        CommerceCredentialPurpose.Tail when kind is { } tailKind && Tail.TryGetValue(tailKind, out var operations) => operations,
        _ => new HashSet<CommerceStripeOperation>(),
    };

    private static HashSet<CommerceStripeOperation> Set(params CommerceStripeOperation[] operations) => [.. operations];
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
    ConnectedAccountRejected,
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
