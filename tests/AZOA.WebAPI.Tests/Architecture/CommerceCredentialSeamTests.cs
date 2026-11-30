// SPDX-License-Identifier: UNLICENSED
// I17 seam guard: only Services/Commerce/Credentials/ turns config or keys into Stripe credentials; see Services/Commerce/Credentials/AGENTS.md §architecture.

using System.Text.RegularExpressions;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Architecture;

public sealed partial class CommerceCredentialSeamTests
{
    private const string SeamDirectory = "Services/Commerce/Credentials/";

    [Fact]
    public void No_commerce_code_outside_the_seam_obtains_stripe_credentials_another_way()
    {
        var violations = CSharpSource.Production().Where(IsCommerceSource).SelectMany(Violations).ToList();

        violations.Should().BeEmpty("commerce code gets Stripe credentials only from ICommerceCredentialResolver (spec §8.0, I17)");
    }

    [Theory]
    [InlineData("Services/Commerce/Orders/Leak.cs", "class A { StripeCredentials C() => new(\"u\", \"k\", default); }")]
    [InlineData("Services/Commerce/Orders/Leak.cs", "class A { object C(IConfiguration c) => c[\"Commerce:Stripe:test:RestrictedKey\"]; }")]
    [InlineData("Services/Commerce/Payees/Leak.cs", "class A { object C(IOptions<CommerceStripeNodeOptions> o) => o.Value.Test; }")]
    [InlineData("Controllers/CommerceController.cs", "class A { object C(IOptions<FiatOptions> o) => o.Value; }")]
    [InlineData("Services/Commerce/Webhooks/Leak.cs", "class A { object C(IConfiguration c) => c[\"Commerce__Stripe__live__RestrictedKey\"]; }")]
    [InlineData("Providers/Stripe/Commerce/Leak.cs", "class A { object C(string k) => new StripeCredentials(\"u\", k, default); }")]
    public void The_rule_turns_red_on_a_planted_bypass(string path, string text)
    {
        var source = CSharpSource.Parse(path, text);

        IsCommerceSource(source).Should().BeTrue();
        Violations(source).Should().NotBeEmpty();
    }

    [Fact]
    public void The_seam_itself_and_gateway_parameters_are_allowed()
    {
        Violations(CSharpSource.Parse(SeamDirectory + "X.cs", "class A { StripeCredentials C(IConfiguration c) => new(c[\"Commerce:Stripe:test:RestrictedKey\"], \"\", default); }"))
            .Should().BeEmpty();
        Violations(CSharpSource.Parse("Providers/Stripe/Commerce/Gateway.cs", "class G { Task Call(StripeCredentials credentials) => Task.CompletedTask; }"))
            .Should().BeEmpty();
    }

    private static bool IsCommerceSource(CSharpSource source) =>
        source.RelativePath.StartsWith("Services/Commerce/", StringComparison.Ordinal)
        || source.RelativePath.StartsWith("Providers/Stripe/Commerce/", StringComparison.Ordinal)
        || (source.RelativePath.StartsWith("Controllers/", StringComparison.Ordinal) && Path.GetFileName(source.RelativePath).StartsWith("Commerce", StringComparison.Ordinal));

    private static IEnumerable<string> Violations(CSharpSource source)
    {
        if (source.RelativePath.StartsWith(SeamDirectory, StringComparison.Ordinal)) yield break;
        var gatewayAdapter = source.RelativePath.StartsWith("Providers/Stripe/Commerce/", StringComparison.Ordinal);

        foreach (var literal in source.Literals.Where(literal => ConfigSlot().IsMatch(literal.Body)))
            yield return $"{source.Location(literal.Start)} reads commerce/unit Stripe configuration";

        foreach (Match match in (gatewayAdapter ? ConstructedCredentials() : CredentialTypes()).Matches(source.Code))
            yield return $"{source.Location(match.Index)} uses {match.Value.Trim()} outside {SeamDirectory}";
    }

    [GeneratedRegex(@"Commerce(:|__)Stripe|^Fiat(:|__)", RegexOptions.IgnoreCase)]
    private static partial Regex ConfigSlot();

    [GeneratedRegex(@"\b(StripeCredentials|CommerceStripeNodeOptions|CommerceStripeEnvironmentSlots|FiatOptions|ICommerceKeySource|BrokerNodeConfigKeySource|CommerceKeyLookup)\b")]
    private static partial Regex CredentialTypes();

    [GeneratedRegex(@"\bnew\s+StripeCredentials\b|\b(CommerceStripeNodeOptions|CommerceStripeEnvironmentSlots|FiatOptions|ICommerceKeySource|BrokerNodeConfigKeySource|CommerceKeyLookup)\b")]
    private static partial Regex ConstructedCredentials();
}
