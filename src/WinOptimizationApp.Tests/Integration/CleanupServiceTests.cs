using System;
using System.IO;
using Xunit;
using WinOptimizationApp.Services;
using WinOptimizationApp.Models;

namespace WinOptimizationApp.Tests.Integration;

public class CleanupServiceTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly CleanupService _service;

    public CleanupServiceTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "WinOptCleanupTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
        _service = new CleanupService(new CommandRunner());
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, true);
        }
    }

    [Fact]
    public void PreviewTarget_ReturnsCorrectMetrics_ForValidDirectory()
    {
        // Arrange
        var file1 = Path.Combine(_tempDirectory, "test1.txt");
        var file2 = Path.Combine(_tempDirectory, "test2.log");
        File.WriteAllText(file1, "Hello World"); // 11 bytes
        File.WriteAllText(file2, "Another File"); // 12 bytes

        // Act
        var result = CleanupService.PreviewTarget("TestTarget", _tempDirectory);

        // Assert
        Assert.Equal("TestTarget", result.Name);
        Assert.Equal(_tempDirectory, result.Path);
        Assert.True(result.Exists);
        Assert.Equal(2, result.FileCount);
        Assert.Equal(23, result.Bytes);
        Assert.Equal("Ready", result.Status);
    }

    [Fact]
    public void DeleteContents_PreservesRecentAndLockedFiles_ReportsActualBytes()
    {
        var old = Path.Combine(_tempDirectory, "old.tmp");
        var recent = Path.Combine(_tempDirectory, "recent.tmp");
        var locked = Path.Combine(_tempDirectory, "locked.tmp");
        foreach (var path in new[] { old, recent, locked }) File.WriteAllText(path, "sample");
        foreach (var path in new[] { old, locked })
        {
            File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-10));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-10));
        }
        using var heldFile = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var errors = new List<string>();
        var target = new CleanupService.CleanupTargetDefinition("fixture", _tempDirectory, "*", TimeSpan.FromDays(7));
        var result = CleanupService.DeleteContents(target, errors, default);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(locked));
        Assert.Equal(1, result.Removed);
        Assert.Equal(2, result.Skipped);
        Assert.Equal(6, result.RemovedBytes);
    }

    [Fact]
    public void DeleteContents_RechecksAgeAfterPreview()
    {
        var path = Path.Combine(_tempDirectory, "changed.tmp");
        File.WriteAllText(path, "sample");
        File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-10));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-10));
        var target = new CleanupService.CleanupTargetDefinition("fixture", _tempDirectory, "*", TimeSpan.FromDays(7));
        Assert.Equal(1, CleanupService.PreviewTarget(target, default).FileCount);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        var result = CleanupService.DeleteContents(target, [], default);
        Assert.True(File.Exists(path));
        Assert.Equal(0, result.Removed);
        Assert.Equal(1, result.Skipped);
    }

    [Fact]
    public void DefaultTempTargets_RequireTwentyFourHours_AndDumpsRequireFourteenDays()
    {
        Assert.All(CleanupService.GetTargets("cleanup.temp"), target => Assert.Equal(TimeSpan.FromHours(24), target.MinimumAge));
        Assert.All(CleanupService.GetTargets("cleanup.crashdumps"), target =>
        {
            Assert.Equal(TimeSpan.FromDays(14), target.MinimumAge);
            Assert.Equal("*.dmp", target.Pattern);
        });
    }

    [Fact]
    public void PreviewTarget_ReturnsExistsFalse_ForMissingDirectory()
    {
        // Arrange
        var missingPath = Path.Combine(_tempDirectory, "DoesNotExist");

        // Act
        var result = CleanupService.PreviewTarget("MissingTarget", missingPath);

        // Assert
        Assert.False(result.Exists);
        Assert.Equal(0, result.FileCount);
        Assert.Equal(0, result.Bytes);
    }

    [Fact]
    public async Task RecycleBinPreviewAndRun_ReportRealItemCountAndBytes()
    {
        var catalog = new MaintenanceCatalog();
        var task = catalog.GetById("cleanup.recyclebin");
        var isEmptied = false;
        _service.RecycleBinQueryOverride = () => isEmptied
            ? new CleanupService.RecycleBinInfo(0, 0)
            : new CleanupService.RecycleBinInfo(4096, 3);
        _service.RecycleBinEmptyOverride = () =>
        {
            isEmptied = true;
            return true;
        };

        var preview = await _service.PreviewAsync(task);
        Assert.Equal(4096, preview.EstimatedBytes);
        Assert.Equal(3, preview.EstimatedFileCount);

        var runResult = await _service.RunAsync(task);
        Assert.True(runResult.Success);
        Assert.Equal(4096, runResult.FreedBytes);
        Assert.Equal(3, runResult.FilesRemoved);
        Assert.Equal(0, runResult.FilesSkipped);
    }

    [Fact]
    public void RecentFilesTargets_AvoidRecursiveDoubleCounting_AndPreviewExcludesPinnedJumpLists()
    {
        var targets = CleanupService.GetTargets("privacy.recentFiles").ToList();
        Assert.Contains(targets, t => t.Name == "Recent documents" && !t.Recurse);
        Assert.Contains(targets, t => t.Name == "Automatic jump lists" && t.Recurse);
        Assert.Contains(targets, t => t.Name == "Custom jump lists" && t.Recurse);

        var subDir = Path.Combine(_tempDirectory, "AutomaticDestinations");
        Directory.CreateDirectory(subDir);
        var pinned = Path.Combine(subDir, "f01b4d95cf55d32a.automaticdestinations-ms");
        var removable = Path.Combine(subDir, "other.automaticdestinations-ms");
        File.WriteAllBytes(pinned, new byte[512]);
        File.WriteAllBytes(removable, new byte[128]);

        var subTarget = new CleanupService.CleanupTargetDefinition("Automatic jump lists", subDir, "*", null, Recurse: true);
        var preview = CleanupService.PreviewTarget(subTarget, CancellationToken.None);
        Assert.Equal(1, preview.FileCount);
        Assert.Equal(128, preview.Bytes);
    }

    [Fact]
    public async Task BrowserTargets_SkipOnlyRunningBrowser_AndIncludeLocalAppDataFirefoxAndGpuCaches()
    {
        var browserTargets = CleanupService.GetTargets("cleanup.browser").ToList();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var firefoxTarget in browserTargets.Where(t => t.BrowserProcessName == "firefox"))
        {
            Assert.StartsWith(Path.Combine(localAppData, "Mozilla", "Firefox", "Profiles"), firefoxTarget.Path, StringComparison.OrdinalIgnoreCase);
        }

        var shaderTargets = CleanupService.GetTargets("cleanup.shaders").ToList();
        Assert.Contains(shaderTargets, t => t.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(shaderTargets, t => t.Name.Contains("AMD", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(shaderTargets, t => t.Name.Contains("Intel", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(CleanupService.GetTargets("cleanup.thumbnails"));
        Assert.NotEmpty(CleanupService.GetTargets("cleanup.windowslogs"));

        _service.ProcessRunningOverride = proc => proc.Equals("msedge", StringComparison.OrdinalIgnoreCase);
        var preview = await _service.PreviewAsync(new MaintenanceCatalog().GetById("cleanup.browser"));
        var edgeTargets = preview.Targets.Where(t => t.Name.StartsWith("Edge ", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.All(edgeTargets, t => Assert.Contains("msedge.exe is running", t.Status, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DeleteContents_RemovesReadOnlyFiles_PrunesEmptyDirectories_AndSkipsLockedWithoutErrors()
    {
        var subDir = Path.Combine(_tempDirectory, "old-sub");
        Directory.CreateDirectory(subDir);
        var readOnlyOld = Path.Combine(subDir, "readonly.tmp");
        var lockedOld = Path.Combine(_tempDirectory, "locked.tmp");

        File.WriteAllBytes(readOnlyOld, new byte[64]);
        File.SetAttributes(readOnlyOld, FileAttributes.ReadOnly);
        File.SetCreationTimeUtc(readOnlyOld, DateTime.UtcNow.AddDays(-5));
        File.SetLastWriteTimeUtc(readOnlyOld, DateTime.UtcNow.AddDays(-5));

        File.WriteAllBytes(lockedOld, new byte[32]);
        File.SetCreationTimeUtc(lockedOld, DateTime.UtcNow.AddDays(-5));
        File.SetLastWriteTimeUtc(lockedOld, DateTime.UtcNow.AddDays(-5));

        using var heldLock = new FileStream(lockedOld, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var errors = new List<string>();
        var target = new CleanupService.CleanupTargetDefinition("fixture", _tempDirectory, "*", TimeSpan.FromHours(24), Recurse: true);

        var result = CleanupService.DeleteContents(target, errors, CancellationToken.None);

        Assert.False(File.Exists(readOnlyOld));
        Assert.False(Directory.Exists(subDir));
        Assert.True(File.Exists(lockedOld));
        Assert.Equal(1, result.Removed);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(64, result.RemovedBytes);
        Assert.Empty(errors);
    }

    [Fact]
    public void ToolJunkAiCachesAndDevTargets_StayStrictlyScopedWithoutRiskingPersonalOrModelData()
    {
        var toolJunk = CleanupService.GetTargets("cleanup.tooljunk").ToList();
        var aiCaches = CleanupService.GetTargets("cleanup.aicaches").ToList();
        var devTargets = CleanupService.GetTargets("cleanup.dev").ToList();

        Assert.Contains(toolJunk, t => t.Path.EndsWith(@"\.android\build-cache", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(toolJunk, t => t.Path.EndsWith(@"\.android\cache", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(toolJunk, t => t.Path.EndsWith(@"\.lmstudio\logs", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(toolJunk, t => t.Path.EndsWith(@"\.paddlex\temp", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(toolJunk, t => t.Path.EndsWith(@"\.claude\debug", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(toolJunk, t => t.Path.EndsWith(@"\.codex\log", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(toolJunk, t => t.Path.EndsWith(@"\.cache\pip", StringComparison.OrdinalIgnoreCase));

        Assert.DoesNotContain(toolJunk, t => t.Path.EndsWith(@"\.android\avd", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(toolJunk, t => t.Path.Contains("debug.keystore", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(toolJunk, t => t.Path.Contains(".ollama", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(toolJunk, t => t.Path.Contains(".gemini", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(toolJunk, t => t.Path.EndsWith(@"\Pictures", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(toolJunk, t => t.Path.Contains("PyCharmMiscProject", StringComparison.OrdinalIgnoreCase));

        Assert.Contains(aiCaches, t => t.Path.EndsWith(@"\.cache\huggingface", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(aiCaches, t => t.Path.EndsWith(@"\.cache\ms-playwright", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(aiCaches, t => t.Path.EndsWith(@"\.cache\torch", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(aiCaches, t => t.Path.EndsWith(@"\.paddlex\official_models", StringComparison.OrdinalIgnoreCase));

        // Ensure zero overlap between tooljunk and aicaches
        var toolPaths = toolJunk.Select(t => t.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(aiCaches, t => toolPaths.Contains(t.Path));

        Assert.Contains(devTargets, t => t.Path.EndsWith(@"\.m2\repository", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(devTargets, t => t.Path.EndsWith(@"\.gradle\caches", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ObsoleteExtensionTargets_RejectTraversal_AndRemoveObsoleteDirectoriesSafely()
    {
        var extRoot = Directory.CreateDirectory(Path.Combine(_tempDirectory, "extensions"));
        var oldExt = Directory.CreateDirectory(Path.Combine(extRoot.FullName, "ms-python.python-2025.0.0"));
        var activeExt = Directory.CreateDirectory(Path.Combine(extRoot.FullName, "ms-python.python-2026.1.0"));
        File.WriteAllBytes(Path.Combine(oldExt.FullName, "extension.js"), new byte[120]);
        File.WriteAllBytes(Path.Combine(activeExt.FullName, "extension.js"), new byte[120]);

        var manifest = """
            {
              "ms-python.python-2025.0.0": true,
              "ms-python.python-2026.1.0": false,
              "../escape": true,
              "..\\evil": true,
              "C:\\Windows": true
            }
            """;
        File.WriteAllText(Path.Combine(extRoot.FullName, ".obsolete"), manifest);

        var targets = CleanupService.GetObsoleteExtensionTargets("VS Code obsolete extension", extRoot.FullName, "Code").ToList();
        var single = Assert.Single(targets);
        Assert.Equal(oldExt.FullName, single.Path);
        Assert.True(single.RemoveTargetDirectory);
        Assert.Equal("Code", single.BlockingProcessName);

        var errors = new List<string>();
        var result = CleanupService.DeleteContents(single, errors, CancellationToken.None);
        Assert.Equal(1, result.Removed);
        Assert.Equal(120, result.RemovedBytes);
        Assert.Empty(errors);
        Assert.False(Directory.Exists(oldExt.FullName));
        Assert.True(Directory.Exists(activeExt.FullName));
    }
}
