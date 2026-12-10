using System.Data.Common;
using EfCoreMcp.Core.Abstractions;
using EfCoreMcp.Core.Domain;
using EfCoreMcp.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace EfCoreMcp.Tests;

/// <summary>
/// Runs <see cref="EntityQueryExecutor"/> against an in-memory SQLite database to verify NULL cell round-trips
/// and that the requested command timeout reaches the database command.
/// </summary>
public sealed class EntityQueryExecutorTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TimeoutRecorder _recorder = new();
    private readonly NoteContextProvider _provider;
    private readonly EntityQueryExecutor _executor;

    public EntityQueryExecutorTests()
    {
        _connection.Open();
        _provider = new NoteContextProvider(_connection, _recorder);
        _executor = new EntityQueryExecutor(_provider, new ModelIntrospector(_provider));

        using var setupContext = _provider.GetContext();
        var database = setupContext.Database;
        database.ExecuteSqlRaw("CREATE TABLE notes (Id INTEGER PRIMARY KEY, Body TEXT NULL)");
        database.ExecuteSqlRaw("INSERT INTO notes (Id, Body) VALUES (1, NULL), (2, 'null')");
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task ExecuteAsync_NullColumn_ReturnsNullNotStringNull()
    {
        var result = await _executor.ExecuteAsync(
            new EntityQueryRequest("Note", new QueryLimits(MaxRows: 10), "Id"));

        Assert.Equal(["Id", "Body"], result.Columns);
        Assert.Null(result.Rows[0][1]);
        Assert.Equal("null", result.Rows[1][1]);
    }

    [Fact]
    public async Task ExecuteAsync_AppliesRequestTimeoutToCommand()
    {
        await _executor.ExecuteAsync(
            new EntityQueryRequest("Note", new QueryLimits(MaxRows: 10, TimeoutSeconds: 17), "Id"));

        var timeout = Assert.Single(_recorder.CommandTimeouts);
        Assert.Equal(17, timeout);
    }

    [Fact]
    public async Task CountAsync_WithoutTimeout_AppliesDefaultTimeoutToCommand()
    {
        var count = await _executor.CountAsync("Note");

        Assert.Equal(2, count);
        var timeout = Assert.Single(_recorder.CommandTimeouts);
        Assert.Equal(SqlQueryExecutor.DefaultTimeoutSeconds, timeout);
    }

    [Fact]
    public async Task CountAsync_WithTimeout_AppliesGivenTimeoutToCommand()
    {
        await _executor.CountAsync("Note", timeoutSeconds: 7);

        var timeout = Assert.Single(_recorder.CommandTimeouts);
        Assert.Equal(7, timeout);
    }

    [Fact]
    public async Task CountAsync_TimeoutOutOfRange_ThrowsArgumentOutOfRangeException()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await _executor.CountAsync("Note", timeoutSeconds: SqlQueryExecutor.MaxTimeoutSeconds + 1));
    }

    /// <summary>
    /// Records the <see cref="DbCommand.CommandTimeout"/> of every reader and scalar command the context executes.
    /// EF Core runs aggregate queries such as LongCountAsync through the reader pipeline on SQLite, so both hooks are needed.
    /// </summary>
    private sealed class TimeoutRecorder : DbCommandInterceptor
    {
        public List<int> CommandTimeouts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            CommandTimeouts.Add(command.CommandTimeout);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            CommandTimeouts.Add(command.CommandTimeout);
            return ValueTask.FromResult(result);
        }
    }

    // Returns a new context per call because the executor disposes the context it receives.
    private sealed class NoteContextProvider(SqliteConnection connection, TimeoutRecorder recorder) : IDbContextProvider
    {
        public DbContext GetContext() => new NoteContext(connection, recorder);

        public ContextInfo GetContextInfo() =>
            new(nameof(NoteContext), "EfCoreMcp.Tests", "Microsoft.EntityFrameworkCore.Sqlite", null, false);

        public void Dispose() { }
    }

    private sealed class NoteContext(SqliteConnection connection, TimeoutRecorder recorder) : DbContext
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseSqlite(connection).AddInterceptors(recorder);
    }

    private sealed class Note
    {
        public int Id { get; set; }

        public string? Body { get; set; }
    }
}
