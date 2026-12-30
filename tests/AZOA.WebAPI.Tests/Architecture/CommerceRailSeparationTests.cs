// SPDX-License-Identifier: UNLICENSED
// Rail separation guard (spec §15): Services/Commerce/** and Controllers/Commerce*.cs must stay independent
// of the unit rail (Services.Fiat, Providers.Fiat, FiatOptions, FiatRailProvider) and contain no hardcoded
// product-name literals. Text scan over CSharpSource (comments and literals separated).

using System.Text.RegularExpressions;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Architecture;

public sealed partial class CommerceRailSeparationTests
{
    [Fact]
    public void Commerce_production_code_does_not_reference_unit_rail_or_hardcode_product_names()
    {
        var violations = CSharpSource.Production()
            .Where(IsScanned)
            .SelectMany(Violations)
            .ToList();

        violations.Should().BeEmpty(
            "Services/Commerce/** and Controllers/Commerce*.cs must not depend on the unit rail (Services.Fiat / Providers.Fiat) or hardcode partner product names");
    }

    [Theory]
    [InlineData("Services/Commerce/Orders/Leak.cs", "using AZOA.WebAPI.Services.Fiat; class A { }")]
    [InlineData("Services/Commerce/Webhooks/Leak.cs", "using AZOA.WebAPI.Services.Fiat.OnRamp; class A { }")]
    [InlineData("Services/Commerce/Payouts/Leak.cs", "using AZOA.WebAPI.Providers.Fiat; class A { }")]
    [InlineData("Controllers/CommerceController.cs", "class A { object X => typeof(AZOA.WebAPI.Services.Fiat.StripeEventEnvelope); }")]
    [InlineData("Controllers/CommerceWebhookController.cs", "class A { object X => typeof(AZOA.WebAPI.Providers.Fiat.FiatOptions); }")]
    [InlineData("Services/Commerce/Orders/Leak.cs", "class A { object X(FiatOptions o) => o; }")]
    [InlineData("Services/Commerce/Orders/Leak.cs", "class A { object X(FiatRailProvider p) => p; }")]
    [InlineData("Services/Commerce/Registration/Leak.cs", "class A { string Brand => \"aevani\"; }")]
    [InlineData("Services/Commerce/Registration/Leak.cs", "class A { string Brand => \"Glitxz\"; }")]
    [InlineData("Controllers/CommerceOperatorController.cs", "class A { string Brand => \"ARDANOVA\"; }")]
    public void The_rule_turns_red_on_a_planted_violation(string path, string text)
    {
        var source = CSharpSource.Parse(path, text);

        IsScanned(source).Should().BeTrue();
        Violations(source).Should().NotBeEmpty();
    }

    [Fact]
    public void Allowed_commerce_code_and_comments_pass()
    {
        var clean = CSharpSource.Parse(
            "Services/Commerce/Payees/Clean.cs",
            "// Pure Aevani readiness comment\nusing AZOA.WebAPI.Providers.Stripe;\nclass A { string Prefix => \"ESCHERBRID\"; string Policy => \"fiat-webhook\"; }");

        IsScanned(clean).Should().BeTrue();
        Violations(clean).Should().BeEmpty();
        IsScanned(CSharpSource.Parse("Services/Fiat/OffRamp/OffRampService.cs", "using AZOA.WebAPI.Providers.Fiat;"))
            .Should().BeFalse();
        IsScanned(CSharpSource.Parse("Providers/Stripe/Commerce/Gateway.cs", "using AZOA.WebAPI.Providers.Fiat;"))
            .Should().BeFalse();
    }

    private static bool IsScanned(CSharpSource source) =>
        source.RelativePath.StartsWith("Services/Commerce/", StringComparison.Ordinal)
        || (source.RelativePath.StartsWith("Controllers/", StringComparison.Ordinal)
            && Path.GetFileName(source.RelativePath).StartsWith("Commerce", StringComparison.Ordinal));

    private static IEnumerable<string> Violations(CSharpSource source)
    {
        foreach (Match match in BannedUnitRailReference().Matches(source.Code))
            yield return $"{source.Location(match.Index)} references unit-rail symbol/namespace '{match.Value}'";

        foreach (var literal in source.Literals)
        {
            var match = HardcodedProductName().Match(literal.Body);
            if (match.Success)
                yield return $"{source.Location(literal.Start)} contains hardcoded product-name literal '{literal.Body}'";
        }
    }

    [GeneratedRegex(@"\b(?:Services\.Fiat|Providers\.Fiat|FiatOptions|FiatRailProvider)\b")]
    private static partial Regex BannedUnitRailReference();

    [GeneratedRegex(@"\b(?:aevani|glitxz|ardanova)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HardcodedProductName();
}
