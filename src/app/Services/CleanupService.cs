using System.Diagnostics;
using System.Runtime.InteropServices;
using WinOptimizationApp.Models;

namespace WinOptimizationApp.Services;

public sealed class CleanupService(CommandRunner commands)
{
    private const uint SHERB_NOCONFIRMATION = 0x00000001;
    private const uint SHERB_NOPROGRESSUI = 0x00000002;
    private const uint SHERB_NOSOUND = 0x00000004;

    private readonly CommandRunner _commands = commands;
    private static readonly EnumerationOptions RecursiveEnumeration = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private static readonly EnumerationOptions TopDirectoryOnlyEnumeration = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public IpcClient? Client { get; set; }

    internal Func<RecycleBinInfo>? RecycleBinQueryOverride { get; set; }
    internal Func<bool>? RecycleBinEmptyOverride { get; set; }
    internal Func<string, bool>? ProcessRunningOverride { get; set; }

    public Task<TaskPreview> PreviewAsync(MaintenanceTask task, CancellationToken cancellationToken = default) =>
        PreviewAsync(task, null, cancellationToken);

    public async Task<TaskPreview> PreviewAsync(
        MaintenanceTask task,
        IReadOnlyList<string>? protectedPaths,
        CancellationToken cancellationToken = default)
    {
        if (Client?.IsConnected == true)
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(new PreviewTaskRequestPayload
            {
                TaskId = task.Id,
                ProtectedPaths = ProtectedPathService.NormalizePaths(protectedPaths).ToList()
            });
            var response = await Client.SendRequestAsync("PreviewTask", payload, cancellationToken);
            return System.Text.Json.JsonSerializer.Deserialize<TaskPreview>(response) ?? throw new InvalidOperationException("Failed to deserialize TaskPreview");
        }

