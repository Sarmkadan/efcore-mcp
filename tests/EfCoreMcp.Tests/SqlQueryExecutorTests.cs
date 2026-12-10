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
