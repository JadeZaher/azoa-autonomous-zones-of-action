using System.Reflection;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Mcp.Tools;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.McpConnector;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AZOA.WebAPI.Mcp;

/// <summary>The public MCP connector: OAuth-protected Streamable HTTP at the configured MCP URL; see Mcp/AGENTS.md.</summary>
public static class McpServerSetup
{
    /// <summary>Registers the connector's stores, OAuth pieces, auth scheme and the SDK server with its tools, prompts and skill resources.</summary>
    public static IServiceCollection AddMcpConnector(this IServiceCollection services, IConfiguration configuration)
    {
        var options = McpConnectorRuntimeSafety.GuardStartup(configuration);
        services.AddOptions<McpConnectorOptions>().Bind(configuration.GetSection(McpConnectorOptions.SectionName));

        services.AddScoped<IMcpGrantStore, SurrealMcpGrantStore>();
        services.AddSingleton<IMcpClientMetadataFetcher, McpClientMetadataFetcher>();
        services.AddScoped<IMcpClientDirectory, McpClientDirectory>();
        services.AddScoped<IMcpTokenService, McpTokenService>();
        services.AddScoped<IMcpAuthorizeService, McpAuthorizeService>();
        services.AddScoped<McpConnectionService>();
        services.AddSingleton<McpBudget>();
        services.AddScoped<McpMemberRunService>();
        services.AddScoped<McpStepRenderer>();
        // Guarded connect (public addresses only, checked on the connected socket), no redirects, no proxy.
        services.AddHttpClient(McpClientMetadataFetcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(McpOutboundAddressGuard.CreateHandler);

        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, McpAccessAuthenticationHandler>(McpAccessAuthentication.SchemeName, _ => { });
        services.AddAuthorization(authorization => authorization.AddPolicy(McpAccessAuthentication.PolicyName, policy => policy
            .AddAuthenticationSchemes(McpAccessAuthentication.SchemeName)
            .RequireAuthenticatedUser()
            .RequireClaim(AzoaClaims.TokenUse, McpClaims.TokenUseMcpAccess)));

        var library = new McpSkillLibrary();
        services.AddSingleton(library);
        services.AddMcpServer(server =>
            {
                server.ServerInfo = new Implementation
                {
                    Name = "azoa",
                    Title = "AZOA",
                    Version = typeof(McpServerSetup).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0",
                };
                server.ServerInstructions = library.Instructions;
            })
            .WithHttpTransport(http => http.Stateless = options.Stateless)
            .WithTools<AzoaConnectorTools>()
            .WithPrompts(library.Prompts.Select(Prompt))
            .WithResources(library.Skills.Select(Resource));
        return services;
    }

    /// <summary>Maps <c>/mcp</c> (the resource URL's path) only when the connector is enabled; the McpAccess policy is the only way in.</summary>
    public static WebApplication MapMcpConnector(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<McpConnectorOptions>>().Value;
        if (!options.Enabled) return app;
        app.MapMcp(options.Path)
            .RequireAuthorization(McpAccessAuthentication.PolicyName)
            .RequireRateLimiting(McpAccessAuthentication.RateLimitPolicy)
            // The default multi-scheme must not try the login JWT or API-key handlers on this path.
            .WithMetadata(new CredentialFreePublicEndpointAttribute())
            // One JSON-RPC message never needs more than this; Kestrel's ~30 MB default would let one call pin memory.
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(256 * 1024));
        return app;
    }

    private static McpServerPrompt Prompt(McpPromptDocument prompt)
        => McpServerPrompt.Create(() => new GetPromptResult
        {
            Description = prompt.Title,
            Messages = [new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = prompt.Text } }],
        }, new McpServerPromptCreateOptions { Name = prompt.Name, Title = prompt.Title, Description = prompt.Title });

    private static McpServerResource Resource(McpSkillDocument skill)
        => McpServerResource.Create(() => new TextResourceContents { Uri = skill.Uri, MimeType = "text/markdown", Text = skill.Text },
            new McpServerResourceCreateOptions
            {
                UriTemplate = skill.Uri,
                Name = skill.Name,
                Title = skill.Title,
                Description = skill.Description,
                MimeType = "text/markdown",
            });
}
