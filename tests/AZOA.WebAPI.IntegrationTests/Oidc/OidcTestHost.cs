using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.Helpers;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.IntegrationTests.Persistence.Surreal;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Services.Oidc;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace AZOA.WebAPI.IntegrationTests.Oidc;

/// <summary>Isolated host with the OIDC provider configured; principals come from <see cref="TestAuthHandler"/>.</summary>
public class OidcTestFactory : AZOATestWebApplicationFactory
{
    public const string Issuer = "https://issuer.azoa.test";
    public const string FrontendBaseUrl = "https://app.azoa.test";

    /// <summary>Every table an OIDC or step-up flow touches; schema goldens are applied before the host starts.</summary>
    public static readonly string[] Tables =
    [
        "user", "consent_grant",
        "oidc_client", "oidc_pending_request", "oidc_authorization_code", "oidc_pairwise_subject",
        "oidc_client_consent", "oidc_signing_key", "oidc_email_proof", "oidc_retired_host",
        "tenant_profile", "tenant_membership",
        "step_up_device", "step_up_enrolment_token", "step_up_approval", "step_up_webhook_delivery",
    ];

    protected override IHost CreateHost(IHostBuilder builder)
    {
        SurrealTestSchema.BootstrapAsync(TestNamespace, Tables).GetAwaiter().GetResult();
        return base.CreateHost(builder);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Oidc:Issuer", Issuer);
        builder.UseSetting("Oidc:FrontendBaseUrl", FrontendBaseUrl);
        builder.UseSetting("Oidc:PairwiseSecret", Convert.ToBase64String(new byte[48].Select((_, i) => (byte)(i + 7)).ToArray()));
        // The flows below make dozens of anonymous protocol calls from one address; the limiter itself is production behaviour.
        builder.UseSetting("RateLimiting:Financial:PermitLimit", "100000");
        builder.UseSetting("AZOA:DebugErrors", "true");
        builder.UseSetting("StepUp:Mode", "Enforce");
        builder.UseSetting("StepUp:RequiredActions:0", "payout.release");
        builder.UseSetting("StepUp:RequiredActions:1", "hold.start");
    }

    /// <summary>A browser-like client: anonymous, never follows the 302 the authorize endpoint answers with.</summary>
    public HttpClient CreateProtocolClient() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>The frontend: holds the AZOA login session for <paramref name="userId"/> (a fresh <c>auth_time</c>).</summary>
    public HttpClient CreateSessionClient(Guid userId) => CreateAuthenticatedClientForUser(userId);

    /// <summary>The namespace is shared by every test of the class fixture, so it is dropped once, when the fixture goes.</summary>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) SurrealTestSchema.DropAsync(TestNamespace).GetAwaiter().GetResult();
    }
}

/// <summary>Same host, but the real JWT bearer pipeline (HS256 <c>Jwt:Key</c>, <c>OnTokenValidated</c>) instead of the synthetic principal.</summary>
public sealed class OidcRealBearerFactory : OidcTestFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.AddAuthentication(o =>
            {
                o.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
                o.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                o.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            });
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                o.ForwardAuthenticate = null;
                o.ForwardChallenge = null;
            });
        });
    }

    /// <summary>Mints the HS256 token shape <c>UserLoginTokenIssuer.BuildLoginToken</c> signs, with controllable time and use.</summary>
    public static string MintJwt(Guid userId, DateTimeOffset authTime, string tokenUse = "login")
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("super-secret-test-key-that-is-long-enough!"));
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId.ToString()),
            new("token_use", tokenUse),
            new("auth_time", authTime.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
            new(JwtRegisteredClaimNames.Iat, authTime.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
        };
        var jwt = new JwtSecurityToken("test", "test", claims, expires: DateTime.UtcNow.AddMinutes(30),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    public HttpClient CreateBearerClient(string jwt)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }
}

/// <summary>Seeding and protocol-driving helpers. Every guess about store/POCO shape is confined to this file.</summary>
public static class OidcFlow
{
    public const string RedirectUri = "https://rp.example.test/cb";
    public const string PostLogoutUri = "https://rp.example.test/bye";

