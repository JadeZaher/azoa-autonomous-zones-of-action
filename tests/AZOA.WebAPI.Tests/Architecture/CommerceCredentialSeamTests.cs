// SPDX-License-Identifier: UNLICENSED
// I17 seam guard: only Services/Commerce/Credentials/ turns config or keys into Stripe credentials; see Services/Commerce/Credentials/AGENTS.md §architecture.
// Text scan over CSharpSource (comments and literals separated); the repo has no Roslyn semantic-model harness.

using System.Text.RegularExpressions;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Architecture;

public sealed partial class CommerceCredentialSeamTests
{
    private const string SeamDirectory = "Services/Commerce/Credentials/";

    [Fact]
    public void No_commerce_code_outside_the_seam_obtains_stripe_credentials_another_way()
    {
        var violations = CSharpSource.Production().Where(IsScanned).SelectMany(Violations).ToList();

        violations.Should().BeEmpty("commerce code gets Stripe credentials only from ICommerceCredentialResolver (spec §8.0, I17)");
    }

    [Theory]
    [InlineData("Services/Commerce/Orders/Leak.cs", "class A { StripeCredentials C() => new(\"u\", \"k\", default); }")]
    [InlineData("Services/Commerce/Orders/Leak.cs", "class A { object C(IConfiguration c) => c[\"Commerce:Stripe:test:RestrictedKey\"]; }")]
    [InlineData("Services/Commerce/Payees/Leak.cs", "class A { object C(IOptions<CommerceStripeNodeOptions> o) => o.Value.Test; }")]
    [InlineData("Controllers/CommerceController.cs", "class A { object C(IOptions<FiatOptions> o) => o.Value; }")]
    [InlineData("Services/Commerce/Webhooks/Leak.cs", "class A { object C(IConfiguration c) => c[\"Commerce__Stripe__live__RestrictedKey\"]; }")]
    [InlineData("Providers/Stripe/Commerce/Leak.cs", "class A { object C(string k) => new StripeCredentials(\"u\", k, default); }")]
    // Unit-rail credential members reached through var, with no banned type name.
    [InlineData("Services/Commerce/Orders/Leak.cs", "class A { object C(dynamic fiat, dynamic env) { var c = fiat.CredentialsFor(env); return c; } }")]
    [InlineData("Services/Commerce/Orders/Leak.cs", "class A { object C(dynamic fiat, dynamic env) { var c = fiat.CredentialsForCreate(env, default); return c; } }")]
    [InlineData("Services/Commerce/Orders/Leak.cs", "class A { object C(dynamic fiat, dynamic env) => fiat.ForEnvironment(env).SecretKey; }")]
    [InlineData("Services/Commerce/Orders/Leak.cs", "class A { object C(dynamic slots) => slots.RestrictedKey; }")]
    // Config read in pieces.
    [InlineData("Services/Commerce/Orders/Leak.cs", "class A { object C(IConfiguration c) => c.GetSection(\"Commerce\").GetSection(\"Stripe\")[\"test:RestrictedKeyX\"]; }")]
    [InlineData("Services/Commerce/Orders/Leak.cs", "class A { object C(IConfiguration c) => c[\"Commerce:\" + \"Stripe\" + \":test\"]; }")]
    // A commerce type outside the scanned folders, found by namespace.
    [InlineData("Services/Elsewhere/Leak.cs", "namespace AZOA.WebAPI.Services.Commerce.Orders; class A { StripeCredentials C() => default; }")]
    [InlineData("Helpers/Leak.cs", "namespace AZOA.WebAPI.Commerce; class A { object C(dynamic fiat) => fiat.CredentialsFor(null); }")]
    // A global-using alias anywhere in production code.
    [InlineData("GlobalUsings.cs", "global using Creds = AZOA.WebAPI.Providers.Fiat.StripeCredentials;")]
    [InlineData("Helpers/GlobalAliases.cs", "global using NodeSlots = AZOA.WebAPI.Services.Commerce.Credentials.CommerceStripeNodeOptions;")]
    public void The_rule_turns_red_on_a_planted_bypass(string path, string text)
    {
        var source = CSharpSource.Parse(path, text);

        IsScanned(source).Should().BeTrue();
        Violations(source).Should().NotBeEmpty();
    }

