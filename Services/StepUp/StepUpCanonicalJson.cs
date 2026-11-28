// SPDX-License-Identifier: UNLICENSED

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>
/// Byte-exact port of the authenticator protocol's <c>canonicalJson</c> (encoding.ts): keys in UTF-16 ordinal order,
/// no whitespace, safe integers only, JSON.stringify string escaping. Hand-written because System.Text.Json encoders differ.
/// </summary>
public static class StepUpCanonicalJson
{
    private const long MaxSafeInteger = 9_007_199_254_740_991;

    /// <summary>Canonical text of <paramref name="node"/>; throws <see cref="FormatException"/> for floats, unsafe integers or unsupported kinds.</summary>
    public static string Serialize(JsonNode? node)
    {
        var builder = new StringBuilder();
        Write(builder, node);
        return builder.ToString();
    }

    /// <summary>Canonical UTF-8 bytes.</summary>
    public static byte[] SerializeToBytes(JsonNode? node) => Encoding.UTF8.GetBytes(Serialize(node));

    /// <summary>Parses relying-party detail as a JSON object, rejecting duplicate keys and non-canonical numbers.</summary>
    public static bool TryParseObject(JsonElement element, out JsonObject? detail)
    {
        detail = null;
        if (element.ValueKind != JsonValueKind.Object) return false;
        try
        {
            // JsonNode.Parse throws on duplicate property names, which is the rejection we want.
            if (JsonNode.Parse(element.GetRawText()) is not JsonObject parsed) return false;
            Serialize(parsed);
            detail = parsed;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or FormatException)
        {
            return false;
        }
    }

    private static void Write(StringBuilder builder, JsonNode? node)
    {
        switch (node)
        {
            case null:
                builder.Append("null");
                return;
            case JsonObject obj:
                builder.Append('{');
                var first = true;
                foreach (var pair in obj.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    if (!first) builder.Append(',');
                    first = false;
                    WriteString(builder, pair.Key);
                    builder.Append(':');
                    Write(builder, pair.Value);
                }
                builder.Append('}');
                return;
            case JsonArray array:
                builder.Append('[');
                for (var index = 0; index < array.Count; index++)
                {
                    if (index > 0) builder.Append(',');
                    Write(builder, array[index]);
                }
                builder.Append(']');
                return;
            case JsonValue value:
                WriteValue(builder, value);
                return;
            default:
                throw new FormatException("Unsupported JSON node.");
        }
    }

    private static void WriteValue(StringBuilder builder, JsonValue value)
    {
        switch (value.GetValueKind())
        {
            case JsonValueKind.String:
                WriteString(builder, value.GetValue<string>());
                return;
            case JsonValueKind.True:
                builder.Append("true");
                return;
            case JsonValueKind.False:
                builder.Append("false");
                return;
            case JsonValueKind.Null:
                builder.Append("null");
                return;
            case JsonValueKind.Number:
                builder.Append(SafeInteger(value.ToJsonString()).ToString(CultureInfo.InvariantCulture));
                return;
            default:
                throw new FormatException("Unsupported JSON value.");
        }
    }

    private static long SafeInteger(string token)
    {
        if (!long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            || token.Contains('.') || token.Contains('e') || token.Contains('E') || token == "-0"
            || Math.Abs(number) > MaxSafeInteger)
            throw new FormatException("Only safe integers are canonical.");
        return number;
    }

    /// <summary>JSON.stringify escaping: quote, backslash, controls (lowercase \u00xx), lone surrogates; everything else verbatim.</summary>
    private static void WriteString(StringBuilder builder, string text)
    {
        builder.Append('"');
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            switch (character)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (character < 0x20)
                        builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    else if (char.IsHighSurrogate(character) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
                    {
                        builder.Append(character).Append(text[index + 1]);
                        index++;
                    }
                    else if (char.IsSurrogate(character))
                        builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        builder.Append(character);
                    break;
            }
        }
        builder.Append('"');
    }
}
