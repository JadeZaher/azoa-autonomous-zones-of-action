using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Managers;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Oidc;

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
    Task<OidcSignupOutcome> SignUpAsync(string requestId, ClientSignupRequest body, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class OidcSignupService(IOidcStore store, IUserManager users, TimeProvider clock) : IOidcSignupService
{
    private const int MinimumPasswordLength = 8;

    /// <inheritdoc/>
    public async Task<OidcSignupOutcome> SignUpAsync(string requestId, ClientSignupRequest body, CancellationToken ct)
    {
        // Every ineligible request answers the same 404, so a caller learns nothing about clients or requests.
        var pending = await store.GetPendingAsync(requestId, ct);
        if (pending is not { Kind: "authorize" } || pending.ExpiresAt <= clock.GetUtcNow()
            || !(pending.Prompt ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("create")
            || await store.GetClientAsync(pending.ClientId, ct) is not { Status: "active", AllowSignup: true } client)
            return OidcSignupOutcome.Fail(OidcErrors.RequestExpired, 404);
        if (string.IsNullOrWhiteSpace(body.Username) || string.IsNullOrWhiteSpace(body.Email) || (body.Password?.Length ?? 0) < MinimumPasswordLength)
            return OidcSignupOutcome.Fail(OidcErrors.InvalidRequest, 400);

        // One account per authorize request: the claim is spent before creation and released only if creation fails.
        if (!await store.TryClaimSignupAsync(pending.Id, ct))
            return OidcSignupOutcome.Fail(OidcErrors.RequestExpired, 409);

        var created = await users.RegisterForClientAsync(
            new UserRegisterModel { Username = body.Username, Email = body.Email, Password = body.Password! },
            ClientSignupAuthorization.For(client.Id, pending.Id));
        if (created.IsError)
        {
            await store.ReleaseSignupAsync(pending.Id, ct);
            return OidcSignupOutcome.Fail(created.Code == SelfRegistrationPolicy.DisabledCode ? SelfRegistrationPolicy.DisabledCode : OidcErrors.InvalidRequest,
                created.Code == SelfRegistrationPolicy.DisabledCode ? 403 : 400);
        }
        return OidcSignupOutcome.Ok;
    }
}
