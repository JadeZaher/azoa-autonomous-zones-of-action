using System.Globalization;
using AZOA.WebAPI.Providers.Fiat;
using AZOA.WebAPI.Providers.Stripe;

namespace AZOA.WebAPI.Tests.Fiat.FakeStripe;

// Endpoints and object state. Only the fields our gateways read are modelled; see AGENTS.md.
public sealed partial class FakeStripeHandler
{
    private const int MinimumSessionLifetimeMinutes = 30;
    private static readonly string[] CancellableIntentStatuses =
        ["requires_payment_method", "requires_confirmation", "requires_action", "requires_capture", "processing"];

    private readonly List<PaymentIntent> _paymentIntents = new();
    private readonly List<CheckoutSession> _sessions = new();
    private readonly List<Refund> _refunds = new();
    private readonly List<Transfer> _transfers = new();
    private readonly List<TransferReversal> _reversals = new();
    private readonly List<StripeEvent> _events = new();
    private readonly Dictionary<string, (long Available, long Pending)> _balances = new();
    private readonly Dictionary<(string Account, string Currency), long> _connectedBalances = new();

    public int PaymentIntentCount { get { lock (_gate) return _paymentIntents.Count; } }
    public int CheckoutSessionCount { get { lock (_gate) return _sessions.Count; } }
    public int RefundCount { get { lock (_gate) return _refunds.Count; } }
    public int TransferCount { get { lock (_gate) return _transfers.Count; } }
    public int TransferReversalCount { get { lock (_gate) return _reversals.Count; } }

    /// <summary>Types of every event emitted so far, oldest first.</summary>
    public IReadOnlyList<string> EventTypes { get { lock (_gate) return _events.Select(e => e.Type).ToList(); } }

    /// <summary>Sets the balance for one currency.</summary>
    public void SetBalance(string currency, long available, long pending = 0)
    {
        lock (_gate) _balances[currency.ToLowerInvariant()] = (available, pending);
    }

    /// <summary>Available balance for one currency (0 when never touched).</summary>
    public long AvailableBalance(string currency)
    {
        lock (_gate) return _balances.TryGetValue(currency.ToLowerInvariant(), out var balance) ? balance.Available : 0;
    }

    /// <summary>When true a transfer reversal larger than the destination's own balance is refused (Stripe-managed-risk accounts).</summary>
    public bool EnforceConnectedBalance { get; set; }

    /// <summary>Sets a connected account's available balance, e.g. empty after the payee paid out.</summary>
    public void SetConnectedBalance(string accountId, string currency, long available)
    {
        lock (_gate) _connectedBalances[(accountId, currency.ToLowerInvariant())] = available;
    }

    /// <summary>A connected account's available balance (0 when never touched).</summary>
    public long ConnectedBalance(string accountId, string currency)
    {
        lock (_gate) return _connectedBalances.GetValueOrDefault((accountId, currency.ToLowerInvariant()));
    }

    /// <summary>
    /// Shared-account mode: another brand's transfer drawn from the same platform balance as ours, carrying that brand's stamp.
    /// Returns the transfer id.
    /// </summary>
    public string AddForeignTransfer(string destination, long amount, string currency, string brand)
    {
        lock (_gate)
        {
            var transfer = new Transfer
            {
                Id = NextId("tr"), Amount = amount, Currency = currency.ToLowerInvariant(), Destination = destination,
                Metadata = new() { [StripeBrandStamp.BrandKey] = brand }, TransferGroup = brand + "-group", Created = Now(),
            };
            _transfers.Add(transfer);
            Credit(transfer.Currency, -amount);
            CreditConnected(destination, transfer.Currency, amount);
            return transfer.Id;
        }
    }

    /// <summary>Simulates the payer confirming a PaymentIntent: automatic capture succeeds, manual capture awaits capture.</summary>
    public void ConfirmPaymentIntent(string paymentIntentId)
    {
        lock (_gate) ConfirmIntent(FindIntent(paymentIntentId) ?? throw new InvalidOperationException("No such payment intent."));
    }

