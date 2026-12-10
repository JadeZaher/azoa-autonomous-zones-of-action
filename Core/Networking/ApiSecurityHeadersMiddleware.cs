namespace AZOA.WebAPI.Core.Networking;

/// <summary>
/// Attaches baseline HTTP security headers across AZOA WebAPI responses just before headers
/// are flushed, preserving any endpoint-specific values already set downstream.
/// </summary>
public sealed class ApiSecurityHeadersMiddleware
{
    private readonly RequestDelegate _next;

    public ApiSecurityHeadersMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.Response.OnStarting(
            static state =>
            {
                ApplyHeaders((HttpContext)state);
                return Task.CompletedTask;
            },
            context);

        return _next(context);
    }

    public static void ApplyHeaders(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var headers = context.Response.Headers;
        SetIfAbsent(headers, "X-Content-Type-Options", "nosniff");
        SetIfAbsent(headers, "X-Frame-Options", "DENY");
        SetIfAbsent(headers, "Content-Security-Policy", "frame-ancestors 'none'");
        SetIfAbsent(headers, "Referrer-Policy", "no-referrer");

        if (IsHttpsRequest(context.Request))
        {
            SetIfAbsent(headers, "Strict-Transport-Security", "max-age=31536000; includeSubDomains");
        }
    }

    private static bool IsHttpsRequest(HttpRequest request)
    {
        if (request.IsHttps)
            return true;

        if (!request.Headers.TryGetValue("X-Forwarded-Proto", out var values))
            return false;

        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
                continue;

            var firstProto = value.Split(',', 2)[0].Trim();
            if (string.Equals(firstProto, "https", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void SetIfAbsent(IHeaderDictionary headers, string name, string value)
    {
        if (!headers.ContainsKey(name))
        {
            headers[name] = value;
        }
    }
}

public static class ApiSecurityHeadersMiddlewareExtensions
{
    public static IApplicationBuilder UseAzoaApiSecurityHeaders(this IApplicationBuilder app)
        => app.UseMiddleware<ApiSecurityHeadersMiddleware>();
}
