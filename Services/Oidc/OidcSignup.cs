using System.Collections.Concurrent;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Managers;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Oidc;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Oidc;

/// <summary>Outcome of a client-scoped signup: created, or a typed refusal with an HTTP status.</summary>
public sealed record OidcSignupOutcome(bool Created, string? Error, int Status)
{
    public static OidcSignupOutcome Ok => new(true, null, 201);
    public static OidcSignupOutcome Fail(string error, int status) => new(false, error, status);
}

/// <summary>Account creation bound to one pending authorize request (design §2.2; Services/Oidc/AGENTS.md §client-scoped-signup).</summary>
public interface IOidcSignupService
{
    /// <summary>Creates the account only when the request is live, has <c>prompt=create</c>, and its client has <c>allowSignup</c>.</summary>
    Task<OidcSignupOutcome> SignUpAsync(string requestId, ClientSignupRequest body, string sourceAddress, CancellationToken ct);
}

/// <summary>Fixed-window attempt counter keyed by an opaque string; process-local and pruned when it grows.</summary>
public sealed class OidcSignupThrottle(TimeProvider clock)
{
    private const int PruneThreshold = 10_000;
    private static readonly TimeSpan Window = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Start, int Count)> windows = new();

    /// <summary>Counts one attempt and returns false once <paramref name="limit"/> is exceeded in the current window.</summary>
    public bool TryAcquire(string key, int limit)
    {
        var now = clock.GetUtcNow();
        if (windows.Count > PruneThreshold)
            foreach (var stale in windows.Where(w => now - w.Value.Start >= Window).Select(w => w.Key).ToList())
                windows.TryRemove(stale, out _);
        var updated = windows.AddOrUpdate(key, _ => (now, 1),
            (_, current) => now - current.Start >= Window ? (now, 1) : (current.Start, current.Count + 1));
        return updated.Count <= limit;
    }
}

/// <inheritdoc/>
public sealed class OidcSignupService(IOidcStore store, IUserManager users, OidcSignupThrottle throttle, IOptions<OidcOptions> options) : IOidcSignupService
{
    private const int MinimumPasswordLength = 8;

    /// <inheritdoc/>
    public async Task<OidcSignupOutcome> SignUpAsync(string requestId, ClientSignupRequest body, string sourceAddress, CancellationToken ct)
    {
        if (!throttle.TryAcquire("ip:" + sourceAddress, options.Value.SignupPerAddressPerHour))
            return OidcSignupOutcome.Fail(OidcErrors.AccessDenied, 429);
        if (string.IsNullOrWhiteSpace(body.Username) || string.IsNullOrWhiteSpace(body.Email) || (body.Password?.Length ?? 0) < MinimumPasswordLength)
            return OidcSignupOutcome.Fail(OidcErrors.InvalidRequest, 400);

        // The pending row is read only to key the per-client budget; RegisterForClientAsync re-verifies and claims it.
        if (await store.GetPendingAsync(requestId, ct) is not { } pending)
            return OidcSignupOutcome.Fail(OidcErrors.RequestExpired, 404);
        if (!throttle.TryAcquire("client:" + pending.ClientId, options.Value.SignupPerClientPerHour))
            return OidcSignupOutcome.Fail(OidcErrors.AccessDenied, 429);

        var created = await users.RegisterForClientAsync(
            new UserRegisterModel { Username = body.Username, Email = body.Email, Password = body.Password! },
            ClientSignupAuthorization.For(requestId));
        if (!created.IsError) return OidcSignupOutcome.Ok;

        // The claim is deliberately NOT released on failure: "taken" vs "created" on retry would be an account oracle.
        return created.Code switch
        {
            SelfRegistrationPolicy.DisabledCode => OidcSignupOutcome.Fail(SelfRegistrationPolicy.DisabledCode, 403),
            ClientSignupAuthorization.RequestInvalidCode => OidcSignupOutcome.Fail(OidcErrors.RequestExpired, 404),
            ClientSignupAuthorization.RequestClaimedCode => OidcSignupOutcome.Fail(OidcErrors.RequestExpired, 409),
            _ => OidcSignupOutcome.Fail(OidcErrors.InvalidRequest, 400),
        };
    }
}