    /// <summary>Simulates the payer finishing a Checkout page; <paramref name="paid"/> false leaves an async payment unpaid.</summary>
    public void CompleteCheckoutSession(string sessionId, bool paid = true)
    {
        lock (_gate)
        {
            var session = _sessions.FirstOrDefault(s => s.Id == sessionId) ?? throw new InvalidOperationException("No such session.");
            if (session.Status != "open")
                throw new InvalidOperationException("Only an open session can complete.");
            var intent = new PaymentIntent
            {
                Id = NextId("pi"), Amount = session.AmountTotal, Currency = session.Currency, CaptureMethod = "automatic",
                Metadata = session.PaymentIntentMetadata, TransferGroup = session.TransferGroup, Created = Now(), Status = "processing",
            };
            _paymentIntents.Add(intent);
            session.PaymentIntentId = intent.Id;
            session.Status = "complete";
            session.Url = null;
            if (paid)
            {
                SettleIntent(intent, intent.Amount);
                session.PaymentStatus = "paid";
            }

            AddEvent("checkout.session.completed", SessionJson(session));
        }
    }

    private (Reply Reply, FakeStripeOutcome Outcome) Route(Incoming incoming)
    {
        var reply = Handle(incoming);
        var outcome = reply.Status >= 500 ? FakeStripeOutcome.ServerError
            : reply.Status >= 400 ? FakeStripeOutcome.Rejected
            : incoming.Method == HttpMethod.Get ? FakeStripeOutcome.Read
            : FakeStripeOutcome.Applied;
        return (reply, outcome);
    }

    private Reply Handle(Incoming incoming)
    {
        var get = incoming.Method == HttpMethod.Get;
        var post = incoming.Method == HttpMethod.Post;
        switch (incoming.Segments)
        {
            case ["payment_intents"] when post: return CreatePaymentIntent(incoming);
            case ["payment_intents", var id] when get: return WithIntent(id, intent => Ok(PaymentIntentJson(intent, ExpandsCharge(incoming))));
            case ["payment_intents", var id, "confirm"] when post: return WithIntent(id, intent => ConfirmExisting(intent));
            case ["payment_intents", var id, "capture"] when post: return WithIntent(id, intent => CaptureIntent(incoming, intent));
            case ["payment_intents", var id, "cancel"] when post: return WithIntent(id, intent => CancelIntent(incoming, intent));
            case ["checkout", "sessions"] when post: return CreateSession(incoming);
            case ["checkout", "sessions", var id] when get: return WithSession(id, session => Ok(SessionJson(session)));
            case ["checkout", "sessions", var id, "expire"] when post: return WithSession(id, ExpireSession);
            case ["refunds"] when post: return CreateRefund(incoming);
            case ["refunds"] when get: return ListRefunds(incoming);
            case ["refunds", var id] when get:
                return _refunds.FirstOrDefault(r => r.Id == id) is { } refund ? Ok(RefundJson(refund)) : Missing("refund", id);
            case ["transfers"] when post: return CreateTransfer(incoming);
            case ["transfers"] when get: return ListTransfers(incoming);
            case ["transfers", var id] when get: return WithTransfer(id, transfer => Ok(TransferJson(transfer)));
            case ["transfers", var id, "reversals"] when post: return WithTransfer(id, transfer => CreateReversal(incoming, transfer));
            case ["transfers", var id, "reversals"] when get:
                return WithTransfer(id, transfer => ListPage(incoming, _reversals.Where(r => r.TransferId == transfer.Id).Reverse(),
                    r => r.Id, ReversalJson, $"/v1/transfers/{transfer.Id}/reversals"));
            case ["accounts"] when post: return CreateAccount(incoming);
            case ["accounts"] when get: return ListAccounts(incoming);
            case ["accounts", var id] when get: return WithAccount(id, account => Ok(AccountJson(account)));
            case ["accounts", var id] when post: return WithAccount(id, account => UpdateAccount(incoming, account));
            case ["account_links"] when post: return CreateAccountLink(incoming);
            case ["charges", var id] when get: return ReadCharge(id);
            case ["disputes"] when get: return ListDisputes(incoming);
            case ["account"] when get: return Ok(PlatformAccountJson());
            case ["balance"] when get: return Ok(BalanceJson());
            case ["events"] when get: return ListEvents(incoming);
            case ["events", var id] when get:
                return _events.FirstOrDefault(e => e.Id == id) is { } stripeEvent ? Ok(EventJson(stripeEvent)) : Missing("event", id);
            default:
                return Fail(404, "invalid_request_error", $"Unrecognized request URL ({incoming.Method}: {incoming.Path}). The fake does not model it.");
        }
    }

