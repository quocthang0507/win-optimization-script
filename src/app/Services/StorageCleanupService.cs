using Microsoft.VisualBasic.FileIO;
using WinOptimizationApp.Models;

namespace WinOptimizationApp.Services;

public sealed class StorageCleanupService(ReportService reports)
{
    private readonly ReportService _reports = reports;

    public static IReadOnlyList<StorageCleanupCandidate> CreateCandidates(DiskScanResult result)
    {
        var candidates = new List<StorageCleanupCandidate>();

        foreach (var file in result.LargestFiles
                     .Where(IsLikelyCleanupCandidate)
                     .OrderByDescending(file => file.Size)
                     .Take(30))
        {
            candidates.Add(new StorageCleanupCandidate(
                $"file:{file.FullPath}",
                file.Name,
                file.FullPath,
                file.Size,
                GetRisk(file),
                StorageCleanupMode.MoveToRecycleBin,
                GetReason(file),
                false));
        }

        var seenFolderPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in result.Root.Children
                     .Where(child => child.IsDirectory && IsLikelyCacheFolder(child))
                     .OrderByDescending(child => child.Size)
                     .Take(12))
        {
            if (seenFolderPaths.Add(folder.FullPath))
            {
                candidates.Add(new StorageCleanupCandidate(
                    $"folder:{folder.FullPath}",
                    folder.Name,
                    folder.FullPath,
                    folder.Size,
                    RiskLevel.Medium,
                    StorageCleanupMode.MoveToRecycleBin,
                    GetCacheFolderReason(folder),
                    true));
            }
        }

        foreach (var (folder, risk, reason) in CollectDevAndAiFolderCandidates(result, seenFolderPaths).Take(12))
        {
            candidates.Add(new StorageCleanupCandidate(
                $"folder:{folder.FullPath}",
                folder.Name,
                folder.FullPath,
                folder.Size,
                risk,
                StorageCleanupMode.MoveToRecycleBin,
                reason,
                true));
        }

