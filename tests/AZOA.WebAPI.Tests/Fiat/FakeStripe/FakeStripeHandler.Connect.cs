using System.Text.Json;

namespace AZOA.WebAPI.Tests.Fiat.FakeStripe;

// Connected accounts, onboarding links and charge reads. The account rules mirror what real Stripe answered
// on the Escherbridge platform in test mode on 2026-11-29 (see AGENTS.md section Connect).
public sealed partial class FakeStripeHandler
{
    /// <summary>What real Stripe answered for a legacy <c>type</c> or a platform that collects losses.</summary>
    public const string LegacyAccountShapeRefusal =
        "You tried to create an Accounts v1 connected account using the legacy `type` field with your platform as the losses collector. "
        + "Use Accounts v2, remove `type`, and set `losses_collector` to `stripe`. "
        + "https://docs.stripe.com/connect/risk-management/connected-accounts-with-managed-risk";

    private readonly List<ConnectedAccount> _accounts = new();
    private int _accountLinks;

    public int AccountCount { get { lock (_gate) return _accounts.Count; } }

    /// <summary>Ids of every connected account opened so far, oldest first.</summary>
    public IReadOnlyList<string> AccountIds { get { lock (_gate) return _accounts.Select(a => a.Id).ToList(); } }

    /// <summary>The person finished hosted onboarding: details submitted, transfers active, payouts enabled.</summary>
    public void CompleteAccountOnboarding(string accountId)
    {
        lock (_gate)
        {
            var account = _accounts.FirstOrDefault(a => a.Id == accountId) ?? throw new InvalidOperationException("No such account.");
            account.DetailsSubmitted = true;
            account.TransfersActive = true;
            account.PayoutsEnabled = true;
        }
    }

    /// <summary>Sets the two readiness facts independently (a real account can report either without the other).</summary>
    public void SetAccountCapabilities(string accountId, bool transfersActive, bool payoutsEnabled)
    {
        lock (_gate)
        {
            var account = _accounts.FirstOrDefault(a => a.Id == accountId) ?? throw new InvalidOperationException("No such account.");
            account.DetailsSubmitted = true;
            account.TransfersActive = transfersActive;
            account.PayoutsEnabled = payoutsEnabled;
        }
    }

    /// <summary>The payer disputes a settled payment: emits <c>charge.dispute.created</c> with the dispute as its object.</summary>
    public void OpenDispute(string paymentIntentId)
    {
        lock (_gate)
        {
            var intent = FindIntent(paymentIntentId) ?? throw new InvalidOperationException("No such payment intent.");
            var dispute = new Dispute { Id = NextId("dp"), PaymentIntentId = intent.Id, ChargeId = intent.ChargeId!, Amount = intent.AmountReceived, Currency = intent.Currency };
            _disputes.Add(dispute);
            AddEvent("charge.dispute.created", DisputeJson(dispute));
        }
    }

    private readonly List<Dispute> _disputes = new();

    private Reply ListDisputes(Incoming incoming)
    {
        var paymentIntent = incoming.Param("payment_intent");
        return ListPage(incoming, _disputes.Where(d => paymentIntent is null || d.PaymentIntentId == paymentIntent).Reverse(),
            d => d.Id, DisputeJson, "/v1/disputes");
    }

    private static Dictionary<string, object?> DisputeJson(Dispute dispute) => new()
    {
        ["id"] = dispute.Id, ["object"] = "dispute", ["charge"] = dispute.ChargeId, ["payment_intent"] = dispute.PaymentIntentId,
        ["amount"] = dispute.Amount, ["currency"] = dispute.Currency, ["status"] = "needs_response", ["livemode"] = false,
        ["balance_transactions"] = Array.Empty<object>(), ["metadata"] = new Dictionary<string, string>(),
    };

    private sealed class Dispute
    {
        public string Id { get; init; } = "";
        public string PaymentIntentId { get; init; } = "";
        public string ChargeId { get; init; } = "";
        public long Amount { get; init; }
        public string Currency { get; init; } = "";
    }

    /// <summary>The newest event of <paramref name="eventType"/> as the JSON body Stripe would deliver to a webhook.</summary>
    public string LastEventBody(string eventType)
    {
        lock (_gate)
            return JsonSerializer.Serialize(EventJson(_events.Last(e => e.Type == eventType)));
    }