    // ---- payment intents ----

    private Reply CreatePaymentIntent(Incoming incoming)
    {
        var invalid = ReadLong(incoming, "amount", out var amount);
        if (invalid is not null)
            return invalid;
        if (amount is not > 0)
            return Fail(400, "invalid_request_error", "Invalid positive integer", "parameter_invalid_integer", "amount");
        var currency = incoming.Param("currency")?.ToLowerInvariant();
        if (string.IsNullOrEmpty(currency))
            return Fail(400, "invalid_request_error", "Missing required param: currency.", "parameter_missing", "currency");

        var intent = new PaymentIntent
        {
            Id = NextId("pi"), Amount = amount.Value, Currency = currency, Created = Now(),
            CaptureMethod = incoming.Param("capture_method") == "manual" ? "manual" : "automatic",
            Metadata = incoming.Nested("metadata"), Status = "requires_payment_method",
        };
        _paymentIntents.Add(intent);
        if (incoming.Param("confirm") == "true")
            ConfirmIntent(intent);
        return Ok(PaymentIntentJson(intent, false));
    }

    private Reply ConfirmExisting(PaymentIntent intent)
    {
        if (intent.Status != "requires_payment_method" && intent.Status != "requires_confirmation")
            return UnexpectedState(intent, "confirmed");
        ConfirmIntent(intent);
        return Ok(PaymentIntentJson(intent, false));
    }

    private Reply CaptureIntent(Incoming incoming, PaymentIntent intent)
    {
        if (intent.Status != "requires_capture")
            return UnexpectedState(intent, "captured");
        var invalid = ReadLong(incoming, "amount_to_capture", out var requested);
        if (invalid is not null)
            return invalid;
        var capture = requested ?? intent.AmountCapturable;
        if (capture <= 0 || capture > intent.AmountCapturable)
            return Fail(400, "invalid_request_error", "The amount_to_capture must be positive and at most the amount_capturable.", "amount_too_large", "amount_to_capture");
        SettleIntent(intent, capture);
        return Ok(PaymentIntentJson(intent, false));
    }

    private Reply CancelIntent(Incoming incoming, PaymentIntent intent)
    {
        if (!CancellableIntentStatuses.Contains(intent.Status))
            return UnexpectedState(intent, "canceled");
        intent.Status = "canceled";
        intent.AmountCapturable = 0;
        intent.CancellationReason = incoming.Param("cancellation_reason");
        AddEvent("payment_intent.canceled", PaymentIntentJson(intent, false));
        return Ok(PaymentIntentJson(intent, false));
    }

    private void ConfirmIntent(PaymentIntent intent)
    {
        if (intent.CaptureMethod == "manual")
        {
            intent.Status = "requires_capture";
            intent.AmountCapturable = intent.Amount;
        }
        else
        {
            SettleIntent(intent, intent.Amount);
        }
    }

    private void SettleIntent(PaymentIntent intent, long received)
    {
        intent.Status = "succeeded";
        intent.AmountReceived = received;
        intent.AmountCapturable = 0;
        intent.ChargeId = NextId("ch");
        intent.BalanceTransactionId = NextId("txn");
        intent.Fee = Math.Min(FeeMinorUnits, received);
        Credit(intent.Currency, received - intent.Fee);
        AddEvent("payment_intent.succeeded", PaymentIntentJson(intent, false));
    }

    private static Reply UnexpectedState(PaymentIntent intent, string action)
        => Fail(400, "invalid_request_error",
            $"This PaymentIntent could not be {action} because it has a status of {intent.Status}.", "payment_intent_unexpected_state");

    private PaymentIntent? FindIntent(string id) => _paymentIntents.FirstOrDefault(p => p.Id == id);

    private Reply WithIntent(string id, Func<PaymentIntent, Reply> action)
        => FindIntent(id) is { } intent ? action(intent) : Missing("payment_intent", id);

