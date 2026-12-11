using System.Text.Json;
using EfCoreMcp.Core.Abstractions;
using EfCoreMcp.Core.Domain;
using EfCoreMcp.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EfCoreMcp.Tests;

/// <summary>
/// Runs filters from <see cref="EntityQueryRequest.Filter"/> through <see cref="EntityQueryExecutor"/> against SQLite
/// so the expression tree is checked by the real EF Core translator.
/// </summary>
public sealed class EntityQueryExecutorFilterTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly PersonContextProvider _provider;
    private readonly EntityQueryExecutor _executor;

    public EntityQueryExecutorFilterTests()
    {
        _connection.Open();
        _provider = new PersonContextProvider(_connection);
        _executor = new EntityQueryExecutor(_provider, new ModelIntrospector(_provider));

        using var setupContext = _provider.GetContext();
        setupContext.Database.ExecuteSqlRaw(
            "CREATE TABLE People (Id INTEGER PRIMARY KEY, Name TEXT NULL, Age INTEGER NOT NULL, Active INTEGER NOT NULL, Score INTEGER NULL, Shadow TEXT NULL)");
        setupContext.Database.ExecuteSqlRaw(
            "INSERT INTO People (Id, Name, Age, Active, Score, Shadow) VALUES " +
            "(1, 'Ann', 30, 1, 90, 'x'), " +
            "(2, 'Bob', 17, 0, NULL, 'x'), " +
            "(3, 'Anna', 45, 1, 70, 'x'), " +
            "(4, 'Carl', 45, 0, 50, 'x'), " +
            "(5, NULL, 22, 1, NULL, 'x')");
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    [Theory]
    [InlineData("Name == 'Ann'", "1")]
    [InlineData("Name != 'Ann'", "2,3,4,5")]  // NULL name counts as not equal, as in C#
    [InlineData("Age < 30", "2,5")]
    [InlineData("Age <= 30", "1,2,5")]
    [InlineData("Age > 30", "3,4")]
    [InlineData("Age >= 30", "1,3,4")]
    [InlineData("Name >= 'B'", "2,4")]
    [InlineData("Name < 'Bob'", "1,3")]
    [InlineData("Score == null", "2,5")]
    [InlineData("Score != null", "1,3,4")]
    [InlineData("Score > 60", "1,3")]
    [InlineData("Active == true", "1,3,5")]
    [InlineData("Active == false", "2,4")]
    public async Task ExecuteAsync_ComparisonOperator_ReturnsMatchingRows(string filter, string expectedIds)
    {
        var result = await RunAsync(filter);

        Assert.Equal(expectedIds, Ids(result));
    }

    [Theory]
    [InlineData("Name.Contains('nn')", "1,3")]
    [InlineData("Name.StartsWith('An')", "1,3")]
    [InlineData("Name.EndsWith('a')", "3")]
    public async Task ExecuteAsync_StringMethod_ReturnsMatchingRows(string filter, string expectedIds)
    {
        var result = await RunAsync(filter);

        Assert.Equal(expectedIds, Ids(result));
    }

    [Theory]
    [InlineData("Name == 'Ann' || Name == 'Bob'", "1,2")]
    [InlineData("Name == 'Ann' or Name == 'Bob'", "1,2")]
    [InlineData("Age > 20 && Active == true", "1,3,5")]
    [InlineData("Age > 20 and Active == true", "1,3,5")]
    [InlineData("Age < 20 || Age > 40", "2,3,4")]
    [InlineData("(Age < 20 || Age > 40) && Active == false", "2,4")]
    [InlineData("Age < 20 || Age > 40 && Active == true", "2,3")]
    public async Task ExecuteAsync_LogicalOperators_RespectPrecedenceAndParentheses(string filter, string expectedIds)
    {
        var result = await RunAsync(filter);

        Assert.Equal(expectedIds, Ids(result));
    }

    [Fact]
    public async Task ExecuteAsync_KeywordLiterals_AndOperatorNamesAreNotTreatedAsProperties()
    {
        var result = await RunAsync("Name.Contains('nn') or Score == null and Active == true");

        Assert.Equal("1,3,5", Ids(result));
    }

    [Fact]
    public async Task ExecuteAsync_ValueOnLeftSide_FlipsOrdering()
    {
        var result = await RunAsync("30 < Age");

        Assert.Equal("3,4", Ids(result));
    }

    [Fact]
    public async Task ExecuteAsync_JsonElementParameters_ConvertToPropertyTypes()
    {
        var parameters = new Dictionary<string, object>
        {
            ["0"] = Json("\"Ann\""),
            ["1"] = Json("20")
        };

        var result = await RunAsync("Name == @0 && Age > @1", parameters);

        Assert.Equal("1", Ids(result));
    }

    [Fact]
    public async Task ExecuteAsync_JsonElementBooleanAndNullParameters_ConvertToNullableAndBoolean()
    {
        var parameters = new Dictionary<string, object>
        {
            ["0"] = Json("true"),
            ["1"] = Json("null")
        };

        var result = await RunAsync("Active == @0 && Score == @1", parameters);

        Assert.Equal("5", Ids(result));
    }

    [Fact]
    public async Task ExecuteAsync_JsonElementNumberForNullableProperty_Compares()
    {
        var parameters = new Dictionary<string, object> { ["0"] = Json("60") };

        var result = await RunAsync("Score > @0", parameters);

        Assert.Equal("1,3", Ids(result));
    }

    [Fact]
    public async Task ExecuteAsync_NonJsonParameters_ConvertToPropertyTypes()
    {
        var parameters = new Dictionary<string, object> { ["age"] = 45, ["name"] = "Carl" };

        var result = await RunAsync("Age == @age && Name == @name", parameters);

        Assert.Equal("4", Ids(result));
    }

    [Theory]
    [InlineData("Age == @0", "\"thirty\"")]
    [InlineData("Age == @0", "30.5")]
    [InlineData("Age == @0", "null")]
    [InlineData("Active == @0", "1")]
    [InlineData("Name == @0", "[1]")]
    public async Task ExecuteAsync_ParameterNotConvertible_ThrowsInvalidOperationException(string filter, string json)
    {
        var parameters = new Dictionary<string, object> { ["0"] = Json(json) };

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(filter, parameters));
    }

    [Fact]
    public async Task ExecuteAsync_UndefinedParameter_ThrowsInvalidOperationException()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync("Name == @1", new Dictionary<string, object> { ["0"] = "Ann" }));
    }

    [Fact]
    public async Task ExecuteAsync_NullFilterParameters_ThrowsInsteadOfReturningUnfilteredRows()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync("Name == @0", null));
    }

    [Theory]
    [InlineData("Name == 'x'; DROP TABLE People")]
    [InlineData("Name == 'x' OR 1=1")]
    [InlineData("Name == 'x' || 1 == 1")]
    [InlineData("Name == 'x') || (Age == 1")]
    [InlineData("Name == 'unterminated")]
    [InlineData("Name.Length > 0")]
    [InlineData("Name.Equals('Ann')")]
    [InlineData("Name.Contains(Name)")]
    [InlineData("Age.Contains('3')")]
    [InlineData("Name == Age")]
    [InlineData("Active")]
    [InlineData("Name == 'a' &&")]
    public async Task ExecuteAsync_InjectionAttempt_IsRejectedBeforeQueryRuns(string filter)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(filter));

        var result = await _executor.ExecuteAsync(new EntityQueryRequest("Person", new QueryLimits(MaxRows: 10), "Id"));
        Assert.Equal(5, result.RowCount);
    }

    [Theory]
    [InlineData("Nickname == 'Ann'")]
    [InlineData("Missing.Contains('a')")]
    [InlineData("Shadow == 'x'")]
    public async Task ExecuteAsync_UnknownOrShadowProperty_ThrowsInvalidOperationException(string filter)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(filter));

        Assert.Contains("not found on entity 'Person'", exception.Message);
    }

    [Fact]
    public async Task ExecuteAsync_UnknownProperty_MessageListsAvailableProperties()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync("Nickname == 'Ann'"));

        Assert.Contains("Property 'Nickname' not found", exception.Message);
        Assert.Contains("Available properties: Active, Age, Id, Name, Score", exception.Message);
    }

    [Fact]
    public async Task ExecuteAsync_OrderingOnBoolean_ThrowsInvalidOperationException()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync("Active > false"));
    }

    private Task<QueryResult> RunAsync(string filter, IReadOnlyDictionary<string, object>? parameters = null) =>
        _executor.ExecuteAsync(new EntityQueryRequest(
            "Person",
            new QueryLimits(MaxRows: 10),
            orderBy: "Id",
            filter: filter,
            filterParameters: parameters));

    private static string Ids(QueryResult result) =>
        string.Join(",", result.Rows.Select(row => Convert.ToInt32(row[0])));

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private sealed class PersonContextProvider(SqliteConnection connection) : IDbContextProvider
    {
        public DbContext GetContext() => new PersonContext(connection);

        public ContextInfo GetContextInfo() =>
            new(nameof(PersonContext), "EfCoreMcp.Tests", "Microsoft.EntityFrameworkCore.Sqlite", null, false);

        public void Dispose() { }
    }

    private sealed class PersonContext(SqliteConnection connection) : DbContext
    {
        public DbSet<Person> People => Set<Person>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseSqlite(connection);

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Person>().Property<string>("Shadow");
    }

    private sealed class Person
    {
        public int Id { get; set; }

        public string? Name { get; set; }

        public int Age { get; set; }

        public bool Active { get; set; }

        public int? Score { get; set; }
    }
}
