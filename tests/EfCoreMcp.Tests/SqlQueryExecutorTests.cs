using EfCoreMcp.Core.Abstractions;
using EfCoreMcp.Core.Domain;
using EfCoreMcp.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EfCoreMcp.Tests;

/// <summary>
/// Runs <see cref="SqlQueryExecutor"/> against an in-memory SQLite database to verify row limiting,
/// truncation detection and row counts.
/// </summary>
public sealed class SqlQueryExecutorTests : IDisposable
{
    private const int ItemCount = 150;

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly SqlQueryExecutor _executor;
    private readonly ItemContextProvider _provider;

    public SqlQueryExecutorTests()
    {
        _connection.Open();
        _provider = new ItemContextProvider(_connection);
        _executor = new SqlQueryExecutor(_provider);

        var database = _provider.GetContext().Database;
        database.ExecuteSqlRaw("CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        database.ExecuteSqlRaw(
            "WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < {0}) " +
            "INSERT INTO items (id, name) SELECT n, 'item' || n FROM seq",
            ItemCount);
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task ExecuteAsync_TrailingLineComment_AppliesRowLimit()
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("SELECT id FROM items -- all rows", new QueryLimits(MaxRows: 10)));

        Assert.Equal(10, result.Rows.Count);
        Assert.Equal(10, result.RowCount);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task ExecuteAsync_TrailingSemicolonAndLineComment_AppliesRowLimit()
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("SELECT id FROM items; -- done", new QueryLimits(MaxRows: 5)));

        Assert.Equal(5, result.RowCount);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task ExecuteAsync_SubqueryContainingLimit_StillAppliesOuterLimit()
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("SELECT id FROM (SELECT id FROM items LIMIT 120) AS sub", new QueryLimits(MaxRows: 10)));

        Assert.Equal(10, result.Rows.Count);
        Assert.Equal(10, result.RowCount);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task ExecuteAsync_SubqueryLimitBelowMaxRows_ReturnsAllRowsNotTruncated()
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("SELECT id FROM (SELECT id FROM items LIMIT 5) AS sub", new QueryLimits(MaxRows: 10)));

        Assert.Equal(5, result.RowCount);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task ExecuteAsync_ResultExactlyAtMaxRows_IsNotTruncated()
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("SELECT id FROM items", new QueryLimits(MaxRows: ItemCount)));

        Assert.Equal(ItemCount, result.Rows.Count);
        Assert.Equal(ItemCount, result.RowCount);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task ExecuteAsync_ResultOneAboveMaxRows_IsTruncatedAtMaxRows()
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("SELECT id FROM items", new QueryLimits(MaxRows: ItemCount - 1)));

        Assert.Equal(ItemCount - 1, result.Rows.Count);
        Assert.Equal(ItemCount - 1, result.RowCount);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task ExecuteAsync_FewerRowsThanMaxRows_ReturnsAllRowsNotTruncated()
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("SELECT id FROM items WHERE id <= 3", new QueryLimits(MaxRows: 10)));

        Assert.Equal(3, result.RowCount);
        Assert.Equal(3, result.Rows.Count);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task ExecuteAsync_CommonTableExpression_AppliesRowLimit()
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("WITH small AS (SELECT id FROM items) SELECT id FROM small", new QueryLimits(MaxRows: 5)));

        Assert.Equal(5, result.RowCount);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task ExecuteAsync_QuotedLiteralWithCommentMarker_IsNotTreatedAsComment()
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("SELECT id, '-- not a comment' AS note FROM items WHERE id <= 4", new QueryLimits(MaxRows: 10)));

        Assert.Equal(4, result.RowCount);
        Assert.Equal("-- not a comment", result.Rows[0][1]);
    }

    [Fact]
    public async Task ExplainAsync_UnindexedFilter_PlanContainsScan()
    {
        var result = await _executor.ExplainAsync(
            new SqlQueryRequest("SELECT id FROM items WHERE name = 'item5'"));

        Assert.Contains("SCAN", result.ExecutionPlan);
    }

    [Fact]
    public async Task ExplainAsync_PrimaryKeyLookup_PlanContainsSearch()
    {
        var result = await _executor.ExplainAsync(
            new SqlQueryRequest("SELECT name FROM items WHERE id = 5"));

        Assert.Contains("SEARCH", result.ExecutionPlan);
        Assert.DoesNotContain("SCAN", result.ExecutionPlan);
    }

    [Theory]
    [InlineData("DELETE FROM items")]
    [InlineData("SELECT 1; SELECT 2")]
    public async Task ExecuteAsync_RejectedBySqlGuard_ThrowsQueryRejectedExceptionWithCode(string sql)
    {
        var exception = await Assert.ThrowsAsync<QueryRejectedException>(() =>
            _executor.ExecuteAsync(new SqlQueryRequest(sql)));

        var expected = sql.StartsWith("DELETE", StringComparison.Ordinal)
            ? QueryRejectionCode.ForbiddenKeyword
            : QueryRejectionCode.MultipleStatements;
        Assert.Equal(expected, exception.Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(10_001)]
    public async Task ExecuteAsync_MaxRowsOutOfRange_ThrowsLimitExceeded(int maxRows)
    {
        var exception = await Assert.ThrowsAsync<QueryRejectedException>(() =>
            _executor.ExecuteAsync(new SqlQueryRequest("SELECT id FROM items", new QueryLimits(MaxRows: maxRows))));

        Assert.Equal(QueryRejectionCode.LimitExceeded, exception.Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(301)]
    public async Task ExecuteAsync_TimeoutOutOfRange_ThrowsLimitExceeded(int timeoutSeconds)
    {
        var exception = await Assert.ThrowsAsync<QueryRejectedException>(() =>
            _executor.ExecuteAsync(new SqlQueryRequest("SELECT id FROM items", new QueryLimits(TimeoutSeconds: timeoutSeconds))));

        Assert.Equal(QueryRejectionCode.LimitExceeded, exception.Code);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(10_000, 300)]
    public async Task ExecuteAsync_LimitsAtBounds_AreAccepted(int maxRows, int timeoutSeconds)
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("SELECT id FROM items", new QueryLimits(MaxRows: maxRows, TimeoutSeconds: timeoutSeconds)));

        Assert.Equal(Math.Min(maxRows, ItemCount), result.RowCount);
    }

    [Fact]
    public async Task ExecuteAsync_ColumnsSelectedOutOfOrder_ReturnInSelectOrder()
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("SELECT name, id FROM items WHERE id <= 2", new QueryLimits(MaxRows: 10)));

        Assert.Equal(["name", "id"], result.Columns);
        Assert.Equal("item1", result.Rows[0][0]);
        Assert.Equal(1, Convert.ToInt32(result.Rows[0][1]));
    }

    [Fact]
    public async Task ExecuteAsync_NullColumnValue_ReturnsNull()
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("SELECT id, NULL AS note FROM items WHERE id = 1", new QueryLimits(MaxRows: 10)));

        Assert.Single(result.Rows);
        Assert.Null(result.Rows[0][1]);
    }

    [Fact]
    public async Task ExecuteAsync_TrailingSemicolonWithWhitespace_ReturnsAllRows()
    {
        var result = await _executor.ExecuteAsync(
            new SqlQueryRequest("SELECT id FROM items WHERE id <= 3 ;  \n", new QueryLimits(MaxRows: 10)));

        Assert.Equal(3, result.RowCount);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task ExecuteAsync_CancelledToken_ThrowsCancelledByClient()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _executor.ExecuteAsync(new SqlQueryRequest("SELECT id FROM items"), cts.Token));

        Assert.Contains("cancelled by the client", exception.Message);
    }

    [Fact]
    public async Task ExecuteAsync_PermanentErrorMentioningConnection_ThrowsProviderExceptionWithoutRetryOrWrap()
    {
        // "connection" in the text used to trigger retries; SQLite reports this as SQLITE_ERROR, which is permanent.
        var exception = await Assert.ThrowsAsync<SqliteException>(() =>
            _executor.ExecuteAsync(new SqlQueryRequest("SELECT id FROM connection_log")));

        Assert.Contains("no such table", exception.Message);
    }

    [Fact]
    public async Task ExecuteUnvalidatedNonQueryAsync_Update_FailsWithReadOnlyError()
    {
        // Bypasses SqlGuard on purpose: only the provider-level read-only mode should stop the write.
        var exception = await Assert.ThrowsAsync<SqliteException>(() =>
            _executor.ExecuteUnvalidatedNonQueryAsync("UPDATE items SET name = 'changed' WHERE id = 1"));

        Assert.Contains("attempt to write a readonly database", exception.Message);

        // query_only is restored afterwards, so the same connection can still write.
        using var command = _connection.CreateCommand();
        command.CommandText = "UPDATE items SET name = 'changed' WHERE id = 1";
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private sealed class ItemContextProvider(SqliteConnection connection) : IDbContextProvider
    {
        private readonly ItemContext _context = new(connection);

        public DbContext GetContext() => _context;

        public ContextInfo GetContextInfo() =>
            new(nameof(ItemContext), "EfCoreMcp.Tests", _context.Database.ProviderName, null, false);

        public void Dispose() => _context.Dispose();
    }

    private sealed class ItemContext(SqliteConnection connection) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseSqlite(connection);
    }
}
