using System.Net.Mail;

namespace AZOA.WebAPI.Services.Auth;

/// <summary>Outbound mail configuration (<c>Email:*</c>); see Services/Auth/AGENTS.md section email.</summary>
public sealed class EmailOptions
{
    public const string StubProvider = "stub";
    public const string ResendProvider = "resend";
    public const string ResendClientName = "azoa-resend";

    public string Provider { get; init; } = StubProvider;
    public string? From { get; init; }
    public string? ReplyTo { get; init; }
    public string? ResendApiKey { get; init; }
    public string ResendBaseUrl { get; init; } = "https://api.resend.com";
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
    public int MaxAttempts { get; init; } = 3;
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    public bool SendsMail => Provider == ResendProvider;

    /// <summary>Reads and validates; throws at boot (never at the first send) for an unknown provider or a missing key/From.</summary>
    public static EmailOptions FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection("Email");
        var provider = (section["Provider"] ?? StubProvider).Trim().ToLowerInvariant();
        if (provider is not (StubProvider or ResendProvider))
            throw new InvalidOperationException($"Email:Provider must be '{StubProvider}' or '{ResendProvider}'.");
        var options = new EmailOptions
        {
            Provider = provider,
            From = Blank(section["From"]),
            ReplyTo = Blank(section["ReplyTo"]),
            ResendApiKey = Blank(section["Resend:ApiKey"]),
            ResendBaseUrl = Blank(section["Resend:BaseUrl"]) ?? "https://api.resend.com",
            Timeout = TimeSpan.FromSeconds(Math.Clamp(section.GetValue<int?>("Resend:TimeoutSeconds") ?? 10, 1, 60)),
            MaxAttempts = Math.Clamp(section.GetValue<int?>("Resend:MaxAttempts") ?? 3, 1, 5),
            RetryBaseDelay = TimeSpan.FromMilliseconds(Math.Clamp(section.GetValue<int?>("Resend:RetryBaseDelayMs") ?? 500, 0, 10_000)),
        };
        if (provider == ResendProvider)
        {
            if (options.ResendApiKey is null)
                throw new InvalidOperationException("Email:Provider is 'resend' but Email:Resend:ApiKey is not set. Set the key or use Email:Provider=stub.");
            if (options.From is null || !MailAddress.TryCreate(options.From, out _))
                throw new InvalidOperationException("Email:Provider is 'resend' but Email:From is missing or not a valid address (for example \"AZOA <no-reply@example.com>\").");
        }
        return options;
    }

    /// <summary><c>a***@e******.com</c>; log and audit text never carries a full recipient.</summary>
    public static string Mask(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return "***";
        var at = address.IndexOf('@');
        if (at <= 0) return "***";
        var domain = address[(at + 1)..];
        var dot = domain.LastIndexOf('.');
        var label = dot > 0 ? domain[..dot] : domain;
        var tld = dot > 0 ? domain[dot..] : string.Empty;
        return $"{address[0]}***@{(label.Length > 0 ? label[0] + new string('*', Math.Max(label.Length - 1, 1)) : "*")}{tld}";
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
