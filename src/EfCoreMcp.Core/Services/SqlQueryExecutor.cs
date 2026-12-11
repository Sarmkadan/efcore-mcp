using System.Data.Common;
using System.Diagnostics;
using EfCoreMcp.Core.Abstractions;
using EfCoreMcp.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EfCoreMcp.Core.Services;

/// <summary>
/// SQL query executor with transient fault retry and cancellation support.
/// </summary>
/// <param name="contextProvider">Source of the DbContext each query runs on</param>
/// <param name="logger">Receives a warning when the provider has no read-only mechanism; null disables the warning</param>
public sealed class SqlQueryExecutor(IDbContextProvider contextProvider, ILogger<SqlQueryExecutor>? logger = null) : ISqlQueryExecutor
{
    /// <summary>
    /// The maximum allowed number of rows returned by a query.
    /// </summary>
    public const int MaxRowsUpperBound = 10_000;

    /// <summary>
    /// The minimum allowed number of rows returned by a query.
    /// </summary>
    public const int MinRows = 1;

    /// <summary>
    /// The maximum allowed query timeout in seconds.
    /// </summary>
    public const int MaxTimeoutSeconds = 300;

    /// <summary>
    /// The minimum allowed query timeout in seconds.
    /// </summary>
    public const int MinTimeoutSeconds = 1;

    /// <summary>
    /// The default query timeout in seconds.
    /// </summary>
    public const int DefaultTimeoutSeconds = 30;

    private const int MaxRetryAttempts = 3;
    private const int RetryDelayMilliseconds = 100;

    /// <summary>
    /// Executes a SQL query with transient fault retry and cancellation support.
    /// </summary>
    /// <param name="request">The SQL query request containing query parameters</param>
    /// <param name="ct">Cancellation token for cooperative cancellation</param>
    /// <returns>Query execution result containing either the successful result or rejection information</returns>
    /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled</exception>
    /// <exception cref="TimeoutException">Thrown when the query exceeds the specified timeout</exception>
    public async Task<QueryResult> ExecuteAsync(SqlQueryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var rejection = SqlGuard.Validate(request.Sql);
        if (rejection is not null)
            throw new QueryRejectedException(rejection);

        var limits = request.Limits ?? new QueryLimits();
        if (limits.MaxRows < MinRows || limits.MaxRows > MaxRowsUpperBound)
            throw new QueryRejectedException(new QueryRejection(QueryRejectionCode.LimitExceeded, $"MaxRows must be between {MinRows} and {MaxRowsUpperBound}. Got: {limits.MaxRows}"));
        if (limits.TimeoutSeconds < MinTimeoutSeconds || limits.TimeoutSeconds > MaxTimeoutSeconds)
            throw new QueryRejectedException(new QueryRejection(QueryRejectionCode.LimitExceeded, $"TimeoutSeconds must be between {MinTimeoutSeconds} and {MaxTimeoutSeconds}. Got: {limits.TimeoutSeconds}"));

        var maxRows = limits.MaxRows;
        var timeoutSeconds = limits.TimeoutSeconds;

        // The context stays alive until the reader is disposed, which happens before this method returns.
        await using var ctx = contextProvider.GetContext();
        var connection = ctx.Database.GetDbConnection();
        var sw = Stopwatch.StartNew();
        var openedHere = false;
        try
        {
            if (connection.State != System.Data.ConnectionState.Open)
            {
                await connection.OpenAsync(ct);
                openedHere = true;
            }

            // Provider-level read-only enforcement as defense-in-depth. Disposed (rolled back) after the reader.
            await using var readOnly = await SqlGuard.TrySetReadOnlyAsync(connection, ctx.Database.ProviderName, logger, ct);

            // Rewrite the SQL query to include a LIMIT clause for server-side row limiting
            var rewrittenSql = RewriteSqlWithLimit(request.Sql, maxRows, ctx.Database.ProviderName);

            await using var command = connection.CreateCommand();
            command.CommandText = rewrittenSql;
            command.CommandTimeout = timeoutSeconds;
            command.Transaction = readOnly.Transaction;

            // Execute with retry policy for transient errors
            await using var reader = await ExecuteWithRetryAsync(
                async innerCt => await command.ExecuteReaderAsync(innerCt),
                ct);

            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
            var rows = new List<IReadOnlyList<object?>>();
            var truncated = false;

            // Stop after maxRows + 1 rows are read. The extra row only signals that more data exists;
            // it is not serialized. This bounds memory even when the SQL rewrite was skipped.
            while (await reader.ReadAsync(ct))
            {
                if (rows.Count == maxRows)
                {
                    truncated = true;
                    break;
                }

                var row = new object?[reader.FieldCount];
                for (var i = 0; i < reader.FieldCount; i++)
                    row[i] = reader.IsDBNull(i) ? null : ValueSerializer.Serialize(reader.GetValue(i), ctx.Database.ProviderName);
                rows.Add(row);
            }

            sw.Stop();
            return new QueryResult(columns, rows, rows.Count, truncated, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            // Distinguish between user cancellation and timeout cancellation
            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException("Query execution was cancelled by the client.");
            }
            throw;
        }
        catch (Exception ex) when (IsTransientError(ex))
        {
            // Wrap transient errors after retry attempts
            throw new Exception(
                $"Transient error occurred after {MaxRetryAttempts} retry attempts. " +
                $"Please try again. Error: {GetErrorMessage(ex)}",
                ex);
        }
        finally
        {
            // Close only what this method opened; a connection that was already open belongs to the caller.
            if (openedHere)
                await connection.CloseAsync();
        }
    }

