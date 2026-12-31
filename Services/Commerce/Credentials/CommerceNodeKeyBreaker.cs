// SPDX-License-Identifier: UNLICENSED
// Node goods circuit (revoked-key breaker, §8.1) and the account-check cache; see Services/Commerce/Credentials/AGENTS.md §breaker, §cache.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Services.Notifications;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>
/// Circuit breaker per environment for the broker key. Opens only when Stripe rejects the broker key (401/403, not a
/// permission error). Recovers by an on-demand probe after a cooldown with exponential backoff. Signature bursts only alert.
/// </summary>
public sealed class CommerceNodeKeyBreaker(
    CommerceStripeConfiguration configuration,
    ICommerceStripeAccountProbe probe,
    TimeProvider clock,
    ILogger<CommerceNodeKeyBreaker> logger,
    IOperatorAlertSink? operatorAlerts = null)
{
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> _confirmations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastConfirmedValid = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CircuitState> _open = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<DateTimeOffset>> _signatureFailures = new(StringComparer.Ordinal);
    private long _signatureBurstAlerts;

    public bool IsOpen(string environment) => _open.ContainsKey(environment);

    /// <summary>Signature-burst alerts raised since start (metric).</summary>
    public long SignatureBurstAlerts => Interlocked.Read(ref _signatureBurstAlerts);

    /// <summary>
    /// A gateway response said 401 with the broker key. That alone never opens the circuit (a connected-account call can fail
    /// for one partner): one platform-scope <c>GET /v1/account</c> confirms it, single-flight per environment and at most once
    /// per cooldown after a passing probe. True only when that probe is itself rejected, which opens the circuit.
    /// </summary>
    internal async Task<bool> ConfirmBrokerRejectionAsync(string environment, StripeCredentials platformCredentials)
    {
        if (IsOpen(environment)) return true;
        var cooldown = TimeSpan.FromSeconds(Math.Max(1, configuration.Current?.CircuitProbeCooldownSeconds ?? 60));
        if (_lastConfirmedValid.TryGetValue(environment, out var at) && clock.GetUtcNow() - at < cooldown) return false;
        var confirmation = _confirmations.GetOrAdd(environment, _ => new Lazy<Task<bool>>(() => ProbeAsync(environment, platformCredentials)));
        return await confirmation.Value;
    }

    private async Task<bool> ProbeAsync(string environment, StripeCredentials platformCredentials)
    {
        try
        {
            var outcome = await probe.AccountOfAsync(platformCredentials, CancellationToken.None);
            if (outcome.Outcome == CommerceAccountProbeOutcome.Rejected)
            {
                ReportBrokerAuthFailure(environment);
                return true;
            }

            _lastConfirmedValid[environment] = clock.GetUtcNow();
            return false;
        }
        finally
        {
            _confirmations.TryRemove(environment, out _);
        }
    }

    internal void ReportBrokerAuthFailure(string environment)
    {
        var settings = configuration.Current;
        var cooldown = TimeSpan.FromSeconds(Math.Max(1, settings?.CircuitProbeCooldownSeconds ?? 60));
        if (_open.TryAdd(environment, new CircuitState(clock.GetUtcNow() + cooldown, cooldown)))
        {
            logger.LogCritical("Commerce node goods circuit OPEN for {Environment} (stripe_auth_rejected); operator action: RUNBOOK §commerce-keys.", environment);
            _ = operatorAlerts?.SendAsync(new OperatorAlert(
                Key: $"commerce-breaker-open:{environment}",
                Severity: "critical",
                Title: $"Commerce broker key circuit OPEN ({environment})",
                Summary: $"The commerce node goods circuit opened for environment '{environment}' (stripe_auth_rejected). Operator action: RUNBOOK §commerce-keys."));
        }
    }

    /// <summary>
    /// A commerce webhook signature failed on a broker endpoint. Anyone can send badly signed requests, so a burst raises an
    /// alert and a metric only; it never opens the money circuit (security review H1).
    /// </summary>
    public void ReportSignatureFailure(string environment)
    {
        var now = clock.GetUtcNow();
        var settings = configuration.Current;
        var window = TimeSpan.FromSeconds(Math.Max(1, settings?.SignatureBurstWindowSeconds ?? 300));
        var threshold = Math.Max(1, settings?.SignatureBurstThreshold ?? 20);
        var queue = _signatureFailures.GetOrAdd(environment, _ => new());
        queue.Enqueue(now);
        while (queue.TryPeek(out var oldest) && now - oldest > window) queue.TryDequeue(out _);
        if (queue.Count < threshold) return;
        queue.Clear();
        Interlocked.Increment(ref _signatureBurstAlerts);
        logger.LogCritical("Commerce webhook signature-failure burst on {Environment}: check endpoint secrets (RUNBOOK §commerce-keys). Circuit unchanged.", environment);
        _ = operatorAlerts?.SendAsync(new OperatorAlert(
            Key: $"commerce-webhook-sig-burst:{environment}",
            Severity: "critical",
            Title: $"Commerce webhook signature-failure burst ({environment})",
            Summary: $"A commerce webhook signature-failure burst occurred on environment '{environment}'. Check endpoint secrets (RUNBOOK §commerce-keys). Circuit unchanged."));
    }

    /// <summary>True once per cooldown while open: the caller may send one recovery probe. Claims the slot so concurrent callers do not stampede.</summary>
    internal bool TryClaimRecoveryProbe(string environment)
    {
        if (!_open.TryGetValue(environment, out var state)) return false;
        var now = clock.GetUtcNow();
        if (now < state.NextProbeAt) return false;
        return _open.TryUpdate(environment, state with { NextProbeAt = now + state.Backoff }, state);
    }

    /// <summary>The recovery probe was still rejected: double the backoff (bounded).</summary>
    internal void RecordRecoveryFailure(string environment)
    {
        if (!_open.TryGetValue(environment, out var state)) return;
        var max = TimeSpan.FromSeconds(Math.Max(1, configuration.Current?.CircuitProbeMaxBackoffSeconds ?? 900));
        var backoff = TimeSpan.FromTicks(Math.Min(state.Backoff.Ticks * 2, max.Ticks));
        _open.TryUpdate(environment, new CircuitState(clock.GetUtcNow() + backoff, backoff), state);
    }

    /// <summary>Closes after a passing probe or an operator reset.</summary>
    public void Close(string environment)
    {
        if (_open.TryRemove(environment, out _))
            logger.LogWarning("Commerce node goods circuit closed for {Environment}.", environment);
    }

    private sealed record CircuitState(DateTimeOffset NextProbeAt, TimeSpan Backoff);
}

