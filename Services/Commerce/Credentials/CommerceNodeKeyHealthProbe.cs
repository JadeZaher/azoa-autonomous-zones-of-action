// SPDX-License-Identifier: UNLICENSED
// Daily broker key health probe (§8.1); see Services/Commerce/Credentials/AGENTS.md §health-probe.

using AZOA.WebAPI.Providers.Fiat;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>Result of one probe: no key material, only verdicts.</summary>
public sealed record CommerceKeyHealth(string Environment, bool Configured, CommerceCredentialRefusalCode? CurrentKeyRefusal, bool? NextKeyMatchesAccount);

/// <summary>Re-checks the broker key's account (fresh, not cached) and the rotation key beside it; a pass closes the node circuit.</summary>
public sealed class CommerceNodeKeyHealthProbe(
    IServiceScopeFactory scopes,
    ICommerceStripeAccountProbe probe,
    CommerceAccountCheckCache accountChecks,
    CommerceNodeKeyBreaker breaker,
    ICommerceBrokerAccountSource brokerAccounts,
    IOptionsMonitor<CommerceStripeNodeOptions> options)
{
    public async Task<CommerceKeyHealth> ProbeAsync(string environment, CancellationToken ct)
    {
        var slots = options.CurrentValue.For(environment);
        if (slots is null || string.IsNullOrEmpty(slots.RestrictedKey)) return new(environment, false, null, null);

        accountChecks.Forget(CommerceStripeContext.NodeBindingId);
        using var scope = scopes.CreateScope();
        var resolution = await scope.ServiceProvider.GetRequiredService<ICommerceCredentialResolver>()
            .ResolveNodeAsync(environment, CommerceNodeCommand.KeyHealthProbe, ct);
        if (resolution.Resolved) breaker.Close(environment);

        bool? nextMatches = null;
        if (!string.IsNullOrEmpty(slots.RestrictedKeyNext))
        {
            var settings = options.CurrentValue;
            var next = await probe.AccountOfAsync(new StripeCredentials(settings.ApiBaseUrl, slots.RestrictedKeyNext, settings.EffectiveTimeout), ct);
            nextMatches = CommerceKeyPrefix.Matches(slots.RestrictedKeyNext, environment)
                && next.Outcome == CommerceAccountProbeOutcome.Account
                && next.AccountId == brokerAccounts.BrokerAccountId(environment);
        }

        return new(environment, true, resolution.Refusal?.Code, nextMatches);
    }
}

/// <summary>Runs the probe once a day per configured environment. Idle-key detection beyond this is not yet verifiable (AGENTS.md §health-probe).</summary>
public sealed class CommerceNodeKeyHealthWorker(CommerceNodeKeyHealthProbe probe, ILogger<CommerceNodeKeyHealthWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
        do
        {
            foreach (var environment in new[] { CommerceEnvironments.Test, CommerceEnvironments.Live })
            {
                try
                {
                    var health = await probe.ProbeAsync(environment, stoppingToken);
                    if (health.Configured && (health.CurrentKeyRefusal is not null || health.NextKeyMatchesAccount == false))
                        logger.LogCritical("Commerce key health failed for {Environment}: current={Refusal}, nextMatches={Next}.",
                            environment, health.CurrentKeyRefusal, health.NextKeyMatchesAccount);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogError("Commerce key health probe could not run for {Environment} ({ErrorType}).", environment, exception.GetType().Name);
                }
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
