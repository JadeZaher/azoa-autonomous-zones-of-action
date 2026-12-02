namespace AZOA.WebAPI.Services.DevKit;

/// <summary>Deletes expired DevKit pairings (after a grace period) and stale attempt counters in bounded batches; see <c>Services/DevKit/AGENTS.md</c>.</summary>
public sealed class DevKitSweepWorker(IServiceScopeFactory scopes, DevKitSettings settings, TimeProvider clock, ILogger<DevKitSweepWorker> logger) : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Grace = TimeSpan.FromHours(1);
    private const int BatchSize = 200;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                if (settings.Enabled)
                {
                    try
                    {
                        using var scope = scopes.CreateScope();
                        await scope.ServiceProvider.GetRequiredService<Interfaces.Stores.IDevKitPairingStore>()
                            .SweepAsync(clock.GetUtcNow(), Grace, BatchSize, stoppingToken);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        // Quiet by design: the next tick retries and expired rows are inert.
                        logger.LogDebug("DevKit sweep failed: {ExceptionType}.", exception.GetType().Name);
                    }
                }
                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