        return candidates;
    }

    public async Task<TaskRunResult> CleanupAsync(
        IReadOnlyList<StorageCleanupCandidate> candidates,
        IReadOnlyList<string>? protectedPaths = null,
        CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.Now;
        var messages = new List<string>();
        var errors = new List<string>();
        long freedBytes = 0;
        var removed = 0;
        var skipped = 0;

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!File.Exists(candidate.SourcePath) && !Directory.Exists(candidate.SourcePath))
            {
                skipped++;
                messages.Add($"Skipped missing item: {candidate.SourcePath}");
                continue;
            }

            if (!IsSafeCandidate(candidate, out var safetyReason, protectedPaths))
            {
                skipped++;
                errors.Add($"Blocked unsafe cleanup target: {candidate.SourcePath}. {safetyReason}");
                continue;
            }

            try
            {
                var actualBytes = !candidate.IsDirectory
                    ? new FileInfo(candidate.SourcePath).Length
                    : candidate.EstimatedBytes;

                if (candidate.CleanupMode == StorageCleanupMode.MoveToRecycleBin)
                {
                    MoveToRecycleBin(candidate);
                }
                else
                {
                    DeletePermanently(candidate);
                }

                freedBytes += actualBytes;
                removed++;
                messages.Add($"{candidate.Label}: {Formatters.FormatBytes(actualBytes)}");
            }
            catch (Exception ex)
            {
                skipped++;
                errors.Add($"{candidate.SourcePath}: {ex.Message}");
            }
        }

        var result = new TaskRunResult(
            "storage.cleanup",
            "Storage Analyzer Cleanup",
            started,
            DateTimeOffset.Now,
            errors.Count == 0,
            freedBytes,
            removed,
            skipped,
            messages,
            errors);

        await _reports.SaveAsync(result, cancellationToken);
        return result;
    }

    public static bool IsSafeCandidate(
        StorageCleanupCandidate candidate,
        out string reason,
        IReadOnlyList<string>? protectedPaths = null)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate.SourcePath))
        {
            reason = "The target path is empty.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidate.SourcePath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            reason = "The target path is invalid.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(fullPath) || fullPath.Equals(Path.GetPathRoot(fullPath)?.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
        {
            reason = "Drive roots cannot be cleaned.";
            return false;
        }

        var protectedTrees = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        }.Where(path => !string.IsNullOrWhiteSpace(path));

        if (protectedTrees.Any(root => PathSafetyService.IsPathWithinOrEqual(fullPath, root)))
        {
            reason = "Windows, Program Files, and ProgramData are protected from manual cleanup.";
            return false;
        }

        if (ProtectedPathService.IntersectsProtectedTree(fullPath, protectedPaths))
        {
            reason = "The target intersects a user-protected path.";
            return false;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var usersRoot = Path.GetDirectoryName(userProfile);
        if (fullPath.Equals(userProfile.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(usersRoot) && fullPath.Equals(usersRoot.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)))
        {
            reason = "User profile roots cannot be cleaned.";
            return false;
        }

        if (candidate.IsDirectory != Directory.Exists(fullPath) || (!candidate.IsDirectory && !File.Exists(fullPath)))
        {
            reason = "The target type changed after the scan.";
            return false;
        }

        if (ContainsReparsePoint(fullPath))
        {
            reason = "Linked or cloud-backed paths require manual review in File Explorer.";
            return false;
        }

        return true;
    }

    private static bool ContainsReparsePoint(string path)
    {
        FileSystemInfo? current = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        while (current is not null && current.Exists)
        {
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            current = current switch
            {
                DirectoryInfo directory => directory.Parent,
                FileInfo file => file.Directory,
                _ => null
            };
        }

        return false;
    }

    private static void MoveToRecycleBin(StorageCleanupCandidate candidate)
    {
        if (candidate.IsDirectory)
        {
            FileSystem.DeleteDirectory(
                candidate.SourcePath,
                UIOption.OnlyErrorDialogs,
                RecycleOption.SendToRecycleBin,
                UICancelOption.ThrowException);
            return;
        }

        FileSystem.DeleteFile(
            candidate.SourcePath,
            UIOption.OnlyErrorDialogs,
            RecycleOption.SendToRecycleBin,
            UICancelOption.ThrowException);
    }

    private static void DeletePermanently(StorageCleanupCandidate candidate)
    {
        if (candidate.IsDirectory)
        {
            Directory.Delete(candidate.SourcePath, true);
        }
        else
        {
            File.Delete(candidate.SourcePath);
        }
    }

    private static bool IsLikelyCleanupCandidate(DiskItem item)
    {
        var extension = item.Extension.ToLowerInvariant();
        return extension is ".tmp" or ".log" or ".dmp" or ".bak" || (extension is ".iso" or ".zip" or ".7z" or ".rar" or ".msi" or ".exe" && IsInDownloads(item.FullPath));
    }

    private static bool IsLikelyCacheFolder(DiskItem item)
    {
        var name = item.Name.ToLowerInvariant();
        return name.Contains("cache", StringComparison.Ordinal) ||
               name.Contains("temp", StringComparison.Ordinal);
    }

    private static string GetCacheFolderReason(DiskItem item)
    {
        return item.Name.Equals(".cache", StringComparison.OrdinalIgnoreCase)
            ? "Developer & AI shared cache folder."
            : "Large cache/temp-like folder.";
    }

    internal static bool TryClassifyDevOrAiFolder(DiskItem folder, out RiskLevel risk, out string reason)
    {
        risk = RiskLevel.Medium;
        reason = string.Empty;
        if (!folder.IsDirectory || string.IsNullOrWhiteSpace(folder.FullPath))
        {
            return false;
        }

        var normalized = folder.FullPath
            .Replace('/', '\\')
            .TrimEnd('\\');

        (string Suffix, RiskLevel Risk, string Reason)[] rules =
        [
            (@"\.android\avd", RiskLevel.High, "Android Virtual Device (AVD) emulator images — review before moving to Recycle Bin."),
            (@"\.ollama\models", RiskLevel.High, "Ollama local LLM models — review unused models before removing."),
            (@"\.lmstudio\models", RiskLevel.High, "LM Studio local GGUF models — review unused models before removing."),
            (@"\.paddlex\official_models", RiskLevel.Medium, "PaddleX pretrained OCR/CV models (re-downloadable)."),
            (@"\.m2\repository", RiskLevel.Medium, "Maven local package cache (re-downloadable)."),
            (@"\.gradle\caches", RiskLevel.Medium, "Gradle build cache (re-downloadable)."),
            (@"\.vscode\extensions", RiskLevel.High, "VS Code installed extensions — review before removing.")
        ];

        foreach (var (suffix, ruleRisk, ruleReason) in rules)
        {
            if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                risk = ruleRisk;
                reason = ruleReason;
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<(DiskItem Folder, RiskLevel Risk, string Reason)> CollectDevAndAiFolderCandidates(
        DiskScanResult result,
        HashSet<string> seenFolderPaths)
    {
        var candidates = new List<(DiskItem Folder, RiskLevel Risk, string Reason)>();

        void VisitDirectory(DiskItem dir)
        {
            if (!dir.IsDirectory)
            {
                return;
            }

            if (TryClassifyDevOrAiFolder(dir, out var risk, out var reason) &&
                seenFolderPaths.Add(dir.FullPath))
            {
                candidates.Add((dir, risk, reason));
            }

            foreach (var child in dir.Children)
            {
                if (child.IsDirectory)
                {
                    VisitDirectory(child);
                }
            }
        }

        foreach (var child in result.Root.Children)
        {
            VisitDirectory(child);
        }

        foreach (var item in result.IndexedItems)
        {
            if (item.IsDirectory &&
                TryClassifyDevOrAiFolder(item, out var risk, out var reason) &&
                seenFolderPaths.Add(item.FullPath))
            {
                candidates.Add((item, risk, reason));
            }
        }

        return candidates.OrderByDescending(c => c.Folder.Size);
    }

    private static RiskLevel GetRisk(DiskItem item)
    {
        var extension = item.Extension.ToLowerInvariant();
        return IsInDownloads(item.FullPath) ? RiskLevel.Medium : extension is ".tmp" or ".log" ? RiskLevel.Safe : RiskLevel.Medium;
    }

    private static string GetReason(DiskItem item)
    {
        var extension = item.Extension.ToLowerInvariant();
        return IsInDownloads(item.FullPath)
            ? "Large installer/archive in Downloads."
            : extension switch
            {
                ".tmp" => "Temporary file.",
                ".log" => "Log file.",
                ".dmp" => "Crash dump.",
                ".bak" => "Backup-like file.",
                _ => "Large cleanup candidate."
            };
    }

    private static bool IsInDownloads(string path)
    {
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return PathSafetyService.IsPathWithinOrEqual(path, downloads);
    }
}
