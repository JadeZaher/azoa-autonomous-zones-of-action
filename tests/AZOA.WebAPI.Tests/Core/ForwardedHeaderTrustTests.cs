using System.Net;
using AZOA.WebAPI.Core.Networking;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.Tests.Core;

public sealed class ForwardedHeaderTrustTests
{
    [Fact]
    public void DisabledByDefault_DoesNotConsumeSpoofableHeaders()
    {
        var configuration = Build(new Dictionary<string, string?>());

        ForwardedHeaderTrust.Build(configuration).Should().BeNull();
    }

    [Fact]
    public void TrustAll_WithoutEdgeOnlyAcknowledgement_FailsStartup()
    {
        var configuration = Build(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:TrustAll"] = "true",
        });

        var act = () => ForwardedHeaderTrust.Build(configuration);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*EdgeOnlyDeploymentAcknowledged=true*");
    }

    [Fact]
    public void ExplicitProxyAndNetwork_AreTheOnlyTrustedForwarders()
    {
        var configuration = Build(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:KnownProxies:0"] = "10.0.0.10",
            ["ForwardedHeaders:KnownNetworks:0"] = "192.168.50.0/24",
        });

        var options = ForwardedHeaderTrust.Build(configuration)!;

        options.KnownProxies.Should().Equal(IPAddress.Parse("10.0.0.10"));
        options.KnownIPNetworks.Should().ContainSingle(network =>
            network.Contains(IPAddress.Parse("192.168.50.42")));
        options.KnownIPNetworks.Should().NotContain(network =>
            network.Contains(IPAddress.Parse("203.0.113.42")));
    }

    [Fact]
    public void EnabledWithoutAnyTrustAnchor_FailsStartup()
    {
        var configuration = Build(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
        });

        var act = () => ForwardedHeaderTrust.Build(configuration);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*no trusted proxy/network*");
    }

    [Fact]
    public async Task UntrustedRemote_CannotRewriteClientAddress()
    {
        var options = ForwardedHeaderTrust.Build(Build(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:KnownProxies:0"] = "10.0.0.10",
        }))!;
        var context = ForwardedContext("203.0.113.9", "198.51.100.7", "https");

        await Pipeline(options)(context);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("203.0.113.9"));
    }

    [Fact]
    public async Task TrustedProxy_RewritesOnlyTheConfiguredForwardLimit()
    {
        var options = ForwardedHeaderTrust.Build(Build(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:ForwardLimit"] = "1",
            ["ForwardedHeaders:KnownProxies:0"] = "10.0.0.10",
        }))!;
        var context = ForwardedContext(
            "10.0.0.10",
            "198.51.100.7, 192.0.2.44",
            "http, https");

        await Pipeline(options)(context);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("192.0.2.44"));
        context.Request.Headers["X-Forwarded-For"].ToString()
            .Should().Be("198.51.100.7");
    }

    // Railway shape: the peer is a CGNAT proxy address; X-Forwarded-For lists the client then a proxy hop; one proto value.
    private static readonly Dictionary<string, string?> RailwayTrustAll = new()
    {
        ["ForwardedHeaders:Enabled"] = "true",
        ["ForwardedHeaders:TrustAll"] = "true",
        ["ForwardedHeaders:EdgeOnlyDeploymentAcknowledged"] = "true",
    };

    [Fact]
    public async Task RailwayShape_WithTheShippedDefaults_KeepsTheProxyAddress()
    {
        var options = ForwardedHeaderTrust.Build(Build(RailwayTrustAll))!;
        var context = ForwardedContext("100.64.0.3", "203.0.113.9, 100.64.0.2", "https");

        await Pipeline(options)(context);

        // Header symmetry fails (2 addresses, 1 proto) so every forwarded header is ignored: this is the live fault.
        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("100.64.0.3"));
    }

    [Fact]
    public async Task OneHopChain_WithLimit2_ResolvesAForgedClientEntry()
    {
        var settings = new Dictionary<string, string?>(RailwayTrustAll)
        {
            ["ForwardedHeaders:ForwardLimit"] = "2",
            ["ForwardedHeaders:RequireHeaderSymmetry"] = "false",
        };
        // The edge adds only the real client; the caller prepended 198.51.100.7.
        var context = ForwardedContext("100.64.0.3", "198.51.100.7, 203.0.113.9", "https");

        await Pipeline(ForwardedHeaderTrust.Build(Build(settings))!)(context);

        // Documents why a limit above the edge's own entry count is unsafe.
        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("198.51.100.7"));
    }

    [Theory]
    [InlineData("198.51.100.7, 203.0.113.9")]
    [InlineData("198.51.100.7, 198.51.100.8, 203.0.113.9")]
    public async Task OneHopChain_WithLimit1_IgnoresForgedEntries(string forwardedFor)
    {
        var settings = new Dictionary<string, string?>(RailwayTrustAll) { ["ForwardedHeaders:RequireHeaderSymmetry"] = "false" };
        var context = ForwardedContext("100.64.0.3", forwardedFor, "https");

        await Pipeline(ForwardedHeaderTrust.Build(Build(settings))!)(context);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("203.0.113.9"));
    }

    [Fact]
    public async Task ShortChain_WithLimit2_TakesWhatTheCallerWrote()
    {
        var settings = new Dictionary<string, string?>(RailwayTrustAll)
        {
            ["ForwardedHeaders:ForwardLimit"] = "2",
            ["ForwardedHeaders:RequireHeaderSymmetry"] = "false",
        };
        var context = ForwardedContext("100.64.0.3", "198.51.100.7", "https");

        await Pipeline(ForwardedHeaderTrust.Build(Build(settings))!)(context);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("198.51.100.7"));
    }

    [Fact]
    public async Task RailwayShape_WithForwardLimit2AndNoSymmetry_ResolvesTheClient()
    {
        var settings = new Dictionary<string, string?>(RailwayTrustAll)
        {
            ["ForwardedHeaders:ForwardLimit"] = "2",
            ["ForwardedHeaders:RequireHeaderSymmetry"] = "false",
        };
        var context = ForwardedContext("100.64.0.3", "203.0.113.9, 100.64.0.2", "https");

        await Pipeline(ForwardedHeaderTrust.Build(Build(settings))!)(context);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("203.0.113.9"));
    }

    [Fact]
    public async Task RailwayShape_WithLimit1AndNoSymmetry_ResolvesOnlyTheProxyHop()
    {
        var settings = new Dictionary<string, string?>(RailwayTrustAll) { ["ForwardedHeaders:RequireHeaderSymmetry"] = "false" };
        var context = ForwardedContext("100.64.0.3", "203.0.113.9, 100.64.0.2", "https");

        await Pipeline(ForwardedHeaderTrust.Build(Build(settings))!)(context);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("100.64.0.2"));
    }

    private static IConfiguration Build(IReadOnlyDictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static DefaultHttpContext ForwardedContext(
        string remoteIp,
        string forwardedFor,
        string forwardedProto)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        context.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
        return context;
    }

    private static RequestDelegate Pipeline(
        Microsoft.AspNetCore.Builder.ForwardedHeadersOptions options)
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseForwardedHeaders(options);
        app.Run(_ => Task.CompletedTask);
        return app.Build();
    }
}
