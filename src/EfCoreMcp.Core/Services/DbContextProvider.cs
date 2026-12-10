using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using EfCoreMcp.Core.Abstractions;
using EfCoreMcp.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EfCoreMcp.Core.Services;

/// <summary>
/// Provides access to a DbContext loaded from a specified assembly.
/// Supports automatic reload when the assembly changes on disk.
/// </summary>
public sealed class DbContextProvider : IDbContextProvider
{
    private readonly ContextConnectionOptions _options;
    private readonly ILogger<DbContextProvider> _logger;
    private readonly Lock _gate = new();
    private DbContextCache _cache;

    public DbContextProvider(
        ContextConnectionOptions options,
        ILogger<DbContextProvider>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? NullLogger<DbContextProvider>.Instance;
        _cache = new DbContextCache(_options, _logger, this);
    }

    public DbContext GetContext()
    {
        lock (_gate)
        {
            return _cache.GetOrCreate();
        }
    }

    public ContextInfo GetContextInfo()
    {
        using var ctx = GetContext();
        bool canConnect;
        try { canConnect = ctx.Database.CanConnect(); }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "CanConnect failed for context type {ContextType}",
                ctx.GetType().FullName ?? ctx.GetType().Name);
            canConnect = false;
        }

        // Get all available context types in the assembly
        var allContextTypes = GetAllContextTypeNames(ctx.GetType().Assembly);

        return new ContextInfo(
            ctx.GetType().FullName ?? ctx.GetType().Name,
            ctx.GetType().Assembly.GetName().Name ?? "",
            ctx.Database.ProviderName,
            TryGetDatabaseName(ctx),
            canConnect,
            allContextTypes);
    }

    private static IReadOnlyList<string>? GetAllContextTypeNames(Assembly assembly)
    {
        var contextTypes = assembly.GetTypes()
            .Where(t => typeof(DbContext).IsAssignableFrom(t) && !t.IsAbstract)
            .ToList();

        return contextTypes.Count > 1 ? contextTypes.Select(t => t.FullName ?? t.Name).ToList() : null;
    }

    private static string? TryGetDatabaseName(DbContext ctx)
    {
        try { return ctx.Database.GetDbConnection().Database; }
        catch { return null; }
    }

    /// <summary>
    /// Raised after the target assembly has been reloaded and the previous context has been replaced.
    /// Handlers run on the thread that performed the reload (a file-watcher thread-pool thread, or the caller of
    /// <see cref="Reload"/>) outside the provider's lock, so they may call back into the provider.
    /// Not raised when a reload attempt fails; the previous context stays in use.
    /// </summary>
    public event EventHandler? Reloaded;

    /// <summary>
    /// Reloads the assembly and creates a fresh DbContext.
    /// This should be called when the assembly file changes on disk.
    /// </summary>
    public void Reload()
    {
        lock (_gate)
        {
            _logger.LogDebug(
                "Recreating context cache for assembly {AssemblyPath}",
                Path.GetFullPath(_options.AssemblyPath));
            _cache.Dispose();
            _cache = new DbContextCache(_options, _logger, this);
        }

        OnReloaded();
    }

    private void OnReloaded() => Reloaded?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        lock (_gate)
        {
            _cache.Dispose();
        }
    }

    private sealed class DbContextCache : IDisposable
    {
        private readonly ContextConnectionOptions _options;
        private readonly ILogger<DbContextProvider> _logger;
        private readonly DbContextProvider _owner;
        private readonly List<string> _staleTempDirs = [];
        private AssemblyLoadContext? _loadContext;
        private string? _tempDir;
        private Func<DbContext>? _factory;
        private FileSystemWatcher? _watcher;
        private string _assemblyPath = string.Empty;
        private DateTime _lastAssemblyWriteTime;
        private bool _disposed;

        public DbContextCache(
            ContextConnectionOptions options,
            ILogger<DbContextProvider> logger,
            DbContextProvider owner)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _owner = owner;
            Initialize();
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }

        private void Initialize()
        {
            _assemblyPath = ResolveAssemblyPath();
            _lastAssemblyWriteTime = File.GetLastWriteTimeUtc(_assemblyPath);
            Commit(LoadTarget(_assemblyPath));
            SetupAssemblyWatcher();
        }

        private string ResolveAssemblyPath() =>
            AssemblyPathValidator.Resolve(_options.AssemblyPath, _options.AssemblyRoot);

        /// <summary>
        /// Loads the assembly into a new collectible context without touching the current state.
        /// On failure everything created here is released and the exception propagates.
        /// </summary>
        private Target LoadTarget(string assemblyPath)
        {
            // Re-validate here, not only at startup: this is the point where the assembly's code runs.
            var tempPath = CreateTempAssemblyCopy(assemblyPath);
            var tempDir = Path.GetDirectoryName(tempPath)!;
            AssemblyLoadContext? loadContext = null;
            try
            {
                loadContext = new AssemblyLoadContext("efcore-mcp-target-" + Guid.NewGuid(), isCollectible: true);
                loadContext.Resolving += (ctx, name) =>
                {
                    var candidate = Path.Combine(tempDir, name.Name + ".dll");
                    return File.Exists(candidate) ? ctx.LoadFromAssemblyPath(candidate) : null;
                };

                var assembly = loadContext.LoadFromAssemblyPath(tempPath);
                var contextType = ResolveContextType(assembly);
                var factory = FindDesignTimeFactory(assembly, contextType) ?? CreateDefaultFactory(contextType);

                _logger.LogInformation(
                    "Loaded context assembly {AssemblyPath} with context type {ContextType}",
                    assemblyPath,
                    contextType.FullName ?? contextType.Name);

                return new Target(loadContext, tempDir, factory);
            }
            catch
            {
                UnloadQuietly(loadContext);
                TryDeleteDirectory(tempDir);
                throw;
            }
        }

        private static string CreateTempAssemblyCopy(string sourcePath)
        {
            // Each copy gets its own directory: a DLL already mapped by a loaded context must never be
            // overwritten in place, and concurrent providers for the same assembly must not share a file.
            var tempDir = Path.Combine(Path.GetTempPath(), "efcore-mcp-assemblies", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            var tempPath = Path.Combine(tempDir, Path.GetFileName(sourcePath));
            try
            {
                File.Copy(sourcePath, tempPath, overwrite: true);
                return tempPath;
            }
            catch
            {
                TryDeleteDirectory(tempDir);
                throw;
            }
        }

        /// <summary>
        /// Makes the new state current. Must run under the provider's lock.
        /// </summary>
        private void Commit(Target next)
        {
            var previousContext = _loadContext;
            var previousDir = _tempDir;

            _loadContext = next.LoadContext;
            _tempDir = next.TempDir;
            _factory = next.Factory;

            UnloadQuietly(previousContext);
            if (previousDir is not null)
            {
                _staleTempDirs.Add(previousDir);
            }
            DeleteStaleTempDirs();
        }

        private void SetupAssemblyWatcher()
        {
            _watcher?.Dispose();

            var assemblyDir = Path.GetDirectoryName(_assemblyPath)!;
            var watcher = new FileSystemWatcher(assemblyDir, Path.GetFileName(_assemblyPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName
            };

            watcher.Changed += OnAssemblyFileEvent;
            watcher.Deleted += OnAssemblyFileEvent;
            watcher.Created += OnAssemblyFileEvent;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }

        private void OnAssemblyFileEvent(object sender, FileSystemEventArgs e) => HandleAssemblyChanged();

        private void HandleAssemblyChanged()
        {
            // Debounce rapid changes. Sleep before taking the lock so GetContext callers are not blocked meanwhile.
            Thread.Sleep(200);

            var reloaded = false;
            lock (_owner._gate)
            {
                if (_disposed) return;

                try
                {
                    var currentWriteTime = File.GetLastWriteTimeUtc(_assemblyPath);
                    if (currentWriteTime == _lastAssemblyWriteTime) return;

                    _lastAssemblyWriteTime = currentWriteTime;
                    reloaded = ReloadInternal();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to check assembly {AssemblyPath} for changes", _assemblyPath);
                }
            }

            if (reloaded)
            {
                _owner.OnReloaded();
            }
        }

        /// <summary>
        /// Loads the changed assembly and swaps it in only when loading succeeds.
        /// </summary>
        /// <returns><see langword="true"/> when the new context was committed; <see langword="false"/> when it failed.</returns>
        private bool ReloadInternal()
        {
            Target next;
            try
            {
                next = LoadTarget(ResolveAssemblyPath());
            }
            catch (Exception ex)
            {
                // A half-written or invalid assembly must not break the running session; keep the previous context.
                _logger.LogError(ex, "Failed to reload assembly {AssemblyPath}; keeping the previous context", _assemblyPath);
                return false;
            }

            _logger.LogDebug("Recreating context cache for assembly {AssemblyPath}", _assemblyPath);
            Commit(next);
            return true;
        }

        public DbContext GetOrCreate()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(DbContextCache));

            _logger.LogDebug(
                "Context cache hit for assembly {AssemblyPath}",
                Path.GetFullPath(_options.AssemblyPath));
            return _factory!();
        }

        private Func<DbContext> CreateDefaultFactory(Type contextType)
        {
            var ctor = contextType.GetConstructor(Type.EmptyTypes);
            if (ctor is null)
            {
                throw new InvalidOperationException(
                    $"Cannot instantiate '{contextType.FullName}': no parameterless constructor.");
            }

            var connectionString = _options.ConnectionString;
            return () =>
            {
                var context = (DbContext)ctor.Invoke(null);
                if (connectionString is { Length: > 0 })
                    context.Database.SetConnectionString(connectionString);
                return context;
            };
        }

        private Type ResolveContextType(Assembly assembly)
        {
            var contextTypes = assembly.GetTypes()
                .Where(t => typeof(DbContext).IsAssignableFrom(t) && !t.IsAbstract)
                .ToList();

            if (_options.ContextTypeName is { } name)
            {
                var match = contextTypes.FirstOrDefault(t =>
                    string.Equals(t.FullName, name, StringComparison.Ordinal) ||
                    string.Equals(t.Name, name, StringComparison.Ordinal));
                return match ?? throw new InvalidOperationException(
                    $"DbContext '{name}' not found. Available: {string.Join(", ", contextTypes.Select(t => t.Name))}");
            }

            return contextTypes.Count switch
            {
                0 => throw new InvalidOperationException("No DbContext types found in the assembly."),
                1 => contextTypes[0],
                _ => throw new InvalidOperationException(
                    $"Multiple DbContext types found ({contextTypes.Count}), specify one using --context <TypeName> or ContextTypeName in options. Available: {string.Join(", ", contextTypes.Select(t => t.FullName ?? t.Name))}")
            };
        }

        private Func<DbContext>? FindDesignTimeFactory(Assembly assembly, Type contextType)
        {
            var factoryInterface = typeof(IDesignTimeDbContextFactory<>).MakeGenericType(contextType);
            var factoryType = assembly.GetTypes()
                .FirstOrDefault(t => !t.IsAbstract && factoryInterface.IsAssignableFrom(t));
            if (factoryType is null) return null;

            var factory = Activator.CreateInstance(factoryType)!;
            var method = factoryInterface.GetMethod("CreateDbContext")!;
            return () => (DbContext)method.Invoke(factory, [Array.Empty<string>()])!;
        }

        private void UnloadQuietly(AssemblyLoadContext? context)
        {
            if (context is null) return;

            try { context.Unload(); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to unload previous assembly context");
            }
        }

        private void DeleteStaleTempDirs() => _staleTempDirs.RemoveAll(TryDeleteDirectory);

        private static bool TryDeleteDirectory(string directory)
        {
            // A directory can stay locked (Windows) until its context is collected; it is retried later.
            try
            {
                Directory.Delete(directory, recursive: true);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void OnProcessExit(object? sender, EventArgs e)
        {
            DeleteStaleTempDirs();
            if (_tempDir is not null)
            {
                TryDeleteDirectory(_tempDir);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;

            try { _watcher?.Dispose(); }
            catch { /* Best effort */ }
            _watcher = null;

            UnloadQuietly(_loadContext);
            _loadContext = null;

            if (_tempDir is not null)
            {
                _staleTempDirs.Add(_tempDir);
                _tempDir = null;
            }
            DeleteStaleTempDirs();
        }

        private sealed record Target(AssemblyLoadContext LoadContext, string TempDir, Func<DbContext> Factory);
    }
}
