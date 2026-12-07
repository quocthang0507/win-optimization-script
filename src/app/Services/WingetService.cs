using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using WinOptimizationApp.Models;

namespace WinOptimizationApp.Services;

public sealed class WingetService
{
    private const string AgreementArguments = "--accept-package-agreements --accept-source-agreements --disable-interactivity";
    private const string SourceAgreementArguments = "--accept-source-agreements --disable-interactivity";
    internal const int ExitCodeUpdateNotApplicable = unchecked((int)0x8A15002B);
    internal const int ExitCodeInstallInstallerFailed = unchecked((int)0x8A150049);
    internal const int ExitCodeDownloadProhibited = unchecked((int)0x8A15004C);
    private const string InstallerLogPrefix = "Installer log is available at:";
    private static readonly Regex MultiSpaceSeparatorRegex = new(@"\s{2,}", RegexOptions.Compiled);
    private static readonly Regex DownloadProgressRegex = new(@"\b\d+(?:\.\d+)?\s*(?:B|KB|MB|GB)\s*/\s*\d+(?:\.\d+)?\s*(?:B|KB|MB|GB)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly EnumerationOptions DownloadEnumeration = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };
    private readonly CommandRunner _commands;

    public IpcClient? Client { get; set; }

    public WingetService(CommandRunner commands)
    {
        _commands = commands;
    }

    public async Task<IReadOnlyList<WingetPackage>> ScanAsync(CancellationToken cancellationToken = default)
    {
        if (Client?.IsConnected == true)
        {
            var response = await Client.SendRequestAsync("ScanWinget", cancellationToken: cancellationToken);
            return System.Text.Json.JsonSerializer.Deserialize<List<WingetPackage>>(response) ?? [];
        }
        if (!_commands.Exists("winget"))
        {
            throw new InvalidOperationException("WinGet is not installed or is not available on PATH.");
        }

        var result = await _commands.RunCaptureAsync("winget.exe", $"upgrade {SourceAgreementArguments}", cancellationToken);
        if (result.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardOutput.Trim()
                : result.StandardError.Trim();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail)
                ? $"WinGet scan failed with exit code {result.ExitCode}."
                : detail);
        }

