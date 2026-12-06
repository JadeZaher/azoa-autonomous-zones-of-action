using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using AZOA.WebAPI.Models.Oidc;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace AZOA.WebAPI.Services.Oidc;

/// <summary>One public JWK; never carries private material (<c>d</c> is absent by construction).</summary>
public sealed record OidcJwk(
    [property: JsonPropertyName("kty")] string Kty,
    [property: JsonPropertyName("crv")] string Crv,
    [property: JsonPropertyName("x")] string X,
    [property: JsonPropertyName("y")] string Y,
    [property: JsonPropertyName("use")] string Use,
    [property: JsonPropertyName("alg")] string Alg,
    [property: JsonPropertyName("kid")] string Kid);

/// <summary>The served JWK Set.</summary>
public sealed record OidcJwks([property: JsonPropertyName("keys")] IReadOnlyList<OidcJwk> Keys);

/// <summary>ES256 signing-key lifecycle for the <c>oidc</c> and <c>webhook</c> purposes.</summary>
public interface IOidcSigningKeyService
{
    public const string PurposeOidc = "oidc";
    public const string PurposeWebhook = "webhook";

    /// <summary>Signing credentials of the active key for <paramref name="purpose"/>; creates keys on first use.</summary>
    Task<SigningCredentials> GetActiveSigningCredentialsAsync(string purpose, CancellationToken ct);

    /// <summary>Public validation keys (active + retiring) for <paramref name="purpose"/>.</summary>
    Task<IReadOnlyList<SecurityKey>> GetValidationKeysAsync(string purpose, CancellationToken ct);

    /// <summary>Public JWKs of active and retiring keys for both purposes.</summary>
    Task<OidcJwks> GetJwksAsync(CancellationToken ct);

    /// <summary>Creates a new active key, demotes the previous one to retiring, returns the new kid.</summary>
    Task<string> RotateAsync(string purpose, CancellationToken ct);

    /// <summary>Generates a first key for each purpose that has none.</summary>
    Task EnsureKeysAsync(CancellationToken ct);

    /// <summary>Rotates keys older than the interval and retires keys past their overlap.</summary>
    Task MaintainAsync(CancellationToken ct);
}

