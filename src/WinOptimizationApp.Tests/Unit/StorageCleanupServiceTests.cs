using WinOptimizationApp.Models;
using WinOptimizationApp.Services;

namespace WinOptimizationApp.Tests.Unit;

public sealed class StorageCleanupServiceTests
{
    [Fact]
    public void IsSafeCandidate_RejectsDriveRootAndProtectedSystemTrees()
    {
        var driveRoot = Path.GetPathRoot(Environment.SystemDirectory)!;
        var rootCandidate = new StorageCleanupCandidate(
            "root", "root", driveRoot, 0, RiskLevel.High,
            StorageCleanupMode.MoveToRecycleBin, "test", true);
        var windowsCandidate = new StorageCleanupCandidate(
            "windows", "windows", Environment.GetFolderPath(Environment.SpecialFolder.Windows), 0, RiskLevel.High,
            StorageCleanupMode.MoveToRecycleBin, "test", true);

        Assert.False(StorageCleanupService.IsSafeCandidate(rootCandidate, out _));
        Assert.False(StorageCleanupService.IsSafeCandidate(windowsCandidate, out _));
    }

    [Fact]
    public void IsSafeCandidate_AllowsOrdinaryFileOutsideProtectedTrees()
    {
        var root = Path.Combine(Path.GetTempPath(), "WinOptimizationApp.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "cleanup.tmp");
        File.WriteAllText(path, "test");
        try
        {
            var candidate = new StorageCleanupCandidate(
                "file", "cleanup.tmp", path, 4, RiskLevel.Safe,
                StorageCleanupMode.MoveToRecycleBin, "test", false);

            Assert.True(StorageCleanupService.IsSafeCandidate(candidate, out var reason), reason);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void IsSafeCandidate_RejectsCandidateContainingUserProtectedPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "WinOptimizationApp.Tests", Guid.NewGuid().ToString("N"));
        var protectedChild = Directory.CreateDirectory(Path.Combine(root, "important"));
        try
        {
            var candidate = new StorageCleanupCandidate(
                "folder", "workspace", root, 0, RiskLevel.Medium,
                StorageCleanupMode.MoveToRecycleBin, "test", true);

            Assert.False(StorageCleanupService.IsSafeCandidate(candidate, out var reason, [protectedChild.FullName]));
            Assert.Contains("user-protected", reason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CreateCandidates_IncludesTempLogDumpBackupFilesAndCacheFolders()
    {
        var result = CreateScanResult(
            largestFiles:
            [
                CreateFile("session.tmp", 10),
                CreateFile("trace.log", 20),
                CreateFile("crash.dmp", 30),
                CreateFile("backup.bak", 40),
                CreateFile("notes.txt", 100)
            ],
            rootChildren:
            [
                CreateDirectory("browser-cache", 500),
                CreateDirectory("plain-folder", 600)
            ]);

        var candidates = StorageCleanupService.CreateCandidates(result);

        Assert.Contains(candidates, item => item.Label == "session.tmp" && item.RiskLevel == RiskLevel.Safe && item.Reason == "Temporary file.");
        Assert.Contains(candidates, item => item.Label == "trace.log" && item.RiskLevel == RiskLevel.Safe && item.Reason == "Log file.");
        Assert.Contains(candidates, item => item.Label == "crash.dmp" && item.RiskLevel == RiskLevel.Medium && item.Reason == "Crash dump.");
        Assert.Contains(candidates, item => item.Label == "backup.bak" && item.RiskLevel == RiskLevel.Medium && item.Reason == "Backup-like file.");
        Assert.Contains(candidates, item => item.Label == "browser-cache" && item.IsDirectory && item.RiskLevel == RiskLevel.Medium);
        Assert.DoesNotContain(candidates, item => item.Label == "notes.txt");
        Assert.DoesNotContain(candidates, item => item.Label == "plain-folder");
    }

    [Fact]
    public void CreateCandidates_TreatsFileExtensionsCaseInsensitively()
    {
        var result = CreateScanResult(
            largestFiles:
            [
                CreateFile("UPPER.LOG", 64, extension: ".LOG"),
                CreateFile("UPPER.TMP", 32, extension: ".TMP")
            ],
            rootChildren: []);

        var candidates = StorageCleanupService.CreateCandidates(result);

        Assert.Contains(candidates, item => item.Label == "UPPER.LOG" && item.RiskLevel == RiskLevel.Safe && item.Reason == "Log file.");
        Assert.Contains(candidates, item => item.Label == "UPPER.TMP" && item.RiskLevel == RiskLevel.Safe && item.Reason == "Temporary file.");
    }

    [Fact]
    public void CreateCandidates_DoesNotSuggestInstallersOrArchivesOutsideDownloads()
    {
        var result = CreateScanResult(
            largestFiles:
            [
                CreateFile("setup.exe", 100),
                CreateFile("archive.zip", 120),
                CreateFile("bundle.msi", 140)
            ],
            rootChildren: []);

        var candidates = StorageCleanupService.CreateCandidates(result);

        Assert.Empty(candidates);
    }

    [Fact]
    public void CreateCandidates_DoesNotTreatDownloadsSiblingFolderAsDownloads()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var path = Path.Combine(userProfile, "DownloadsBackup", "archive.zip");
        var result = CreateScanResult(
            largestFiles:
            [
                CreateFile("archive.zip", 120, fullPath: path)
            ],
            rootChildren: []);

        var candidates = StorageCleanupService.CreateCandidates(result);

        Assert.Empty(candidates);
    }

    [Fact]
    public void CreateCandidates_OrdersAndLimitsFileAndFolderCandidates()
    {
        var files = Enumerable.Range(0, 40)
            .Select(index => CreateFile($"trace-{index:00}.log", index + 1))
            .ToList();
        var folders = Enumerable.Range(0, 20)
            .Select(index => CreateDirectory($"cache-{index:00}", index + 1))
            .ToList();
        var result = CreateScanResult(files, folders);

        var candidates = StorageCleanupService.CreateCandidates(result);

        var fileCandidates = candidates.Where(item => !item.IsDirectory).ToList();
        var folderCandidates = candidates.Where(item => item.IsDirectory).ToList();
        Assert.Equal(30, fileCandidates.Count);
        Assert.Equal(12, folderCandidates.Count);
        Assert.Equal("trace-39.log", fileCandidates[0].Label);
        Assert.Equal("cache-19", folderCandidates[0].Label);
    }

    [Fact]
    public async Task CleanupAsync_ReportsActualFileSizeRatherThanStaleEstimate()
    {
        var root = Path.Combine(Path.GetTempPath(), "WinOptimizationApp.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var filePath = Path.Combine(root, "grown.tmp");
        await File.WriteAllBytesAsync(filePath, new byte[256]);
        var service = new StorageCleanupService(new ReportService(new PathService(root)));

        try
        {
            var candidate = new StorageCleanupCandidate(
                "file:grown",
                "grown.tmp",
                filePath,
                EstimatedBytes: 10, // Stale estimate
                RiskLevel.Safe,
                StorageCleanupMode.PermanentDelete,
                "Temporary file.",
                false);

            var result = await service.CleanupAsync([candidate]);
            Assert.True(result.Success);
            Assert.Equal(256, result.FreedBytes);
            Assert.Equal(1, result.FilesRemoved);
            Assert.False(File.Exists(filePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CreateCandidates_ClassifiesDevAndAiFoldersWithAccurateRiskAndRecycleBinMode()
    {
        var dirs = new[]
        {
            new DiskItem { Name = "avd", FullPath = @"C:\Users\dev\.android\avd", IsDirectory = true, Size = 6_000_000_000 },
            new DiskItem { Name = "models", FullPath = @"C:\Users\dev\.ollama\models", IsDirectory = true, Size = 2_000_000_000 },
            new DiskItem { Name = "models", FullPath = @"C:\Users\dev\.lmstudio\models", IsDirectory = true, Size = 1_500_000_000 },
            new DiskItem { Name = "official_models", FullPath = @"C:\Users\dev\.paddlex\official_models", IsDirectory = true, Size = 1_400_000_000 },
            new DiskItem { Name = "repository", FullPath = @"C:\Users\dev\.m2\repository", IsDirectory = true, Size = 200_000_000 },
            new DiskItem { Name = "caches", FullPath = @"C:\Users\dev\.gradle\caches", IsDirectory = true, Size = 300_000_000 },
            new DiskItem { Name = "extensions", FullPath = @"C:\Users\dev\.vscode\extensions", IsDirectory = true, Size = 3_000_000_000 }
        };

        var result = CreateScanResult([], dirs);
        var candidates = StorageCleanupService.CreateCandidates(result);

        Assert.Contains(candidates, c => c.SourcePath == @"C:\Users\dev\.android\avd" && c.RiskLevel == RiskLevel.High && c.CleanupMode == StorageCleanupMode.MoveToRecycleBin);
        Assert.Contains(candidates, c => c.SourcePath == @"C:\Users\dev\.ollama\models" && c.RiskLevel == RiskLevel.High);
        Assert.Contains(candidates, c => c.SourcePath == @"C:\Users\dev\.lmstudio\models" && c.RiskLevel == RiskLevel.High);
        Assert.Contains(candidates, c => c.SourcePath == @"C:\Users\dev\.paddlex\official_models" && c.RiskLevel == RiskLevel.Medium);
        Assert.Contains(candidates, c => c.SourcePath == @"C:\Users\dev\.m2\repository" && c.RiskLevel == RiskLevel.Medium);
        Assert.Contains(candidates, c => c.SourcePath == @"C:\Users\dev\.gradle\caches" && c.RiskLevel == RiskLevel.Medium);
        Assert.Contains(candidates, c => c.SourcePath == @"C:\Users\dev\.vscode\extensions" && c.RiskLevel == RiskLevel.High);
    }

    private static DiskScanResult CreateScanResult(IReadOnlyList<DiskItem> largestFiles, IReadOnlyList<DiskItem> rootChildren)
    {
        var root = CreateDirectory("root", rootChildren.Sum(item => item.Size));
        foreach (var child in rootChildren)
        {
            root.Children.Add(child);
        }

        return new DiskScanResult(
            root,
            DateTimeOffset.Now,
            DateTimeOffset.Now,
            root.Size + largestFiles.Sum(item => item.Size),
            largestFiles.Count,
            rootChildren.Count,
            0,
            [],
            largestFiles,
            [],
            false);
    }

    private static DiskItem CreateFile(string name, long size, string? extension = null, string? fullPath = null)
    {
        return new DiskItem
        {
            Name = name,
            FullPath = fullPath ?? Path.Combine("C:\\scan-root", name),
            IsDirectory = false,
            Size = size,
            AllocatedSize = size,
            FileCount = 1,
            Extension = extension ?? Path.GetExtension(name),
            LastModified = DateTimeOffset.Now,
            ScanStatus = "Scanned"
        };
    }

    private static DiskItem CreateDirectory(string name, long size)
    {
        return new DiskItem
        {
            Name = name,
            FullPath = Path.Combine("C:\\scan-root", name),
            IsDirectory = true,
            Size = size,
            AllocatedSize = size,
            FileCount = 1,
            FolderCount = 0,
            LastModified = DateTimeOffset.Now,
            ScanStatus = "Scanned"
        };
    }
}