    public static async Task<Guid> SeedUserAsync(IServiceProvider host, string? email = null, Guid? ownerTenantId = null)
    {
        using var scope = host.CreateScope();
        var id = Guid.NewGuid();
        var created = await scope.ServiceProvider.GetRequiredService<IUserStore>().CreateIfAbsentAsync(new User
        {
            Id = id,
            Username = "u" + id.ToString("N")[..12],
            Email = email ?? $"{id:N}@person.test",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString("N"), workFactor: 4),
            IsActive = true,
            OwnerTenantId = ownerTenantId,
        });
        if (created.IsError) throw new InvalidOperationException($"user seed failed: {created.Message}");
        return id;
    }

    public static async Task<string> SeedClientAsync(IServiceProvider host, bool firstParty = false, string status = "active",
        string authMethod = "none", string? secret = null, Guid? tenantId = null, string? stepUpWebhookUrl = null, bool allowSignup = false)
    {
        using var scope = host.CreateScope();
        var clientId = "c_" + Guid.NewGuid().ToString("N")[..16];
        var created = await scope.ServiceProvider.GetRequiredService<IOidcStore>().CreateClientAsync(new OidcClient
        {
            Id = clientId,
            DisplayName = "Example RP",
            VerifiedDomain = "rp.example.test",
            RedirectUris = [RedirectUri],
            PostLogoutRedirectUris = [PostLogoutUri],
            TokenEndpointAuthMethod = authMethod,
            SecretDigest = secret is null ? null : OpaqueTokenDigest.Compute(secret),
            FirstParty = firstParty,
            AllowSignup = allowSignup,
            Status = status,
            TenantId = tenantId?.ToString("N"),
            StepUpWebhookUrl = stepUpWebhookUrl,
            CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        if (!created) throw new InvalidOperationException("client seed failed");
        return clientId;
    }

    /// <summary>The mailbox proof a real <c>email-proof/confirm</c> would have written for the user's current address.</summary>
    public static async Task SeedEmailProofAsync(IServiceProvider host, Guid userId, string email)
    {
        using var scope = host.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IOidcStore>().UpsertEmailProofAsync(new OidcEmailProof
        {
            Id = userId.ToString("N"),
            EmailDigest = OidcClaimsBuilder.EmailDigest(email),
            Method = "azoa-mailbox",
            VerifiedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
    }

    public static string NewVerifier() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Query(string clientId, string verifier, string state = "st1", string nonce = "n1",
        string scope = "openid", string? extra = null, string? redirectUri = null, string method = "S256")
        => $"client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString(redirectUri ?? RedirectUri)}&response_type=code"
           + $"&scope={Uri.EscapeDataString(scope)}&state={state}&nonce={nonce}"
           + $"&code_challenge={Challenge(verifier)}&code_challenge_method={method}{(extra is null ? "" : "&" + extra)}";

    /// <summary>GET connect/authorize and return the 302 target.</summary>
    public static async Task<Uri> AuthorizeAsync(HttpClient protocol, string query)
    {
        using var response = await protocol.GetAsync("connect/authorize?" + query);
        response.StatusCode.Should_BeRedirect();
        return response.Headers.Location!.IsAbsoluteUri ? response.Headers.Location : new Uri(protocol.BaseAddress!, response.Headers.Location);
    }

    public static string? Param(Uri uri, string name)
    {
        var raw = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).FirstOrDefault(p => p[0] == name);
        return raw is null ? null : Uri.UnescapeDataString(raw.ElementAtOrDefault(1) ?? "");
    }

    /// <summary>The frontend step: authorize, then call <c>complete</c> with the user's session. Returns the code and the RP redirect.</summary>
    public static async Task<(string Code, Uri Redirect)> CodeAsync(HttpClient protocol, HttpClient session, string clientId,
        string verifier, string scope = "openid", string? extra = null, bool shareAzoaId = false, string nonce = "n1")
    {
        var parked = await AuthorizeAsync(protocol, Query(clientId, verifier, scope: scope, extra: extra, nonce: nonce));
        var requestId = Param(parked, "request") ?? throw new InvalidOperationException($"no request id in {parked}");
        using var complete = await session.PostAsJsonAsync($"connect/authorize/{requestId}/complete", new { consent = true, shareAzoaId });
        complete.EnsureSuccessStatusCode();
        var redirect = new Uri((await complete.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("redirectUri").GetString()!);
        return (Param(redirect, "code")!, redirect);
    }

    public static Task<HttpResponseMessage> ExchangeAsync(HttpClient protocol, string clientId, string code, string verifier,
        string? redirectUri = null, string? secret = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "connect/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirectUri ?? RedirectUri,
                ["client_id"] = clientId,
                ["code_verifier"] = verifier,
            }),
        };
        if (secret is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{secret}")));
        return protocol.SendAsync(request);
    }

    public static async Task<JsonElement> TokensAsync(HttpClient protocol, string clientId, string code, string verifier)
    {
        using var response = await ExchangeAsync(protocol, clientId, code, verifier);
        response.StatusCode.Should_BeOk(await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public static async Task<HttpResponseMessage> UserInfoAsync(HttpClient protocol, string accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "connect/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await protocol.SendAsync(request);
    }

    public static JwtSecurityToken Read(string jwt) => new JwtSecurityTokenHandler().ReadJwtToken(jwt);

    /// <summary>Validates <paramref name="jwt"/> against only the keys the public JWKS endpoint serves.</summary>
    public static async Task<JwtSecurityToken> ValidateAgainstJwksAsync(HttpClient protocol, string jwt, string audience)
    {
        var jwks = new JsonWebKeySet(await protocol.GetStringAsync(".well-known/jwks.json"));
        new JwtSecurityTokenHandler().ValidateToken(jwt, new TokenValidationParameters
        {
            ValidIssuer = OidcTestFactory.Issuer,
            ValidAudience = audience,
            IssuerSigningKeys = jwks.GetSigningKeys(),
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
        }, out var validated);
        return (JwtSecurityToken)validated;
    }

    private static void Should_BeRedirect(this HttpStatusCode code)
    {
        if (code is not (HttpStatusCode.Redirect or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect))
            throw new InvalidOperationException($"expected a redirect, got {(int)code}");
    }

    private static void Should_BeOk(this HttpStatusCode code, string body)
    {
        if (code != HttpStatusCode.OK) throw new InvalidOperationException($"expected 200, got {(int)code}: {body}");
    }
}
