// SPDX-License-Identifier: UNLICENSED

using System.Globalization;
using System.Text;

namespace AZOA.WebAPI.Services.Kyc;

/// <summary>Outcome of comparing a re-verified subject with the person bound to a user.</summary>
public enum BirthdayComparison { Same, Different, Unknown }

public enum KycIdentityMatch
{
    SamePerson,
    NameMismatch,
    DifferentPerson,
}

/// <summary>Conservative cross-vendor name/date comparison for restore checks; see Services/Kyc/AGENTS.md §restore-identity.</summary>
public static class KycNameMatching
{
    // Letters NFKD does not decompose.
    private static readonly IReadOnlyDictionary<char, string> Folds = new Dictionary<char, string>
    {
        ['\u00DF'] = "SS", ['\u00C6'] = "AE", ['\u00E6'] = "AE", ['\u00D8'] = "O", ['\u00F8'] = "O", ['\u0141'] = "L", ['\u0142'] = "L",
        ['\u0110'] = "D", ['\u0111'] = "D", ['\u00DE'] = "TH", ['\u00FE'] = "TH", ['\u0152'] = "OE", ['\u0153'] = "OE",
    };

    // ICAO 9303 / German transliteration of umlauts (MRZ "MUELLER" for "Müller").
    private static readonly IReadOnlyDictionary<char, string> Umlauts = new Dictionary<char, string>
    {
        ['\u00C4'] = "AE", ['\u00E4'] = "AE", ['\u00D6'] = "OE", ['\u00F6'] = "OE", ['\u00DC'] = "UE", ['\u00FC'] = "UE",
    };

    /// <summary>True when the names are equal after folding, under plain diacritic stripping OR umlaut transliteration.</summary>
    public static bool SameName(string? stored, string? verified)
    {
        if (string.IsNullOrWhiteSpace(stored) || string.IsNullOrWhiteSpace(verified)) return false;
        return Canonical(stored, umlauts: false) == Canonical(verified, umlauts: false)
            || Canonical(stored, umlauts: true) == Canonical(verified, umlauts: true)
            || Canonical(stored, umlauts: true) == Canonical(verified, umlauts: false)
            || Canonical(stored, umlauts: false) == Canonical(verified, umlauts: true);
    }

    private static readonly string[] BirthdayFormats = ["yyyy-MM-dd", "yyyyMMdd", "dd.MM.yyyy", "yyyy/MM/dd"];

    /// <summary>Same calendar date (ISO yyyy-MM-dd); unparseable never matches.</summary>
    public static bool SameBirthday(string? stored, string? verified) => CompareBirthday(stored, verified) == BirthdayComparison.Same;

    /// <summary>
    /// Compares a STORED birth date (ISO first, then other date-only formats or an ISO instant) with a verified ISO one.
    /// An unparseable stored value is Unknown, never Different: another vendor's format is not evidence of another person.
    /// </summary>
    public static BirthdayComparison CompareBirthday(string? stored, string? verified)
    {
        if (!DateOnly.TryParseExact(verified?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var right))
            return BirthdayComparison.Unknown;
        var text = stored?.Trim();
        if (DateOnly.TryParseExact(text, BirthdayFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var left)
            || (text is not null && text.Contains('T') && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant)
                && (left = DateOnly.FromDateTime(instant.UtcDateTime)) != default))
            return left == right ? BirthdayComparison.Same : BirthdayComparison.Different;
        return BirthdayComparison.Unknown;
    }

    /// <summary>NFKD, combining marks stripped, special letters folded, upper-cased, separators collapsed to one space.</summary>
    public static string Canonical(string value, bool umlauts)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
            builder.Append(umlauts && Umlauts.TryGetValue(character, out var transliterated) ? transliterated : character.ToString());
        var decomposed = builder.ToString().Normalize(NormalizationForm.FormKD);
        var folded = new StringBuilder(decomposed.Length);
        var pendingSpace = false;
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            if (!char.IsLetterOrDigit(character)) { pendingSpace = folded.Length > 0; continue; }
            if (pendingSpace) { folded.Append(' '); pendingSpace = false; }
            if (Folds.TryGetValue(character, out var replacement)) folded.Append(replacement);
            else folded.Append(char.ToUpperInvariant(character));
        }
        return folded.ToString();
    }
}
