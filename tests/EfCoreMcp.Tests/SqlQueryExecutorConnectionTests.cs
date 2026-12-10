using System.Data;
using System.Data.Common;
using EfCoreMcp.Core.Abstractions;
using EfCoreMcp.Core.Domain;
using EfCoreMcp.Core.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EfCoreMcp.Tests;

/// <summary>
/// Verifies that <see cref="SqlQueryExecutor"/> does not leave database connections open. The provider hands out a
/// fresh context per call, as the real provider does, over a file-backed SQLite database with pooling disabled so
/// that an unclosed connection keeps its native handle.
/// </summary>
public sealed class SqlQueryExecutorConnectionTests : IDisposable
{
    private const int QueryCount = 50;

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"efcore-mcp-{Guid.NewGuid():N}.db");
    private readonly FreshContextProvider _provider;
    private readonly SqlQueryExecutor _executor;

    public SqlQueryExecutorConnectionTests()
    {
        _provider = new FreshContextProvider(_databasePath);
        _executor = new SqlQueryExecutor(_provider);

        using var setup = new FileItemContext(_databasePath);
        setup.Database.ExecuteSqlRaw("CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        setup.Database.ExecuteSqlRaw("INSERT INTO items (id, name) VALUES (1, 'first'), (2, 'second')");
    }

    public void Dispose()
    {
        if (File.Exists(_databasePath))
            File.Delete(_databasePath);
    }

    [Fact]
    public async Task ExecuteAsync_RepeatedQueries_LeaveNoConnectionOpen()
    {
        for (var i = 0; i < QueryCount; i++)
        {
            var result = await _executor.ExecuteAsync(new SqlQueryRequest("SELECT id, name FROM items"));
            Assert.Equal(2, result.RowCount);
        }

        Assert.Equal(QueryCount, _provider.Connections.Count);
        Assert.Equal(QueryCount, _provider.OpenedCount);
        Assert.All(_provider.Connections, connection => Assert.Equal(ConnectionState.Closed, connection.State));
    }

    private sealed class FreshContextProvider(string databasePath) : IDbContextProvider
    {
        private readonly List<DbConnection> _connections = [];

        public IReadOnlyList<DbConnection> Connections => _connections;

        public int OpenedCount { get; private set; }

        public DbContext GetContext()
        {
            var context = new FileItemContext(databasePath);
            var connection = context.Database.GetDbConnection();
            connection.StateChange += (_, e) =>
            {
                if (e.CurrentState == ConnectionState.Open)
                    OpenedCount++;
            };
            _connections.Add(connection);
            return context;
        }

        public ContextInfo GetContextInfo() =>
            new(nameof(FileItemContext), "EfCoreMcp.Tests", "Microsoft.EntityFrameworkCore.Sqlite", null, true);

        public void Dispose()
        {
        }
    }

    private sealed class FileItemContext(string databasePath) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseSqlite($"Data Source={databasePath};Pooling=False");
    }
}