    private static bool ExpandsCharge(Incoming incoming)
        => incoming.QueryPairs.Any(pair => pair.Key.StartsWith("expand", StringComparison.Ordinal)
            && pair.Value.StartsWith("latest_charge", StringComparison.Ordinal));

    private static Dictionary<string, object?> PaymentIntentJson(PaymentIntent intent, bool expandCharge) => new()
    {
        ["id"] = intent.Id,
        ["object"] = "payment_intent",
        ["amount"] = intent.Amount,
        ["amount_capturable"] = intent.AmountCapturable,
        ["amount_received"] = intent.AmountReceived,
        ["currency"] = intent.Currency,
        ["status"] = intent.Status,
        ["capture_method"] = intent.CaptureMethod,
        ["cancellation_reason"] = intent.CancellationReason,
        ["transfer_group"] = intent.TransferGroup,
        ["metadata"] = intent.Metadata,
        ["livemode"] = false,
        ["created"] = intent.Created,
        ["latest_charge"] = intent.ChargeId is null ? null : expandCharge ? ChargeJson(intent) : intent.ChargeId,
    };

    private static Dictionary<string, object?> ChargeJson(PaymentIntent intent) => new()
    {
        ["id"] = intent.ChargeId,
        ["object"] = "charge",
        ["amount"] = intent.AmountReceived,
        ["amount_refunded"] = intent.AmountRefunded,
        ["currency"] = intent.Currency,
        ["disputed"] = false,
        ["livemode"] = false,
        ["created"] = intent.Created,
        ["payment_intent"] = intent.Id,
        ["metadata"] = intent.Metadata,
        ["balance_transaction"] = new Dictionary<string, object?>
        {
            ["id"] = intent.BalanceTransactionId,
            ["object"] = "balance_transaction",
            ["amount"] = intent.AmountReceived,
            ["fee"] = intent.Fee,
            ["net"] = intent.AmountReceived - intent.Fee,
            ["currency"] = intent.Currency,
        },
    };

    // ---- checkout sessions ----

