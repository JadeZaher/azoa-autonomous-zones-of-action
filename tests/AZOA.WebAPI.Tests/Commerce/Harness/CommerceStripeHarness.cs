using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Tests.Fiat.FakeStripe;
using Microsoft.Extensions.Logging.Abstractions;

namespace AZOA.WebAPI.Tests.Commerce.Harness;

/// <summary>Fake Stripe plus the real commerce adapter, brand-stamping on; see <c>Commerce/Harness/AGENTS.md</c>.</summary>
public sealed class CommerceStripeHarness
{
    public CommerceStripeHarness(long platformUsd = 100_000)
    {
        Stripe = new FakeStripeHandler();
        Stripe.SetBalance("usd", platformUsd);
        Credentials = Stripe.Credentials with { StampBrand = true };
        Gateway = new StripeCommerceGateway(Stripe.HttpClientFactory, NullLogger<StripeCommerceGateway>.Instance);
    }

    public FakeStripeHandler Stripe { get; }

    public StripeCredentials Credentials { get; }

    public StripeCommerceGateway Gateway { get; }

    /// <summary>Opens and onboards a connected account; returns its id.</summary>
    public async Task<string> OnboardedAccountAsync(string tag = "payee")
    {
        var created = await Gateway.CreateConnectedAccountAsync(Credentials, new CommerceAccountRequest("claim-" + tag, "subject-" + tag, "US", "acct-key-" + tag));
        var accountId = created.Value!.AccountId;
        Stripe.CompleteAccountOnboarding(accountId);
        return accountId;
    }

    public static CommerceTransferRequest Transfer(string accountId, string key, long amount = 5000)
        => new("intent-" + key, accountId, amount, "usd", "group-" + key, key);
}
