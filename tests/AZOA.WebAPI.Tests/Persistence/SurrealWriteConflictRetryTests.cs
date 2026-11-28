using AZOA.WebAPI.Providers.Stores.Surreal;

namespace AZOA.WebAPI.Tests.Persistence;

public sealed class SurrealWriteConflictRetryTests
{
    private const string ConflictMessage = "Transaction write conflict. This transaction can be retried";

    private static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    [Theory]
    [InlineData("Transaction write conflict. This transaction can be retried", true)]
    [InlineData("TRANSACTION WRITE CONFLICT", true)]
    [InlineData("The write conflict happened; it CAN BE RETRIED", true)]
    [InlineData("Database record `native_preparation:x` already exists", false)]
    [InlineData("Transaction conflict: Resource busy", false)]
    public void IsWriteConflict_ClassifiesByMessage(string message, bool expected)
        => Assert.Equal(expected, SurrealWriteConflictRetry.IsWriteConflict(new InvalidOperationException(message)));

    [Fact]
    public void IsWriteConflict_SeesConflictWrappedInInnerException()
        => Assert.True(SurrealWriteConflictRetry.IsWriteConflict(
            new AggregateException("outer", new InvalidOperationException(ConflictMessage))));

    [Fact]
    public async Task ExecuteAsync_RetriesConflictsThenReturnsTheSuccessfulResult()
    {
        var seenAttempts = new List<int>();
        var result = await SurrealWriteConflictRetry.ExecuteAsync(attempt =>
        {
            seenAttempts.Add(attempt);
            return attempt < 2 ? throw new InvalidOperationException(ConflictMessage) : Task.FromResult("claimed");
        }, CancellationToken.None, NoDelay);

        Assert.Equal("claimed", result);
        Assert.Equal(new[] { 0, 1, 2 }, seenAttempts);
    }

    [Fact]
    public async Task ExecuteAsync_RethrowsTheConflictOnceAttemptsAreExhausted()
    {
        var calls = 0;
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => SurrealWriteConflictRetry.ExecuteAsync<string>(_ =>
        {
            calls++;
            throw new InvalidOperationException(ConflictMessage);
        }, CancellationToken.None, NoDelay));

        Assert.Equal(ConflictMessage, thrown.Message);
        Assert.Equal(SurrealWriteConflictRetry.MaxAttempts, calls);
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotRetryOtherFailures()
    {
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => SurrealWriteConflictRetry.ExecuteAsync<string>(_ =>
        {
            calls++;
            throw new InvalidOperationException("Native preparation claim disappeared.");
        }, CancellationToken.None, NoDelay));

        Assert.Equal(1, calls);
    }
}
