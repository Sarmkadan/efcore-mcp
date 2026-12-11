using System.Data.Common;
using System.Reflection;

namespace EfCoreMcp.Core.Services;

/// <summary>
/// Shared retry policy for database operations. Only errors the provider marks as transient are retried.
/// </summary>
internal static class TransientRetry
{
    /// <summary>
    /// Total number of attempts, including the first one, before a transient error is surfaced.
    /// </summary>
    internal const int MaxAttempts = 3;

    private const int RetryDelayMilliseconds = 100;

    // SQLite primary result codes that mean "try again later": SQLITE_BUSY and SQLITE_LOCKED.
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;

    // Microsoft.Data.Sqlite is not referenced by the core library, so its exception is recognised by type name.
    private const string SqliteExceptionTypeName = "Microsoft.Data.Sqlite.SqliteException";
    private const string SqliteErrorCodePropertyName = "SqliteErrorCode";

    /// <summary>
    /// Runs <paramref name="operation"/>, retrying up to <see cref="MaxAttempts"/> times while it fails with a transient error.
    /// Non-transient errors, timeouts and cancellation are rethrown on the first occurrence without retry.
    /// </summary>
    /// <typeparam name="T">The result type of the operation</typeparam>
    /// <param name="operation">The operation to run; receives the cancellation token</param>
    /// <param name="ct">Cancellation token; checked before each attempt and during the delay between attempts</param>
    /// <returns>The result of the first successful attempt</returns>
    /// <exception cref="TransientQueryException">Thrown when the last attempt still fails with a transient error. The provider exception is its inner exception.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="ct"/> is cancelled</exception>
    internal static async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct) where T : notnull
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                return await operation(ct);
            }
            catch (Exception ex) when (IsTransientError(ex))
            {
                if (attempt >= MaxAttempts)
                {
                    throw new TransientQueryException(
                        $"Transient error occurred after {MaxAttempts} retry attempts. " +
                        $"Please try again. Error: {GetErrorMessage(ex)}",
                        ex);
                }

                await Task.Delay(RetryDelayMilliseconds, ct);
            }
        }
    }

    /// <summary>
    /// Decides whether an exception is safe to retry. A <see cref="DbException"/> is transient when its provider says so
    /// (<see cref="DbException.IsTransient"/>); SQLite exceptions are transient only for SQLITE_BUSY and SQLITE_LOCKED.
    /// Message text is never inspected, and timeouts and cancellation are never retried.
    /// </summary>
    /// <param name="ex">The exception to classify</param>
    /// <returns>True when the operation may be retried; otherwise false</returns>
    internal static bool IsTransientError(Exception ex)
    {
        if (ex is OperationCanceledException or TimeoutException)
            return false;

        if (ex is DbException dbException && dbException.IsTransient)
            return true;

        return IsSqliteTransientCode(ex);
    }

    /// <summary>
    /// Extracts the first line of an exception message for inclusion in a wrapping error.
    /// </summary>
    /// <param name="ex">The exception</param>
    /// <returns>The trimmed first line of the message, or the full message when it has no non-empty line</returns>
    internal static string GetErrorMessage(Exception ex)
    {
        return ex.Message.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim() ?? ex.Message;
    }

    private static bool IsSqliteTransientCode(Exception ex)
    {
        var type = ex.GetType();
        if (type.FullName != SqliteExceptionTypeName)
            return false;

        var code = type.GetProperty(SqliteErrorCodePropertyName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(ex);
        return code is SqliteBusy or SqliteLocked;
    }
}
