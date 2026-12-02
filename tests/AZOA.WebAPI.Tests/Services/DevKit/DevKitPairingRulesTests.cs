using AZOA.WebAPI.Services.DevKit;
using FluentAssertions;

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
