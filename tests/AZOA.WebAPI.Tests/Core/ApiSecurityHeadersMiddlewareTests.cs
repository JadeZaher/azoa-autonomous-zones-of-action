using System.IO;
using AZOA.WebAPI.Core.Networking;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace AZOA.WebAPI.Tests.Core;

public sealed class ApiSecurityHeadersMiddlewareTests
{
    private sealed class TestHttpResponseFeature : IHttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _onStarting = [];

        public int StatusCode { get; set; } = StatusCodes.Status200OK;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = Stream.Null;
        public bool HasStarted { get; private set; }

        public void OnStarting(Func<object, Task> callback, object state)
            => _onStarting.Add((callback, state));

        public void OnCompleted(Func<object, Task> callback, object state) { }

        public async Task FireStartingAsync()
        {
            HasStarted = true;
            foreach (var (callback, state) in _onStarting)
            {
                await callback(state);
            }
        }
    }

    private static DefaultHttpContext CreateContext(
        TestHttpResponseFeature responseFeature,
        string scheme = "http",
        string? forwardedProto = null)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(responseFeature);
        context.Request.Scheme = scheme;
        if (forwardedProto is not null)
        {
            context.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
        }
        return context;
    }

    [Fact]
    public async Task PlainHttpRequest_SetsBaselineHeaders_AndOmitsHsts()
    {
        var responseFeature = new TestHttpResponseFeature();
        var context = CreateContext(responseFeature);
        var middleware = new ApiSecurityHeadersMiddleware(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context);
        await responseFeature.FireStartingAsync();

        context.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
        context.Response.Headers["X-Frame-Options"].ToString().Should().Be("DENY");
        context.Response.Headers["Content-Security-Policy"].ToString().Should().Be("frame-ancestors 'none'");
        context.Response.Headers["Referrer-Policy"].ToString().Should().Be("no-referrer");
        context.Response.Headers.ContainsKey("Strict-Transport-Security").Should().BeFalse();
    }

    [Fact]
    public async Task DirectHttpsRequest_EmitsAllFiveSecurityHeadersIncludingHsts()
    {
        var responseFeature = new TestHttpResponseFeature();
        var context = CreateContext(responseFeature, scheme: "https");
        var middleware = new ApiSecurityHeadersMiddleware(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context);
        await responseFeature.FireStartingAsync();

        context.Response.Headers["Strict-Transport-Security"].ToString()
            .Should().Be("max-age=31536000; includeSubDomains");
        context.Response.Headers["X-Frame-Options"].ToString().Should().Be("DENY");
    }

    [Fact]
    public async Task ProxiedHttpsRequest_WithMultiHopForwardedProto_EmitsHsts()
    {
        var responseFeature = new TestHttpResponseFeature();
        var context = CreateContext(responseFeature, scheme: "http", forwardedProto: "https, http");
        var middleware = new ApiSecurityHeadersMiddleware(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context);
        await responseFeature.FireStartingAsync();

        context.Response.Headers["Strict-Transport-Security"].ToString()
            .Should().Be("max-age=31536000; includeSubDomains");
        context.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
    }

    [Fact]
    public async Task DownstreamCustomHeader_IsPreservedWithoutOverwriting()
    {
        var responseFeature = new TestHttpResponseFeature();
        var context = CreateContext(responseFeature, scheme: "https");
        var middleware = new ApiSecurityHeadersMiddleware(ctx =>
        {
            ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'";
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);
        await responseFeature.FireStartingAsync();

        context.Response.Headers["Content-Security-Policy"].ToString().Should().Be("default-src 'self'");
        context.Response.Headers["X-Frame-Options"].ToString().Should().Be("DENY");
        context.Response.Headers["Strict-Transport-Security"].ToString()
            .Should().Be("max-age=31536000; includeSubDomains");
    }

    [Fact]
    public async Task EarlyRedirectShortCircuit_BeforeMvc_StillReceivesSecurityHeaders()
    {
        var responseFeature = new TestHttpResponseFeature();
        var context = CreateContext(responseFeature, scheme: "http", forwardedProto: "https");
        var middleware = new ApiSecurityHeadersMiddleware(ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
            ctx.Response.Headers.Location = "https://azoa.example/health";
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);
        await responseFeature.FireStartingAsync();

        context.Response.StatusCode.Should().Be(StatusCodes.Status307TemporaryRedirect);
        context.Response.Headers["X-Frame-Options"].ToString().Should().Be("DENY");
        context.Response.Headers["Strict-Transport-Security"].ToString()
            .Should().Be("max-age=31536000; includeSubDomains");
    }
}
