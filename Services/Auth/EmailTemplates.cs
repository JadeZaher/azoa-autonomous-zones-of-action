using System.Net;
using AZOA.WebAPI.Models;

namespace AZOA.WebAPI.Services.Auth;

/// <summary>Plain transactional templates. Each yields the full message plus a REDACTED twin that is safe to store.</summary>
public static class EmailTemplates
{
    public const string Redacted = "[redacted]";

    public static (OutboundEmail Message, MemberHandoffDelivery Audit) EmailProof(Guid id, string to, string code)
        => Build(id, "email-proof", to, "Your AZOA verification code",
            $"Your AZOA verification code is {code}.\nIt expires in 15 minutes. If you did not ask for it, ignore this email.",
            $"Your AZOA verification code is {Redacted}.\nIt expires in 15 minutes.",
            $"<p>Your AZOA verification code is <strong>{WebUtility.HtmlEncode(code)}</strong>.</p><p>It expires in 15 minutes. If you did not ask for it, ignore this email.</p>");

    public static (OutboundEmail Message, MemberHandoffDelivery Audit) Invitation(Guid id, string to, string? displayName, string inviteUrl,
        string inviteUrlRedacted, DateTimeOffset expiresAt)
    {
        var expires = expiresAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture);
        var greeting = string.IsNullOrWhiteSpace(displayName) ? "You have been invited to AZOA." : $"{displayName.Trim()}, you have been invited to AZOA.";
        string Text(string link) => $"{greeting}\nOpen this link to create your account: {link}\nThe link works once and expires at {expires}. Sign up with this email address.";
        return Build(id, "invitation", to, "Your AZOA invitation", Text(inviteUrl), Text(inviteUrlRedacted),
            $"<p>{WebUtility.HtmlEncode(greeting)}</p><p><a href=\"{WebUtility.HtmlEncode(inviteUrl)}\">Create your account</a></p><p>The link works once and expires at {expires}. Sign up with this email address.</p>");
    }

    public static (OutboundEmail Message, MemberHandoffDelivery Audit) Handoff(Guid id, string to, MemberHandoffDelivery plain, string redactedText)
        => Build(id, "member-handoff", to, plain.Subject, plain.Text, redactedText,
            "<p>" + WebUtility.HtmlEncode(plain.Text).Replace("\n", "<br>") + "</p>");

    private static (OutboundEmail, MemberHandoffDelivery) Build(Guid id, string kind, string to, string subject, string text, string redactedText, string html)
        => (new OutboundEmail(id, kind, to, subject, text, html), new MemberHandoffDelivery(to, subject, redactedText));
}
