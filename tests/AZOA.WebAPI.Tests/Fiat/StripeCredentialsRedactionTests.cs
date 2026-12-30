using System.Text.Json;
using AZOA.WebAPI.Providers.Stripe;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Fiat;

public sealed class StripeCredentialsRedactionTests
{
    private const string Sentinel = "sk_live_SENTINEL_do_not_print";
    private static readonly StripeCredentials Value = new("https://api.stripe.test", Sentinel, TimeSpan.FromSeconds(5), StampBrand: true);

    private sealed record Embedding(StripeCredentials Credentials, string Label);

    [Fact]
    public void NoFormattingOrSerialisationPathPrintsTheSecretKey()
    {
        var rendered = new[]
        {
            Value.ToString(),
            $"{Value}",
            string.Format("{0}", Value),
            new Embedding(Value, "x").ToString(),
            $"{new Embedding(Value, "x")}",
            JsonSerializer.Serialize(Value),
            JsonSerializer.Serialize(new Embedding(Value, "x")),
            new InvalidOperationException($"failed {Value}").Message,
        };

        rendered.Should().AllSatisfy(text => text.Should().NotContain(Sentinel));
        Value.ToString().Should().Contain("https://api.stripe.test").And.Contain("[redacted]");
    }

    [Fact]
    public void ValueEqualityStillDistinguishesKeys()
    {
        var same = new StripeCredentials("https://api.stripe.test", Sentinel, TimeSpan.FromSeconds(5), StampBrand: true);
        var otherKey = Value with { SecretKey = "sk_live_other" };

        Value.Should().Be(same);
        Value.GetHashCode().Should().Be(same.GetHashCode());
        Value.Should().NotBe(otherKey);
        Value.SecretKey.Should().Be(Sentinel);
    }
}
