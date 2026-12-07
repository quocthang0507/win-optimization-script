using WinOptimizationApp.Models;
using WinOptimizationApp.Services;

namespace WinOptimizationApp.Tests.Integration;

public sealed class Winapp2CleanupServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WinOptimizationApp.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task PreviewAsync_PreservesDatabaseWarningsWithoutDeletingAnything()
    {
        var service = new Winapp2CleanupService(new ReportService(new PathService(_root)));
        var preview = await service.PreviewAsync([new CleanerEntry { Name = "Browser", Warning = "Signs you out." }]);
        Assert.Contains("Browser: Signs you out.", preview.Warnings);
        Assert.Empty(preview.Candidates);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task PreviewAndRun_SupportWildcardDeduplicationAndExclusions()
    {
        var cache = Path.Combine(_root, "App1", "cache");
        Directory.CreateDirectory(cache);
        var removable = Path.Combine(cache, "session.tmp");
        var protectedFile = Path.Combine(cache, "protected.tmp");
        var protectedDirectory = Path.Combine(cache, "keep");
        var protectedByPath = Path.Combine(protectedDirectory, "session.tmp");
        Directory.CreateDirectory(protectedDirectory);
        await File.WriteAllBytesAsync(removable, new byte[120]);
        await File.WriteAllBytesAsync(protectedFile, new byte[80]);
        await File.WriteAllBytesAsync(protectedByPath, new byte[40]);

        var entry = new CleanerEntry { Name = "Example" };
        entry.FileKeys.Add(new FileKeyEntry { Path = Path.Combine(_root, "App*", "cache"), Extension = "*.tmp", Recurse = true });
        entry.FileKeys.Add(new FileKeyEntry { Path = cache, Extension = "session.tmp" });
        entry.ExcludeKeys.Add(ExcludeKeyEntry.Parse($"FILE|{cache}|protected.*"));
        entry.ExcludeKeys.Add(ExcludeKeyEntry.Parse($"PATH|{protectedDirectory}"));
        entry.RegKeys.Add(new RegKeyEntry { Root = "HKCU", Key = "Software\\Example" });

        var service = new Winapp2CleanupService(new ReportService(new PathService(_root)));
        var preview = await service.PreviewAsync([entry]);

        var candidate = Assert.Single(preview.Candidates);
        Assert.Equal(removable, candidate.Path);
        Assert.Equal(120, preview.TotalBytes);
        Assert.Contains(preview.Warnings, warning => warning.Contains("registry rule", StringComparison.OrdinalIgnoreCase));

        var result = await service.RunAsync(preview, 1);
        Assert.True(result.Success);
        Assert.False(File.Exists(removable));
        Assert.True(File.Exists(protectedFile));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "logs"), "maintenance-*.json"));
    }

    [Fact]
    public async Task PreviewAsync_SkipsUserProtectedPaths()
    {
        var cache = Path.Combine(_root, "App", "cache");
        Directory.CreateDirectory(cache);
        var protectedFile = Path.Combine(cache, "keep.tmp");
        await File.WriteAllBytesAsync(protectedFile, new byte[32]);
        var entry = new CleanerEntry { Name = "Protected Example" };
        entry.FileKeys.Add(new FileKeyEntry { Path = cache, Extension = "*.tmp" });
        var service = new Winapp2CleanupService(new ReportService(new PathService(_root)));

        var preview = await service.PreviewAsync([entry], [cache]);

        Assert.Empty(preview.Candidates);
        Assert.Contains(preview.Warnings, warning => warning.Contains("user-protected", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(protectedFile));
    }

    [Fact]
    public async Task PreviewAsync_CustomDatabaseBlocksArbitraryNonDisposableDirectory()
    {
        var root = Path.Combine(
            AppContext.BaseDirectory,
            "Winapp2SafetyTests",
            Guid.NewGuid().ToString("N"),
            "UserContent");
        Directory.CreateDirectory(root);
        var importantFile = Path.Combine(root, "important.txt");
        await File.WriteAllTextAsync(importantFile, "keep");
        var entry = new CleanerEntry { Name = "Untrusted custom rule" };
        entry.FileKeys.Add(new FileKeyEntry { Path = root, Extension = "*", Recurse = true });
        var service = new Winapp2CleanupService(new ReportService(new PathService(_root)));

        try
        {
            var preview = await service.PreviewAsync([entry], restrictCustomDatabase: true);

            Assert.Empty(preview.Candidates);
            Assert.Contains(preview.Warnings, warning => warning.Contains("unsafe", StringComparison.OrdinalIgnoreCase));
            Assert.True(File.Exists(importantFile));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(root)!, recursive: true);
        }
    }

    [Fact]
    public async Task PreviewAsync_CustomDatabaseAllowsRecognizedCacheDirectory()
    {
        var cache = Path.Combine(_root, "ExampleApp", "Cache");
        Directory.CreateDirectory(cache);
        var cacheFile = Path.Combine(cache, "session.tmp");
        await File.WriteAllTextAsync(cacheFile, "cache");
        var entry = new CleanerEntry { Name = "Trusted cache shape" };
        entry.FileKeys.Add(new FileKeyEntry { Path = cache, Extension = "*.tmp" });
        var service = new Winapp2CleanupService(new ReportService(new PathService(_root)));

        try
        {
            var preview = await service.PreviewAsync([entry], restrictCustomDatabase: true);

            Assert.Equal(cacheFile, Assert.Single(preview.Candidates).Path);
        }
        finally
        {
            Directory.Delete(Path.Combine(_root, "ExampleApp"), recursive: true);
        }
    }

    [Fact]
    public async Task PreviewAndRun_SupportMultiPatternsReadOnlyFilesAndRemoveSelfDirectoryPruning()
    {
        var cacheDir = Path.Combine(_root, "TestBrowser", "Cache", "Nested");
        Directory.CreateDirectory(cacheDir);
        var ldbFile = Path.Combine(cacheDir, "0001.ldb");
        var lockFile = Path.Combine(cacheDir, "LOCK");
        var keepFile = Path.Combine(cacheDir, "README.txt");

        await File.WriteAllBytesAsync(ldbFile, new byte[64]);
        await File.WriteAllBytesAsync(lockFile, new byte[32]);
        await File.WriteAllBytesAsync(keepFile, new byte[16]);
        File.SetAttributes(ldbFile, FileAttributes.ReadOnly);

        var entry = new CleanerEntry { Name = "MultiPattern Browser" };
        entry.FileKeys.Add(FileKeyEntry.Parse($"{Path.Combine(_root, "TestBrowser", "Cache")}|*.ldb;LOCK|REMOVESELF"));

        var service = new Winapp2CleanupService(new ReportService(new PathService(_root)));
        var preview = await service.PreviewAsync([entry]);

        Assert.Equal(2, preview.Candidates.Count);
        Assert.Equal(96, preview.TotalBytes);

        // Remove keepFile so REMOVESELF directory pruning can delete the now-empty tree cleanly.
        File.Delete(keepFile);

        var result = await service.RunAsync(preview, 1);
        Assert.True(result.Success);
        Assert.Equal(2, result.FilesRemoved);
        Assert.Equal(96, result.FreedBytes);
        Assert.False(File.Exists(ldbFile));
        Assert.False(File.Exists(lockFile));
        Assert.False(Directory.Exists(Path.Combine(_root, "TestBrowser", "Cache")));
    }

    [Fact]
    public async Task PreviewAndRun_SupportMultiPatternsReadOnlyAndRemoveSelfPruning()
    {
        var cacheRoot = Path.Combine(_root, "MultiApp", "Cache");
        var nestedDir = Path.Combine(cacheRoot, "Sub");
        Directory.CreateDirectory(nestedDir);

        var ldbFile = Path.Combine(nestedDir, "0001.ldb");
        var lockFile = Path.Combine(cacheRoot, "LOCK");
        var keepFile = Path.Combine(cacheRoot, "keep.dat");
        await File.WriteAllBytesAsync(ldbFile, new byte[45]);
        await File.WriteAllBytesAsync(lockFile, new byte[15]);
        await File.WriteAllBytesAsync(keepFile, new byte[90]);
        File.SetAttributes(ldbFile, FileAttributes.ReadOnly);

        var entry = new CleanerEntry { Name = "MultiPatternApp" };
        entry.FileKeys.Add(FileKeyEntry.Parse($"{cacheRoot}|*.ldb;LOCK|REMOVESELF"));

        var service = new Winapp2CleanupService(new ReportService(new PathService(_root)));
        var preview = await service.PreviewAsync([entry]);

        Assert.Equal(2, preview.Candidates.Count);
        Assert.Equal(60, preview.TotalBytes);

        var result = await service.RunAsync(preview, 1);
        Assert.True(result.Success);
        Assert.Equal(2, result.FilesRemoved);
        Assert.Equal(60, result.FreedBytes);
        Assert.False(File.Exists(ldbFile));
        Assert.False(File.Exists(lockFile));
        Assert.False(Directory.Exists(nestedDir));
        Assert.True(File.Exists(keepFile));
        Assert.True(Directory.Exists(cacheRoot));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