/// <summary>Remembers which (binding, environment, account, key) tuples passed the account check. Holds no key, only an HMAC of it.</summary>
public sealed class CommerceAccountCheckCache(CommerceStripeConfiguration configuration, TimeProvider clock)
{
    private readonly byte[] _processSalt = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<CacheKey, DateTimeOffset> _verifiedAt = new();

    private TimeSpan Ttl => TimeSpan.FromSeconds(Math.Max(0, configuration.Current?.AccountCheckCacheSeconds ?? 0));

    public bool IsVerified(string bindingId, string environment, string accountId, string key) =>
        _verifiedAt.TryGetValue(KeyOf(bindingId, environment, accountId, key), out var at) && clock.GetUtcNow() - at < Ttl;

    public void MarkVerified(string bindingId, string environment, string accountId, string key)
    {
        var now = clock.GetUtcNow();
        foreach (var expired in _verifiedAt.Where(entry => now - entry.Value >= Ttl).Select(entry => entry.Key).ToList())
            _verifiedAt.TryRemove(expired, out _);
        _verifiedAt[KeyOf(bindingId, environment, accountId, key)] = now;
    }

    public void Forget(string bindingId)
    {
        foreach (var cacheKey in _verifiedAt.Keys.Where(cacheKey => cacheKey.BindingId == bindingId).ToList())
            _verifiedAt.TryRemove(cacheKey, out _);
    }

    internal int Count => _verifiedAt.Count;

    // Every field is part of the key: dropping any one lets a verification made for one binding serve another.
    private CacheKey KeyOf(string bindingId, string environment, string accountId, string key) =>
        new(bindingId, environment, accountId, Convert.ToHexString(HMACSHA256.HashData(_processSalt, Encoding.UTF8.GetBytes(key))));

    private readonly record struct CacheKey(string BindingId, string Environment, string AccountId, string KeyFingerprint);
}