    private Reply CreateAccount(Incoming incoming)
    {
        if (incoming.Param("type") is not null || incoming.Param("controller[losses][payments]") != "stripe")
            return Fail(400, "invalid_request_error", LegacyAccountShapeRefusal);
        var country = incoming.Param("country");
        if (string.IsNullOrWhiteSpace(country))
            return Fail(400, "invalid_request_error", "Missing required param: country.", "parameter_missing", "country");

        var account = new ConnectedAccount
        {
            Id = NextId("acct"), Country = country, Created = Now(),
            DashboardType = incoming.Param("controller[stripe_dashboard][type]") ?? "full",
            RequirementCollection = incoming.Param("controller[requirement_collection]") ?? "stripe",
            LossesPayments = incoming.Param("controller[losses][payments]")!,
            FeesPayer = incoming.Param("controller[fees][payer]") ?? "account",
            PayoutInterval = incoming.Param("settings[payouts][schedule][interval]") ?? "daily",
            Metadata = incoming.Nested("metadata"),
        };
        _accounts.Add(account);
        return Ok(AccountJson(account));
    }

    private Reply UpdateAccount(Incoming incoming, ConnectedAccount account)
    {
        if (incoming.Param("settings[payouts][schedule][interval]") is { } interval)
            account.PayoutInterval = interval;
        return Ok(AccountJson(account));
    }

    private Reply ListAccounts(Incoming incoming)
    {
        var invalidFrom = ReadLong(incoming, "created[gte]", out var createdFrom);
        if (invalidFrom is not null)
            return invalidFrom;
        var invalidTo = ReadLong(incoming, "created[lte]", out var createdTo);
        if (invalidTo is not null)
            return invalidTo;
        var matching = _accounts.Where(a => (createdFrom is null || a.Created >= createdFrom) && (createdTo is null || a.Created <= createdTo));
        return ListPage(incoming, matching.Reverse(), a => a.Id, AccountJson, "/v1/accounts");
    }

    private Reply CreateAccountLink(Incoming incoming)
    {
        var accountId = incoming.Param("account");
        if (_accounts.All(a => a.Id != accountId))
            return Missing("account", accountId ?? string.Empty);
        if (incoming.Param("type") != "account_onboarding")
            return Fail(400, "invalid_request_error", "Invalid type.", "parameter_invalid_enum", "type");
        return Ok(new Dictionary<string, object?>
        {
            ["object"] = "account_link", ["created"] = Now(), ["expires_at"] = Now() + 300,
            ["url"] = $"https://connect.fake-stripe.test/setup/{accountId}/{++_accountLinks}",
        });
    }

    private Reply ReadCharge(string chargeId)
        => _paymentIntents.FirstOrDefault(p => p.ChargeId == chargeId) is { } intent ? Ok(ChargeJson(intent)) : Missing("charge", chargeId);

    private Reply WithAccount(string id, Func<ConnectedAccount, Reply> action)
        => _accounts.FirstOrDefault(a => a.Id == id) is { } account ? action(account) : Missing("account", id);

    private static Dictionary<string, object?> AccountJson(ConnectedAccount account) => new()
    {
        ["id"] = account.Id,
        ["object"] = "account",
        // Accounts opened with `controller` report the legacy type as "none".
        ["type"] = "none",
        ["country"] = account.Country,
        ["controller"] = new Dictionary<string, object?>
        {
            ["type"] = "application",
            ["is_controller"] = true,
            ["requirement_collection"] = account.RequirementCollection,
            ["stripe_dashboard"] = new Dictionary<string, object?> { ["type"] = account.DashboardType },
            ["losses"] = new Dictionary<string, object?> { ["payments"] = account.LossesPayments },
            ["fees"] = new Dictionary<string, object?> { ["payer"] = account.FeesPayer },
        },
        ["capabilities"] = new Dictionary<string, object?> { ["transfers"] = account.TransfersActive ? "active" : "inactive" },
        ["payouts_enabled"] = account.PayoutsEnabled,
        ["charges_enabled"] = false,
        ["details_submitted"] = account.DetailsSubmitted,
        ["requirements"] = new Dictionary<string, object?>
        {
            ["currently_due"] = account.DetailsSubmitted ? Array.Empty<string>() : new[] { "external_account", "individual.verification.document" },
            ["past_due"] = Array.Empty<string>(),
            ["disabled_reason"] = account.PayoutsEnabled ? null : "requirements.past_due",
        },
        ["settings"] = new Dictionary<string, object?>
        {
            ["payouts"] = new Dictionary<string, object?>
            {
                ["schedule"] = new Dictionary<string, object?> { ["interval"] = account.PayoutInterval },
            },
        },
        ["metadata"] = account.Metadata,
        ["created"] = account.Created,
    };

    private sealed class ConnectedAccount
    {
        public string Id { get; init; } = "";
        public string Country { get; init; } = "";
        public long Created { get; init; }
        public string DashboardType { get; init; } = "";
        public string RequirementCollection { get; init; } = "";
        public string LossesPayments { get; init; } = "";
        public string FeesPayer { get; init; } = "";
        public string PayoutInterval { get; set; } = "";
        public Dictionary<string, string> Metadata { get; init; } = new();
        public bool DetailsSubmitted { get; set; }
        public bool TransfersActive { get; set; }
        public bool PayoutsEnabled { get; set; }
    }
}
