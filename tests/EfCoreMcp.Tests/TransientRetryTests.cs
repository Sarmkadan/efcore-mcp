using System.Data.Common;
using EfCoreMcp.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EfCoreMcp.Tests;

/// <summary>
/// Verifies transient error classification and the retry policy shared by the SQL and entity query executors.
/// </summary>
public sealed class TransientRetryTests
{
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const int SqliteError = 1;
    private const int SqliteConstraint = 19;

    [Fact]
    public void IsTransientError_DbExceptionReportingTransient_ReturnsTrue()
    {
        Assert.True(TransientRetry.IsTransientError(new StubDbException("provider reports a retryable failure", isTransient: true)));
    }

    [Theory]
    [InlineData("no such table: connection_log")]
    [InlineData("connection refused for user 'app'")]
    [InlineData("network timeout, deadlock, server busy, unavailable")]
    public void IsTransientError_DbExceptionWithKeywordsButNotTransient_ReturnsFalse(string message)
    {
        Assert.False(TransientRetry.IsTransientError(new StubDbException(message, isTransient: false)));
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("connection reset by peer")]
    [InlineData("resource temporarily unavailable, please retry")]
    public void IsTransientError_PlainExceptionWithKeywords_ReturnsFalse(string message)
    {
        Assert.False(TransientRetry.IsTransientError(new InvalidOperationException(message)));
    }

    [Theory]
    [InlineData(SqliteBusy)]
    [InlineData(SqliteLocked)]
    public void IsTransientError_SqliteBusyOrLocked_ReturnsTrue(int code)
    {
        Assert.True(TransientRetry.IsTransientError(new SqliteException("database is locked", code)));
    }

    [Theory]
    [InlineData(SqliteError)]
    [InlineData(SqliteConstraint)]
    public void IsTransientError_OtherSqliteCodes_ReturnsFalse(int code)
    {
        Assert.False(TransientRetry.IsTransientError(new SqliteException("permanent failure", code)));
    }

    [Fact]
    public void IsTransientError_Timeout_ReturnsFalse()
    {
        Assert.False(TransientRetry.IsTransientError(new TimeoutException("Execution Timeout Expired")));
    }

    [Fact]
    public void IsTransientError_OperationCanceled_ReturnsFalse()
    {
        Assert.False(TransientRetry.IsTransientError(new OperationCanceledException()));
    }

    [Fact]
    public async Task ExecuteAsync_TransientThenSuccess_RetriesAndReturnsResult()
    {
        var calls = 0;

        var result = await TransientRetry.ExecuteAsync(_ =>
        {
            calls++;
            if (calls == 1)
                throw new StubDbException("busy", isTransient: true);
            return Task.FromResult(42);
        }, CancellationToken.None);

        Assert.Equal(42, result);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ExecuteAsync_PermanentError_IsRethrownUnwrappedWithoutRetry()
    {
        var calls = 0;
        var original = new StubDbException("connection refused for user", isTransient: false);

        var thrown = await Assert.ThrowsAsync<StubDbException>(() =>
            TransientRetry.ExecuteAsync<int>(_ =>
            {
                calls++;
                throw original;
            }, CancellationToken.None));

        Assert.Same(original, thrown);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExecuteAsync_TransientOnEveryAttempt_ThrowsOneWrapperAroundOriginalAfterMaxAttempts()
    {
        var calls = 0;
        var original = new SqliteException("database is locked", SqliteBusy);

        var thrown = await Assert.ThrowsAsync<TransientQueryException>(() =>
            TransientRetry.ExecuteAsync<int>(_ =>
            {
                calls++;
                throw original;
            }, CancellationToken.None));

        Assert.Equal(TransientRetry.MaxAttempts, calls);
        Assert.Same(original, thrown.InnerException);
        Assert.Contains($"after {TransientRetry.MaxAttempts} retry attempts", thrown.Message);
        Assert.Contains("database is locked", thrown.Message);
    }

    [Fact]
    public async Task ExecuteAsync_Timeout_IsNotRetried()
    {
        var calls = 0;

        await Assert.ThrowsAsync<TimeoutException>(() =>
            TransientRetry.ExecuteAsync<int>(_ =>
            {
                calls++;
                throw new TimeoutException("Execution Timeout Expired");
            }, CancellationToken.None));

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExecuteAsync_CancelledDuringRetryDelay_ThrowsCancellationNotWrapper()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TransientRetry.ExecuteAsync<int>(_ =>
            {
                calls++;
                cts.Cancel();
                throw new StubDbException("busy", isTransient: true);
            }, cts.Token));

        Assert.Equal(1, calls);
    }

    private sealed class StubDbException(string message, bool isTransient) : DbException(message)
    {
        public override bool IsTransient => isTransient;
    }
}