    private Reply CreateSession(Incoming incoming)
    {
        long total = 0;
        for (var index = 0; ; index++)
        {
            var unit = incoming.Param($"line_items[{index}][price_data][unit_amount]");
            if (unit is null)
                break;
            var quantity = incoming.Param($"line_items[{index}][quantity]") ?? "1";
            if (!long.TryParse(unit, NumberStyles.None, CultureInfo.InvariantCulture, out var unitAmount)
                || !long.TryParse(quantity, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                return Fail(400, "invalid_request_error", "Invalid positive integer", "parameter_invalid_integer", $"line_items[{index}]");
            total += unitAmount * count;
        }

        var currency = incoming.Param("line_items[0][price_data][currency]")?.ToLowerInvariant();
        if (total <= 0 || string.IsNullOrEmpty(currency))
            return Fail(400, "invalid_request_error", "Missing required param: line_items.", "parameter_missing", "line_items");
        if (string.IsNullOrWhiteSpace(incoming.Param("success_url")))
            return Fail(400, "invalid_request_error", "Missing required param: success_url.", "parameter_missing", "success_url");

        var now = Now();
        var expiresAt = now + 24 * 3600;
        var invalid = ReadLong(incoming, "expires_at", out var requestedExpiry);
        if (invalid is not null)
            return invalid;
        if (requestedExpiry is { } requested)
        {
            if (requested < now + MinimumSessionLifetimeMinutes * 60 || requested > now + 24 * 3600)
                return Fail(400, "invalid_request_error",
                    "`expires_at` must be at least 30 minutes and at most 24 hours from now.", null, "expires_at");
            expiresAt = requested;
        }

        var session = new CheckoutSession
        {
            Id = NextId("cs"), AmountTotal = total, Currency = currency, Created = now, ExpiresAt = expiresAt,
            ClientReferenceId = incoming.Param("client_reference_id"), Metadata = incoming.Nested("metadata"),
            PaymentIntentMetadata = incoming.Nested("payment_intent_data[metadata]"),
            TransferGroup = incoming.Param("payment_intent_data[transfer_group]"),
            StatementDescriptorSuffix = incoming.Param("payment_intent_data[statement_descriptor_suffix]"),
            CustomerEmail = incoming.Param("customer_email"),
            SuccessUrl = incoming.Param("success_url")!, CancelUrl = incoming.Param("cancel_url"),
            Mode = incoming.Param("mode") ?? "payment",
        };
        session.Url = "https://checkout.stripe.test/c/pay/" + session.Id;
        _sessions.Add(session);
        return Ok(SessionJson(session));
    }

    private Reply ExpireSession(CheckoutSession session)
    {
        if (session.Status != "open")
            return Fail(400, "invalid_request_error",
                "Only Checkout Sessions with a status of `open` can be expired.", null);
        session.Status = "expired";
        session.Url = null;
        AddEvent("checkout.session.expired", SessionJson(session));
        return Ok(SessionJson(session));
    }

    private Reply WithSession(string id, Func<CheckoutSession, Reply> action)
        => _sessions.FirstOrDefault(s => s.Id == id) is { } session ? action(session) : Missing("checkout.session", id);

    private static Dictionary<string, object?> SessionJson(CheckoutSession session) => new()
    {
        ["id"] = session.Id,
        ["object"] = "checkout.session",
        ["mode"] = session.Mode,
        ["url"] = session.Url,
        ["payment_intent"] = session.PaymentIntentId,
        ["status"] = session.Status,
        ["payment_status"] = session.PaymentStatus,
        ["amount_total"] = session.AmountTotal,
        ["currency"] = session.Currency,
        ["customer_email"] = session.CustomerEmail,
        ["livemode"] = false,
        ["created"] = session.Created,
        ["expires_at"] = session.ExpiresAt,
        ["client_reference_id"] = session.ClientReferenceId,
        ["metadata"] = session.Metadata,
        ["success_url"] = session.SuccessUrl,
        ["cancel_url"] = session.CancelUrl,
    };

    // ---- refunds ----

    private Reply CreateRefund(Incoming incoming)
    {
        var intentId = incoming.Param("payment_intent");
        if (string.IsNullOrEmpty(intentId))
            return Fail(400, "invalid_request_error", "Must provide either charge or payment_intent.", "parameter_missing", "payment_intent");
        var intent = FindIntent(intentId);
        if (intent is null)
            return Missing("payment_intent", intentId);
        if (intent.ChargeId is null)
            return Fail(400, "invalid_request_error", "This PaymentIntent has no charge to refund.", "charge_not_refundable");

        var invalid = ReadLong(incoming, "amount", out var requested);
        if (invalid is not null)
            return invalid;
        var remaining = intent.AmountReceived - intent.AmountRefunded;
        var amount = requested ?? remaining;
        if (amount <= 0)
            return Fail(400, "invalid_request_error", "Invalid positive integer", "parameter_invalid_integer", "amount");
        if (amount > remaining)
            return Fail(400, "invalid_request_error", "Refund amount is greater than unrefunded amount on charge.", null, "amount");

        intent.AmountRefunded += amount;
        var refund = new Refund
        {
            Id = NextId("re"), PaymentIntentId = intent.Id, ChargeId = intent.ChargeId, Amount = amount,
            Currency = intent.Currency, Status = "succeeded", Metadata = incoming.Nested("metadata"), Created = Now(),
        };
        _refunds.Add(refund);
        Credit(intent.Currency, -amount);
        AddEvent("charge.refunded", ChargeJson(intent));
        return Ok(RefundJson(refund));
    }

    private Reply ListRefunds(Incoming incoming)
    {
        var intentId = incoming.Param("payment_intent");
        var chargeId = incoming.Param("charge");
        var matching = _refunds.Where(r => (intentId is null || r.PaymentIntentId == intentId) && (chargeId is null || r.ChargeId == chargeId));
        return ListPage(incoming, matching.Reverse(), r => r.Id, RefundJson, "/v1/refunds");
    }

    private static Dictionary<string, object?> RefundJson(Refund refund) => new()
    {
        ["id"] = refund.Id,
        ["object"] = "refund",
        ["amount"] = refund.Amount,
        ["currency"] = refund.Currency,
        ["payment_intent"] = refund.PaymentIntentId,
        ["charge"] = refund.ChargeId,
        ["status"] = refund.Status,
        ["metadata"] = refund.Metadata,
        ["created"] = refund.Created,
    };

    // ---- transfers and reversals ----

    private Reply CreateTransfer(Incoming incoming)
    {
        var invalid = ReadLong(incoming, "amount", out var amount);
        if (invalid is not null)
            return invalid;
        if (amount is not > 0)
            return Fail(400, "invalid_request_error", "Invalid positive integer", "parameter_invalid_integer", "amount");
        var currency = incoming.Param("currency")?.ToLowerInvariant();
        var destination = incoming.Param("destination");
        if (string.IsNullOrEmpty(currency) || string.IsNullOrEmpty(destination))
            return Fail(400, "invalid_request_error", "Missing required param: currency or destination.", "parameter_missing");
        if (EnforceBalance && AvailableBalanceLocked(currency) < amount)
            return Fail(400, "invalid_request_error", "You have insufficient funds in your Stripe account for this transfer.", "balance_insufficient");

        var transfer = new Transfer
        {
            Id = NextId("tr"), Amount = amount.Value, Currency = currency, Destination = destination,
            Metadata = incoming.Nested("metadata"), TransferGroup = incoming.Param("transfer_group"), Created = Now(),
        };
        _transfers.Add(transfer);
        Credit(currency, -amount.Value);
        CreditConnected(destination, currency, amount.Value);
        AddEvent("transfer.created", TransferJson(transfer));
        return Ok(TransferJson(transfer));
    }

    private Reply ListTransfers(Incoming incoming)
    {
        var group = incoming.Param("transfer_group");
        var destination = incoming.Param("destination");
        var matching = _transfers.Where(t => (group is null || t.TransferGroup == group) && (destination is null || t.Destination == destination));
        return ListPage(incoming, matching.Reverse(), t => t.Id, TransferJson, "/v1/transfers");
    }

    private Reply CreateReversal(Incoming incoming, Transfer transfer)
    {
        var invalid = ReadLong(incoming, "amount", out var requested);
        if (invalid is not null)
            return invalid;
        var remaining = transfer.Amount - transfer.AmountReversed;
        var amount = requested ?? remaining;
        if (amount <= 0)
            return Fail(400, "invalid_request_error", "Invalid positive integer", "parameter_invalid_integer", "amount");
        if (amount > remaining)
            return Fail(400, "invalid_request_error", "Reversal amount is greater than transfer amount remaining.", null, "amount");

        // Stripe-managed risk: the reversal pulls from the connected account, which may have nothing left.
        if (EnforceConnectedBalance && ConnectedBalanceLocked(transfer.Destination, transfer.Currency) < amount)
            return Fail(400, "invalid_request_error", "Insufficient funds in the connected account to reverse this transfer.", "balance_insufficient");

        transfer.AmountReversed += amount;
        CreditConnected(transfer.Destination, transfer.Currency, -amount);
        var reversal = new TransferReversal
        {
            Id = NextId("trr"), TransferId = transfer.Id, Amount = amount, Currency = transfer.Currency,
            Metadata = incoming.Nested("metadata"), Created = Now(),
        };
        _reversals.Add(reversal);
        Credit(transfer.Currency, amount);
        AddEvent("transfer.reversed", TransferJson(transfer));
        return Ok(ReversalJson(reversal));
    }

    private Reply WithTransfer(string id, Func<Transfer, Reply> action)
        => _transfers.FirstOrDefault(t => t.Id == id) is { } transfer ? action(transfer) : Missing("transfer", id);

    private static Dictionary<string, object?> TransferJson(Transfer transfer) => new()
    {
        ["id"] = transfer.Id,
        ["object"] = "transfer",
        ["amount"] = transfer.Amount,
        ["amount_reversed"] = transfer.AmountReversed,
        ["currency"] = transfer.Currency,
        ["destination"] = transfer.Destination,
        ["reversed"] = transfer.AmountReversed == transfer.Amount,
        ["metadata"] = transfer.Metadata,
        ["transfer_group"] = transfer.TransferGroup,
        ["livemode"] = false,
        ["created"] = transfer.Created,
    };

    private static Dictionary<string, object?> ReversalJson(TransferReversal reversal) => new()
    {
        ["id"] = reversal.Id,
        ["object"] = "transfer_reversal",
        ["amount"] = reversal.Amount,
        ["currency"] = reversal.Currency,
        ["transfer"] = reversal.TransferId,
        ["metadata"] = reversal.Metadata,
        ["created"] = reversal.Created,
    };

    // ---- balance and events ----

    private long AvailableBalanceLocked(string currency)
        => _balances.TryGetValue(currency, out var balance) ? balance.Available : 0;

    private long ConnectedBalanceLocked(string account, string currency)
        => _connectedBalances.GetValueOrDefault((account, currency));

    private void CreditConnected(string account, string currency, long delta)
        => _connectedBalances[(account, currency)] = ConnectedBalanceLocked(account, currency) + delta;

    private void Credit(string currency, long delta)
    {
        var current = _balances.TryGetValue(currency, out var balance) ? balance : default;
        _balances[currency] = (current.Available + delta, current.Pending);
    }

    private Dictionary<string, object?> PlatformAccountJson() => new()
    {
        ["id"] = PlatformAccountId,
        ["object"] = "account",
        ["country"] = "US",
        ["charges_enabled"] = true,
        ["payouts_enabled"] = true,
        ["details_submitted"] = true,
        ["capabilities"] = new Dictionary<string, object?>
        {
            ["card_payments"] = "active",
            ["transfers"] = "active",
        },
        ["requirements"] = new Dictionary<string, object?>
        {
            ["currently_due"] = Array.Empty<string>(),
            ["past_due"] = Array.Empty<string>(),
            ["disabled_reason"] = null,
        },
    };

    /// <summary>Account id returned by <c>GET /v1/account</c>.</summary>
    public string PlatformAccountId { get; set; } = "acct_fake_platform";

    private Dictionary<string, object?> BalanceJson() => new()
    {
        ["object"] = "balance",
        ["livemode"] = false,
        ["available"] = _balances.Select(b => new Dictionary<string, object?> { ["amount"] = b.Value.Available, ["currency"] = b.Key }).ToList(),
        ["pending"] = _balances.Select(b => new Dictionary<string, object?> { ["amount"] = b.Value.Pending, ["currency"] = b.Key }).ToList(),
    };

    private void AddEvent(string type, Dictionary<string, object?> snapshot)
        => _events.Add(new StripeEvent { Id = NextId("evt"), Type = type, Created = Now(), Object = snapshot });

    private Reply ListEvents(Incoming incoming)
    {
        var type = incoming.Param("type");
        var invalidFrom = ReadLong(incoming, "created[gte]", out var createdFrom);
        if (invalidFrom is not null)
            return invalidFrom;
        var invalidTo = ReadLong(incoming, "created[lte]", out var createdTo);
        if (invalidTo is not null)
            return invalidTo;
        var matching = _events.Where(e => (type is null || e.Type == type)
            && (createdFrom is null || e.Created >= createdFrom) && (createdTo is null || e.Created <= createdTo));
        return ListPage(incoming, matching.Reverse(), e => e.Id, EventJson, "/v1/events");
    }

    private static Dictionary<string, object?> EventJson(StripeEvent stripeEvent) => new()
    {
        ["id"] = stripeEvent.Id,
        ["object"] = "event",
        ["api_version"] = StripeGateway.ApiVersion,
        ["created"] = stripeEvent.Created,
        ["type"] = stripeEvent.Type,
        ["livemode"] = false,
        ["pending_webhooks"] = 0,
        ["data"] = new Dictionary<string, object?> { ["object"] = stripeEvent.Object },
    };

    // ---- shared helpers ----

    private static Reply Ok(object body) => new(200, body);

    private static Reply Missing(string kind, string id)
        => Fail(404, "invalid_request_error", $"No such {kind}: '{id}'", "resource_missing", kind);

    private static Reply Fail(int status, string type, string message, string? code = null, string? param = null)
        => new(status, new Dictionary<string, object?>
        {
            ["error"] = new Dictionary<string, object?> { ["type"] = type, ["code"] = code, ["message"] = message, ["param"] = param },
        });

    /// <summary>Parses an optional integer parameter; returns a 400 reply when present but malformed.</summary>
    private static Reply? ReadLong(Incoming incoming, string name, out long? value)
    {
        value = null;
        var text = incoming.Param(name);
        if (text is null)
            return null;
        if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
            return Fail(400, "invalid_request_error", "Invalid integer: " + text, "parameter_invalid_integer", name);
        value = parsed;
        return null;
    }

    private static Reply ListPage<T>(Incoming incoming, IEnumerable<T> newestFirst, Func<T, string> idOf,
        Func<T, Dictionary<string, object?>> toJson, string url)
    {
        var invalid = ReadLong(incoming, "limit", out var limitValue);
        if (invalid is not null)
            return invalid;
        var limit = limitValue ?? 10;
        if (limit is < 1 or > 100)
            return Fail(400, "invalid_request_error", "Invalid limit: must be between 1 and 100.", "parameter_invalid_integer_range", "limit");

        var items = newestFirst.ToList();
        if (incoming.Param("starting_after") is { Length: > 0 } after)
        {
            var position = items.FindIndex(item => idOf(item) == after);
            if (position < 0)
                return Fail(400, "invalid_request_error", $"No such object: '{after}'", "resource_missing", "starting_after");
            items = items.Skip(position + 1).ToList();
        }

        return Ok(new Dictionary<string, object?>
        {
            ["object"] = "list",
            ["url"] = url,
            ["has_more"] = items.Count > limit,
            ["data"] = items.Take((int)limit).Select(toJson).ToList(),
        });
    }

    private sealed class PaymentIntent
    {
        public string Id { get; init; } = "";
        public long Amount { get; init; }
        public long AmountReceived { get; set; }
        public long AmountCapturable { get; set; }
        public long AmountRefunded { get; set; }
        public long Fee { get; set; }
        public string Currency { get; init; } = "";
        public string Status { get; set; } = "";
        public string CaptureMethod { get; init; } = "automatic";
        public string? CancellationReason { get; set; }
        public string? TransferGroup { get; init; }
        public Dictionary<string, string> Metadata { get; init; } = new();
        public string? ChargeId { get; set; }
        public string? BalanceTransactionId { get; set; }
        public long Created { get; init; }
    }

    private sealed class CheckoutSession
    {
        public string Id { get; init; } = "";
        public string Mode { get; init; } = "payment";
        public string? Url { get; set; }
        public string? PaymentIntentId { get; set; }
        public string Status { get; set; } = "open";
        public string PaymentStatus { get; set; } = "unpaid";
        public long AmountTotal { get; init; }
        public string Currency { get; init; } = "";
        public long Created { get; init; }
        public long ExpiresAt { get; init; }
        public string? ClientReferenceId { get; init; }
        public Dictionary<string, string> Metadata { get; init; } = new();
        public Dictionary<string, string> PaymentIntentMetadata { get; init; } = new();
        public string? TransferGroup { get; init; }
        public string? StatementDescriptorSuffix { get; init; }
        public string? CustomerEmail { get; init; }
        public string SuccessUrl { get; init; } = "";
        public string? CancelUrl { get; init; }
    }

    private sealed class Refund
    {
        public string Id { get; init; } = "";
        public string PaymentIntentId { get; init; } = "";
        public string? ChargeId { get; init; }
        public long Amount { get; init; }
        public string Currency { get; init; } = "";
        public string Status { get; init; } = "";
        public Dictionary<string, string> Metadata { get; init; } = new();
        public long Created { get; init; }
    }

    private sealed class Transfer
    {
        public string Id { get; init; } = "";
        public long Amount { get; init; }
        public long AmountReversed { get; set; }
        public string Currency { get; init; } = "";
        public string Destination { get; init; } = "";
        public Dictionary<string, string> Metadata { get; init; } = new();
        public string? TransferGroup { get; init; }
        public long Created { get; init; }
    }

    private sealed class TransferReversal
    {
        public string Id { get; init; } = "";
        public string TransferId { get; init; } = "";
        public long Amount { get; init; }
        public string Currency { get; init; } = "";
        public Dictionary<string, string> Metadata { get; init; } = new();
        public long Created { get; init; }
    }

    private sealed class StripeEvent
    {
        public string Id { get; init; } = "";
        public string Type { get; init; } = "";
        public long Created { get; init; }
        public Dictionary<string, object?> Object { get; init; } = new();
    }
}