    /// <summary>
    /// Runs a non-query statement with the same provider-level read-only enforcement as <see cref="ExecuteAsync"/>,
    /// but without SqlGuard validation. Lets tests confirm that the provider alone rejects writes.
    /// </summary>
    /// <param name="sql">Statement to run; not validated</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Rows affected as reported by the provider</returns>
    internal async Task<int> ExecuteUnvalidatedNonQueryAsync(string sql, CancellationToken ct = default)
    {
        await using var ctx = contextProvider.GetContext();
        var connection = ctx.Database.GetDbConnection();
        var openedHere = connection.State != System.Data.ConnectionState.Open;
        if (openedHere)
            await connection.OpenAsync(ct);

        try
        {
            await using var readOnly = await SqlGuard.TrySetReadOnlyAsync(connection, ctx.Database.ProviderName, logger, ct);
            return await ExecuteNonQueryAsync(connection, readOnly.Transaction, sql, DefaultTimeoutSeconds, ct);
        }
        finally
        {
            if (openedHere)
                await connection.CloseAsync();
        }
    }

    /// <summary>
    /// Executes a database operation with retry logic for transient errors.
    /// </summary>
    /// <typeparam name="T">The return type of the operation</typeparam>
    /// <param name="operation">The database operation to execute</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The result of the operation</returns>
    /// <exception cref="OperationCanceledException">Thrown when cancellation is requested</exception>
    /// <exception cref="TimeoutException">Thrown when operation times out</exception>
    private async Task<T> ExecuteWithRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken ct) where T : class
    {
        var attempt = 0;
        var lastException = (Exception?)null;

        while (true)
        {
            // Check cancellation before each attempt
            ct.ThrowIfCancellationRequested();

            try
            {
                return await operation(ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsTransientError(ex))
            {
                attempt++;
                lastException = ex;

                if (attempt >= MaxRetryAttempts)
                {
                    throw new Exception(
                        $"Transient error occurred after {MaxRetryAttempts} retry attempts. " +
                        $"Error: {GetErrorMessage(ex)}",
                        ex);
                }

                // Delay before retry, but respect cancellation
                try
                {
                    await Task.Delay(RetryDelayMilliseconds, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
            }
        }
    }

    /// <summary>
    /// Determines if an exception is transient (retryable).
    /// This checks for common transient error patterns in exception messages.
    /// </summary>
    /// <param name="ex">The exception to check</param>
    /// <returns>True if the error is transient; otherwise false</returns>
    internal static bool IsTransientError(Exception ex)
    {
        if (ex is OperationCanceledException)
            return false;

        var message = ex.Message.ToLowerInvariant();

        // Common transient error patterns
        return message.Contains("timeout") ||
               message.Contains("deadlock") ||
               message.Contains("network") ||
               message.Contains("connection") ||
               message.Contains("server busy") ||
               message.Contains("resource") ||
               message.Contains("temporarily") ||
               message.Contains("retry") ||
               message.Contains("unavailable");
    }

    /// <summary>
    /// Extracts a user-friendly error message from an exception.
    /// </summary>
    /// <param name="ex">The exception</param>
    /// <returns>User-friendly error message</returns>
    internal static string GetErrorMessage(Exception ex)
    {
        return ex.Message.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim() ?? ex.Message;
    }

    /// <summary>
    /// Wraps a SELECT or WITH statement in a derived table with a row limit of <paramref name="maxRows"/> + 1,
    /// so the reader can detect truncation. Statements are wrapped rather than appended to, which keeps the
    /// limit outside any user comment, semicolon or subquery LIMIT.
    /// </summary>
    /// <param name="sql">The original SQL query. Trailing whitespace, comments and semicolons are dropped.</param>
    /// <param name="maxRows">Maximum number of rows to return to the caller.</param>
    /// <param name="providerName">Database provider name (e.g., "Microsoft.EntityFrameworkCore.SqlServer")</param>
    /// <returns>
    /// The rewritten query, or the trimmed original when it cannot be wrapped for the provider
    /// (SQL Server WITH or ORDER BY queries, and non-SELECT statements). Those rely on the reader cap.
    /// </returns>
    private static string RewriteSqlWithLimit(string sql, int maxRows, string? providerName)
    {
        ArgumentException.ThrowIfNullOrEmpty(sql);

        var body = TrimTrailingCommentsAndSemicolons(sql);
        var isWith = body.StartsWith("WITH", StringComparison.OrdinalIgnoreCase);
        if (!isWith && !body.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            return body;

        var rowLimit = maxRows + 1;
        var upperProvider = (providerName ?? "").ToUpperInvariant();

        if (upperProvider.Contains("SQLSERVER"))
        {
            // SQL Server rejects a CTE inside a derived table, and rejects ORDER BY in a derived table
            // unless TOP/OFFSET is also present. Fall back to the reader cap for both.
            if (isWith || body.Contains("ORDER BY", StringComparison.OrdinalIgnoreCase))
                return body;

            return $"SELECT TOP ({rowLimit}) * FROM ({body}\n) AS efmcp_q";
        }

        if (upperProvider.Contains("ORACLE"))
            return $"SELECT * FROM ({body}\n) efmcp_q FETCH FIRST {rowLimit} ROWS ONLY";

        // PostgreSQL, MySQL, SQLite and any other provider: standard LIMIT on a derived table
        return $"SELECT * FROM ({body}\n) AS efmcp_q LIMIT {rowLimit}";
    }

    /// <summary>
    /// Removes trailing whitespace, comments and semicolons from a SQL statement. Comment markers and
    /// semicolons inside string literals and quoted identifiers are preserved.
    /// </summary>
    /// <param name="sql">The SQL statement to trim</param>
    /// <returns>The statement ending at its last significant character</returns>
    private static string TrimTrailingCommentsAndSemicolons(string sql)
    {
        var end = 0;
        var i = 0;

        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (c == '-' && next == '-')
            {
                // Line comment: not significant. Runs to the end of the line.
                i += 2;
                while (i < sql.Length && sql[i] is not ('\n' or '\r'))
                    i++;
            }
            else if (c == '/' && next == '*')
            {
                // Block comment: not significant. An unterminated one runs to the end of input.
                var close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? sql.Length : close + 2;
            }
            else if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else
            {
                i = c is '\'' or '"' or '`' or '[' ? SkipQuoted(sql, i) : i + 1;
                end = i;
            }
        }

        var trimmed = sql[..end];
        while (trimmed.EndsWith(';'))
            trimmed = trimmed[..^1].TrimEnd();

        return trimmed;
    }

    /// <summary>
    /// Returns the index just past the quoted token that starts at <paramref name="start"/>.
    /// </summary>
    /// <param name="sql">The SQL text</param>
    /// <param name="start">Index of the opening quote, backtick or '['</param>
    /// <returns>Index after the closing quote, or the length of the text if it is unterminated</returns>
    private static int SkipQuoted(string sql, int start)
    {
        var close = sql[start] == '[' ? ']' : sql[start];
        var end = sql.IndexOf(close, start + 1);
        return end < 0 ? sql.Length : end + 1;
    }


    /// <summary>
    /// Generates an execution plan for a SQL query without executing it.
    /// The query is validated for read-only compliance and then wrapped with the appropriate EXPLAIN command
    /// based on the database provider.
    /// </summary>
    /// <param name="request">The SQL query request containing query parameters</param>
    /// <param name="ct">Cancellation token for cooperative cancellation</param>
    /// <returns>Execution plan result containing the raw plan and a performance summary</returns>
    /// <exception cref="ArgumentNullException">Thrown when request is null</exception>
    /// <exception cref="QueryRejectedException">Thrown when the query is rejected by validation</exception>
    public async Task<ExecutionPlanResult> ExplainAsync(SqlQueryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var rejection = SqlGuard.Validate(request.Sql);
        if (rejection is not null)
            throw new QueryRejectedException(rejection);

        var timeoutSeconds = request.Limits?.TimeoutSeconds ?? DefaultTimeoutSeconds;
        if (timeoutSeconds < MinTimeoutSeconds || timeoutSeconds > MaxTimeoutSeconds)
            throw new QueryRejectedException(new QueryRejection(QueryRejectionCode.LimitExceeded, $"TimeoutSeconds must be between {MinTimeoutSeconds} and {MaxTimeoutSeconds}. Got: {timeoutSeconds}"));

        await using var ctx = contextProvider.GetContext();
        var providerName = ctx.Database.ProviderName ?? "";
        var connection = ctx.Database.GetDbConnection();
        var openedHere = false;

        try
        {
            if (connection.State != System.Data.ConnectionState.Open)
            {
                await connection.OpenAsync(ct);
                openedHere = true;
            }

            // Provider-level read-only enforcement. Disposed (rolled back) after the plan has been read.
            await using var readOnly = await SqlGuard.TrySetReadOnlyAsync(connection, providerName, logger, ct);
            var transaction = readOnly.Transaction;

            var script = GetExplainScript(request.Sql, providerName);

            if (script.Setup is not null)
                await ExecuteNonQueryAsync(connection, transaction, script.Setup, timeoutSeconds, ct);

            string executionPlan;
            try
            {
                executionPlan = await ReadPlanAsync(connection, transaction, script.Explain, timeoutSeconds, providerName, ct);
            }
            finally
            {
                // Always restore session state (e.g. SHOWPLAN), even when the plan read failed or was cancelled
                if (script.Teardown is not null)
                    await ExecuteNonQueryAsync(connection, transaction, script.Teardown, timeoutSeconds, CancellationToken.None);
            }

            // Generate a performance summary from the execution plan
            var summary = AnalyzeExecutionPlan(executionPlan, request.Sql, providerName);

            return new ExecutionPlanResult(executionPlan, summary, request.Sql);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested)
                throw new OperationCanceledException("Query analysis was cancelled by the client.");
            throw;
        }
        finally
        {
            // Close only what this method opened; a connection that was already open belongs to the caller.
            if (openedHere)
                await connection.CloseAsync();
        }
    }

    /// <summary>
    /// Runs a command that returns no rows, such as a session setting or a statement that only populates a plan table.
    /// </summary>
    /// <param name="connection">Open database connection</param>
    /// <param name="transaction">Transaction from the read-only scope, or null when none is open</param>
    /// <param name="commandText">SQL text to execute</param>
    /// <param name="timeoutSeconds">Command timeout in seconds</param>
    /// <param name="ct">Cancellation token</param>
    private static async Task<int> ExecuteNonQueryAsync(System.Data.Common.DbConnection connection, DbTransaction? transaction, string commandText, int timeoutSeconds, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = timeoutSeconds;
        command.Transaction = transaction;
        return await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Runs a plan-producing command and joins every returned row into plain text.
    /// </summary>
    /// <param name="connection">Open database connection</param>
    /// <param name="transaction">Transaction from the read-only scope, or null when none is open</param>
    /// <param name="commandText">The EXPLAIN or plan-reading SQL text</param>
    /// <param name="timeoutSeconds">Command timeout in seconds</param>
    /// <param name="providerName">Database provider name, used to pick the row layout</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The plan text, one line per returned row</returns>
    private static async Task<string> ReadPlanAsync(System.Data.Common.DbConnection connection, DbTransaction? transaction, string commandText, int timeoutSeconds, string providerName, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = timeoutSeconds;
        command.Transaction = transaction;

        await using var reader = await command.ExecuteReaderAsync(ct);

        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync(ct))
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }

        return providerName.Contains("SQLITE", StringComparison.OrdinalIgnoreCase)
            ? FormatSqlitePlan(columns, rows)
            : FormatPlanRows(rows);
    }

    /// <summary>
    /// Formats SQLite <c>EXPLAIN QUERY PLAN</c> rows (id, parent, notused, detail) as an indented tree.
    /// Each row is indented two spaces per ancestor, using the parent id to find the depth.
    /// </summary>
    /// <param name="columns">Column names returned by the reader</param>
    /// <param name="rows">Rows returned by the reader</param>
    /// <returns>The plan text, one line per node</returns>
    private static string FormatSqlitePlan(List<string> columns, IReadOnlyList<object?[]> rows)
    {
        var idIndex = columns.FindIndex(c => c.Equals("id", StringComparison.OrdinalIgnoreCase));
        var parentIndex = columns.FindIndex(c => c.Equals("parent", StringComparison.OrdinalIgnoreCase));
        var detailIndex = columns.FindIndex(c => c.Equals("detail", StringComparison.OrdinalIgnoreCase));
        if (detailIndex < 0)
            return FormatPlanRows(rows);

        var depthById = new Dictionary<long, int>();
        var lines = new List<string>(rows.Count);
        foreach (var row in rows)
        {
            var depth = 0;
            if (parentIndex >= 0 && row[parentIndex] is long parent && depthById.TryGetValue(parent, out var parentDepth))
                depth = parentDepth + 1;

            if (idIndex >= 0 && row[idIndex] is long id)
                depthById[id] = depth;

            lines.Add(new string(' ', depth * 2) + row[detailIndex]);
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Formats plan rows by joining every column with " | " and every row with a newline.
    /// </summary>
    /// <param name="rows">Rows returned by the reader; null values render as "NULL"</param>
    /// <returns>The plan text, one line per row</returns>
    private static string FormatPlanRows(IEnumerable<object?[]> rows) =>
        string.Join("\n", rows.Select(row => string.Join(" | ", row.Select(value =>
            value is null ? "NULL" : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)))));

    /// <summary>
    /// The commands needed to produce a plan for one query: an optional setup command, the command whose rows form the plan,
    /// and an optional teardown command that always runs after the plan is read.
    /// </summary>
    /// <param name="Setup">Command to run before the plan is read, or null</param>
    /// <param name="Explain">Command whose returned rows are the plan</param>
    /// <param name="Teardown">Command that restores session state after the plan is read, or null</param>
    private sealed record ExplainScript(string? Setup, string Explain, string? Teardown);

    /// <summary>
    /// Builds the commands that produce an execution plan for the given SQL query based on the database provider.
    /// </summary>
    /// <param name="sql">The SQL query to analyze</param>
    /// <param name="providerName">Database provider name</param>
    /// <returns>The explain script for the provider</returns>
    private static ExplainScript GetExplainScript(string sql, string providerName)
    {
        ArgumentException.ThrowIfNullOrEmpty(sql);

        // Normalize the SQL query
        var normalizedSql = sql.Trim();
        if (normalizedSql.EndsWith(";", StringComparison.OrdinalIgnoreCase))
            normalizedSql = normalizedSql[..^1].Trim();

        // Determine the appropriate EXPLAIN syntax based on provider
        var upperProvider = providerName.ToUpperInvariant();

        if (upperProvider.Contains("SQLSERVER"))
        {
            // SHOWPLAN_TEXT must be switched on in its own batch; the query then returns its plan instead of running
            return new ExplainScript("SET SHOWPLAN_TEXT ON", normalizedSql, "SET SHOWPLAN_TEXT OFF");
        }
        else if (upperProvider.Contains("POSTGRESQL"))
        {
            // PostgreSQL returns one row per plan line
            return new ExplainScript(null, $"EXPLAIN (FORMAT TEXT) {normalizedSql}", null);
        }
        else if (upperProvider.Contains("MYSQL"))
        {
            // MySQL uses EXPLAIN [FORMAT=JSON]
            return new ExplainScript(null, $"EXPLAIN {normalizedSql}", null);
        }
        else if (upperProvider.Contains("SQLITE"))
        {
            // SQLite uses EXPLAIN QUERY PLAN
            return new ExplainScript(null, $"EXPLAIN QUERY PLAN {normalizedSql}", null);
        }
        else if (upperProvider.Contains("ORACLE"))
        {
            // Oracle populates PLAN_TABLE in one statement and renders it in a separate one
            return new ExplainScript($"EXPLAIN PLAN FOR {normalizedSql}", "SELECT * FROM TABLE(DBMS_XPLAN.DISPLAY)", null);
        }
        else
        {
            // Default to EXPLAIN for other providers (many support it)
            return new ExplainScript(null, $"EXPLAIN {normalizedSql}", null);
        }
    }

    /// <summary>
    /// Analyzes an execution plan and generates a human-readable summary of performance issues.
    /// </summary>
    /// <param name="executionPlan">The raw execution plan text</param>
    /// <param name="originalQuery">The original SQL query being analyzed</param>
    /// <param name="providerName">Database provider name for provider-specific analysis</param>
    /// <returns>Human-readable performance summary highlighting issues like table scans, missing indexes, etc.</returns>
    private static string AnalyzeExecutionPlan(string executionPlan, string originalQuery, string providerName)
    {
        var summary = new List<string>();
        var upperPlan = executionPlan.ToUpperInvariant();
        var upperQuery = originalQuery.ToUpperInvariant();

        // Check for table scans on large tables
        if (upperPlan.Contains("SCAN") && !upperPlan.Contains("INDEX SCAN"))
        {
            summary.Add("Potential table scan detected - consider adding indexes to frequently filtered columns.");
        }

        // Check for index usage
        if (!upperPlan.Contains("INDEX") && !upperPlan.Contains("SEQUENTIAL SCAN"))
        {
            summary.Add("No index usage detected - queries may be inefficient on large datasets.");
        }

        // Check for sorting operations that might require temporary tables
        if (upperPlan.Contains("SORT") || upperPlan.Contains("TEMP"))
        {
            summary.Add("Sorting operation detected - consider adding indexes to ORDER BY columns.");
        }

        // Check for nested loop joins which can be expensive
        if (upperPlan.Contains("NESTED LOOP"))
        {
            summary.Add("Nested loop joins detected - consider optimizing join conditions or adding indexes.");
        }

        // Check for large result sets
        if (upperQuery.Contains("SELECT *") && !upperQuery.Contains("WHERE"))
        {
            summary.Add("SELECT * without WHERE clause - consider adding filtering conditions.");
        }

        // Provider-specific checks
        var upperProvider = providerName.ToUpperInvariant();
        if (upperProvider.Contains("SQLSERVER") && executionPlan.Contains("TABLE SCAN"))
        {
            summary.Add("SQL Server table scan detected - ensure proper indexes exist on filtered columns.");
        }
        else if (upperProvider.Contains("POSTGRESQL") && executionPlan.Contains("SEQ SCAN"))
        {
            summary.Add("PostgreSQL sequential scan detected - consider adding indexes to WHERE clause columns.");
        }
        else if (upperProvider.Contains("SQLITE") && executionPlan.Contains("SCAN TABLE"))
        {
            summary.Add("SQLite full table scan detected - indexes may improve performance.");
        }

        // If no issues found, provide positive feedback
        if (summary.Count == 0)
        {
            summary.Add("Query plan looks efficient - no obvious performance bottlenecks detected.");
        }

        return string.Join(" ", summary);
    }
}
