using EfCoreMcp.Core.Abstractions;
using EfCoreMcp.Core.Domain;
using EfCoreMcp.Core.Services;
using Microsoft.EntityFrameworkCore;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace EfCoreMcp.Tests;

public class DbContextProviderTests
{
    [Fact]
    public void GetContext_HappyPath_ReturnsDbContext()
    {
        // Arrange
        var options = new ContextConnectionOptions
        {
            AssemblyPath = typeof(AnalyzerContext).Assembly.Location,
            ContextTypeName = typeof(AnalyzerContext).FullName
        };
        var provider = new DbContextProvider(options);

        // Act
        var context = provider.GetContext();

        // Assert
        Assert.IsAssignableFrom<DbContext>(context);
    }

    [Fact]
    public void GetContextInfo_HappyPath_ReturnsContextInfo()
    {
        // Arrange
        var options = new ContextConnectionOptions
        {
            AssemblyPath = typeof(AnalyzerContext).Assembly.Location,
            ContextTypeName = typeof(AnalyzerContext).FullName
        };
        var provider = new DbContextProvider(options);

        // Act
        var contextInfo = provider.GetContextInfo();

        // Assert
        Assert.NotNull(contextInfo);
        Assert.NotEmpty(contextInfo.ContextType);
    }

    [Fact]
    public void Dispose_DisposesProvider()
    {
        // Arrange
        var options = new ContextConnectionOptions
        {
            AssemblyPath = typeof(AnalyzerContext).Assembly.Location,
            ContextTypeName = typeof(AnalyzerContext).FullName
        };
        var provider = new DbContextProvider(options);

        // Act and Assert
        provider.Dispose();
        Assert.Throws<ObjectDisposedException>(() => provider.GetContext());
    }

    [Fact]
    public void GetContext_NullOptions_ThrowsArgumentNullException()
    {
        // Act and Assert
        // Null-forgiving operator: the test exercises the runtime null guard, so the compile-time nullability warning is intentional.
        Assert.Throws<ArgumentNullException>(() => new DbContextProvider(null!));
    }

    [Fact]
    public async Task Reload_AssemblyOverwrittenTwice_KeepsSingleWatcherAndRebuildsModel()
    {
        var dir = Path.Combine(Path.GetTempPath(), "efcore-mcp-reload-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var source = typeof(AnalyzerContext).Assembly.Location;
            var target = Path.Combine(dir, Path.GetFileName(source));
            File.Copy(source, target);

            var options = new ContextConnectionOptions
            {
                AssemblyPath = target,
                AssemblyRoot = dir,
                ContextTypeName = typeof(AnalyzerContext).FullName
            };
            using var provider = new DbContextProvider(options);
            var introspector = new ModelIntrospector(provider);

            var initialLocation = GetContextAssemblyLocation(provider);
            var initialModel = introspector.DescribeModel();
            var initialWatcher = GetWatcher(provider);
            Assert.NotNull(initialWatcher);

            var reloads = new SemaphoreSlim(0);
            provider.Reloaded += (_, _) => reloads.Release();

            var writeTime = DateTime.UtcNow;
            for (var i = 1; i <= 2; i++)
            {
                // Overwrite in place and move the timestamp forward so each overwrite is seen as a change.
                File.Copy(source, target, overwrite: true);
                File.SetLastWriteTimeUtc(target, writeTime.AddMinutes(i));

                Assert.True(await reloads.WaitAsync(TimeSpan.FromSeconds(15)), $"Reload {i} did not complete.");
            }

            Assert.Same(initialWatcher, GetWatcher(provider));
            Assert.NotEqual(initialLocation, GetContextAssemblyLocation(provider));

            var reloadedModel = introspector.DescribeModel();
            Assert.NotSame(initialModel, reloadedModel);
            Assert.Equal(
                initialModel.Entities.Select(e => e.Name),
                reloadedModel.Entities.Select(e => e.Name));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { /* Best effort: the test copy may still be held on some platforms. */ }
        }
    }

    private static string GetContextAssemblyLocation(DbContextProvider provider)
    {
        using var ctx = provider.GetContext();
        return ctx.GetType().Assembly.Location;
    }

    private static object? GetWatcher(DbContextProvider provider)
    {
        var cache = typeof(DbContextProvider)
            .GetField("_cache", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(provider)!;
        return cache.GetType()
            .GetField("_watcher", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(cache);
    }
}
