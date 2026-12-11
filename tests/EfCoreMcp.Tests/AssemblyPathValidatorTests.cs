using System;
using System.IO;
using EfCoreMcp.Core.Services;
using Xunit;

namespace EfCoreMcp.Tests;

/// <summary>
/// Covers <see cref="AssemblyPathValidator"/>. Each test runs in its own temporary directory, removed on dispose.
/// </summary>
public sealed class AssemblyPathValidatorTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(), "efcore-mcp-assembly-validator-" + Guid.NewGuid().ToString("N"));

    private readonly string _root;

    public AssemblyPathValidatorTests()
    {
        _root = Path.Combine(_tempDirectory, "root");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void Resolve_DotDotWithForwardSlash_Throws()
    {
        var path = _root + "/../app.dll";

        var exception = Assert.Throws<ArgumentException>(() => AssemblyPathValidator.Resolve(path));

        Assert.Contains("..", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_DotDotWithBackslash_Throws()
    {
        var path = _root + "\\..\\app.dll";

        Assert.Throws<ArgumentException>(() => AssemblyPathValidator.Resolve(path));
    }

    [Theory]
    [InlineData("app.txt")]
    [InlineData("app.so")]
    [InlineData("app")]
    [InlineData("app.dll.txt")]
    public void Resolve_ExtensionOtherThanDllOrExe_Throws(string fileName)
    {
        var path = Path.Combine(_root, fileName);

        Assert.Throws<ArgumentException>(() => AssemblyPathValidator.Resolve(path));
    }

    [Theory]
    [InlineData("app.dll")]
    [InlineData("app.exe")]
    [InlineData("APP.DLL")]
    [InlineData("App.Dll")]
    public void Resolve_DllOrExeExtensionAnyCase_ReturnsFullPath(string fileName)
    {
        var path = Path.Combine(_root, fileName);

        var resolved = AssemblyPathValidator.Resolve(path, _root);

        Assert.Equal(Path.GetFullPath(path), resolved);
    }

    [Fact]
    public void Resolve_PathInsideRoot_ReturnsFullPath()
    {
        var nested = Path.Combine(_root, "bin", "Debug");
        Directory.CreateDirectory(nested);
        var path = Path.Combine(nested, "app.dll");
        File.WriteAllText(path, string.Empty);

        var resolved = AssemblyPathValidator.Resolve(path, _root);

        Assert.Equal(Path.GetFullPath(path), resolved);
    }

    [Fact]
    public void Resolve_SiblingDirectorySharingRootPrefix_Throws()
    {
        var root = Path.Combine(_tempDirectory, "a");
        var sibling = Path.Combine(_tempDirectory, "ab");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(sibling);
        var path = Path.Combine(sibling, "x.dll");
        File.WriteAllText(path, string.Empty);

        Assert.Throws<ArgumentException>(() => AssemblyPathValidator.Resolve(path, root));
    }

    [Fact]
    public void Resolve_SymlinkInsideRootPointingOutside_Throws()
    {
        var outside = Path.Combine(_tempDirectory, "outside");
        Directory.CreateDirectory(outside);
        var target = Path.Combine(outside, "secret.dll");
        File.WriteAllText(target, string.Empty);
        var link = Path.Combine(_root, "link.dll");
        if (!TryCreateSymbolicLink(link, target))
        {
            // Creating symlinks on Windows needs Developer Mode or elevation; there is nothing to verify without one.
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            Assert.Fail($"Could not create symbolic link '{link}' -> '{target}'.");
        }

        Assert.Throws<ArgumentException>(() => AssemblyPathValidator.Resolve(link, _root));
    }

    [Fact]
    public void ResolveRoot_RootWithTrailingSeparator_ReturnsPathWithoutSeparator()
    {
        var withSeparator = _root + Path.DirectorySeparatorChar;

        var resolvedRoot = AssemblyPathValidator.ResolveRoot(withSeparator);

        Assert.Equal(Path.GetFullPath(_root), resolvedRoot);
    }

    [Fact]
    public void Resolve_RootWithTrailingSeparator_AcceptsPathInsideRoot()
    {
        var path = Path.Combine(_root, "app.dll");
        File.WriteAllText(path, string.Empty);
        var withSeparator = _root + Path.DirectorySeparatorChar;

        var resolved = AssemblyPathValidator.Resolve(path, withSeparator);

        Assert.Equal(Path.GetFullPath(path), resolved);
    }

    [Fact]
    public void ResolveRoot_NonExistentDirectory_Throws()
    {
        var missing = Path.Combine(_tempDirectory, "missing");

        Assert.Throws<ArgumentException>(() => AssemblyPathValidator.ResolveRoot(missing));
    }

    [Fact]
    public void Resolve_NullAllowedRoot_ReturnsFullPathWithoutRootCheck()
    {
        var path = Path.Combine(_tempDirectory, "elsewhere", "missing", "app.dll");

        var resolved = AssemblyPathValidator.Resolve(path, allowedRoot: null);

        Assert.Equal(Path.GetFullPath(path), resolved);
    }

    private static bool TryCreateSymbolicLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
