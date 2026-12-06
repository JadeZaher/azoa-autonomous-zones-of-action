using System.Globalization;
using System.Text;

namespace AZOA.WebAPI.Helpers;

/// <summary>
/// The one sanitiser for author- or user-supplied text shown on approval pages, device payloads and audit rows: drops control,
/// format (bidi/zero-width), line/paragraph separator, private-use and unassigned code points and invisible fillers, keeps at most
/// two combining marks per base character, and caps by rune with a visible ellipsis (never splits a surrogate pair).
/// </summary>
public static class DisplayText
{
    public const int DefaultMax = 64;
    private const int MaxCombiningMarks = 2;

    /// <summary>Hangul fillers and the braille blank render as nothing but are ordinary letters/symbols to Unicode.</summary>
    private static readonly HashSet<int> InvisibleLetters = [0x3164, 0x115F, 0x1160, 0xFFA0, 0x2800];

    public static string Clean(string? value, int max = DefaultMax)
    {
        if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
        var runes = new List<Rune>(value.Length);
        var marks = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                or UnicodeCategory.Surrogate || InvisibleLetters.Contains(rune.Value)) continue;
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                if (++marks > MaxCombiningMarks) continue;
            }
            else marks = 0;
            runes.Add(rune);
        }
        var text = string.Concat(runes.Select(rune => rune.ToString())).Trim();
        var trimmed = text.EnumerateRunes().ToList();
        return trimmed.Count <= max ? text : string.Concat(trimmed.Take(max - 1).Select(rune => rune.ToString())).TrimEnd() + "…";
    }

    /// <summary>True when <paramref name="value"/> needs no cleaning at all (used to refuse, not repair, values the member signs).</summary>
    public static bool IsClean(string? value) => string.Equals(value ?? string.Empty, Clean(value, int.MaxValue), StringComparison.Ordinal);
}