    [Fact]
    public void The_seam_itself_gateway_parameters_and_unrelated_code_are_allowed()
    {
        Violations(CSharpSource.Parse(SeamDirectory + "X.cs", "class A { StripeCredentials C(IConfiguration c) => new(c[\"Commerce:Stripe:test:RestrictedKey\"], \"\", default); }"))
            .Should().BeEmpty();
        Violations(CSharpSource.Parse("Providers/Stripe/Commerce/Gateway.cs",
                "namespace AZOA.WebAPI.Providers.Stripe.Commerce; class G { Task Call(StripeCredentials credentials) => Send(credentials.SecretKey); }"))
            .Should().BeEmpty();
        IsScanned(CSharpSource.Parse("Services/Commercial/X.cs", "namespace AZOA.WebAPI.Services.Commercial; class A { }")).Should().BeFalse();
        Violations(CSharpSource.Parse("Services/Commerce/Orders/Fine.cs", "class A { string T => \"commerce_order\"; string U => \"stripe_account_id\"; }"))
            .Should().BeEmpty();
    }

    private static bool IsScanned(CSharpSource source) => IsCommerceSource(source) || GlobalUsing().IsMatch(source.Code);

    private static bool IsCommerceSource(CSharpSource source) =>
        source.RelativePath.StartsWith("Services/Commerce/", StringComparison.Ordinal)
        || source.RelativePath.StartsWith("Providers/Stripe/Commerce/", StringComparison.Ordinal)
        || (source.RelativePath.StartsWith("Controllers/", StringComparison.Ordinal) && Path.GetFileName(source.RelativePath).StartsWith("Commerce", StringComparison.Ordinal))
        || CommerceNamespace().IsMatch(source.Code);

    private static bool IsGatewayAdapter(CSharpSource source) =>
        source.RelativePath.StartsWith("Providers/Stripe/Commerce/", StringComparison.Ordinal)
        || source.Code.Contains("namespace AZOA.WebAPI.Providers.Stripe.Commerce", StringComparison.Ordinal);

    private static IEnumerable<string> Violations(CSharpSource source)
    {
        if (source.RelativePath.StartsWith(SeamDirectory, StringComparison.Ordinal)) yield break;

        if (!IsCommerceSource(source))
        {
            // Not commerce code: only its global usings are checked (an alias there reaches every commerce file).
            foreach (Match line in GlobalUsing().Matches(source.Code))
                if (CredentialTokens().IsMatch(line.Value))
                    yield return $"{source.Location(line.Index)} global using exposes a Stripe credential type";
            yield break;
        }

        foreach (var literal in source.Literals.Where(literal => ConfigSlot().IsMatch(literal.Body)))
            yield return $"{source.Location(literal.Start)} reads commerce/unit Stripe configuration";

        var pieces = source.Literals.Where(literal => ConfigPiece().IsMatch(literal.Body.Trim())).ToList();
        if (pieces.Any(literal => literal.Body.Contains("ommerce", StringComparison.OrdinalIgnoreCase))
            && pieces.Any(literal => literal.Body.Contains("tripe", StringComparison.OrdinalIgnoreCase)))
            yield return $"{source.Location(pieces[0].Start)} builds the Commerce/Stripe config path from pieces";

        foreach (Match match in (IsGatewayAdapter(source) ? AdapterTokens() : CredentialTokens()).Matches(source.Code))
            yield return $"{source.Location(match.Index)} uses {match.Value.Trim()} outside {SeamDirectory}";
    }

    [GeneratedRegex(@"Commerce(:|__)Stripe|^Fiat(:|__)", RegexOptions.IgnoreCase)]
    private static partial Regex ConfigSlot();

    [GeneratedRegex(@"^(Commerce|Stripe)(:|__)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ConfigPiece();

    [GeneratedRegex(@"\bnamespace\s+[\w.]*\bCommerce\b")]
    private static partial Regex CommerceNamespace();

    [GeneratedRegex(@"\bglobal\s+using\b[^;]*;")]
    private static partial Regex GlobalUsing();

    [GeneratedRegex(@"\b(StripeCredentials|CommerceStripeNodeOptions|CommerceStripeEnvironmentSlots|CommerceStripeConfiguration|CommerceStripeTestOverrides|FiatOptions|ICommerceKeySource|BrokerNodeConfigKeySource|CommerceKeyLookup|CredentialsFor|CredentialsForCreate|ForEnvironment|SecretKey|RestrictedKey|RestrictedKeyNext)\b")]
    private static partial Regex CredentialTokens();

    [GeneratedRegex(@"\bnew\s+StripeCredentials\b|\b(CommerceStripeNodeOptions|CommerceStripeEnvironmentSlots|CommerceStripeConfiguration|CommerceStripeTestOverrides|FiatOptions|ICommerceKeySource|BrokerNodeConfigKeySource|CommerceKeyLookup|CredentialsFor|CredentialsForCreate|ForEnvironment|RestrictedKey|RestrictedKeyNext)\b")]
    private static partial Regex AdapterTokens();
}
