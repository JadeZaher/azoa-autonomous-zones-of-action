namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <summary>Bounded, jittered retry for SurrealDB's retryable "Transaction write conflict" failures; see AGENTS.md.</summary>
internal static class SurrealWriteConflictRetry
{
    /// <summary>Total attempts (first try included) before the conflict is rethrown.</summary>
    internal const int MaxAttempts = 6;

    private const int BaseDelayMilliseconds = 15;
    private const int MaxJitterMilliseconds = 25;

    /// <summary>True when the exception (or an inner one) is a SurrealDB write conflict that the server marks retryable.</summary>
    internal static bool IsWriteConflict(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            var message = current.Message;
            if (message.Contains("Transaction write conflict", StringComparison.OrdinalIgnoreCase)
                || (message.Contains("write conflict", StringComparison.OrdinalIgnoreCase)
                    && message.Contains("can be retried", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    /// <summary>Runs <paramref name="operation"/> (given the zero-based attempt number), retrying write conflicts up to <see cref="MaxAttempts"/>.</summary>
    internal static async Task<T> ExecuteAsync<T>(
        Func<int, Task<T>> operation, CancellationToken ct = default, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await operation(attempt);
            }
            catch (Exception exception) when (attempt < MaxAttempts - 1 && IsWriteConflict(exception))
            {
                var jitter = Random.Shared.Next(0, MaxJitterMilliseconds + 1);
                await delay(TimeSpan.FromMilliseconds(BaseDelayMilliseconds * (attempt + 1) + jitter), ct);
            }
        }
    }
}
