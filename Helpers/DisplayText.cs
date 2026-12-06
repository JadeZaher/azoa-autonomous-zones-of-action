using System.Globalization;
using System.Text;

namespace AZOA.WebAPI.Helpers;

/// <summary>
/// The one sanitiser for author- or user-supplied text shown on approval pages, device payloads and audit rows: drops control,
/// newline, bidi-override and zero-width characters and caps the result with a visible ellipsis.
/// </summary>
public static class DisplayText
{
    public const int DefaultMax = 64;

    public static string Clean(string? value, int max = DefaultMax)
    {
        if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) continue;
            builder.Append(rune.ToString());
        }
        var text = builder.ToString().Trim();
        return text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
    }
}