/// <inheritdoc/>
public sealed class OidcSigningKeyService(
    IOidcStore store, IDataProtectionProvider protection, IOptions<OidcOptions> options, TimeProvider clock, ILogger<OidcSigningKeyService> logger) : IOidcSigningKeyService, IDisposable
{
    // Signing keys handed out by this scoped service share its lifetime, so the native key handles are released with the scope.
    private readonly List<ECDsa> _ownedKeys = [];

    private static readonly string[] Purposes = [IOidcSigningKeyService.PurposeOidc, IOidcSigningKeyService.PurposeWebhook];
    private readonly IDataProtector _protector = protection.CreateProtector("azoa.oidc.signing-key.v1");

    /// <inheritdoc/>
    public async Task<SigningCredentials> GetActiveSigningCredentialsAsync(string purpose, CancellationToken ct)
    {
        var active = (await store.ListKeysAsync(purpose, ct)).FirstOrDefault(k => k.State == "active");
        if (active is null)
        {
            await RotateAsync(purpose, ct);
            active = (await store.ListKeysAsync(purpose, ct)).First(k => k.State == "active");
        }

        byte[] pkcs8;
        try
        {
            pkcs8 = Convert.FromBase64String(_protector.Unprotect(active.PrivateKeyProtected));
        }
        catch (CryptographicException)
        {
            // The Data Protection key ring that sealed this key is gone (see Services/Oidc/AGENTS.md §signing-keys): it can never
            // sign again, so rotate. Its public half stays in JWKS as retiring, so tokens it already issued still verify.
            logger.LogWarning("OIDC {Purpose} signing key {Kid} cannot be unsealed (Data Protection key ring lost?); rotating to a new key.", purpose, active.Id);
            await RotateAsync(purpose, ct);
            active = (await store.ListKeysAsync(purpose, ct)).First(k => k.State == "active");
            pkcs8 = Convert.FromBase64String(_protector.Unprotect(active.PrivateKeyProtected));
        }

        var ecdsa = ECDsa.Create();
        _ownedKeys.Add(ecdsa);
        ecdsa.ImportPkcs8PrivateKey(pkcs8, out _);
        // Not cached: IdentityModel would otherwise keep a provider wrapping this (soon disposed) instance under the same kid.
        var uncached = new CryptoProviderFactory { CacheSignatureProviders = false };
        return new SigningCredentials(new ECDsaSecurityKey(ecdsa) { KeyId = active.Id, CryptoProviderFactory = uncached }, SecurityAlgorithms.EcdsaSha256)
        {
            CryptoProviderFactory = uncached,
        };
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<SecurityKey>> GetValidationKeysAsync(string purpose, CancellationToken ct)
        => (await store.ListKeysAsync(purpose, ct)).Select(PublicKey).ToList();

    /// <inheritdoc/>
    public void Dispose()
    {
        foreach (var key in _ownedKeys) key.Dispose();
        _ownedKeys.Clear();
    }

    /// <inheritdoc/>
    public async Task<OidcJwks> GetJwksAsync(CancellationToken ct)
    {
        // Never publish a set without an active key: the boot worker races the first request, so seed on demand (see Services/Oidc/AGENTS.md §jwks-never-empty).
        await EnsureKeysAsync(ct);
        var jwks = new List<OidcJwk>();
        foreach (var purpose in Purposes)
            jwks.AddRange((await store.ListKeysAsync(purpose, ct))
                .Select(k => new OidcJwk("EC", "P-256", k.PublicX, k.PublicY, "sig", SecurityAlgorithms.EcdsaSha256, k.Id)));
        return new OidcJwks(jwks);
    }

    /// <inheritdoc/>
    public async Task<string> RotateAsync(string purpose, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var previous = (await store.ListKeysAsync(purpose, ct)).Where(k => k.State == "active").ToList();

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = ecdsa.ExportParameters(false).Q;
        var x = OidcIds.Base64Url(point.X!);
        var y = OidcIds.Base64Url(point.Y!);
        // RFC 7638 thumbprint: members in lexicographic order, no whitespace.
        var kid = OidcIds.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes($"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{x}\",\"y\":\"{y}\"}}")));

        await store.CreateKeyAsync(new OidcSigningKey
        {
            Id = kid,
            Purpose = purpose,
            State = "active",
            PrivateKeyProtected = _protector.Protect(Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey())),
            PublicX = x,
            PublicY = y,
            CreatedAt = now,
        }, ct);

        // The old key stays verifiable for the longest access-token life plus skew, then retires.
        var retireAfter = now + options.Value.AccessTokenLifetime + options.Value.KeyOverlap;
        foreach (var old in previous)
            await store.TryTransitionKeyAsync(old.Id, "active", "retiring", now, retireAfter, ct);
        return kid;
    }

    /// <inheritdoc/>
    public async Task EnsureKeysAsync(CancellationToken ct)
    {
        foreach (var purpose in Purposes)
            if (!(await store.ListKeysAsync(purpose, ct)).Any(k => k.State == "active"))
                await RotateAsync(purpose, ct);
    }

    /// <inheritdoc/>
    public async Task MaintainAsync(CancellationToken ct)
    {
        await EnsureKeysAsync(ct);
        var now = clock.GetUtcNow();
        foreach (var purpose in Purposes)
        {
            var keys = await store.ListKeysAsync(purpose, ct);
            if (keys.FirstOrDefault(k => k.State == "active") is { } active && now - active.CreatedAt >= options.Value.KeyRotationInterval)
                await RotateAsync(purpose, ct);
            foreach (var key in keys.Where(k => k.State == "retiring" && k.RetireAfter is { } due && due <= now))
                await store.TryTransitionKeyAsync(key.Id, "retiring", "retired", now, null, ct);
        }
    }

    private static SecurityKey PublicKey(OidcSigningKey key)
    {
        var ecdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = OidcIds.FromBase64Url(key.PublicX), Y = OidcIds.FromBase64Url(key.PublicY) },
        });
        return new ECDsaSecurityKey(ecdsa) { KeyId = key.Id };
    }
}

/// <summary>Creates the first keys at boot, rotates on <see cref="OidcOptions.KeyRotationInterval"/>, and purges expired pending authorize/end-session rows each tick.</summary>
public sealed class OidcKeyRotationWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<OidcKeyRotationWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(5);

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IOidcSigningKeyService>().MaintainAsync(stoppingToken);
                await scope.ServiceProvider.GetRequiredService<IOidcStore>().SweepExpiredPendingAsync(clock.GetUtcNow(), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Long-running worker boundary: log and retry on the next tick.
                logger.LogError(ex, "OIDC maintenance (signing keys, expired pending requests) failed; retrying next tick.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