        return await Task.Run(() =>
        {
            var warningDetails = GetWarningDetails(task.Id, ProcessRunningOverride).ToList();
            var warnings = warningDetails.Select(warning => warning.Fallback).ToList();

            if (task.Id.Equals("cleanup.recyclebin", StringComparison.OrdinalIgnoreCase))
            {
                var info = QueryRecycleBin();
                var itemCount = (int)Math.Min(int.MaxValue, Math.Max(0, info.ItemCount));
                var bytesCount = Math.Max(0, info.Bytes);
                var exists = itemCount > 0 || bytesCount > 0;
                var rbTarget = new CleanupTargetPreview(
                    "Recycle Bin",
                    "shell:RecycleBinFolder",
                    exists,
                    bytesCount,
                    itemCount,
                    exists ? "Ready" : "Empty");

                return new TaskPreview(
                    task.Id,
                    $"{Formatters.FormatBytes(bytesCount)} across {itemCount:N0} file(s)",
                    bytesCount,
                    itemCount,
                    [rbTarget],
                    warnings,
                    [])
                {
                    WarningDetails = warningDetails
                };
            }

            var normalizedProtectedPaths = ProtectedPathService.NormalizePaths(protectedPaths);
            var rawTargets = task.Id.Equals("cleanup.dev", StringComparison.OrdinalIgnoreCase)
                ? GetDeveloperCacheTargets(includeNugetGlobalPackages: _commands.Exists("dotnet"))
                : GetTargets(task.Id);

            var targets = DeduplicateTargets(rawTargets)
                .Select(target =>
                {
                    var blockingProcess = target.BrowserProcessName ?? target.BlockingProcessName;
                    if (!string.IsNullOrWhiteSpace(blockingProcess) &&
                        IsBrowserProcessRunning(blockingProcess))
                    {
                        var exists = File.Exists(target.Path) || Directory.Exists(target.Path);
                        return new CleanupTargetPreview(
                            target.Name,
                            target.Path,
                            exists,
                            0,
                            0,
                            $"Skipped: {blockingProcess}.exe is running");
                    }

                    return ProtectedPathService.IntersectsProtectedTree(target.Path, normalizedProtectedPaths)
                        ? new CleanupTargetPreview(target.Name, target.Path, File.Exists(target.Path) || Directory.Exists(target.Path), 0, 0, "Protected")
                        : PreviewTarget(target, cancellationToken);
                })
                .ToList();

            var commands = GetPlannedCommands(task.Id).ToList();
            var bytes = targets.Sum(target => target.Bytes);
            var files = targets.Sum(target => target.FileCount);

            var summary = commands.Count > 0 && targets.Count == 0
                ? $"{commands.Count} command(s) ready"
                : $"{Formatters.FormatBytes(bytes)} across {files:N0} file(s)";

            return new TaskPreview(task.Id, summary, bytes, files, targets, warnings, commands) { WarningDetails = warningDetails };
        }, cancellationToken);
    }

    public Task<TaskRunResult> RunAsync(MaintenanceTask task, CancellationToken cancellationToken = default) =>
        RunAsync(task, null, cancellationToken);

    public async Task<TaskRunResult> RunAsync(
        MaintenanceTask task,
        IReadOnlyList<string>? protectedPaths,
        CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.Now;
        var messages = new List<string>();
        var errors = new List<string>();
        long freedBytes = 0;
        var filesRemoved = 0;
        var filesSkipped = 0;
        var normalizedProtectedPaths = ProtectedPathService.NormalizePaths(protectedPaths);

        try
        {
            switch (task.Id)
            {
                case "cleanup.dev":
                    {
                        var hasDotnet = _commands.Exists("dotnet");
                        var hasPip = _commands.Exists("pip");
                        var hasNpm = _commands.Exists("npm");
                        var hasYarn = _commands.Exists("yarn");

                        var allDevTargets = DeduplicateTargets(GetDeveloperCacheTargets(includeNugetGlobalPackages: hasDotnet)).ToList();
                        var (beforeBytes, beforeFiles) = MeasureTargets(allDevTargets, normalizedProtectedPaths, cancellationToken);

                        foreach (var command in GetPlannedCommands(task.Id))
                        {
                            var (fileName, arguments) = SplitCommand(command);
                            var result = await _commands.RunCaptureAsync(fileName, arguments, cancellationToken);
                            messages.Add($"{command}: exit {result.ExitCode}");
                            if (!string.IsNullOrWhiteSpace(result.StandardOutput))
                            {
                                messages.Add(result.StandardOutput.Trim());
                            }

                            if (result.ExitCode != 0 && !string.IsNullOrWhiteSpace(result.StandardError))
                            {
                                errors.Add(result.StandardError.Trim());
                            }
                        }

                        var directTargets = DeduplicateTargets(GetDirectDeveloperCleanupTargets(hasDotnet, hasPip, hasNpm, hasYarn));
                        foreach (var target in directTargets)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (ProtectedPathService.IntersectsProtectedTree(target.Path, normalizedProtectedPaths))
                            {
                                filesSkipped++;
                                messages.Add($"Skipped protected target: {target.Path}");
                                continue;
                            }

                            if (!IsSafeCleanupPath(target.Path))
                            {
                                filesSkipped++;
                                errors.Add($"Skipped unsafe path: {target.Path}");
                                continue;
                            }

                            var (_, skippedCount, _) = DeleteContents(target, errors, cancellationToken, messages);
                            filesSkipped += skippedCount;
                        }

                        var (afterBytes, afterFiles) = MeasureTargets(allDevTargets, normalizedProtectedPaths, cancellationToken);
                        freedBytes = Math.Max(0, beforeBytes - afterBytes);
                        filesRemoved = Math.Max(0, beforeFiles - afterFiles);
                        messages.Add($"Developer caches cleared: {Formatters.FormatBytes(freedBytes)} ({filesRemoved:N0} file(s) removed).");
                        break;
                    }

                case "cleanup.recyclebin":
                    {
                        var before = QueryRecycleBin();
                        if (before.ItemCount == 0 && before.Bytes == 0)
                        {
                            messages.Add("Recycle Bin is already empty.");
                            break;
                        }

                        var emptied = await EmptyRecycleBinAsync(cancellationToken);
                        var after = QueryRecycleBin();
                        freedBytes = Math.Max(0, before.Bytes - after.Bytes);
                        filesRemoved = (int)Math.Clamp(before.ItemCount - after.ItemCount, 0, int.MaxValue);
                        filesSkipped = (int)Math.Clamp(after.ItemCount, 0, int.MaxValue);

                        if (!emptied && freedBytes == 0 && filesRemoved == 0)
                        {
                            errors.Add("Failed to empty the Recycle Bin.");
                        }
                        else
                        {
                            messages.Add($"Emptied Recycle Bin: {Formatters.FormatBytes(freedBytes)} ({filesRemoved:N0} item(s) removed).");
                        }
                        break;
                    }

                case "cleanup.diskcleanup":
                    {
                        foreach (var command in GetPlannedCommands(task.Id))
                        {
                            var (fileName, arguments) = SplitCommand(command);
                            var result = await _commands.RunCaptureAsync(fileName, arguments, cancellationToken);
                            messages.Add($"{command}: exit {result.ExitCode}");
                            if (!string.IsNullOrWhiteSpace(result.StandardOutput))
                            {
                                messages.Add(result.StandardOutput.Trim());
                            }

                            if (result.ExitCode != 0 && !string.IsNullOrWhiteSpace(result.StandardError))
                            {
                                errors.Add(result.StandardError.Trim());
                                break;
                            }
                        }
                        break;
                    }

                case "cleanup.windowsupdate":
                    {
                        var stoppedServices = new List<string>();
                        try
                        {
                            foreach (var serviceName in new[] { "wuauserv", "bits", "dosvc" })
                            {
                                var stopResult = await _commands.RunCaptureAsync(
                                    "sc.exe",
                                    $"stop {serviceName}",
                                    cancellationToken);
                                if (stopResult.ExitCode == 0)
                                {
                                    stoppedServices.Add(serviceName);
                                }
                            }
                            if (stoppedServices.Count > 0)
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(750), cancellationToken);
                            }

                            foreach (var target in DeduplicateTargets(GetTargets(task.Id)))
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                if (ProtectedPathService.IntersectsProtectedTree(target.Path, normalizedProtectedPaths))
                                {
                                    filesSkipped++;
                                    messages.Add($"Skipped protected target: {target.Path}");
                                    continue;
                                }

                                if (!IsSafeCleanupPath(target.Path))
                                {
                                    filesSkipped++;
                                    errors.Add($"Skipped unsafe path: {target.Path}");
                                    continue;
                                }

                                var (removedCount, skippedCount, removedBytes) =
                                    DeleteContents(target, errors, cancellationToken, messages);
                                freedBytes += removedBytes;
                                filesRemoved += removedCount;
                                filesSkipped += skippedCount;
                                messages.Add($"Cleaned {target.Name}: {Formatters.FormatBytes(removedBytes)}.");
                            }
                        }
                        finally
                        {
                            foreach (var serviceName in stoppedServices.AsEnumerable().Reverse())
                            {
                                var startResult = await _commands.RunCaptureAsync(
                                    "sc.exe",
                                    $"start {serviceName}",
                                    CancellationToken.None);
                                if (startResult.ExitCode != 0)
                                {
                                    errors.Add($"Could not restart Windows service {serviceName}.");
                                }
                            }
                        }
                        break;
                    }

                case "privacy.clipboard":
                    await _commands.RunCaptureAsync("cmd.exe", "/c echo off | clip", cancellationToken);
                    messages.Add("Clipboard cleared.");
                    break;

                case "privacy.powershell":
                    {
                        var historyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "PowerShell", "PSReadLine", "ConsoleHost_history.txt");
                        var preview = PreviewTarget("PowerShell history", historyPath);
                        if (File.Exists(historyPath) && IsSafeFile(historyPath) &&
                            !ProtectedPathService.IntersectsProtectedTree(historyPath, normalizedProtectedPaths))
                        {
                            ClearReadOnlyAttribute(historyPath);
                            File.Delete(historyPath);
                            freedBytes += preview.Bytes;
                            filesRemoved++;
                        }
                        break;
                    }

                case "network.dns":
                    {
                        var result = await _commands.RunCaptureAsync("ipconfig.exe", "/flushdns", cancellationToken);
                        messages.Add(result.StandardOutput.Trim());
                        if (result.ExitCode != 0)
                        {
                            errors.Add(result.StandardError.Trim());
                        }
                        break;
                    }

                case "settings.storage":
                    if (await CommandRunner.StartShellAsync("ms-settings:storagesense", string.Empty))
                    {
                        messages.Add("Opened Storage Sense settings.");
                    }
                    else
                    {
                        errors.Add("Windows Storage Sense settings could not be opened.");
                    }
                    break;

                default:
                    foreach (var target in DeduplicateTargets(GetTargets(task.Id)))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var blockingProcess = target.BrowserProcessName ?? target.BlockingProcessName;
                        if (!string.IsNullOrWhiteSpace(blockingProcess) &&
                            IsBrowserProcessRunning(blockingProcess))
                        {
                            filesSkipped++;
                            messages.Add($"Skipped {target.Name}: {blockingProcess}.exe is running.");
                            continue;
                        }
                        if (ProtectedPathService.IntersectsProtectedTree(target.Path, normalizedProtectedPaths))
                        {
                            filesSkipped++;
                            messages.Add($"Skipped protected target: {target.Path}");
                            continue;
                        }

                        var preview = PreviewTarget(target, cancellationToken);
                        if (!preview.Exists)
                        {
                            continue;
                        }

                        if (!IsSafeCleanupPath(target.Path))
                        {
                            filesSkipped += preview.FileCount;
                            errors.Add($"Skipped unsafe path: {target.Path}");
                            continue;
                        }

                        var (removedCount, skippedCount, removedBytes) = DeleteContents(target, errors, cancellationToken, messages);
                        freedBytes += removedBytes;
                        filesRemoved += removedCount;
                        filesSkipped += skippedCount;
                        messages.Add($"Cleaned {target.Name}: {Formatters.FormatBytes(removedBytes)}; skipped {skippedCount} file(s) (recent, protected, linked or in use).");
                    }
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
        }

        return new TaskRunResult(
            task.Id,
            task.Label,
            started,
            DateTimeOffset.Now,
            errors.Count == 0,
            freedBytes,
            filesRemoved,
            filesSkipped,
            messages,
            errors);
    }

    internal RecycleBinInfo QueryRecycleBin()
    {
        if (RecycleBinQueryOverride is not null)
        {
            return RecycleBinQueryOverride();
        }

        try
        {
            var info = new SHQUERYRBINFO
            {
                cbSize = Marshal.SizeOf<SHQUERYRBINFO>()
            };
            var hr = SHQueryRecycleBinW(null, ref info);
            return hr >= 0
                ? new RecycleBinInfo(Math.Max(0, info.i64Size), Math.Max(0, info.i64NumItems))
                : default;
        }
        catch
        {
            return default;
        }
    }

    private async Task<bool> EmptyRecycleBinAsync(CancellationToken cancellationToken)
    {
        if (RecycleBinEmptyOverride is not null)
        {
            return RecycleBinEmptyOverride();
        }

        const int HResultEmptyOrUnexpected = unchecked((int)0x8000FFFF);
        try
        {
            var hr = await Task.Run(
                () => SHEmptyRecycleBinW(IntPtr.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND),
                cancellationToken);
            if (hr == 0 || hr == HResultEmptyOrUnexpected)
            {
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through to PowerShell Clear-RecycleBin fallback.
        }

        var result = await _commands.RunCaptureAsync(
            "powershell.exe",
            "-NoProfile -Command \"Clear-RecycleBin -Force -ErrorAction SilentlyContinue\"",
            cancellationToken);
        return result.ExitCode == 0;
    }

    internal static IEnumerable<CleanupTargetDefinition> GetTargets(string taskId)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";

        return taskId switch
        {
            "cleanup.temp" => GetTempTargets(localAppData, windir),
            "cleanup.shaders" => GetShaderCacheTargets(localAppData, appData, programData),
            "cleanup.thumbnails" =>
            [
                new CleanupTargetDefinition("Explorer Thumbnail Cache", Path.Combine(localAppData, "Microsoft", "Windows", "Explorer"), "thumbcache_*.db", null, Recurse: false),
                new CleanupTargetDefinition("RDP Bitmap Cache (.bmc)", Path.Combine(localAppData, "Microsoft", "Terminal Server Client", "Cache"), "*.bmc", null, Recurse: false),
                new CleanupTargetDefinition("RDP Bitmap Cache (.bin)", Path.Combine(localAppData, "Microsoft", "Terminal Server Client", "Cache"), "*.bin", null, Recurse: false)
            ],
            "cleanup.crashdumps" =>
            [
                new CleanupTargetDefinition("User crash dumps", Path.Combine(localAppData, "CrashDumps"), "*.dmp", TimeSpan.FromDays(14))
            ],
            "cleanup.errorreports" =>
            [
                new CleanupTargetDefinition("System WER archive", Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportArchive"), "*", TimeSpan.FromDays(14)),
                new CleanupTargetDefinition("System WER queue", Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportQueue"), "*", TimeSpan.FromDays(14)),
                new CleanupTargetDefinition("User WER archive", Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportArchive"), "*", TimeSpan.FromDays(14)),
                new CleanupTargetDefinition("User WER queue", Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportQueue"), "*", TimeSpan.FromDays(14))
            ],
            "cleanup.prefetch" =>
            [
                new CleanupTargetDefinition("Stale Windows Prefetch", Path.Combine(windir, "Prefetch"), "*.pf", TimeSpan.FromDays(30))
            ],
            "cleanup.defenderlogs" =>
            [
                new CleanupTargetDefinition("Defender support logs", Path.Combine(programData, "Microsoft", "Windows Defender", "Support"), "*.log", TimeSpan.FromDays(30)),
                new CleanupTargetDefinition("Defender support traces", Path.Combine(programData, "Microsoft", "Windows Defender", "Support"), "*.etl", TimeSpan.FromDays(30))
            ],
            "cleanup.systemdumps" =>
            [
                new CleanupTargetDefinition("System memory dump", Path.Combine(windir, "MEMORY.DMP"), "*", TimeSpan.FromDays(7)),
                new CleanupTargetDefinition("System minidumps", Path.Combine(windir, "Minidump"), "*.dmp", TimeSpan.FromDays(7))
            ],
            "cleanup.windowslogs" =>
            [
                new CleanupTargetDefinition("Windows CBS Archives", Path.Combine(windir, "Logs", "CBS"), "*.cab", TimeSpan.FromDays(7)),
                new CleanupTargetDefinition("Windows CBS Logs", Path.Combine(windir, "Logs", "CBS"), "*.log", TimeSpan.FromDays(7)),
                new CleanupTargetDefinition("Windows DISM Logs", Path.Combine(windir, "Logs", "DISM"), "*.log", TimeSpan.FromDays(7)),
                new CleanupTargetDefinition("Windows Update Logs", Path.Combine(windir, "Logs", "WindowsUpdate"), "*.etl", TimeSpan.FromDays(7)),
                new CleanupTargetDefinition("Windows MeasuredBoot Logs", Path.Combine(windir, "Logs", "MeasuredBoot"), "*.log", TimeSpan.FromDays(7)),
                new CleanupTargetDefinition("Windows Setup Logs (Panther)", Path.Combine(windir, "Panther"), "*.log", TimeSpan.FromDays(7)),
                new CleanupTargetDefinition("Elevated Diagnostics", Path.Combine(localAppData, "ElevatedDiagnostics"), "*", TimeSpan.FromDays(7))
            ],
            "cleanup.browser" => GetBrowserTargets(localAppData, appData),
            "cleanup.dev" => GetDeveloperCacheTargets(includeNugetGlobalPackages: false),
            "cleanup.tooljunk" => GetToolJunkTargets(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            "cleanup.aicaches" => GetAiCacheTargets(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            "cleanup.windowsupdate" =>
            [
                ("Windows Update downloads", Path.Combine(windir, "SoftwareDistribution", "Download")),
                ("Delivery Optimization", Path.Combine(windir, "SoftwareDistribution", "DeliveryOptimization")),
                ("ProgramData Delivery Optimization", Path.Combine(programData, "Microsoft", "Windows", "DeliveryOptimization", "Cache"))
            ],
            "cleanup.windowsold" =>
            [
                ("Windows.old", Path.Combine(systemDrive, "Windows.old"))
            ],
            "privacy.recentFiles" => GetRecentFileTargets(appData),
            "privacy.powershell" =>
            [
                ("PowerShell history", Path.Combine(appData, "Microsoft", "Windows", "PowerShell", "PSReadLine", "ConsoleHost_history.txt"))
            ],
            "privacy.browserHistory" => GetBrowserHistoryTargets(localAppData, appData),
            "privacy.browserCookies" => GetBrowserCookieAndSessionTargets(localAppData, appData),
            _ => []
        };
    }

    private static IEnumerable<CleanupTargetDefinition> GetTempTargets(string localAppData, string windir)
    {
        var age = TimeSpan.FromHours(24);
        yield return new CleanupTargetDefinition("User temp", Path.GetTempPath(), "*", age);
        yield return new CleanupTargetDefinition("Windows temp", Path.Combine(windir, "Temp"), "*", age);
        yield return new CleanupTargetDefinition("Squirrel temp", Path.Combine(localAppData, "SquirrelTemp"), "*", age);
        yield return new CleanupTargetDefinition("Windows INetCache", Path.Combine(localAppData, "Microsoft", "Windows", "INetCache", "IE"), "*", age);

        var packagesRoot = Path.Combine(localAppData, "Packages");
        if (!Directory.Exists(packagesRoot))
        {
            yield break;
        }

        string[] packageDirs;
        try
        {
            packageDirs = Directory.GetDirectories(packagesRoot);
        }
        catch
        {
            yield break;
        }

        foreach (var packageDir in packageDirs)
        {
            var tempState = Path.Combine(packageDir, "TempState");
            if (Directory.Exists(tempState))
            {
                yield return new CleanupTargetDefinition($"Store App Temp ({Path.GetFileName(packageDir)})", tempState, "*", age);
            }
        }
    }

    private static IEnumerable<CleanupTargetDefinition> GetShaderCacheTargets(string localAppData, string appData, string programData)
    {
        yield return ("DirectX shader cache", Path.Combine(localAppData, "D3DSCache"));
        yield return ("NVIDIA DXCache", Path.Combine(localAppData, "NVIDIA", "DXCache"));
        yield return ("NVIDIA GLCache", Path.Combine(localAppData, "NVIDIA", "GLCache"));
        yield return ("NVIDIA ComputeCache", Path.Combine(appData, "NVIDIA", "ComputeCache"));
        yield return ("NVIDIA NV_Cache", Path.Combine(programData, "NVIDIA Corporation", "NV_Cache"));
        yield return ("AMD DxCache", Path.Combine(localAppData, "AMD", "DxCache"));
        yield return ("AMD DxcCache", Path.Combine(localAppData, "AMD", "DxcCache"));
        yield return ("AMD GLCache", Path.Combine(localAppData, "AMD", "GLCache"));
        yield return ("AMD VkCache", Path.Combine(localAppData, "AMD", "VkCache"));
        yield return ("Intel ShaderCache", Path.Combine(localAppData, "Intel", "ShaderCache"));
    }

    private static IEnumerable<CleanupTargetDefinition> GetDeveloperCacheTargets(bool includeNugetGlobalPackages)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        yield return ("NuGet HTTP v3 cache", Path.Combine(localAppData, "NuGet", "v3-cache"));
        yield return ("NuGet plugins cache", Path.Combine(localAppData, "NuGet", "plugins-cache"));
        yield return ("NuGet scratch", Path.Combine(localAppData, "Temp", "NuGetScratch"));
        if (includeNugetGlobalPackages && !string.IsNullOrWhiteSpace(userProfile))
        {
            yield return ("NuGet global packages", Path.Combine(userProfile, ".nuget", "packages"));
        }
        yield return ("pip cache", Path.Combine(localAppData, "pip", "cache"));
        yield return ("npm cache (LocalAppData)", Path.Combine(localAppData, "npm-cache"));
        yield return ("npm cache (AppData)", Path.Combine(appData, "npm-cache"));
        yield return ("Yarn cache", Path.Combine(localAppData, "Yarn", "Cache"));
        yield return ("uv cache", Path.Combine(localAppData, "uv", "cache"));
        yield return ("Go build cache", Path.Combine(localAppData, "go-build"));
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            yield return ("Maven local repository", Path.Combine(userProfile, ".m2", "repository"));
            yield return ("Gradle caches", Path.Combine(userProfile, ".gradle", "caches"));
        }
    }

    private static IEnumerable<CleanupTargetDefinition> GetDirectDeveloperCleanupTargets(
        bool hasDotnet,
        bool hasPip,
        bool hasNpm,
        bool hasYarn)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (!hasDotnet)
        {
            yield return ("NuGet HTTP v3 cache", Path.Combine(localAppData, "NuGet", "v3-cache"));
            yield return ("NuGet plugins cache", Path.Combine(localAppData, "NuGet", "plugins-cache"));
            yield return ("NuGet scratch", Path.Combine(localAppData, "Temp", "NuGetScratch"));
        }
        if (!hasPip)
        {
            yield return ("pip cache", Path.Combine(localAppData, "pip", "cache"));
        }
        if (!hasNpm)
        {
            yield return ("npm cache (LocalAppData)", Path.Combine(localAppData, "npm-cache"));
            yield return ("npm cache (AppData)", Path.Combine(appData, "npm-cache"));
        }
        if (!hasYarn)
        {
            yield return ("Yarn cache", Path.Combine(localAppData, "Yarn", "Cache"));
        }
        yield return ("uv cache", Path.Combine(localAppData, "uv", "cache"));
        yield return ("Go build cache", Path.Combine(localAppData, "go-build"));
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            yield return ("Maven local repository", Path.Combine(userProfile, ".m2", "repository"));
            yield return ("Gradle caches", Path.Combine(userProfile, ".gradle", "caches"));
        }
    }

    private static IEnumerable<CleanupTargetDefinition> GetToolJunkTargets(string userProfile)
    {
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            yield break;
        }

        // Android Studio / SDK disposable build caches only (never avd, debug.keystore, or adbkey)
        yield return ("Android build cache", Path.Combine(userProfile, ".android", "build-cache"));
        yield return ("Android cache", Path.Combine(userProfile, ".android", "cache"));

        // AI tool logs and scratch temp (never models, configs, conversations, or auth keys)
        yield return ("LM Studio logs", Path.Combine(userProfile, ".lmstudio", "logs"));
        yield return ("LM Studio cache", Path.Combine(userProfile, ".lmstudio", "cache"));
        yield return ("PaddleX temp", Path.Combine(userProfile, ".paddlex", "temp"));
        yield return new CleanupTargetDefinition("Claude debug logs", Path.Combine(userProfile, ".claude", "debug"), "*", TimeSpan.FromDays(7));
        yield return new CleanupTargetDefinition("Codex logs", Path.Combine(userProfile, ".codex", "log"), "*", TimeSpan.FromDays(7));
        yield return new CleanupTargetDefinition("Codex temp", Path.Combine(userProfile, ".codex", "tmp"), "*", TimeSpan.FromHours(24));

        // Lightweight dev tool caches under ~/.cache (no overlap with cleanup.aicaches)
        string[] safeDevCacheSubdirs = ["pip", "uv", "pre-commit", "eslint", "typescript", "node", "yarn", "npm", "go-build"];
        foreach (var subDir in safeDevCacheSubdirs)
        {
            yield return ($"User .cache ({subDir})", Path.Combine(userProfile, ".cache", subDir));
        }

        // Obsolete IDE extensions listed in .obsolete manifest
        foreach (var target in GetObsoleteExtensionTargets("VS Code obsolete extension", Path.Combine(userProfile, ".vscode", "extensions"), "Code"))
        {
            yield return target;
        }
        foreach (var target in GetObsoleteExtensionTargets("Antigravity IDE obsolete extension", Path.Combine(userProfile, ".antigravity-ide", "extensions"), "Antigravity"))
        {
            yield return target;
        }
    }

    private static IEnumerable<CleanupTargetDefinition> GetAiCacheTargets(string userProfile)
    {
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            yield break;
        }

        string[] aiAndRuntimeSubdirs =
        [
            "huggingface",
            "ms-playwright",
            "puppeteer",
            "torch",
            "whisper",
            "selenium",
            "clip",
            "paddle",
            "triton",
            "keras",
            "nltk_data",
            "transformers"
        ];

        foreach (var subDir in aiAndRuntimeSubdirs)
        {
            yield return ($"AI & runtime cache ({subDir})", Path.Combine(userProfile, ".cache", subDir));
        }

        yield return ("PaddleX pretrained models", Path.Combine(userProfile, ".paddlex", "official_models"));
    }

    internal static IEnumerable<CleanupTargetDefinition> GetObsoleteExtensionTargets(
        string labelPrefix,
        string extensionsRoot,
        string blockingProcessName)
    {
        var manifestPath = Path.Combine(extensionsRoot, ".obsolete");
        if (!Directory.Exists(extensionsRoot) || !File.Exists(manifestPath))
        {
            yield break;
        }

        Dictionary<string, bool>? entries;
        try
        {
            var json = File.ReadAllText(manifestPath);
            entries = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, bool>>(json);
        }
        catch
        {
            yield break;
        }

        if (entries is null || entries.Count == 0)
        {
            yield break;
        }

        foreach (var (extFolderName, isObsolete) in entries)
        {
            if (!isObsolete || string.IsNullOrWhiteSpace(extFolderName))
            {
                continue;
            }

            if (extFolderName.Contains('\\') ||
                extFolderName.Contains('/') ||
                extFolderName.Contains(':') ||
                extFolderName.Contains("..", StringComparison.Ordinal) ||
                extFolderName.StartsWith('.') ||
                !string.Equals(extFolderName, Path.GetFileName(extFolderName), StringComparison.Ordinal))
            {
                continue;
            }

            var candidate = Path.Combine(extensionsRoot, extFolderName);
            if (!Directory.Exists(candidate) || !PathSafetyService.IsPathWithinOrEqual(candidate, extensionsRoot))
            {
                continue;
            }

            yield return new CleanupTargetDefinition(
                $"{labelPrefix} ({extFolderName})",
                candidate,
                "*",
                null,
                Recurse: true,
                RemoveTargetDirectory: true,
                BlockingProcessName: blockingProcessName);
        }
    }

    private static IEnumerable<CleanupTargetDefinition> GetRecentFileTargets(string appData)
    {
        var recentRoot = Path.Combine(appData, "Microsoft", "Windows", "Recent");
        yield return new CleanupTargetDefinition("Recent documents", recentRoot, "*", null, Recurse: false);
        yield return new CleanupTargetDefinition("Automatic jump lists", Path.Combine(recentRoot, "AutomaticDestinations"), "*", null, Recurse: true);
        yield return new CleanupTargetDefinition("Custom jump lists", Path.Combine(recentRoot, "CustomDestinations"), "*", null, Recurse: true);
    }

    private static IEnumerable<CleanupTargetDefinition> GetBrowserTargets(string localAppData, string appData)
    {
        var chromiumRoots = new (string Name, string ProcessName, string Root)[]
        {
            ("Edge", "msedge", Path.Combine(localAppData, "Microsoft", "Edge", "User Data")),
            ("Chrome", "chrome", Path.Combine(localAppData, "Google", "Chrome", "User Data")),
            ("Brave", "brave", Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data")),
            ("Vivaldi", "vivaldi", Path.Combine(localAppData, "Vivaldi", "User Data")),
            ("Opera", "opera", Path.Combine(localAppData, "Opera Software", "Opera Stable")),
            ("Opera", "opera", Path.Combine(appData, "Opera Software", "Opera Stable")),
            ("Opera GX", "opera", Path.Combine(localAppData, "Opera Software", "Opera GX Stable")),
            ("Opera GX", "opera", Path.Combine(appData, "Opera Software", "Opera GX Stable"))
        };

        // Service Worker storage may contain offline web-app data, not disposable cache.
        string[] chromiumProfileCachePaths =
        [
            "Cache",
            "Code Cache",
            "GPUCache",
            "DawnCache",
            "DawnGraphiteCache",
            "DawnWebGPUCache",
            "Media Cache"
        ];

        string[] chromiumRootCachePaths =
        [
            "GrShaderCache",
            "GraphiteDawnCache",
            "ShaderCache",
            "BrowserMetrics",
            Path.Combine("Crashpad", "reports")
        ];

        foreach (var (name, processName, root) in chromiumRoots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var rootCachePath in chromiumRootCachePaths)
            {
                yield return new CleanupTargetDefinition(
                    $"{name} {rootCachePath}",
                    Path.Combine(root, rootCachePath),
                    BrowserProcessName: processName);
            }

            var profiles = GetChromiumProfileDirectories(root);
            foreach (var profile in profiles)
            {
                var profileName = Path.GetFileName(profile);
                foreach (var cachePath in chromiumProfileCachePaths)
                {
                    yield return new CleanupTargetDefinition(
                        $"{name} {profileName} {cachePath}",
                        Path.Combine(profile, cachePath),
                        BrowserProcessName: processName);
                }
            }
        }

        // Firefox stores caches in LocalAppData rather than Roaming AppData.
        var firefoxLocalProfiles = Path.Combine(localAppData, "Mozilla", "Firefox", "Profiles");
        if (Directory.Exists(firefoxLocalProfiles))
        {
            string[] firefoxCacheSubpaths = ["cache2", "startupCache", "jumpListCache", "thumbnails"];
            foreach (var profile in Directory.GetDirectories(firefoxLocalProfiles))
            {
                var profileName = Path.GetFileName(profile);
                foreach (var cacheSubpath in firefoxCacheSubpaths)
                {
                    yield return new CleanupTargetDefinition(
                        $"Firefox {profileName} {cacheSubpath}",
                        Path.Combine(profile, cacheSubpath),
                        BrowserProcessName: "firefox");
                }
            }
        }
    }

    private static IEnumerable<CleanupTargetDefinition> GetBrowserHistoryTargets(string localAppData, string appData)
    {
        string[] chromiumHistoryFiles = ["History", "History-journal", "Visited Links", "Top Sites", "Top Sites-journal"];

        foreach (var (browser, processName, profile) in GetChromiumProfiles(localAppData, appData))
        {
            foreach (var file in chromiumHistoryFiles)
            {
                yield return new CleanupTargetDefinition(
                    $"{browser} {Path.GetFileName(profile)} {file}",
                    Path.Combine(profile, file),
                    BrowserProcessName: processName);
            }
        }

        foreach (var profile in GetFirefoxProfiles(appData))
        {
            // places.sqlite also stores bookmarks. Never delete it to clear history.
            yield return new CleanupTargetDefinition(
                $"Firefox {Path.GetFileName(profile)} form history",
                Path.Combine(profile, "formhistory.sqlite"),
                BrowserProcessName: "firefox");
        }
    }

    private static IEnumerable<CleanupTargetDefinition> GetBrowserCookieAndSessionTargets(string localAppData, string appData)
    {
        foreach (var (browser, processName, profile) in GetChromiumProfiles(localAppData, appData))
        {
            var profileName = Path.GetFileName(profile);
            yield return new CleanupTargetDefinition($"{browser} {profileName} cookies", Path.Combine(profile, "Network", "Cookies"), BrowserProcessName: processName);
            yield return new CleanupTargetDefinition($"{browser} {profileName} cookies journal", Path.Combine(profile, "Network", "Cookies-journal"), BrowserProcessName: processName);
            yield return new CleanupTargetDefinition($"{browser} {profileName} legacy cookies", Path.Combine(profile, "Cookies"), BrowserProcessName: processName);
            yield return new CleanupTargetDefinition($"{browser} {profileName} legacy cookies journal", Path.Combine(profile, "Cookies-journal"), BrowserProcessName: processName);
            yield return new CleanupTargetDefinition($"{browser} {profileName} sessions", Path.Combine(profile, "Sessions"), BrowserProcessName: processName);
            yield return new CleanupTargetDefinition($"{browser} {profileName} session storage", Path.Combine(profile, "Session Storage"), BrowserProcessName: processName);
        }

        foreach (var profile in GetFirefoxProfiles(appData))
        {
            var profileName = Path.GetFileName(profile);
            yield return new CleanupTargetDefinition($"Firefox {profileName} cookies", Path.Combine(profile, "cookies.sqlite"), BrowserProcessName: "firefox");
            yield return new CleanupTargetDefinition($"Firefox {profileName} cookies wal", Path.Combine(profile, "cookies.sqlite-wal"), BrowserProcessName: "firefox");
            yield return new CleanupTargetDefinition($"Firefox {profileName} cookies shm", Path.Combine(profile, "cookies.sqlite-shm"), BrowserProcessName: "firefox");
            yield return new CleanupTargetDefinition($"Firefox {profileName} session", Path.Combine(profile, "sessionstore.jsonlz4"), BrowserProcessName: "firefox");
            yield return new CleanupTargetDefinition($"Firefox {profileName} session backups", Path.Combine(profile, "sessionstore-backups"), BrowserProcessName: "firefox");
        }
    }

    private static IEnumerable<string> GetChromiumProfileDirectories(string root)
    {
        return Directory.GetDirectories(root)
            .Where(path => Path.GetFileName(path).Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                           Path.GetFileName(path).StartsWith("Profile ", StringComparison.OrdinalIgnoreCase))
            .DefaultIfEmpty(root);
    }

    private static IEnumerable<(string Browser, string ProcessName, string Profile)> GetChromiumProfiles(string localAppData, string appData)
    {
        var chromiumRoots = new (string Browser, string ProcessName, string Root)[]
        {
            ("Edge", "msedge", Path.Combine(localAppData, "Microsoft", "Edge", "User Data")),
            ("Chrome", "chrome", Path.Combine(localAppData, "Google", "Chrome", "User Data")),
            ("Brave", "brave", Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data")),
            ("Vivaldi", "vivaldi", Path.Combine(localAppData, "Vivaldi", "User Data")),
            ("Opera", "opera", Path.Combine(appData, "Opera Software", "Opera Stable")),
            ("Opera GX", "opera", Path.Combine(appData, "Opera Software", "Opera GX Stable"))
        };

        foreach (var (browser, processName, root) in chromiumRoots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var profile in GetChromiumProfileDirectories(root))
            {
                yield return (browser, processName, profile);
            }
        }
    }

    private static IEnumerable<string> GetFirefoxProfiles(string appData)
    {
        var firefoxProfiles = Path.Combine(appData, "Mozilla", "Firefox", "Profiles");
        return Directory.Exists(firefoxProfiles)
            ? Directory.GetDirectories(firefoxProfiles)
            : [];
    }

    internal static IEnumerable<CleanupWarning> GetWarningDetails(string taskId, Func<string, bool>? isProcessRunningOverride = null)
    {
        if (taskId == "cleanup.temp")
            yield return new CleanupWarning("oldTemp", "Only temporary files created and modified more than 24 hours ago are eligible. In-use files are skipped.", []);
        if (taskId is "cleanup.browser" or "privacy.browserHistory" or "privacy.browserCookies")
        {
            string[] names = ["msedge", "chrome", "firefox", "brave", "vivaldi", "opera"];
            foreach (var processName in names)
            {
                var running = isProcessRunningOverride?.Invoke(processName) ?? IsProcessRunning(processName);
                if (running)
                {
                    yield return new CleanupWarning("browserRunning", $"{processName}.exe is running; its cleanup is skipped until it is closed.", [$"{processName}.exe"]);
                }
            }
        }

        if (taskId is "cleanup.windowsupdate" or "cleanup.windowsold")
        {
            yield return new CleanupWarning("highRisk", "High-risk cleanup: create a restore point before running.", []);
        }

        if (taskId == "cleanup.prefetch")
        {
            yield return new CleanupWarning("oldPrefetch", "Only Prefetch files older than 30 days are eligible; recent launch data is preserved.", []);
        }

        if (taskId == "cleanup.defenderlogs")
        {
            yield return new CleanupWarning("defenderLogs", "Protection history and quarantine are not included; only old support logs are eligible.", []);
        }

        if (taskId == "cleanup.windowslogs")
        {
            yield return new CleanupWarning("oldLogs", "Only Windows servicing and diagnostic logs older than 7 days are eligible.", []);
        }

        if (taskId == "cleanup.aicaches")
        {
            yield return new CleanupWarning("aiCaches", "Downloaded AI models and browser automation runtimes will be re-downloaded when needed.", []);
        }

        if (taskId is "cleanup.errorreports" or "cleanup.systemdumps")
        {
            yield return new CleanupWarning("diagnostics", "These diagnostic files may be useful when investigating recent Windows failures.", []);
        }
    }

    private bool IsBrowserProcessRunning(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        return ProcessRunningOverride?.Invoke(processName) ?? IsProcessRunning(processName);
    }

    private static bool IsProcessRunning(string name)
    {
        var processes = Process.GetProcessesByName(name);
        try { return processes.Length > 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private IEnumerable<string> GetPlannedCommands(string taskId)
    {
        if (taskId == "cleanup.diskcleanup")
        {
            yield return "cleanmgr.exe /sageset:7307";
            yield return "cleanmgr.exe /sagerun:7307";
            yield break;
        }

        if (taskId != "cleanup.dev")
        {
            yield break;
        }

        if (_commands.Exists("dotnet"))
        {
            yield return "dotnet nuget locals all --clear";
        }

        if (_commands.Exists("pip"))
        {
            yield return "pip cache purge";
        }

        if (_commands.Exists("npm"))
        {
            yield return "npm cache clean --force";
        }

        if (_commands.Exists("yarn"))
        {
            yield return "yarn cache clean";
        }
    }

    internal static (long Bytes, int Files) MeasureTargets(
        IEnumerable<CleanupTargetDefinition> targets,
        IReadOnlyList<string>? normalizedProtectedPaths,
        CancellationToken cancellationToken)
    {
        long totalBytes = 0;
        var totalFiles = 0;

        foreach (var target in DeduplicateTargets(targets))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ProtectedPathService.IntersectsProtectedTree(target.Path, normalizedProtectedPaths))
            {
                continue;
            }

            var preview = PreviewTarget(target, cancellationToken);
            if (!preview.Exists)
            {
                continue;
            }

            totalBytes += preview.Bytes;
            totalFiles += preview.FileCount;
        }

        return (totalBytes, totalFiles);
    }

    internal static IEnumerable<CleanupTargetDefinition> DeduplicateTargets(IEnumerable<CleanupTargetDefinition> targets)
    {
        var seen = new HashSet<(string Path, string Pattern, bool Recurse)>(TargetKeyComparer.Instance);
        foreach (var target in targets)
        {
            string normalized;
            try
            {
                normalized = Path.GetFullPath(target.Path)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                normalized = target.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }

            if (seen.Add((normalized, target.Pattern, target.Recurse)))
            {
                yield return target;
            }
        }
    }

    internal static CleanupTargetPreview PreviewTarget(string name, string path)
    {
        return PreviewTarget(new CleanupTargetDefinition(name, path), CancellationToken.None);
    }

    internal static CleanupTargetPreview PreviewTarget(
        CleanupTargetDefinition target,
        CancellationToken cancellationToken)
    {
        var name = target.Name;
        var path = target.Path;
        try
        {
            if (HasReparsePoint(path))
                return new CleanupTargetPreview(name, path, File.Exists(path) || Directory.Exists(path), 0, 0, "Skipped linked path");
            if (File.Exists(path))
            {
                if (IsProtectedRecentJumpListFile(path))
                {
                    return new CleanupTargetPreview(name, path, true, 0, 0, "Protected");
                }

                var file = new FileInfo(path);
                if (!MatchesTargetFilter(file, target))
                {
                    return new CleanupTargetPreview(name, path, true, 0, 0, "No eligible files");
                }
                return new CleanupTargetPreview(name, path, true, file.Length, 1, TargetStatus(target));
            }

            if (!Directory.Exists(path))
            {
                return new CleanupTargetPreview(name, path, false, 0, 0, "Not found");
            }

            var enumeration = target.Recurse ? RecursiveEnumeration : TopDirectoryOnlyEnumeration;
            long bytes = 0;
            var fileCount = 0;
            foreach (var file in Directory.EnumerateFiles(path, target.Pattern, enumeration))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsProtectedRecentJumpListFile(file))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(file);
                    if (!MatchesTargetFilter(info, target))
                    {
                        continue;
                    }
                    bytes += info.Length;
                    fileCount++;
                }
                catch
                {
                    // Locked or inaccessible files are counted as skipped during cleanup.
                }
            }

            return new CleanupTargetPreview(name, path, true, bytes, fileCount, TargetStatus(target));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new CleanupTargetPreview(name, path, Directory.Exists(path) || File.Exists(path), 0, 0, ex.Message);
        }
    }

    internal static (int Removed, int Skipped, long RemovedBytes) DeleteContents(
        CleanupTargetDefinition target,
        List<string> errors,
        CancellationToken cancellationToken,
        List<string>? messages = null)
    {
        var path = target.Path;
        var removed = 0;
        var skipped = 0;
        long removedBytes = 0;
        cancellationToken.ThrowIfCancellationRequested();
        if (HasReparsePoint(path))
        {
            errors.Add($"Skipped linked or inaccessible path: {path}");
            return (0, 1, 0);
        }

        if (File.Exists(path))
        {
            try
            {
                if (IsProtectedRecentJumpListFile(path))
                {
                    return (0, 1, 0);
                }

                var info = new FileInfo(path);
                if (!MatchesTargetFilter(info, target))
                {
                    return (0, 1, 0);
                }
                using var lease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
                if (!MatchesTargetFilter(new FileInfo(path), target)) return (0, 1, 0);
                var bytes = lease.Length;
                ClearReadOnlyAttribute(path);
                File.Delete(path);
                return (1, 0, bytes);
            }
            catch (IOException ex) when (IsSharingOrLockViolation(ex))
            {
                return (0, 1, 0);
            }
            catch (Exception ex)
            {
                errors.Add($"{path}: {ex.Message}");
                return (0, 1, 0);
            }
        }

        if (!Directory.Exists(path))
        {
            return (0, 0, 0);
        }

        var enumeration = target.Recurse ? RecursiveEnumeration : TopDirectoryOnlyEnumeration;
        List<string> files;
        List<string> dirs;
        try
        {
            files = Directory.EnumerateFiles(path, target.Pattern, enumeration).ToList();
            dirs = target.Pattern == "*" && target.Recurse
                ? Directory.EnumerateDirectories(path, "*", enumeration)
                    .OrderByDescending(directory => directory.Length)
                    .ToList()
                : [];
        }
        catch (UnauthorizedAccessException ex) when (!SystemStatusService.IsAdministrator())
        {
            messages?.Add($"Skipped {target.Name}: requires administrator permission ({ex.Message}).");
            return (0, 1, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add($"{path}: {ex.Message}");
            return (0, 1, 0);
        }

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Revalidate immediately before deletion, rather than trust an earlier scan.
                if (HasReparsePoint(file) || IsProtectedRecentJumpListFile(file) || !MatchesTargetFilter(new FileInfo(file), target))
                {
                    skipped++;
                    continue;
                }

                using var lease = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Delete);
                if (!MatchesTargetFilter(new FileInfo(file), target))
                {
                    skipped++;
                    continue;
                }
                var bytes = lease.Length;
                ClearReadOnlyAttribute(file);
                File.Delete(file);
                removed++;
                removedBytes += bytes;
            }
            catch (IOException ex) when (IsSharingOrLockViolation(ex))
            {
                skipped++;
            }
            catch (Exception ex)
            {
                skipped++;
                errors.Add($"{file}: {ex.Message}");
            }
        }

        foreach (var dir in dirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!HasReparsePoint(dir))
                {
                    ClearReadOnlyAttribute(dir);
                    Directory.Delete(dir, false);
                }
            }
            catch
            {
                // Directory not empty due to skipped files, or access denied.
            }
        }

        if (target.RemoveTargetDirectory && Directory.Exists(path) && !HasReparsePoint(path))
        {
            try
            {
                ClearReadOnlyAttribute(path);
                Directory.Delete(path, false);
            }
            catch
            {
                // Directory not empty due to skipped files, or access denied.
            }
        }

        return (removed, skipped, removedBytes);
    }

    internal static bool MatchesTargetFilter(FileInfo file, CleanupTargetDefinition target)
    {
        return target.MinimumAge is null ||
               (file.LastWriteTimeUtc <= DateTime.UtcNow - target.MinimumAge.Value &&
                file.CreationTimeUtc <= DateTime.UtcNow - target.MinimumAge.Value);
    }

    internal static bool IsProtectedRecentJumpListFile(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        return fileName.Equals("f01b4d95cf55d32a.automaticdestinations-ms", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("5b39b05c22c0cbb0.customdestinations-ms", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("f01b4d95cf55d32a.customdestinations-ms", StringComparison.OrdinalIgnoreCase);
    }

    private static void ClearReadOnlyAttribute(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
    }

    private static bool IsSharingOrLockViolation(IOException ex)
    {
        const int SharingViolation = unchecked((int)0x80070020);
        const int LockViolation = unchecked((int)0x80070021);
        return ex.HResult is SharingViolation or LockViolation;
    }

    private static bool HasReparsePoint(string path)
    {
        try
        {
            for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                if ((File.Exists(current) || Directory.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return true;
            }
            return false;
        }
        catch { return true; }
    }

    private static string TargetStatus(CleanupTargetDefinition target)
    {
        if (target.MinimumAge is not { } age)
        {
            return "Ready";
        }

        return age.TotalHours < 48
            ? $"Ready (older than {Math.Max(1, (int)age.TotalHours)} hours)"
            : $"Ready (older than {Math.Max(1, (int)age.TotalDays)} days)";
    }

    private static bool IsSafeFile(string path)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return PathSafetyService.IsPathWithinOrEqual(path, appData);
    }

    private static bool IsSafeCleanupPath(string path)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(fullPath) || fullPath.Length <= 3)
        {
            return false;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";

        var packagesRoot = Path.Combine(localAppData, "Packages").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.IsNullOrWhiteSpace(packagesRoot) &&
            Path.GetFileName(fullPath).Equals("TempState", StringComparison.OrdinalIgnoreCase))
        {
            var packageParent = Path.GetDirectoryName(fullPath);
            var rootCandidate = packageParent is null ? null : Path.GetDirectoryName(packageParent);
            if (!string.IsNullOrWhiteSpace(rootCandidate) &&
                rootCandidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Equals(packagesRoot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var dotCacheRoot = Path.Combine(userProfile, ".cache").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (PathSafetyService.IsPathWithinOrEqual(fullPath, dotCacheRoot) &&
                !fullPath.Equals(dotCacheRoot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string[] extensionRoots =
            [
                Path.Combine(userProfile, ".vscode", "extensions").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.Combine(userProfile, ".antigravity-ide", "extensions").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            ];
            foreach (var extRoot in extensionRoots)
            {
                if (PathSafetyService.IsPathWithinOrEqual(fullPath, extRoot) &&
                    !fullPath.Equals(extRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        string[] allowedRoots =
        [
            Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.Combine(windir, "Temp"),
            Path.Combine(localAppData, "SquirrelTemp"),
            Path.Combine(localAppData, "Microsoft", "Windows", "INetCache", "IE"),
            Path.Combine(localAppData, "D3DSCache"),
            Path.Combine(localAppData, "NVIDIA", "DXCache"),
            Path.Combine(localAppData, "NVIDIA", "GLCache"),
            Path.Combine(appData, "NVIDIA", "ComputeCache"),
            Path.Combine(programData, "NVIDIA Corporation", "NV_Cache"),
            Path.Combine(localAppData, "AMD", "DxCache"),
            Path.Combine(localAppData, "AMD", "DxcCache"),
            Path.Combine(localAppData, "AMD", "GLCache"),
            Path.Combine(localAppData, "AMD", "VkCache"),
            Path.Combine(localAppData, "Intel", "ShaderCache"),
            Path.Combine(localAppData, "Microsoft", "Windows", "Explorer"),
            Path.Combine(localAppData, "Microsoft", "Terminal Server Client", "Cache"),
            Path.Combine(localAppData, "CrashDumps"),
            Path.Combine(localAppData, "ElevatedDiagnostics"),
            Path.Combine(localAppData, "Microsoft", "Windows", "WER"),
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data"),
            Path.Combine(localAppData, "Google", "Chrome", "User Data"),
            Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data"),
            Path.Combine(localAppData, "Vivaldi", "User Data"),
            Path.Combine(localAppData, "Opera Software", "Opera Stable"),
            Path.Combine(appData, "Opera Software", "Opera Stable"),
            Path.Combine(localAppData, "Opera Software", "Opera GX Stable"),
            Path.Combine(appData, "Opera Software", "Opera GX Stable"),
            Path.Combine(localAppData, "Mozilla", "Firefox", "Profiles"),
            Path.Combine(appData, "Mozilla", "Firefox", "Profiles"),
            Path.Combine(appData, "Microsoft", "Windows", "Recent"),
            Path.Combine(windir, "SoftwareDistribution", "Download"),
            Path.Combine(windir, "SoftwareDistribution", "DeliveryOptimization"),
            Path.Combine(programData, "Microsoft", "Windows", "DeliveryOptimization", "Cache"),
            Path.Combine(programData, "Microsoft", "Windows", "WER"),
            Path.Combine(programData, "Microsoft", "Windows Defender", "Support"),
            Path.Combine(windir, "Prefetch"),
            Path.Combine(windir, "Minidump"),
            Path.Combine(windir, "MEMORY.DMP"),
            Path.Combine(windir, "Logs", "CBS"),
            Path.Combine(windir, "Logs", "DISM"),
            Path.Combine(windir, "Logs", "WindowsUpdate"),
            Path.Combine(windir, "Logs", "MeasuredBoot"),
            Path.Combine(windir, "Panther"),
            Path.Combine(systemDrive, "Windows.old"),
            Path.Combine(localAppData, "NuGet", "v3-cache"),
            Path.Combine(localAppData, "NuGet", "plugins-cache"),
            Path.Combine(localAppData, "Temp", "NuGetScratch"),
            Path.Combine(localAppData, "pip", "cache"),
            Path.Combine(localAppData, "npm-cache"),
            Path.Combine(appData, "npm-cache"),
            Path.Combine(localAppData, "Yarn", "Cache"),
            Path.Combine(localAppData, "uv", "cache"),
            Path.Combine(localAppData, "go-build"),
            Path.Combine(userProfile, ".android", "build-cache"),
            Path.Combine(userProfile, ".android", "cache"),
            Path.Combine(userProfile, ".lmstudio", "logs"),
            Path.Combine(userProfile, ".lmstudio", "cache"),
            Path.Combine(userProfile, ".paddlex", "temp"),
            Path.Combine(userProfile, ".paddlex", "official_models"),
            Path.Combine(userProfile, ".claude", "debug"),
            Path.Combine(userProfile, ".codex", "log"),
            Path.Combine(userProfile, ".codex", "tmp"),
            Path.Combine(userProfile, ".m2", "repository"),
            Path.Combine(userProfile, ".gradle", "caches")
        ];

        return allowedRoots.Any(root => PathSafetyService.IsPathWithinOrEqual(fullPath, root));
    }

    private static (string FileName, string Arguments) SplitCommand(string command)
    {
        var trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            var nextQuote = trimmed.IndexOf('"', 1);
            if (nextQuote > 0)
            {
                var exe = trimmed.Substring(1, nextQuote - 1);
                var args = trimmed.Substring(nextQuote + 1).Trim();
                return (exe, args);
            }
        }

        var firstSpace = trimmed.IndexOf(' ', StringComparison.Ordinal);
        return firstSpace < 0
            ? (trimmed, string.Empty)
            : (trimmed[..firstSpace], trimmed[(firstSpace + 1)..]);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    private sealed class TargetKeyComparer : IEqualityComparer<(string Path, string Pattern, bool Recurse)>
    {
        public static readonly TargetKeyComparer Instance = new();

        public bool Equals((string Path, string Pattern, bool Recurse) x, (string Path, string Pattern, bool Recurse) y) =>
            x.Recurse == y.Recurse &&
            string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Pattern, y.Pattern, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Path, string Pattern, bool Recurse) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Pattern),
                obj.Recurse);
    }

    internal readonly record struct RecycleBinInfo(long Bytes, long ItemCount);

    internal sealed record CleanupTargetDefinition(
        string Name,
        string Path,
        string Pattern = "*",
        TimeSpan? MinimumAge = null,
        bool Recurse = true,
        string? BrowserProcessName = null,
        bool RemoveTargetDirectory = false,
        string? BlockingProcessName = null)
    {
        public static implicit operator CleanupTargetDefinition((string Name, string Path) target) =>
            new(target.Name, target.Path);
    }
}

