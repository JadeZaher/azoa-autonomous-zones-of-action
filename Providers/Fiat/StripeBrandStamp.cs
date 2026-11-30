// SPDX-License-Identifier: UNLICENSED

using System.Text.Json;
using System.Text.RegularExpressions;

namespace AZOA.WebAPI.Providers.Fiat;

/// <summary>What an object's <c>eb_brand</c> stamp says about whose it is.</summary>
public enum StripeObjectBrand
{
    /// <summary>No stamp: may be this node's own object from before stamping existed.</summary>
    Unstamped = 0,

    /// <summary>Stamped <see cref="StripeBrandStamp.OwnBrand"/>.</summary>
    Own = 1,

    /// <summary>Stamped by another brand sharing the Stripe account.</summary>
    Foreign = 2,
}

/// <summary>
/// The <c>eb_brand</c> / <c>eb_ref</c> / <c>eb_kind</c> metadata every Stripe create from this node carries, and the
/// reading of it. Applied in one place (<see cref="Apply"/>, called by both gateways' send path) so no create can skip it.
/// See <c>Providers/Fiat/AGENTS.md</c> section shared-account-ownership.
/// </summary>
public static class StripeBrandStamp
{
    public const string BrandKey = "eb_brand";
    public const string ReferenceKey = "eb_ref";
    public const string KindKey = "eb_kind";
    public const string OwnBrand = "azoa";

    /// <summary>The <c>eb_kind</c> values.</summary>
    public static class Kinds
    {
        public const string Checkout = "checkout";
        public const string ConnectedAccount = "connected_account";
        public const string Transfer = "transfer";
        public const string TransferReversal = "transfer_reversal";
        public const string BankPayout = "bank_payout";
        public const string Refund = "refund";
    }

    private sealed record Rule(string Kind, string[] MetadataPrefixes, string ReferenceField);

    // POST paths that create an object with metadata; segments after /v1 with {id} as a wildcard.
    private static readonly (string[] Segments, Rule Rule)[] CreateRules =
    [
        (["checkout", "sessions"], new(Kinds.Checkout, ["metadata", "payment_intent_data[metadata]"], "client_reference_id")),
        (["accounts"], new(Kinds.ConnectedAccount, ["metadata"], "metadata[azoa_payout_claim]")),
        (["transfers"], new(Kinds.Transfer, ["metadata"], "metadata[azoa_intent_id]")),
        (["transfers", "{id}", "reversals"], new(Kinds.TransferReversal, ["metadata"], "metadata[azoa_intent_id]")),
        (["payouts"], new(Kinds.BankPayout, ["metadata"], "metadata[azoa_intent_id]")),
        (["refunds"], new(Kinds.Refund, ["metadata"], "metadata[azoa_intent_id]")),
    ];

    // POST paths that create nothing a webhook could later be about, so they carry no stamp.
    private static readonly string[][] ExemptPosts =
    [
        ["checkout", "sessions", "{id}", "expire"],
        ["account_links"],
        ["accounts", "{id}"],
    ];

    /// <summary>
    /// The form a request is sent with: a POST create gets the stamp, a GET and an exempt POST pass through, and any
    /// other POST path throws so a new create cannot ship unstamped.
    /// </summary>
    public static IReadOnlyCollection<KeyValuePair<string, string>>? Apply(
        HttpMethod method, string path, IReadOnlyCollection<KeyValuePair<string, string>>? form)
    {
        if (method != HttpMethod.Post)
            return form;

        var segments = Segments(path);
        if (ExemptPosts.Any(pattern => Matches(pattern, segments)))
            return form;

        var rule = CreateRules.Where(candidate => Matches(candidate.Segments, segments)).Select(candidate => candidate.Rule).FirstOrDefault()
            ?? throw new InvalidOperationException(
                $"POST {path} has no brand-stamp rule; add it to StripeBrandStamp.CreateRules or ExemptPosts.");

        var stamped = new List<KeyValuePair<string, string>>(form ?? []);
        var reference = stamped.FirstOrDefault(pair => pair.Key == rule.ReferenceField).Value;
        foreach (var prefix in rule.MetadataPrefixes)
        {
            stamped.Add(new($"{prefix}[{BrandKey}]", OwnBrand));
            stamped.Add(new($"{prefix}[{KindKey}]", rule.Kind));
            if (!string.IsNullOrWhiteSpace(reference))
                stamped.Add(new($"{prefix}[{ReferenceKey}]", reference));
        }

        return stamped;
    }

    /// <summary>Reads an <c>eb_brand</c> value; a blank value is no stamp.</summary>
    public static StripeObjectBrand Classify(string? brand)
        => string.IsNullOrWhiteSpace(brand)
            ? StripeObjectBrand.Unstamped
            : string.Equals(brand.Trim(), OwnBrand, StringComparison.OrdinalIgnoreCase)
                ? StripeObjectBrand.Own
                : StripeObjectBrand.Foreign;

    private static string[] Segments(string path)
    {
        var bare = path.Split('?', 2)[0].Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return bare.Length > 0 && bare[0] == "v1" ? bare[1..] : bare;
    }

    private static bool Matches(string[] pattern, string[] segments)
        => pattern.Length == segments.Length
            && pattern.Zip(segments).All(pair => pair.First == "{id}" || pair.First == pair.Second);
}

/// <summary>Stripe's error <c>type</c>, <c>code</c> and a scrubbed, truncated <c>message</c>; never keys, never the body.</summary>
public readonly record struct StripeErrorDetail(string Type, string Code, string Message)
{
    private const int MaxMessageLength = 300;

    private static readonly Regex KeyLike = new(@"\b(?:sk|rk|pk|whsec)_[A-Za-z0-9_]+", RegexOptions.Compiled);

    /// <summary>Reads the three fields; each is <c>none</c> when absent or when the body is not a Stripe error.</summary>
    public static StripeErrorDetail Read(string? body)
    {
        const string none = "none";
        if (string.IsNullOrWhiteSpace(body))
            return new(none, none, none);

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.Object)
                return new(none, none, none);

            var message = Text(error, "message");
            if (message is not null)
            {
                message = KeyLike.Replace(message, "[redacted]").ReplaceLineEndings(" ");
                if (message.Length > MaxMessageLength)
                    message = message[..MaxMessageLength];
            }

            return new(Text(error, "type") ?? none, Text(error, "code") ?? none, message ?? none);
        }
        catch (JsonException)
        {
            return new(none, none, none);
        }
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()
                : null;
}