        return Parse(result.StandardOutput);
    }

    public async Task<WingetPackageUpgradeResult> UpgradePackageAsync(WingetPackage package, CancellationToken cancellationToken = default)
    {
        if (!IsValidPackageId(package.Id))
        {
            return new WingetPackageUpgradeResult(package, false, -1, string.Empty, "Invalid WinGet package ID.");
        }
        if (Client?.IsConnected == true)
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(package);
            var response = await Client.SendRequestAsync("UpgradeWingetPackage", payload, cancellationToken);
            return System.Text.Json.JsonSerializer.Deserialize<WingetPackageUpgradeResult>(response)
                ?? new WingetPackageUpgradeResult(package, false, -1, string.Empty, "Failed to deserialize winget upgrade result.");
        }

        if (!_commands.Exists("winget"))
        {
            return new WingetPackageUpgradeResult(package, false, -1, string.Empty, "winget is not available.");
        }

        var result = await _commands.RunCaptureAsync("winget.exe", BuildUpgradeArguments(package), cancellationToken);
        var effectivePackage = package;
        if (result.ExitCode != 0 &&
            package.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase) &&
            IsUpdateNotApplicable(result.ExitCode, result.StandardOutput, result.StandardError))
        {
            var fallbackPackage = await TryFindInstalledWingetEquivalentAsync(package, cancellationToken);
            if (fallbackPackage is not null)
            {
                var fallbackResult = await _commands.RunCaptureAsync("winget.exe", BuildUpgradeArguments(fallbackPackage), cancellationToken);
                result = fallbackResult;
                effectivePackage = fallbackPackage;
            }
        }

        if (result.ExitCode != 0 && NeedsAllUsersMsiRetry(result.ExitCode, result.StandardOutput))
        {
            var retryResult = await _commands.RunCaptureAsync(
                "winget.exe",
                BuildUpgradeArguments(effectivePackage, customInstallerArguments: "ALLUSERS=1"),
                cancellationToken);
            result = retryResult;
        }

        return new WingetPackageUpgradeResult(
            package,
            result.ExitCode == 0,
            result.ExitCode,
            result.StandardOutput.Trim(),
            result.StandardError.Trim());
    }

    public async Task<WingetPackageUpgradeResult> DownloadPackageAsync(
        WingetPackage package,
        string downloadDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidPackageId(package.Id))
        {
            return new WingetPackageUpgradeResult(package, false, -1, string.Empty, "Invalid WinGet package ID.");
        }
        if (!IsSafeDownloadDirectory(downloadDirectory))
        {
            return new WingetPackageUpgradeResult(package, false, -1, string.Empty, "The selected download directory is protected or invalid.");
        }

        if (Client?.IsConnected == true)
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(new WingetPackageDownloadRequest(package, downloadDirectory));
            var response = await Client.SendRequestAsync("DownloadWingetPackage", payload, cancellationToken);
            return System.Text.Json.JsonSerializer.Deserialize<WingetPackageUpgradeResult>(response)
                ?? new WingetPackageUpgradeResult(package, false, -1, string.Empty, "Failed to deserialize winget download result.");
        }

        if (!_commands.Exists("winget"))
        {
            return new WingetPackageUpgradeResult(package, false, -1, string.Empty, "winget is not available.");
        }

        var targetDirectory = Path.GetFullPath(downloadDirectory);
        var stagingRoot = Path.Combine(Path.GetTempPath(), "WinOptimizationApp", "WingetDownloads");
        var stagingDirectory = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(targetDirectory);
            Directory.CreateDirectory(stagingDirectory);
            var result = await _commands.RunCaptureAsync(
                "winget.exe",
                BuildDownloadArguments(package, stagingDirectory),
                cancellationToken);
            if (result.ExitCode != 0 &&
                package.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase) &&
                ShouldRetryDownloadFromWingetSource(result.ExitCode, result.StandardOutput, result.StandardError))
            {
                var fallbackPackage = await TryFindInstalledWingetEquivalentAsync(package, cancellationToken);
                if (fallbackPackage is not null)
                {
                    result = await _commands.RunCaptureAsync(
                        "winget.exe",
                        BuildDownloadArguments(fallbackPackage, stagingDirectory),
                        cancellationToken);
                }
            }

            if (result.ExitCode != 0)
            {
                return new WingetPackageUpgradeResult(
                    package,
                    false,
                    result.ExitCode,
                    result.StandardOutput.Trim(),
                    result.StandardError.Trim());
            }

            PromoteDownloadedArtifacts(stagingDirectory, targetDirectory, cancellationToken);
            return new WingetPackageUpgradeResult(
                package,
                true,
                result.ExitCode,
                result.StandardOutput.Trim(),
                result.StandardError.Trim());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new WingetPackageUpgradeResult(
                package,
                false,
                -1,
                string.Empty,
                $"Could not save the downloaded package: {ex.Message}");
        }
        finally
        {
            TryDeleteDownloadStaging(stagingDirectory, stagingRoot);
        }
    }

    public async Task<WingetPackageUpgradeResult> InstallPackageAsync(string packageId, CancellationToken cancellationToken = default)
    {
        if (!IsValidPackageId(packageId))
        {
            return new WingetPackageUpgradeResult(
                new WingetPackage(packageId, packageId, "", "", ""),
                false,
                -1,
                string.Empty,
                "Invalid WinGet package ID.");
        }

        if (Client?.IsConnected == true)
        {
            var response = await Client.SendRequestAsync("InstallWingetPackage", packageId, cancellationToken);
            return System.Text.Json.JsonSerializer.Deserialize<WingetPackageUpgradeResult>(response)
                ?? new WingetPackageUpgradeResult(new WingetPackage(packageId, packageId, "", "", ""), false, -1, string.Empty, "Failed to deserialize winget install result.");
        }

        if (!_commands.Exists("winget"))
        {
            return new WingetPackageUpgradeResult(new WingetPackage(packageId, packageId, "", "", ""), false, -1, string.Empty, "winget is not available.");
        }

        var result = await _commands.RunCaptureAsync("winget.exe", BuildInstallArguments(packageId), cancellationToken);
        return new WingetPackageUpgradeResult(
            new WingetPackage(packageId, packageId, "", "", ""),
            result.ExitCode == 0,
            result.ExitCode,
            result.StandardOutput.Trim(),
            result.StandardError.Trim());
    }

    public static string BuildUpgradeAllArguments()
    {
        return $"upgrade --all --silent {AgreementArguments}";
    }

    public static string BuildUpgradeArguments(WingetPackage package)
    {
        return BuildUpgradeArguments(package, null);
    }

    public static string BuildUpgradeArguments(WingetPackage package, string? customInstallerArguments)
    {
        var source = string.IsNullOrWhiteSpace(package.Source)
            ? string.Empty
            : $" --source {QuoteArgument(package.Source)}";
        var custom = string.IsNullOrWhiteSpace(customInstallerArguments)
            ? string.Empty
            : $" --custom {QuoteArgument(customInstallerArguments)}";

        return $"upgrade --id {QuoteArgument(package.Id)} --exact --silent{source}{custom} {AgreementArguments}";
    }

    internal static string BuildShowArguments(string packageId, string? source = null)
    {
        var sourceArgument = string.IsNullOrWhiteSpace(source)
            ? string.Empty
            : $" --source {QuoteArgument(source)}";

        return $"show --id {QuoteArgument(packageId)} --exact{sourceArgument} {SourceAgreementArguments}";
    }

    public static string GetPackageWebUrl(WingetPackage package)
    {
        if (package.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase))
        {
            return $"https://apps.microsoft.com/detail/{Uri.EscapeDataString(package.Id)}";
        }

        return $"https://winget.run/pkg/{Uri.EscapeDataString(package.Id)}";
    }

    public static string BuildDownloadArguments(WingetPackage package, string downloadDirectory)
    {
        var source = string.IsNullOrWhiteSpace(package.Source)
            ? string.Empty
            : $" --source {QuoteArgument(package.Source)}";

        return $"download --id {QuoteArgument(package.Id)} --exact{source} --download-directory {QuoteArgument(downloadDirectory)} {AgreementArguments}";
    }

    public static string BuildInstallArguments(string packageId)
    {
        return $"install --id {QuoteArgument(packageId)} --exact --silent {AgreementArguments}";
    }

    public static bool IsValidPackageId(string packageId)
    {
        return !string.IsNullOrWhiteSpace(packageId) &&
               packageId.Length <= 255 &&
               packageId.All(character => char.IsLetterOrDigit(character) || character is '.' or '-' or '_' or '+');
    }

    public static bool IsPackagePinned(string packageId, IEnumerable<string>? pinnedIds)
    {
        if (string.IsNullOrWhiteSpace(packageId) || pinnedIds is null)
        {
            return false;
        }

        return pinnedIds.Any(id => id.Equals(packageId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<WingetPackage> FilterPinnedPackages(
        IEnumerable<WingetPackage> packages,
        IEnumerable<string>? pinnedIds,
        bool includePinned = false)
    {
        var pinnedSet = (pinnedIds ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return packages
            .Where(pkg => includePinned || !pinnedSet.Contains(pkg.Id))
            .ToList();
    }

    public static IReadOnlyList<string> TogglePinnedPackage(
        IEnumerable<string>? pinnedIds,
        string packageId,
        out bool isNowPinned)
    {
        var list = (pinnedIds ?? [])
            .Where(IsValidPackageId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!IsValidPackageId(packageId))
        {
            isNowPinned = false;
            return list;
        }

        var existingIndex = list.FindIndex(id => id.Equals(packageId, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0)
        {
            list.RemoveAt(existingIndex);
            isNowPinned = false;
        }
        else
        {
            list.Add(packageId);
            isNowPinned = true;
        }

        return list;
    }

    public static bool IsSafeDownloadDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            var fullPath = Path.GetFullPath(directory).TrimEnd('\\', '/');
            var root = Path.GetPathRoot(fullPath)?.TrimEnd('\\', '/');
            if (string.IsNullOrWhiteSpace(fullPath) || fullPath.Equals(root, StringComparison.OrdinalIgnoreCase)) return false;

            string[] protectedTrees =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            ];
            return !protectedTrees.Where(path => !string.IsNullOrWhiteSpace(path))
                .Any(path => PathSafetyService.IsPathWithinOrEqual(fullPath, path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static IReadOnlyList<string> PromoteDownloadedArtifacts(
        string stagingDirectory,
        string targetDirectory,
        CancellationToken cancellationToken = default)
    {
        var stagingRoot = Path.GetFullPath(stagingDirectory);
        var targetRoot = Path.GetFullPath(targetDirectory);
        if (!Directory.Exists(stagingRoot))
        {
            return [];
        }

        Directory.CreateDirectory(targetRoot);
        var savedFiles = new List<string>();
        foreach (var sourcePath in Directory.EnumerateFiles(stagingRoot, "*", DownloadEnumeration))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsWingetManifestFile(sourcePath))
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(stagingRoot, sourcePath);
            var destinationPath = Path.GetFullPath(Path.Combine(targetRoot, relativePath));
            if (!PathSafetyService.IsPathWithinOrEqual(destinationPath, targetRoot))
            {
                throw new IOException("WinGet returned an artifact outside the download staging directory.");
            }

            var destinationParent = Path.GetDirectoryName(destinationPath)
                ?? throw new IOException("The downloaded artifact has no destination directory.");
            Directory.CreateDirectory(destinationParent);
            var partialPath = destinationPath + $".winoptimization-{Guid.NewGuid():N}.partial";
            try
            {
                File.Copy(sourcePath, partialPath, overwrite: true);
                File.Move(partialPath, destinationPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(partialPath))
                {
                    File.Delete(partialPath);
                }
            }
            savedFiles.Add(destinationPath);
        }

        return savedFiles;
    }

    internal static bool IsWingetManifestFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".yml", StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteDownloadStaging(string stagingDirectory, string stagingRoot)
    {
        try
        {
            var fullStagingPath = Path.GetFullPath(stagingDirectory);
            var fullStagingRoot = Path.GetFullPath(stagingRoot);
            if (Directory.Exists(fullStagingPath) &&
                !fullStagingPath.Equals(fullStagingRoot, StringComparison.OrdinalIgnoreCase) &&
                PathSafetyService.IsPathWithinOrEqual(fullStagingPath, fullStagingRoot))
            {
                Directory.Delete(fullStagingPath, recursive: true);
            }
        }
        catch
        {
            // A later maintenance pass can remove an inaccessible staging directory.
        }
    }

    internal sealed record WingetSearchEntry(string Name, string Id, string Version, string Match);

    internal static IReadOnlyList<WingetPackage> Parse(string output)
    {
        var packages = new List<WingetPackage>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return packages;
        }

        var lines = NormalizeConsoleLines(output);
        var separatorIndex = Array.FindIndex(lines, IsSeparatorLine);
        if (separatorIndex < 0)
        {
            return packages;
        }

        var headerLine = separatorIndex > 0 ? lines[separatorIndex - 1] : null;
        var columnStarts = DetectColumnStarts(headerLine, minColumns: 4, maxColumns: 5);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = separatorIndex + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (IsFooterOrSectionBoundary(line))
            {
                break;
            }

            string name;
            string id;
            string installed;
            string available;
            string source;

            if (columnStarts is not null)
            {
                var columns = SliceByDisplayColumns(line, columnStarts);
                name = columns[0];
                id = columns[1];
                installed = columns[2];
                available = columns[3];
                source = columns.Length >= 5 ? columns[4] : string.Empty;
            }
            else
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5)
                {
                    continue;
                }

                source = parts[^1];
                available = parts[^2];
                installed = parts[^3];
                id = parts[^4];
                name = string.Join(' ', parts[..^4]);
            }

            if (string.IsNullOrWhiteSpace(name) ||
                string.IsNullOrWhiteSpace(available) ||
                !IsValidPackageId(id) ||
                source.Contains(' ', StringComparison.Ordinal))
            {
                continue;
            }

            var dedupeKey = $"{source}|{id}";
            if (!seen.Add(dedupeKey))
            {
                continue;
            }

            packages.Add(new WingetPackage(name, id, installed, available, source));
        }

        return packages;
    }

    internal static IReadOnlyList<WingetSearchEntry> ParseSearchResults(string output)
    {
        var entries = new List<WingetSearchEntry>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return entries;
        }

        var lines = NormalizeConsoleLines(output);
        var separatorIndex = Array.FindIndex(lines, IsSeparatorLine);
        if (separatorIndex < 0)
        {
            return entries;
        }

        var headerLine = separatorIndex > 0 ? lines[separatorIndex - 1] : null;
        var columnStarts = DetectColumnStarts(headerLine, minColumns: 3, maxColumns: 4);
        if (columnStarts is null)
        {
            return entries;
        }

        for (var i = separatorIndex + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (IsFooterOrSectionBoundary(line))
            {
                break;
            }

            var columns = SliceByDisplayColumns(line, columnStarts);
            var name = columns[0];
            var id = columns[1];
            var version = columns[2];
            var match = columns.Length >= 4 ? columns[3] : string.Empty;

            if (string.IsNullOrWhiteSpace(name) || !IsValidPackageId(id))
            {
                continue;
            }

            entries.Add(new WingetSearchEntry(name, id, version, match));
        }

        return entries;
    }

    public static string SummarizeFailure(WingetPackageUpgradeResult result)
    {
        return ExtractFailureDetail(result.ExitCode, result.StandardOutput, result.StandardError, inspectLogFile: true);
    }

    internal static string ExtractFailureDetail(
        int exitCode,
        string standardOutput,
        string standardError,
        bool inspectLogFile = true)
    {
        var errorLines = NormalizeConsoleLines(standardError)
            .Select(line => line.Trim())
            .Where(line => !IsNoiseOutputLine(line))
            .ToList();
        if (errorLines.Count > 0)
        {
            return errorLines[^1];
        }

        var logPath = ExtractInstallerLogPath(standardOutput);
        var msiReason = inspectLogFile && !string.IsNullOrWhiteSpace(logPath)
            ? TryExtractMsiLogReason(logPath)
            : null;

        var meaningfulOutputLines = NormalizeConsoleLines(standardOutput)
            .Select(line => line.Trim())
            .Where(line => !IsNoiseOutputLine(line))
            .ToList();
        var lastMeaningful = meaningfulOutputLines.LastOrDefault();

        if (!string.IsNullOrWhiteSpace(lastMeaningful) && !string.IsNullOrWhiteSpace(msiReason))
        {
            return $"{lastMeaningful} — {msiReason}";
        }

        if (!string.IsNullOrWhiteSpace(lastMeaningful))
        {
            return lastMeaningful;
        }

        if (!string.IsNullOrWhiteSpace(msiReason))
        {
            return msiReason;
        }

        return exitCode < 0
            ? $"Exit code {exitCode} (0x{unchecked((uint)exitCode):X8})"
            : $"Exit code {exitCode}";
    }

    internal static string? ExtractInstallerLogPath(string standardOutput)
    {
        if (string.IsNullOrWhiteSpace(standardOutput))
        {
            return null;
        }

        foreach (var line in NormalizeConsoleLines(standardOutput))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(InstallerLogPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var path = trimmed[InstallerLogPrefix.Length..].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(path))
                {
                    return path;
                }
            }
        }

        return null;
    }

    internal static bool NeedsAllUsersMsiRetry(int exitCode, string standardOutput, string? msiLogText = null)
    {
        var isInstaller1603 = exitCode == ExitCodeInstallInstallerFailed ||
                              standardOutput.Contains("exit code: 1603", StringComparison.OrdinalIgnoreCase);
        if (!isInstaller1603)
        {
            return false;
        }

        var logContent = msiLogText;
        if (logContent is null)
        {
            var logPath = ExtractInstallerLogPath(standardOutput);
            if (string.IsNullOrWhiteSpace(logPath) || !IsReadableLogFile(logPath))
            {
                return false;
            }

            logContent = ReadHeadLines(logPath, maxLines: 500);
        }

        if (string.IsNullOrWhiteSpace(logContent))
        {
            return false;
        }

        return logContent.Contains("ALLUSERS=1", StringComparison.OrdinalIgnoreCase) &&
               (logContent.Contains("already installed for everyone", StringComparison.OrdinalIgnoreCase) ||
                logContent.Contains("installed for all users", StringComparison.OrdinalIgnoreCase) ||
                logContent.Contains("MSIINSTALLPERUSER", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsUpdateNotApplicable(int exitCode, string standardOutput, string standardError)
    {
        if (exitCode == ExitCodeUpdateNotApplicable)
        {
            return true;
        }

        return standardOutput.Contains("does not apply to your system or requirements", StringComparison.OrdinalIgnoreCase) ||
               standardError.Contains("does not apply to your system or requirements", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldRetryDownloadFromWingetSource(int exitCode, string standardOutput, string standardError)
    {
        if (exitCode == ExitCodeDownloadProhibited || IsUpdateNotApplicable(exitCode, standardOutput, standardError))
        {
            return true;
        }

        return standardOutput.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
               standardOutput.Contains("prohibited", StringComparison.OrdinalIgnoreCase) ||
               standardError.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
               standardError.Contains("prohibited", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<WingetPackage?> TryFindInstalledWingetEquivalentAsync(
        WingetPackage package,
        CancellationToken cancellationToken)
    {
        var searchResult = await _commands.RunCaptureAsync(
            "winget.exe",
            $"search --tag {QuoteArgument(package.Id)} --source \"winget\" {SourceAgreementArguments}",
            cancellationToken);
        if (searchResult.ExitCode != 0)
        {
            return null;
        }

        var candidates = ParseSearchResults(searchResult.StandardOutput);
        var match = candidates.FirstOrDefault(entry =>
            IsValidPackageId(entry.Id) &&
            entry.Name.Equals(package.Name, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return null;
        }

        var listResult = await _commands.RunCaptureAsync(
            "winget.exe",
            $"list --id {QuoteArgument(match.Id)} --exact --source \"winget\" {SourceAgreementArguments}",
            cancellationToken);
        if (listResult.ExitCode != 0)
        {
            return null;
        }

        var installedMatches = Parse(listResult.StandardOutput);
        var confirmed = installedMatches.Any(item => item.Id.Equals(match.Id, StringComparison.OrdinalIgnoreCase)) ||
                        listResult.StandardOutput.Contains(match.Id, StringComparison.OrdinalIgnoreCase);
        if (!confirmed)
        {
            return null;
        }

        return package with { Id = match.Id, Source = "winget" };
    }

    internal static string[] NormalizeConsoleLines(string output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return [];
        }

        var rawLines = output.Split('\n');
        var normalized = new string[rawLines.Length];
        for (var i = 0; i < rawLines.Length; i++)
        {
            var line = rawLines[i].TrimEnd('\r');
            var lastCarriageReturn = line.LastIndexOf('\r');
            if (lastCarriageReturn >= 0)
            {
                line = line[(lastCarriageReturn + 1)..];
            }

            normalized[i] = line;
        }

        return normalized;
    }

    internal static int[]? DetectColumnStarts(string? headerLine, int minColumns = 3, int maxColumns = 5)
    {
        if (string.IsNullOrWhiteSpace(headerLine))
        {
            return null;
        }

        var tokenStarts = new List<int>();
        var inToken = false;
        var displayColumn = 0;
        foreach (var rune in headerLine.EnumerateRunes())
        {
            var isWhitespace = Rune.IsWhiteSpace(rune);
            if (!isWhitespace && !inToken)
            {
                tokenStarts.Add(displayColumn);
                inToken = true;
            }
            else if (isWhitespace)
            {
                inToken = false;
            }

            displayColumn += GetDisplayWidth(rune);
        }

        if (tokenStarts.Count >= minColumns && tokenStarts.Count <= maxColumns)
        {
            return tokenStarts.ToArray();
        }

        if (tokenStarts.Count > maxColumns)
        {
            var spanStarts = new List<int>();
            var trimmed = headerLine.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                var leadingOffset = headerLine.Length - headerLine.TrimStart().Length;
                var currentIndex = leadingOffset;
                foreach (Match separatorMatch in MultiSpaceSeparatorRegex.Matches(headerLine, leadingOffset))
                {
                    if (separatorMatch.Index > currentIndex)
                    {
                        spanStarts.Add(GetDisplayColumnAtCharIndex(headerLine, currentIndex));
                    }

                    currentIndex = separatorMatch.Index + separatorMatch.Length;
                }

                if (currentIndex < headerLine.Length && !string.IsNullOrWhiteSpace(headerLine[currentIndex..]))
                {
                    spanStarts.Add(GetDisplayColumnAtCharIndex(headerLine, currentIndex));
                }
            }

            if (spanStarts.Count >= minColumns && spanStarts.Count <= maxColumns)
            {
                return spanStarts.ToArray();
            }
        }

        return null;
    }

    private static string[] SliceByDisplayColumns(string line, int[] columnStarts)
    {
        var count = columnStarts.Length;
        var rawIndices = new int[count];
        for (var i = 0; i < count; i++)
        {
            rawIndices[i] = FindCharIndexForDisplayColumn(line, columnStarts[i]);
        }

        var snappedIndices = new int[count];
        snappedIndices[0] = rawIndices[0];
        for (var i = 1; i < count; i++)
        {
            var idx = Math.Clamp(rawIndices[i], snappedIndices[i - 1], line.Length);
            if (idx > snappedIndices[i - 1] &&
                idx < line.Length &&
                !char.IsWhiteSpace(line[idx - 1]) &&
                !char.IsWhiteSpace(line[idx]))
            {
                idx = SnapToNearestWhitespaceBoundary(line, idx, snappedIndices[i - 1]);
            }

            snappedIndices[i] = idx;
        }

        var columns = new string[count];
        for (var i = 0; i < count; i++)
        {
            var start = snappedIndices[i];
            var end = i + 1 < count ? snappedIndices[i + 1] : line.Length;
            columns[i] = start < end ? line[start..end].Trim() : string.Empty;
        }

        return columns;
    }

    private static int SnapToNearestWhitespaceBoundary(string line, int targetIndex, int minStartIndex)
    {
        var backwardWhitespace = -1;
        for (var i = targetIndex - 1; i > minStartIndex; i--)
        {
            if (char.IsWhiteSpace(line[i]))
            {
                if (!string.IsNullOrWhiteSpace(line[minStartIndex..i]))
                {
                    backwardWhitespace = i;
                }

                break;
            }
        }

        var forwardWhitespace = -1;
        for (var i = targetIndex; i < line.Length; i++)
        {
            if (char.IsWhiteSpace(line[i]))
            {
                forwardWhitespace = i;
                break;
            }
        }

        if (backwardWhitespace >= 0 && forwardWhitespace >= 0)
        {
            var backDistance = targetIndex - backwardWhitespace;
            var forwardDistance = forwardWhitespace - targetIndex;
            return forwardDistance <= backDistance ? forwardWhitespace : backwardWhitespace;
        }

        if (forwardWhitespace >= 0)
        {
            return forwardWhitespace;
        }

        if (backwardWhitespace >= 0)
        {
            return backwardWhitespace;
        }

        return targetIndex;
    }

    private static int FindCharIndexForDisplayColumn(string text, int targetDisplayColumn)
    {
        if (targetDisplayColumn <= 0 || string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var currentColumn = 0;
        var charIndex = 0;
        while (charIndex < text.Length)
        {
            if (currentColumn >= targetDisplayColumn)
            {
                return charIndex;
            }

            var status = Rune.DecodeFromUtf16(text.AsSpan(charIndex), out var rune, out var charsConsumed);
            if (status != System.Buffers.OperationStatus.Done || charsConsumed <= 0)
            {
                charsConsumed = 1;
                currentColumn += 1;
            }
            else
            {
                currentColumn += GetDisplayWidth(rune);
            }

            charIndex += charsConsumed;
        }

        return text.Length;
    }

    private static int GetDisplayColumnAtCharIndex(string text, int targetCharIndex)
    {
        var clamped = Math.Clamp(targetCharIndex, 0, text.Length);
        var currentColumn = 0;
        var charIndex = 0;
        while (charIndex < clamped)
        {
            var status = Rune.DecodeFromUtf16(text.AsSpan(charIndex, clamped - charIndex), out var rune, out var charsConsumed);
            if (status != System.Buffers.OperationStatus.Done || charsConsumed <= 0)
            {
                charsConsumed = 1;
                currentColumn += 1;
            }
            else
            {
                currentColumn += GetDisplayWidth(rune);
            }

            charIndex += charsConsumed;
        }

        return currentColumn;
    }

    private static int GetDisplayWidth(Rune rune)
    {
        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
        {
            return 0;
        }

        var value = rune.Value;
        if ((value >= 0x1100 && value <= 0x115F) ||
            (value >= 0x2E80 && value <= 0x9FFF) ||
            (value >= 0xAC00 && value <= 0xD7A3) ||
            (value >= 0xF900 && value <= 0xFAFF) ||
            (value >= 0xFE10 && value <= 0xFE6F) ||
            (value >= 0xFF00 && value <= 0xFF60) ||
            (value >= 0xFFE0 && value <= 0xFFE6) ||
            (value >= 0x1F300 && value <= 0x1FAFF) ||
            (value >= 0x20000 && value <= 0x3FFFD))
        {
            return 2;
        }

        return 1;
    }

    private static bool IsSeparatorLine(string line)
    {
        var trimmed = line.Trim();
        return trimmed.Length >= 3 && trimmed.All(character => character == '-');
    }

    private static bool IsFooterOrSectionBoundary(string line)
    {
        return line.Contains("upgrades available", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("No installed package", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("version numbers that cannot be determined", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("have pins that prevent", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("require explicit targeting", StringComparison.OrdinalIgnoreCase) ||
               line.StartsWith("The following packages", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNoiseOutputLine(string trimmedLine)
    {
        if (string.IsNullOrWhiteSpace(trimmedLine))
        {
            return true;
        }

        if (trimmedLine.All(character => character is '-' or '\\' or '|' or '/' or '█' or '▒' or '░' or '▓' or '▀' or '▄' or '▌' or '▐' or ' '))
        {
            return true;
        }

        if (DownloadProgressRegex.IsMatch(trimmedLine))
        {
            return true;
        }

        if (trimmedLine.Length <= 5 && trimmedLine.EndsWith('%') && trimmedLine[..^1].All(char.IsDigit))
        {
            return true;
        }

        return trimmedLine.StartsWith("Found ", StringComparison.OrdinalIgnoreCase) ||
               trimmedLine.StartsWith("This application is licensed", StringComparison.OrdinalIgnoreCase) ||
               trimmedLine.StartsWith("Microsoft is not responsible", StringComparison.OrdinalIgnoreCase) ||
               trimmedLine.StartsWith("Downloading ", StringComparison.OrdinalIgnoreCase) ||
               trimmedLine.StartsWith("Successfully verified installer hash", StringComparison.OrdinalIgnoreCase) ||
               trimmedLine.StartsWith("Starting package install", StringComparison.OrdinalIgnoreCase) ||
               trimmedLine.StartsWith("Starting package upgrade", StringComparison.OrdinalIgnoreCase) ||
               trimmedLine.StartsWith(InstallerLogPrefix, StringComparison.OrdinalIgnoreCase) ||
               trimmedLine.StartsWith("The following packages", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReadableLogFile(string path)
    {
        try
        {
            var extension = Path.GetExtension(path);
            return (extension.Equals(".log", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)) &&
                   File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static string ReadHeadLines(string logPath, int maxLines)
    {
        try
        {
            using var reader = new StreamReader(logPath, detectEncodingFromByteOrderMarks: true);
            var builder = new StringBuilder();
            for (var i = 0; i < maxLines; i++)
            {
                var line = reader.ReadLine();
                if (line is null)
                {
                    break;
                }

                builder.AppendLine(line);
            }

            return builder.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string? TryExtractMsiLogReason(string logPath)
    {
        if (!IsReadableLogFile(logPath))
        {
            return null;
        }

        try
        {
            using var reader = new StreamReader(logPath, detectEncodingFromByteOrderMarks: true);
            string? fallbackError = null;
            for (var i = 0; i < 2000; i++)
            {
                var line = reader.ReadLine();
                if (line is null)
                {
                    break;
                }

                var productMarker = line.IndexOf("Product:", StringComparison.OrdinalIgnoreCase);
                if (productMarker >= 0)
                {
                    var reasonMarker = line.IndexOf(" -- ", productMarker, StringComparison.Ordinal);
                    if (reasonMarker >= 0)
                    {
                        var reason = line[(reasonMarker + 4)..].Trim();
                        if (!string.IsNullOrWhiteSpace(reason) &&
                            !reason.Equals("Installation failed.", StringComparison.OrdinalIgnoreCase) &&
                            !reason.Equals("Configuration failed.", StringComparison.OrdinalIgnoreCase) &&
                            !reason.Equals("Installation completed successfully.", StringComparison.OrdinalIgnoreCase) &&
                            !reason.Equals("Removal completed successfully.", StringComparison.OrdinalIgnoreCase) &&
                            !reason.Equals("Restart required.", StringComparison.OrdinalIgnoreCase))
                        {
                            return reason;
                        }
                    }
                }

                if (fallbackError is null)
                {
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith("Error ", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 10)
                    {
                        fallbackError = trimmed;
                    }
                }
            }

            return fallbackError;
        }
        catch
        {
            return null;
        }
    }

    public async Task<WingetPackageDetails?> ShowPackageAsync(string packageId, string? source = null, CancellationToken cancellationToken = default)
    {
        if (!IsValidPackageId(packageId) || !_commands.Exists("winget"))
        {
            return null;
        }

        var result = await _commands.RunCaptureAsync("winget.exe", BuildShowArguments(packageId, source), cancellationToken);
        if (result.ExitCode != 0)
        {
            return null;
        }

        return ParseShowOutput(packageId, result.StandardOutput);
    }

    private static WingetPackageDetails ParseShowOutput(string packageId, string output)
    {
        var details = new WingetPackageDetails { Id = packageId };
        var lines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        string currentMultiLineKey = "";
        var multiLineValues = new List<string>();

        void FlushMultiLine()
        {
            if (!string.IsNullOrEmpty(currentMultiLineKey))
            {
                var combined = string.Join("\n", multiLineValues).Trim();
                if (combined.StartsWith("'") && combined.EndsWith("'") && combined.Length >= 2)
                    combined = combined.Substring(1, combined.Length - 2).Trim();
                if (combined.StartsWith("\"") && combined.EndsWith("\"") && combined.Length >= 2)
                    combined = combined.Substring(1, combined.Length - 2).Trim();

                switch (currentMultiLineKey.ToLowerInvariant())
                {
                    case "description":
                        details.Description = combined;
                        break;
                    case "release notes":
                    case "releasenotes":
                        details.ReleaseNotes = combined;
                        break;
                    case "tags":
                        details.Tags = multiLineValues.Select(t => t.Trim())
                                                      .Select(t => t.StartsWith("- ") ? t.Substring(2).Trim() : t)
                                                      .Where(t => !string.IsNullOrEmpty(t))
                                                      .ToList();
                        break;
                }
                currentMultiLineKey = "";
                multiLineValues.Clear();
            }
        }

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            if (line.StartsWith("  ") && !string.IsNullOrEmpty(currentMultiLineKey))
            {
                multiLineValues.Add(line.Trim());
                continue;
            }

            if (line.TrimStart().StartsWith("- ") && !string.IsNullOrEmpty(currentMultiLineKey))
            {
                multiLineValues.Add(line.TrimStart().Substring(2).Trim());
                continue;
            }

            FlushMultiLine();

            int colonIndex = line.IndexOf(':');
            if (colonIndex > 0)
            {
                string key = line.Substring(0, colonIndex).Trim();
                string val = line.Substring(colonIndex + 1).Trim();

                bool isMultiLineKey = key.Equals("description", StringComparison.OrdinalIgnoreCase) ||
                                      key.Equals("releasenotes", StringComparison.OrdinalIgnoreCase) ||
                                      key.Equals("release notes", StringComparison.OrdinalIgnoreCase) ||
                                      key.Equals("tags", StringComparison.OrdinalIgnoreCase) ||
                                      key.Equals("documentations", StringComparison.OrdinalIgnoreCase) ||
                                      key.Equals("documentation", StringComparison.OrdinalIgnoreCase);

                if (isMultiLineKey)
                {
                    currentMultiLineKey = key;
                    if (!string.IsNullOrEmpty(val))
                    {
                        multiLineValues.Add(val);
                    }
                }
                else if (string.IsNullOrEmpty(val))
                {
                    currentMultiLineKey = key;
                }
                else
                {
                    // If val starts with quote and ends with quote, strip them
                    if (val.StartsWith("'") && val.EndsWith("'") && val.Length >= 2) val = val.Substring(1, val.Length - 2).Trim();
                    if (val.StartsWith("\"") && val.EndsWith("\"") && val.Length >= 2) val = val.Substring(1, val.Length - 2).Trim();

                    switch (key.ToLowerInvariant())
                    {
                        case "version":
                        case "packageversion":
                            details.Version = val;
                            break;
                        case "publisher":
                            details.Publisher = val;
                            break;
                        case "publisher url":
                        case "publisherurl":
                            details.PublisherUrl = val;
                            break;
                        case "homepage":
                        case "packageurl":
                            details.Homepage = val;
                            break;
                        case "license":
                            details.License = val;
                            break;
                        case "license url":
                        case "licenseurl":
                            details.LicenseUrl = val;
                            break;
                        case "release notes url":
                        case "releasenotesurl":
                            details.ReleaseNotesUrl = val;
                            break;
                        case "installer url":
                        case "installerurl":
                            details.InstallerUrl = val;
                            break;
                        case "installer type":
                        case "installertype":
                            details.InstallerType = val;
                            break;
                        case "packagename":
                            details.Name = val;
                            break;
                    }
                }
            }
            else if (line.StartsWith("Found ") && line.Contains("[") && line.Contains("]"))
            {
                int nameStart = 6;
                int nameEnd = line.IndexOf('[');
                if (nameEnd > nameStart)
                {
                    details.Name = line.Substring(nameStart, nameEnd - nameStart).Trim();
                }
            }
        }

        FlushMultiLine();
        return details;
    }

    private static string QuoteArgument(string value)
    {
        return $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
    }
}
