// SPDX-License-Identifier: UNLICENSED
// Node goods circuit (revoked-key breaker, §8.1) and the account-check cache; see Services/Commerce/Credentials/AGENTS.md §breaker, §cache.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>Circuit breaker per environment for the broker key: open on 401/403 or a signature-failure burst; no retry storm.</summary>
public sealed class CommerceNodeKeyBreaker(
    IOptionsMonitor<CommerceStripeNodeOptions> options,
    TimeProvider clock,
    ILogger<CommerceNodeKeyBreaker> logger)
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _openSince = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<DateTimeOffset>> _signatureFailures = new(StringComparer.Ordinal);

    public bool IsOpen(string environment) => _openSince.ContainsKey(environment);

    /// <summary>Stripe answered 401/403 to the broker key. Own-keys contexts trip the partner breaker (Phase 3b), not this one.</summary>
    public void ReportAuthFailure(CommerceStripeContext context)
    {
        if (context.Mode == CommerceModes.Broker) Open(context.Environment, "stripe_auth_rejected");
    }

    internal void ReportBrokerAuthFailure(string environment) => Open(environment, "stripe_auth_rejected");

    /// <summary>A commerce webhook signature failed on a broker endpoint; a burst opens the circuit.</summary>
    public void ReportSignatureFailure(string environment)
    {
        var now = clock.GetUtcNow();
        var settings = options.CurrentValue;
        var window = TimeSpan.FromSeconds(Math.Max(1, settings.SignatureBurstWindowSeconds));
        var queue = _signatureFailures.GetOrAdd(environment, _ => new());
        queue.Enqueue(now);
        while (queue.TryPeek(out var oldest) && now - oldest > window) queue.TryDequeue(out _);
        if (queue.Count >= Math.Max(1, settings.SignatureBurstThreshold)) Open(environment, "webhook_signature_burst");
    }

    /// <summary>Closes after a passing health probe or an operator reset.</summary>
    public void Close(string environment)
    {
        if (_openSince.TryRemove(environment, out _))
            logger.LogWarning("Commerce node goods circuit closed for {Environment}.", environment);
        _signatureFailures.TryRemove(environment, out _);
    }

    private void Open(string environment, string reason)
    {
        if (_openSince.TryAdd(environment, clock.GetUtcNow()))
            logger.LogCritical("Commerce node goods circuit OPEN for {Environment} ({Reason}); operator action: RUNBOOK §commerce-keys.", environment, reason);
    }
}

/// <summary>Remembers which (binding, environment, account, key) tuples passed the account check. Holds no key, only an HMAC of it.</summary>
public sealed class CommerceAccountCheckCache(IOptionsMonitor<CommerceStripeNodeOptions> options, TimeProvider clock)
{
    private readonly byte[] _processSalt = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<CacheKey, DateTimeOffset> _verifiedAt = new();

    public bool IsVerified(string bindingId, string environment, string accountId, string key) =>
        _verifiedAt.TryGetValue(KeyOf(bindingId, environment, accountId, key), out var at)
        && clock.GetUtcNow() - at < TimeSpan.FromSeconds(Math.Max(0, options.CurrentValue.AccountCheckCacheSeconds));

    public void MarkVerified(string bindingId, string environment, string accountId, string key) =>
        _verifiedAt[KeyOf(bindingId, environment, accountId, key)] = clock.GetUtcNow();

    public void Forget(string bindingId) =>
        _verifiedAt.Keys.Where(cacheKey => cacheKey.BindingId == bindingId).ToList().ForEach(cacheKey => _verifiedAt.TryRemove(cacheKey, out _));

    // Every field is part of the key: dropping any one lets a verification made for one binding serve another.
    private CacheKey KeyOf(string bindingId, string environment, string accountId, string key) =>
        new(bindingId, environment, accountId, Convert.ToHexString(HMACSHA256.HashData(_processSalt, Encoding.UTF8.GetBytes(key))));

    private readonly record struct CacheKey(string BindingId, string Environment, string AccountId, string KeyFingerprint);
}
