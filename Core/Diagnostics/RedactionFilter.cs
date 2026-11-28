using System.Text.RegularExpressions;

namespace AZOA.WebAPI.Core.Diagnostics;

/// <summary>
/// Replaces sensitive values in dictionaries and JSON strings with <c>[REDACTED]</c>
/// using case-insensitive substring matching against the configured deny-list.
/// </summary>
public static partial class RedactionFilter
{
    private const string Replacement = "[REDACTED]";

    /// <summary>
    /// Returns a new dictionary with any entry whose key contains a deny-list substring
    /// replaced by <c>[REDACTED]</c>. Surviving string values, including those nested in
    /// dictionaries and lists, have Stripe secret values redacted. Input is not mutated.
    /// </summary>
    public static Dictionary<string, object?> Redact(
        IEnumerable<KeyValuePair<string, object?>> source,
        IReadOnlyList<string> denyList)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source)
        {
            result[key] = IsSensitiveKey(key, denyList) ? Replacement : RedactSecretsInValue(value);
        }
        return result;
    }

    /// <summary>Replaces Stripe secret values (<c>sk_</c>, <c>rk_</c>, <c>whsec_</c> prefixes) with <c>[REDACTED]</c>.</summary>
    public static string RedactSecretValues(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return StripeSecretValue().Replace(text, Replacement);
    }

    // Value-pattern rule: the prefix plus a long alphanumeric body is the signal, whatever the key is named and whatever
    // precedes it (no left boundary: escapes like %3D, %20 or a backslash-n end in an alphanumeric and would hide one). Real Stripe
    // secrets have 24+ body characters with no underscore; ordinary words (task_test_retry) have short or underscored tails.
    [GeneratedRegex("(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{16,}|whsec_[A-Za-z0-9+/=]{16,}", RegexOptions.CultureInvariant)]
    private static partial Regex StripeSecretValue();

    private static object? RedactSecretsInValue(object? value) => value switch
    {
        string text => RedactSecretValues(text),
        IEnumerable<KeyValuePair<string, object?>> pairs => pairs.ToDictionary(
            pair => pair.Key,
            pair => RedactSecretsInValue(pair.Value),
            StringComparer.OrdinalIgnoreCase),
        IEnumerable<object?> items => items.Select(RedactSecretsInValue).ToList(),
        _ => value,
    };

    /// <summary>
    /// Redacts JSON string values whose property name matches a deny-list entry, then Stripe
    /// secret values anywhere in the text. Replaces <c>"key":"anyvalue"</c> with <c>"key":"[REDACTED]"</c>.
    /// </summary>
    public static string RedactJson(string json, IReadOnlyList<string> denyList)
    {
        if (string.IsNullOrEmpty(json)) return json;

        foreach (var key in denyList)
        {
            // Match "key":"<value>" — value is any quoted string (non-greedy).
            var pattern = $"\"([^\"]*{Regex.Escape(key)}[^\"]*)\": *\"[^\"]*\"";
            json = Regex.Replace(json, pattern, $"\"$1\":\"{Replacement}\"",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        return RedactSecretValues(json);
    }

    private static bool IsSensitiveKey(string key, IReadOnlyList<string> denyList)
    {
        var lower = key.ToLowerInvariant();
        foreach (var entry in denyList)
        {
            if (lower.Contains(entry, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
