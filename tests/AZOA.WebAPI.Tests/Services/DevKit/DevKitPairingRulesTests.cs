using AZOA.WebAPI.Services.DevKit;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace AZOA.WebAPI.Tests.Services.DevKit;

/// <summary>Pure rules of the DevKit pairing: client-name sanitising, PKCE S256 and typed-code normalisation.</summary>
public sealed class DevKitPairingRulesTests
{
    [Theory]
    [InlineData("Claude Code", "Claude Code")]
    [InlineData("  Cursor_2  ", "Cursor_2")]
    [InlineData("AZOA Official Installer", "Unnamed tool")]
    [InlineData("Cl\u0430ude", "Unnamed tool")]
    [InlineData("evil.exe", "Unnamed tool")]
    [InlineData("", "Unnamed tool")]
    [InlineData("a-very-long-tool-name-that-keeps-going-past-forty", "Unnamed tool")]
    public void Client_names_follow_the_community_display_name_rules(string raw, string expected)
        => DevKitPairingService.SanitizeClientName(raw).Should().Be(expected);

    [Theory]
    [InlineData(null, null, null, null, null)]
    [InlineData("/devkit-pair", "", "", "", null)]
    [InlineData("", "https://site.example.org/app", "", "", null)]
    [InlineData("", "ftp://site.example.org", "", "", null)]
    [InlineData("", "http://site.example.org", "", "", null)]
    [InlineData("", "https://u:p@site.example.org", "", "", null)]
    [InlineData("", "", "", "", null)]
    [InlineData("https://dev.example.org/", "https://auth.example.org", "", "", "https://dev.example.org/devkit-pair")]
    [InlineData("", "", "https://oidc.example.org", "", "https://oidc.example.org/devkit-pair")]
    [InlineData("/x", "", "", "https://hosted.example.org/", "https://hosted.example.org/devkit-pair")]
    [InlineData("", "http://localhost:3000", "", "", "http://localhost:3000/devkit-pair")]
    public void Verification_url_is_absolute_from_the_first_valid_origin_setting_or_absent(
        string? explicitBase, string? auth, string? oidc, string? hosted, string? expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DevKit:VerificationBaseUrl"] = explicitBase,
            ["Auth:FrontendBaseUrl"] = auth,
            ["Oidc:FrontendBaseUrl"] = oidc,
            ["Tenant:ClaimInvites:HostedBaseUrl"] = hosted,
        }).Build();

        new DevKitSettings(configuration).VerificationUrl.Should().Be(expected);
    }

    [Fact]
    public void S256_matches_the_rfc7636_appendix_b_vector_and_only_that_verifier_verifies()
    {
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

        DevKitCrypto.ChallengeOf(verifier).Should().Be(challenge);
        DevKitCrypto.VerifierMatches(verifier, DevKitCrypto.HashChallenge(challenge)).Should().BeTrue();
        DevKitCrypto.VerifierMatches(verifier[..^1] + "Y", DevKitCrypto.HashChallenge(challenge)).Should().BeFalse();
    }

    [Theory]
    [InlineData("abcd-efgh", "ABCDEFGH")]
    [InlineData(" ab cd efgh ", "ABCDEFGH")]
    [InlineData("ABCDEFG", null)]
    [InlineData("ABCDEF0H", null)]
    [InlineData("ABCDEFGHJ", null)]
    public void Typed_codes_are_forgiving_about_case_and_separators_but_strict_about_the_alphabet(string typed, string? expected)
        => DevKitCrypto.NormalizeCode(typed).Should().Be(expected);
}
