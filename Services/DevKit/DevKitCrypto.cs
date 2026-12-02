using System.Security.Cryptography;
using System.Text;

namespace AZOA.WebAPI.Services.DevKit;

/// <summary>Code, id, hash and PKCE helpers of the DevKit pairing; see <c>Services/DevKit/AGENTS.md</c>.</summary>
public static class DevKitCrypto
{
    /// <summary>31 characters with no 0/O, 1/I/L look-alikes; 8 of them carry about 39 bits.</summary>
    public const string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    public const int CodeLength = 8;

    /// <summary>Public pairing id: 128 random bits, lowercase hex.</summary>
    public static string NewPairingId() => ByteEncoding.ToLowerHex(RandomNumberGenerator.GetBytes(16));

    /// <summary>Exactly 32 lowercase hex characters.</summary>
    public static bool IsPairingId(string? value)
        => value is { Length: 32 } && value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public static string NewUserCode()
        => string.Create(CodeLength, 0, static (span, _) =>
        {
            for (var index = 0; index < span.Length; index++)
                span[index] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
        });

    /// <summary>Upper-cases and strips spaces and hyphens; null when the result is not exactly a code.</summary>
    public static string? NormalizeCode(string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed) || typed.Length > 32)
            return null;
        var code = new string(typed.Where(character => character is not (' ' or '-')).Select(char.ToUpperInvariant).ToArray());
        return code.Length == CodeLength && code.All(character => CodeAlphabet.Contains(character)) ? code : null;
    }

    public static string HashCode(string normalizedCode) => Sha256Hex("azoa-devkit-code:" + normalizedCode);

    public static string HashChallenge(string challenge) => Sha256Hex("azoa-devkit-challenge:" + challenge);

    /// <summary>A PKCE S256 challenge is 43 base64url characters.</summary>
    public static bool IsChallenge(string? value)
        => value is { Length: 43 } && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    /// <summary>RFC 7636 verifier grammar: 43 to 128 unreserved characters.</summary>
    public static bool IsVerifier(string? value)
        => value is { Length: >= 43 and <= 128 } && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~');

    /// <summary>S256: base64url(SHA-256(verifier)) without padding.</summary>
    public static string ChallengeOf(string verifier)
        => Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Constant-time check that the verifier produces the challenge whose hash was stored.</summary>
    public static bool VerifierMatches(string verifier, string storedChallengeHash)
        => CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(HashChallenge(ChallengeOf(verifier))),
            Encoding.ASCII.GetBytes(storedChallengeHash));

    private static string Sha256Hex(string value) => ByteEncoding.ToLowerHex(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
