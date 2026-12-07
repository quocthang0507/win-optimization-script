param(
    [switch]$Compile,
    [switch]$Preview
)

# Check for Administrator privileges
if (-not ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole] "Administrator")) {
    Write-Host "This script must be run as Administrator." -ForegroundColor Red
    Write-Host "Right-click the file and choose 'Run with PowerShell (Admin)'." -ForegroundColor Yellow
    Pause
    exit
}

# Enable UTF-8 output for proper character display
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Pause-ForUser {
    param(
        [string]$Message = "Press Enter to return to the menu"
    )
    [void](Read-Host $Message)
}

function Write-OperationReport {
    param(
        [string]$ActionName,
        [bool]$PreviewMode,
        [string[]]$Messages
    )
    try {
        $repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
        if ([string]::IsNullOrWhiteSpace($repoRoot) -or -not (Test-Path -LiteralPath $repoRoot)) {
            $repoRoot = $PSScriptRoot
        }
        $logsDir = Join-Path $repoRoot "logs"
        if (-not (Test-Path -LiteralPath $logsDir)) {
            New-Item -ItemType Directory -Path $logsDir -Force | Out-Null
        }
        $stamp = (Get-Date).ToString("yyyyMMdd-HHmmss")
        $reportPath = Join-Path $logsDir "cli-report-$stamp.json"
        $payload = [ordered]@{
            timestamp   = (Get-Date).ToString("o")
            action      = $ActionName
            previewMode = $PreviewMode
            messages    = @($Messages)
        }
        $payload | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $reportPath -Encoding UTF8
    }
    catch {
        # Best-effort logging
    }
}

function Invoke-Spinner {
    param(
        [string]$Message,
        [ScriptBlock]$ScriptBlock,
        [object[]]$Arguments = @(),
        [ScriptBlock]$InitializationScript = $null,
        [switch]$SupportsPreview
    )

    $isPreview = [bool]$script:Preview
    if ($isPreview -and -not $SupportsPreview) {
        Write-Host "[PREVIEW] Would execute: $Message" -ForegroundColor Cyan
        Write-OperationReport -ActionName $Message -PreviewMode $true -Messages @("Preview only: $Message")
        return
    }

    $effectiveArgs = $Arguments
    if ($SupportsPreview -and $effectiveArgs.Count -eq 0) {
        $effectiveArgs = @($isPreview)
    }

    $displayPrefix = if ($isPreview) { "[PREVIEW] $Message" } else { $Message }
    Write-Host -NoNewline "$displayPrefix ["
    $spinner = @('-', '\', '|', '/')
    $i = 0

    $runspace = $null
    $ps = $null
    $outputLines = @()
    $infoLines = @()
    $warningLines = @()
    $errorLines = @()

    try {
        # Run in an in-process STA runspace so Windows PowerShell 5.1 does not hit CreateProcess's 32 KB -EncodedCommand limit.
        $runspace = [runspacefactory]::CreateRunspace()
        $runspace.ApartmentState = [System.Threading.ApartmentState]::STA
        $runspace.ThreadOptions = [System.Management.Automation.Runspaces.PSThreadOptions]::ReuseThread
        $runspace.Open()

        $ps = [powershell]::Create()
        $ps.Runspace = $runspace

        if ($null -ne $InitializationScript) {
            [void]$ps.AddScript($InitializationScript.ToString(), $false)
            [void]$ps.Invoke()
            if ($ps.Streams.Error.Count -gt 0) {
                $errorLines += @($ps.Streams.Error | ForEach-Object { "$_" })
            }
            $ps.Commands.Clear()
        }

        [void]$ps.AddScript($ScriptBlock.ToString())
        foreach ($arg in @($effectiveArgs)) {
            [void]$ps.AddArgument($arg)
        }

        $asyncResult = $ps.BeginInvoke()
        while (-not $asyncResult.IsCompleted) {
            Write-Host -NoNewline ("`b" + $spinner[$i])
            $i = ($i + 1) % $spinner.Count
            Start-Sleep -Milliseconds 100
        }

        $outputLines = @($ps.EndInvoke($asyncResult))
        $infoLines = @($ps.Streams.Information | ForEach-Object { "$($_.MessageData)" })
        $warningLines = @($ps.Streams.Warning | ForEach-Object { "$_" })
        $errorLines += @($ps.Streams.Error | ForEach-Object { "$_" })
    }
    catch {
        $errorLines += @($_.Exception.Message)
    }
    finally {
        if ($null -ne $ps) { $ps.Dispose() }
        if ($null -ne $runspace) {
            try { $runspace.Close() } catch { }
            $runspace.Dispose()
        }
    }

    if ($errorLines.Count -gt 0 -and $outputLines.Count -eq 0 -and $infoLines.Count -eq 0) {
        Write-Host -NoNewline "`b] Failed." -ForegroundColor Red
    }
    else {
        Write-Host -NoNewline "`b] Done." -ForegroundColor Green
    }
    Write-Host ""

    foreach ($line in $outputLines) { Write-Host $line }
    foreach ($line in $infoLines) { Write-Host $line }
    foreach ($line in $warningLines) { Write-Host $line -ForegroundColor Yellow }
    foreach ($line in $errorLines) { Write-Host $line -ForegroundColor Red }

    $reportLines = @()
    $reportLines += @($outputLines | ForEach-Object { "$_" })
    $reportLines += @($infoLines | ForEach-Object { "$_" })
    $reportLines += @($warningLines | ForEach-Object { "WARN: $_" })
    $reportLines += @($errorLines | ForEach-Object { "ERROR: $_" })
    Write-OperationReport -ActionName $Message -PreviewMode $isPreview -Messages $reportLines
}

function Write-Rule {
    param(
        [int]$Width = 50,
        [ConsoleColor]$Color = [ConsoleColor]::DarkGray
    )
    Write-Host ("=" * $Width) -ForegroundColor $Color
}

function Write-Title {
    param(
        [string]$Text,
        [string]$Subtitle
    )

    $Host.UI.RawUI.WindowTitle = $Text
    Clear-Host
    Write-Rule
    Write-Host (" {0} " -f $Text.ToUpperInvariant()) -ForegroundColor Cyan
    if ($Subtitle) {
        Write-Host (" {0} " -f $Subtitle) -ForegroundColor DarkGray
    }
    Write-Rule
}

function Write-Section {
    param(
        [Parameter(Mandatory)]
        [string]$Title
    )
    Write-Host "[$Title]" -ForegroundColor Magenta
}

function Get-OrderedMenuItems {
    $orderedItems = foreach ($group in $script:MenuGroupOrder) {
        if ($group -eq 'Exit') { continue }

        $script:MenuItemsRaw | Where-Object { $_.Group -eq $group }
    }

    @($orderedItems)
}

function Get-DirectoryCleanupInitializationScript {
    {
        function Format-SizeBytes {
            param([int64]$Bytes)
            if ($Bytes -ge 1GB) { return ("{0:N2} GB" -f ($Bytes / 1GB)) }
            if ($Bytes -ge 1MB) { return ("{0:N2} MB" -f ($Bytes / 1MB)) }
            if ($Bytes -ge 1KB) { return ("{0:N2} KB" -f ($Bytes / 1KB)) }
            return ("{0} B" -f $Bytes)
        }

        function Test-HasReparsePoint {
            param([string]$Path)
            try {
                if ([string]::IsNullOrWhiteSpace($Path)) { return $true }
                $current = [System.IO.Path]::GetFullPath($Path)
                while (-not [string]::IsNullOrEmpty($current)) {
                    if ([System.IO.File]::Exists($current) -or [System.IO.Directory]::Exists($current)) {
                        $attrs = [System.IO.File]::GetAttributes($current)
                        if (($attrs -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                            return $true
                        }
                    }
                    $current = [System.IO.Path]::GetDirectoryName($current)
                }
                return $false
            }
            catch {
                return $true
            }
        }

        function Clear-DirectoryContents {
            param(
                [Parameter(Mandatory)]
                [string]$Path,
                [string]$Pattern = '*',
                [double]$MinAgeHours = 0,
                [switch]$NoRecurse,
                [switch]$RemoveTargetDir,
                [switch]$PreviewOnly,
                [string[]]$ExcludeFileNames = @()
            )

            if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path)) {
                return [pscustomobject]@{
                    Exists       = $false
                    FileCount    = 0
                    SkippedCount = 0
                    FreedBytes   = [int64]0
                }
            }

            if (Test-HasReparsePoint -Path $Path) {
                return [pscustomobject]@{
                    Exists       = $true
                    FileCount    = 0
                    SkippedCount = 1
                    FreedBytes   = [int64]0
                }
            }

            $excludeLookup = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
            foreach ($exName in $ExcludeFileNames) {
                if (-not [string]::IsNullOrWhiteSpace($exName)) {
                    [void]$excludeLookup.Add($exName)
                }
            }

            $cutoffUtc = if ($MinAgeHours -gt 0) { [DateTime]::UtcNow.AddHours(-$MinAgeHours) } else { $null }

            $gciParams = @{
                LiteralPath = $Path
                Filter      = $Pattern
                File        = $true
                Force       = $true
                ErrorAction = 'SilentlyContinue'
            }
            if (-not $NoRecurse) {
                $gciParams['Recurse'] = $true
            }

            $files = @(Get-ChildItem @gciParams)
            $actionCount = 0
            $skippedCount = 0
            [int64]$actionBytes = 0

            foreach ($file in $files) {
                if ($excludeLookup.Contains($file.Name)) {
                    $skippedCount++
                    continue
                }

                if (($file.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 -or
                    (Test-HasReparsePoint -Path $file.FullName)) {
                    $skippedCount++
                    continue
                }

                if ($null -ne $cutoffUtc) {
                    if ($file.LastWriteTimeUtc -gt $cutoffUtc -or $file.CreationTimeUtc -gt $cutoffUtc) {
                        $skippedCount++
                        continue
                    }
                }

                if ($PreviewOnly) {
                    $actionCount++
                    $actionBytes += [int64]$file.Length
                }
                else {
                    try {
                        if (($file.Attributes -band [System.IO.FileAttributes]::ReadOnly) -ne 0) {
                            $file.Attributes = ($file.Attributes -band (-bnot [System.IO.FileAttributes]::ReadOnly))
                        }
                        $fileLen = [int64]$file.Length
                        [System.IO.File]::Delete($file.FullName)
                        $actionCount++
                        $actionBytes += $fileLen
                    }
                    catch {
                        $skippedCount++
                    }
                }
            }

            if (-not $PreviewOnly -and $Pattern -eq '*' -and -not $NoRecurse) {
                $dirs = @(Get-ChildItem -LiteralPath $Path -Directory -Recurse -Force -ErrorAction SilentlyContinue |
                    Sort-Object -Property { $_.FullName.Length } -Descending)
                foreach ($dir in $dirs) {
                    try {
                        if (-not (Test-HasReparsePoint -Path $dir.FullName)) {
                            if (($dir.Attributes -band [System.IO.FileAttributes]::ReadOnly) -ne 0) {
                                $dir.Attributes = ($dir.Attributes -band (-bnot [System.IO.FileAttributes]::ReadOnly))
                            }
                            [System.IO.Directory]::Delete($dir.FullName, $false)
                        }
                    }
                    catch {
                        # Ignore non-empty or locked directories
                    }
                }

                if ($RemoveTargetDir -and (Test-Path -LiteralPath $Path) -and -not (Test-HasReparsePoint -Path $Path)) {
                    try {
                        $targetInfo = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
                        if ($null -ne $targetInfo -and (($targetInfo.Attributes -band [System.IO.FileAttributes]::ReadOnly) -ne 0)) {
                            $targetInfo.Attributes = ($targetInfo.Attributes -band (-bnot [System.IO.FileAttributes]::ReadOnly))
                        }
                        [System.IO.Directory]::Delete($Path, $false)
                    }
                    catch {
                        # Ignore non-empty or locked target directory
                    }
                }
            }

            return [pscustomobject]@{
                Exists       = $true
                FileCount    = $actionCount
                SkippedCount = $skippedCount
                FreedBytes   = [int64]$actionBytes
            }
        }

        function Measure-TargetPaths {
            param([string[]]$Paths)
            [int64]$totalBytes = 0
            $totalFiles = 0
            foreach ($p in ($Paths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)) {
                if ((Test-Path -LiteralPath $p) -and -not (Test-HasReparsePoint -Path $p)) {
                    $items = @(Get-ChildItem -LiteralPath $p -Recurse -File -Force -ErrorAction SilentlyContinue)
                    foreach ($item in $items) {
                        $totalFiles++
                        $totalBytes += [int64]$item.Length
                    }
                }
            }
            return [pscustomobject]@{
                Files = $totalFiles
                Bytes = [int64]$totalBytes
            }
        }

        function Get-ObsoleteExtensionTargets {
            param(
                [string]$ExtensionsRoot,
                [string]$BlockingProcessName
            )

            $manifestPath = Join-Path $ExtensionsRoot ".obsolete"
            if (-not (Test-Path -LiteralPath $ExtensionsRoot) -or -not (Test-Path -LiteralPath $manifestPath)) {
                return @()
            }

            try {
                $rawJson = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 -ErrorAction Stop
                if ([string]::IsNullOrWhiteSpace($rawJson)) { return @() }
                $manifest = $rawJson | ConvertFrom-Json -ErrorAction Stop
            }
            catch {
                return @()
            }

            if ($null -eq $manifest) { return @() }

            $normalizedRoot = [System.IO.Path]::GetFullPath($ExtensionsRoot).TrimEnd('\', '/')
            $results = @()

            foreach ($prop in $manifest.PSObject.Properties) {
                $extName = $prop.Name
                $isObsolete = ($prop.Value -eq $true)
                if (-not $isObsolete -or [string]::IsNullOrWhiteSpace($extName)) { continue }

                if ($extName.Contains('\') -or
                    $extName.Contains('/') -or
                    $extName.Contains(':') -or
                    $extName.Contains('..') -or
                    $extName.StartsWith('.') -or
                    $extName -ne [System.IO.Path]::GetFileName($extName)) {
                    continue
                }

                $candidate = Join-Path $ExtensionsRoot $extName
                if (-not (Test-Path -LiteralPath $candidate)) { continue }
                $fullCandidate = [System.IO.Path]::GetFullPath($candidate)
                if (-not $fullCandidate.StartsWith(($normalizedRoot + "\"), [System.StringComparison]::OrdinalIgnoreCase)) {
                    continue
                }

                $results += [pscustomobject]@{
                    Name                = $extName
                    Path                = $fullCandidate
                    BlockingProcessName = $BlockingProcessName
                }
            }

            return $results
        }

        function Get-RecycleBinStats {
            if (-not ('WinOptCliRecycleBin' -as [type])) {
                Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class WinOptCliRecycleBin {
    [StructLayout(LayoutKind.Sequential)]
    public struct SHQUERYRBINFO {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SHQueryRecycleBinW(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    public static long[] Query() {
        var info = new SHQUERYRBINFO();
        info.cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO));
        int hr = SHQueryRecycleBinW(null, ref info);
        if (hr >= 0) {
            return new long[] { Math.Max(0L, info.i64Size), Math.Max(0L, info.i64NumItems) };
        }
        return new long[] { 0L, 0L };
    }
}
"@ -ErrorAction SilentlyContinue
            }

            if ('WinOptCliRecycleBin' -as [type]) {
                try {
                    $res = [WinOptCliRecycleBin]::Query()
                    return [pscustomobject]@{
                        Bytes     = [int64]$res[0]
                        ItemCount = [int64]$res[1]
                    }
                }
                catch { }
            }

            return [pscustomobject]@{
                Bytes     = [int64]0
                ItemCount = [int64]0
            }
        }

        function Get-SafeToolJunkList {
            $userProfile = $env:USERPROFILE
            $targets = @()

            # Android Studio build caches only (never avd, debug.keystore, or adbkey)
            $targets += [pscustomobject]@{ Name = "Android build-cache"; Path = (Join-Path $userProfile ".android\build-cache"); MinAgeHours = 0; RemoveDir = $false; BlockingProc = $null }
            $targets += [pscustomobject]@{ Name = "Android cache"; Path = (Join-Path $userProfile ".android\cache"); MinAgeHours = 0; RemoveDir = $false; BlockingProc = $null }

            # AI tool logs & scratch temp (never models, configs, conversations, or keys)
            $targets += [pscustomobject]@{ Name = "LM Studio logs"; Path = (Join-Path $userProfile ".lmstudio\logs"); MinAgeHours = 0; RemoveDir = $false; BlockingProc = $null }
            $targets += [pscustomobject]@{ Name = "LM Studio cache"; Path = (Join-Path $userProfile ".lmstudio\cache"); MinAgeHours = 0; RemoveDir = $false; BlockingProc = $null }
            $targets += [pscustomobject]@{ Name = "PaddleX temp"; Path = (Join-Path $userProfile ".paddlex\temp"); MinAgeHours = 0; RemoveDir = $false; BlockingProc = $null }
            $targets += [pscustomobject]@{ Name = "Claude debug logs (>7d)"; Path = (Join-Path $userProfile ".claude\debug"); MinAgeHours = 168; RemoveDir = $false; BlockingProc = $null }
            $targets += [pscustomobject]@{ Name = "Codex logs (>7d)"; Path = (Join-Path $userProfile ".codex\log"); MinAgeHours = 168; RemoveDir = $false; BlockingProc = $null }
            $targets += [pscustomobject]@{ Name = "Codex temp (>24h)"; Path = (Join-Path $userProfile ".codex\tmp"); MinAgeHours = 24; RemoveDir = $false; BlockingProc = $null }

            # Lightweight dev tool caches under ~/.cache (zero overlap with heavy AI model caches)
            foreach ($subDir in @('pip', 'uv', 'pre-commit', 'eslint', 'typescript', 'node', 'yarn', 'npm', 'go-build')) {
                $targets += [pscustomobject]@{ Name = "User .cache ($subDir)"; Path = (Join-Path $userProfile ".cache\$subDir"); MinAgeHours = 0; RemoveDir = $false; BlockingProc = $null }
            }

            # Obsolete IDE extensions from .obsolete manifest
            foreach ($ext in (Get-ObsoleteExtensionTargets -ExtensionsRoot (Join-Path $userProfile ".vscode\extensions") -BlockingProcessName "Code")) {
                $targets += [pscustomobject]@{ Name = "VS Code obsolete ($($ext.Name))"; Path = $ext.Path; MinAgeHours = 0; RemoveDir = $true; BlockingProc = $ext.BlockingProcessName }
            }
            foreach ($ext in (Get-ObsoleteExtensionTargets -ExtensionsRoot (Join-Path $userProfile ".antigravity-ide\extensions") -BlockingProcessName "Antigravity")) {
                $targets += [pscustomobject]@{ Name = "Antigravity obsolete ($($ext.Name))"; Path = $ext.Path; MinAgeHours = 0; RemoveDir = $true; BlockingProc = $ext.BlockingProcessName }
            }

            return $targets
        }
    }
}

$script:MenuTitle = "System Maintenance Tool"
$script:MenuSubtitle = "Run tasks by number (or 'q' to quit)"
$script:MenuGroupOrder = @('Quick Cleanup', 'Deep Cleanup', 'Optimization', 'Repair', 'Software', 'Network', 'Privacy', 'Info', 'Exit')
$script:MenuItemsRaw = @(
    [pscustomobject]@{ Group = 'Quick Cleanup'; Risk = 'Safe'; Label = '1-Click Safe Cleanup (Temp >24h + Thumbnails + Dev/IDE Junk)'; Action = { Run-OneClickSafeCleanup } }
    [pscustomobject]@{ Group = 'Quick Cleanup'; Risk = 'Safe'; Label = 'Clean temporary files (>24h, Store apps, Squirrel, INetCache)'; Action = { Clean-TempFiles } }
    [pscustomobject]@{ Group = 'Quick Cleanup'; Risk = 'Safe'; Label = 'Clean Thumbnail & RDP bitmap caches'; Action = { Clean-ThumbnailCaches } }
    [pscustomobject]@{ Group = 'Quick Cleanup'; Risk = 'Safe'; Label = 'Clean Dev/IDE/AI junk (.android cache, obsolete ext, AI logs)'; Action = { Clean-DevToolJunk } }
    [pscustomobject]@{ Group = 'Quick Cleanup'; Risk = 'Safe'; Label = 'Clean GPU & DirectX shader caches (NVIDIA, AMD, Intel)'; Action = { Clean-GpuShaderCaches } }
    [pscustomobject]@{ Group = 'Quick Cleanup'; Risk = 'Medium'; Label = 'Clear browser cache (Edge, Chrome, Firefox, Brave, Vivaldi, Opera)'; Action = { Clear-BrowserCache } }
    [pscustomobject]@{ Group = 'Quick Cleanup'; Risk = 'Safe'; Label = 'Empty Recycle Bin (with size & item report)'; Action = { Empty-RecycleBin } }
    [pscustomobject]@{ Group = 'Quick Cleanup'; Risk = 'Safe'; Label = 'Clear clipboard contents'; Action = { Clear-Clipboard } }

    [pscustomobject]@{ Group = 'Deep Cleanup'; Risk = 'Medium'; Label = 'Run Disk Cleanup (automatic)'; Action = { Run-DiskCleanupAuto } }
    [pscustomobject]@{ Group = 'Deep Cleanup'; Risk = 'Medium'; Label = 'Run Disk Cleanup (GUI)'; Action = { Run-DiskCleanupGUI } }
    [pscustomobject]@{ Group = 'Deep Cleanup'; Risk = 'Medium'; Label = 'Clean developer caches (NuGet, pip, npm, yarn, uv, Go, Maven, Gradle)'; Action = { Clean-DeveloperCaches } }
    [pscustomobject]@{ Group = 'Deep Cleanup'; Risk = 'Medium'; Label = 'Clean AI Model & Runtime caches (.cache/huggingface, torch, playwright, paddlex)'; Action = { Clean-AiModelCaches } }
    [pscustomobject]@{ Group = 'Deep Cleanup'; Risk = 'Medium'; Label = 'Clean Windows servicing & diagnostic logs (>7d: CBS, DISM, Panther)'; Action = { Clean-WindowsServicingLogs } }
    [pscustomobject]@{ Group = 'Deep Cleanup'; Risk = 'High'; Label = 'Clear Windows Update cache'; Action = { Clear-WindowsUpdateCache } }
    [pscustomobject]@{ Group = 'Deep Cleanup'; Risk = 'High'; Label = 'Clear Windows Event Logs'; Action = { Clear-EventLogs } }
    [pscustomobject]@{ Group = 'Deep Cleanup'; Risk = 'High'; Label = 'Remove old Windows installation files'; Action = { Remove-OldWindowsFiles } }

    [pscustomobject]@{ Group = 'Optimization'; Risk = 'Safe'; Label = 'Optimize drives (Trim/Defrag)'; Action = { Optimize-Drives } }
    [pscustomobject]@{ Group = 'Optimization'; Risk = 'Medium'; Label = 'Disable Hibernation (reclaim GBs of space)'; Action = { Disable-Hibernation } }

    [pscustomobject]@{ Group = 'Repair'; Risk = 'Medium'; Label = 'Repair system issues using DISM'; Action = { Run-DISMRepair } }
    [pscustomobject]@{ Group = 'Repair'; Risk = 'Safe'; Label = 'Run System File Checker (sfc /scannow)'; Action = { Run-SFCScan } }
    [pscustomobject]@{ Group = 'Repair'; Risk = 'Safe'; Label = 'Restart Windows Explorer'; Action = { Restart-Explorer } }

    [pscustomobject]@{ Group = 'Software'; Risk = 'Medium'; Label = "Update software (winget upgrade --all)"; Action = { Run-WingetUpgrade } }
    [pscustomobject]@{ Group = 'Software'; Risk = 'Safe'; Label = 'Quick compile this tool to EXE'; Action = { Compile-UtilitiesToExe } }

    [pscustomobject]@{ Group = 'Network'; Risk = 'Safe'; Label = 'Flush DNS cache'; Action = { Flush-DNS } }

    [pscustomobject]@{ Group = 'Info'; Risk = 'Safe'; Label = 'Check system uptime'; Action = { Show-Uptime } }

    [pscustomobject]@{ Group = 'Privacy'; Risk = 'Medium'; Label = 'Clear PowerShell command history'; Action = { Clear-History } }
    [pscustomobject]@{ Group = 'Privacy'; Risk = 'Safe'; Label = 'Clear Start/Taskbar recent list (preserves Quick Access pins)'; Action = { Clear-StartTaskbarRecentList } }

    [pscustomobject]@{ Group = 'Exit'; Risk = 'Safe'; Label = 'Exit'; Action = { } }
)

function Show-FullMenu {
    $subtitle = if ($script:Preview) { "$($script:MenuSubtitle) [PREVIEW DRY-RUN MODE]" } else { $script:MenuSubtitle }
    Write-Title -Text $script:MenuTitle -Subtitle $subtitle

    $flatItems = Get-OrderedMenuItems
    $i = 1
    foreach ($group in $script:MenuGroupOrder) {
        if ($group -eq 'Exit') { continue }

        $items = @($flatItems | Where-Object { $_.Group -eq $group })
        if ($items.Count -gt 0) {
            Write-Host " [$group]" -ForegroundColor Magenta
            foreach ($item in $items) {
                $riskBadge = if ($item.Risk) { "[$($item.Risk)]" } else { "[Safe]" }
                Write-Host (" {0}  {1,-8} {2}" -f $i.ToString().PadLeft(2), $riskBadge, $item.Label)
                $i++
            }
            Write-Host ""
        }
    }
    Write-Host "  0  Exit" -ForegroundColor DarkGray
    Write-Rule
}

function Run-OneClickSafeCleanup {
    Invoke-Spinner -Message "Running 1-Click Safe Cleanup" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)

        [int64]$totalBytes = 0
        $totalFiles = 0
        $totalSkipped = 0

        # 1. Temp files > 24h
        $tempPaths = @(
            $env:TEMP,
            "$env:WINDIR\Temp",
            (Join-Path $env:LOCALAPPDATA "SquirrelTemp"),
            (Join-Path $env:LOCALAPPDATA "Microsoft\Windows\INetCache\IE")
        )
        $packagesRoot = Join-Path $env:LOCALAPPDATA "Packages"
        if (Test-Path -LiteralPath $packagesRoot) {
            foreach ($pkg in @(Get-ChildItem -LiteralPath $packagesRoot -Directory -ErrorAction SilentlyContinue)) {
                $tempState = Join-Path $pkg.FullName "TempState"
                if (Test-Path -LiteralPath $tempState) { $tempPaths += $tempState }
            }
        }
        [int64]$tempBytes = 0; $tempCount = 0
        foreach ($tp in ($tempPaths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)) {
            $res = Clear-DirectoryContents -Path $tp -MinAgeHours 24 -PreviewOnly:$IsPreview
            $tempBytes += $res.FreedBytes; $tempCount += $res.FileCount; $totalSkipped += $res.SkippedCount
        }
        $totalBytes += $tempBytes; $totalFiles += $tempCount
        Write-Output ("  - Temporary files (>24h): {0} ({1:N0} files)" -f (Format-SizeBytes $tempBytes), $tempCount)

        # 2. Thumbnails & RDP caches
        [int64]$thumbBytes = 0; $thumbCount = 0
        $thumbTargets = @(
            @{ Path = (Join-Path $env:LOCALAPPDATA "Microsoft\Windows\Explorer"); Pattern = "thumbcache_*.db" },
            @{ Path = (Join-Path $env:LOCALAPPDATA "Microsoft\Terminal Server Client\Cache"); Pattern = "*.bmc" },
            @{ Path = (Join-Path $env:LOCALAPPDATA "Microsoft\Terminal Server Client\Cache"); Pattern = "*.bin" }
        )
        foreach ($tt in $thumbTargets) {
            $res = Clear-DirectoryContents -Path $tt.Path -Pattern $tt.Pattern -NoRecurse -PreviewOnly:$IsPreview
            $thumbBytes += $res.FreedBytes; $thumbCount += $res.FileCount; $totalSkipped += $res.SkippedCount
        }
        $totalBytes += $thumbBytes; $totalFiles += $thumbCount
        Write-Output ("  - Thumbnail & RDP caches: {0} ({1:N0} files)" -f (Format-SizeBytes $thumbBytes), $thumbCount)

        # 3. Safe Dev / IDE / AI Tool Junk
        [int64]$junkBytes = 0; $junkCount = 0
        foreach ($tj in (Get-SafeToolJunkList)) {
            if (-not [string]::IsNullOrWhiteSpace($tj.BlockingProc) -and
                (Get-Process -Name $tj.BlockingProc -ErrorAction SilentlyContinue)) {
                $totalSkipped++
                Write-Output ("  - Skipped {0}: {1}.exe is running." -f $tj.Name, $tj.BlockingProc)
                continue
            }
            $res = Clear-DirectoryContents -Path $tj.Path -MinAgeHours $tj.MinAgeHours -RemoveTargetDir:$tj.RemoveDir -PreviewOnly:$IsPreview
            $junkBytes += $res.FreedBytes; $junkCount += $res.FileCount; $totalSkipped += $res.SkippedCount
        }
        $totalBytes += $junkBytes; $totalFiles += $junkCount
        Write-Output ("  - Safe Dev/IDE/AI tool junk: {0} ({1:N0} files)" -f (Format-SizeBytes $junkBytes), $junkCount)

        $verb = if ($IsPreview) { "Estimated reclaimable" } else { "Total freed" }
        Write-Output ("{0}: {1} ({2:N0} files, {3:N0} skipped)." -f $verb, (Format-SizeBytes $totalBytes), $totalFiles, $totalSkipped)
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)
    Pause-ForUser
}

function Optimize-Drives {
    Invoke-Spinner -Message "Optimizing drives (Trim/Defrag)" -ScriptBlock {
        $drives = Get-Volume | Where-Object { $_.DriveLetter -ne $null -and $_.DriveType -eq 'Fixed' }
        foreach ($drive in $drives) {
            Write-Output "Optimizing $($drive.DriveLetter): ($($drive.FileSystemLabel))..."
            # -ReTrim for SSDs, -Defrag for HDDs (Optimize-Volume handles this automatically)
            Optimize-Volume -DriveLetter $drive.DriveLetter -ReTrim -Defrag -Verbose
        }
    }
    Pause-ForUser
}

function Disable-Hibernation {
    Invoke-Spinner -Message "Disabling Hibernation" -ScriptBlock {
        powercfg -h off
        Write-Output "Hibernation disabled and hiberfil.sys removed."
    }
    Pause-ForUser
}

function Clear-History {
    Invoke-Spinner -Message "Clearing PowerShell history" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)
        $historyPath = "$env:APPDATA\Microsoft\Windows\PowerShell\PSReadLine\ConsoleHost_history.txt"
        if (Test-Path -LiteralPath $historyPath) {
            $len = [int64](Get-Item -LiteralPath $historyPath -Force).Length
            if ($IsPreview) {
                Write-Output ("Would remove PowerShell history ({0})." -f (Format-SizeBytes $len))
            }
            else {
                Remove-Item -LiteralPath $historyPath -Force
                Write-Output ("Cleared PowerShell history ({0})." -f (Format-SizeBytes $len))
            }
        }
        else {
            Write-Output "No PowerShell history file found."
        }
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)
    Pause-ForUser
}

function Compile-UtilitiesToExe {
    Write-Host "Compiling this script to an EXE..." -ForegroundColor Cyan

    # When running as a compiled EXE, the original .ps1 path is not available.
    if ([string]::IsNullOrWhiteSpace($PSCommandPath) -or -not (Test-Path -LiteralPath $PSCommandPath)) {
        Write-Host "Source .ps1 path not found. Run this from the .ps1 file to compile." -ForegroundColor Yellow
        Pause-ForUser
        return
    }

    $defaultOut = [System.IO.Path]::ChangeExtension($PSCommandPath, '.exe')
    $out = (Read-Host "Output EXE path (Enter for default: $defaultOut)").Trim()
    if ([string]::IsNullOrWhiteSpace($out)) {
        $out = $defaultOut
    }

    $outDir = Split-Path -Path $out -Parent
    if (-not [string]::IsNullOrWhiteSpace($outDir) -and -not (Test-Path -LiteralPath $outDir)) {
        Write-Host "Output folder does not exist: $outDir" -ForegroundColor Yellow
        Pause-ForUser
        return
    }

    try {
        if (-not (Get-Module -ListAvailable -Name PS2EXE)) {
            Write-Host "Installing PS2EXE (CurrentUser)..." -ForegroundColor DarkGray
            Install-PackageProvider -Name NuGet -MinimumVersion 2.8.5.201 -Force -Scope CurrentUser | Out-Null
            Install-Module -Name PS2EXE -Scope CurrentUser -Force -AllowClobber
        }

        Import-Module PS2EXE -ErrorAction Stop
        Invoke-PS2EXE -InputFile $PSCommandPath -OutputFile $out -requireAdmin -ErrorAction Stop

        if (Test-Path -LiteralPath $out) {
            Write-Host "Built: $out" -ForegroundColor Green
        }
        else {
            Write-Host "Build completed but EXE was not found at: $out" -ForegroundColor Yellow
        }
    }
    catch {
        Write-Host "Failed to compile to EXE." -ForegroundColor Red
        Write-Host $_.Exception.Message -ForegroundColor DarkRed
    }

    Pause-ForUser
}

function Clear-StartTaskbarRecentList {
    Invoke-Spinner -Message "Clearing Start/Taskbar recent items (keeping pinned Quick Access)" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)
        $recentRoot = Join-Path $env:APPDATA 'Microsoft\Windows\Recent'
        $pinnedJumpLists = @(
            'f01b4d95cf55d32a.automaticdestinations-ms',
            '5b39b05c22c0cbb0.customdestinations-ms',
            'f01b4d95cf55d32a.customdestinations-ms'
        )

        [int64]$bytes = 0
        $count = 0
        $skipped = 0

        $resRoot = Clear-DirectoryContents -Path $recentRoot -NoRecurse -PreviewOnly:$IsPreview -ExcludeFileNames $pinnedJumpLists
        $bytes += $resRoot.FreedBytes; $count += $resRoot.FileCount; $skipped += $resRoot.SkippedCount

        foreach ($sub in @('AutomaticDestinations', 'CustomDestinations')) {
            $resSub = Clear-DirectoryContents -Path (Join-Path $recentRoot $sub) -PreviewOnly:$IsPreview -ExcludeFileNames $pinnedJumpLists
            $bytes += $resSub.FreedBytes; $count += $resSub.FileCount; $skipped += $resSub.SkippedCount
        }

        $verb = if ($IsPreview) { "Would remove" } else { "Removed" }
        Write-Output ("{0} {1:N0} recent/jump-list items ({2}; {3:N0} skipped/preserved)." -f $verb, $count, (Format-SizeBytes $bytes), $skipped)
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)

    if (-not $script:Preview) {
        while ($true) {
            $answer = (Read-Host "Restart Windows Explorer now to refresh UI? (Y/N)").Trim()
            if ($answer -match '^(y|yes)$') {
                Invoke-Spinner -Message "Restarting Windows Explorer" -ScriptBlock {
                    Stop-Process -Name explorer -Force -ErrorAction SilentlyContinue
                    Start-Process explorer.exe
                }
                break
            }
            if ($answer -match '^(n|no)$') {
                Write-Host "Tip: You can refresh later by signing out/in or restarting Explorer." -ForegroundColor DarkGray
                break
            }
            Write-Host "Please enter Y or N." -ForegroundColor Yellow
        }
    }

    Pause-ForUser
}

function Run-WingetUpgrade {
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
        Write-Host "winget is not available on this system." -ForegroundColor Yellow
        Write-Host "Install 'App Installer' from Microsoft Store, then try again." -ForegroundColor DarkGray
        Pause-ForUser
        return
    }

    if ($script:Preview) {
        Write-Host "[PREVIEW] Would run: winget upgrade --all --silent --accept-package-agreements --accept-source-agreements --disable-interactivity" -ForegroundColor Cyan
        Pause-ForUser
        return
    }

    Write-Host "Running 'winget upgrade --all' with source/package agreements accepted..." -ForegroundColor Cyan
    # Using Start-Process to prevent the progress bar from bugging out PowerShell's output
    Start-Process -FilePath "winget" -ArgumentList "upgrade --all --silent --accept-package-agreements --accept-source-agreements --disable-interactivity" -Wait -NoNewWindow
    Pause-ForUser
}

function Run-DISMRepair {
    Invoke-Spinner -Message "Running DISM health check and repair" -ScriptBlock {
        dism /online /cleanup-image /scanhealth *>&1
        dism /online /cleanup-image /restorehealth *>&1
    }
    Pause-ForUser
}

function Run-DiskCleanupGUI {
    Invoke-Spinner -Message "Launching Disk Cleanup (GUI)" -ScriptBlock {
        Start-Process -FilePath "cleanmgr.exe" -ArgumentList "/d $env:SystemDrive" -NoNewWindow -Wait
    }
    Pause-ForUser
}

function Run-DiskCleanupAuto {
    Invoke-Spinner -Message "Running automatic Disk Cleanup" -ScriptBlock {
        cleanmgr /sageset:1 | Out-Null
        cleanmgr /sagerun:1 | Out-Null
    }
    Pause-ForUser
}

function Clean-TempFiles {
    Invoke-Spinner -Message "Cleaning temporary files (>24h)" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)
        [int64]$freedBytes = 0
        $removedFiles = 0
        $skippedFiles = 0
        $clearedPaths = 0

        $tempPaths = @(
            $env:TEMP,
            "$env:WINDIR\Temp",
            (Join-Path $env:LOCALAPPDATA "SquirrelTemp"),
            (Join-Path $env:LOCALAPPDATA "Microsoft\Windows\INetCache\IE")
        )
        $packagesRoot = Join-Path $env:LOCALAPPDATA "Packages"
        if (Test-Path -LiteralPath $packagesRoot) {
            foreach ($pkg in @(Get-ChildItem -LiteralPath $packagesRoot -Directory -ErrorAction SilentlyContinue)) {
                $tempState = Join-Path $pkg.FullName "TempState"
                if (Test-Path -LiteralPath $tempState) { $tempPaths += $tempState }
            }
        }
        $tempPaths = @($tempPaths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)

        foreach ($path in $tempPaths) {
            $result = Clear-DirectoryContents -Path $path -MinAgeHours 24 -PreviewOnly:$IsPreview
            if ($result.Exists) {
                $clearedPaths++
                $freedBytes += $result.FreedBytes
                $removedFiles += $result.FileCount
                $skippedFiles += $result.SkippedCount
            }
        }

        $verb = if ($IsPreview) { "Would free" } else { "Freed" }
        Write-Output ("Checked {0} temp locations: {1} {2} ({3:N0} files, {4:N0} skipped)." -f $clearedPaths, $verb, (Format-SizeBytes $freedBytes), $removedFiles, $skippedFiles)
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)
    Pause-ForUser
}

function Clean-ThumbnailCaches {
    Invoke-Spinner -Message "Cleaning Thumbnail & RDP bitmap caches" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)
        [int64]$freedBytes = 0
        $removedFiles = 0
        $skippedFiles = 0

        $targets = @(
            @{ Path = (Join-Path $env:LOCALAPPDATA "Microsoft\Windows\Explorer"); Pattern = "thumbcache_*.db" },
            @{ Path = (Join-Path $env:LOCALAPPDATA "Microsoft\Terminal Server Client\Cache"); Pattern = "*.bmc" },
            @{ Path = (Join-Path $env:LOCALAPPDATA "Microsoft\Terminal Server Client\Cache"); Pattern = "*.bin" }
        )

        foreach ($t in $targets) {
            $result = Clear-DirectoryContents -Path $t.Path -Pattern $t.Pattern -NoRecurse -PreviewOnly:$IsPreview
            if ($result.Exists) {
                $freedBytes += $result.FreedBytes
                $removedFiles += $result.FileCount
                $skippedFiles += $result.SkippedCount
            }
        }

        $verb = if ($IsPreview) { "Would free" } else { "Freed" }
        Write-Output ("Thumbnail & RDP caches: {0} {1} ({2:N0} files, {3:N0} skipped)." -f $verb, (Format-SizeBytes $freedBytes), $removedFiles, $skippedFiles)
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)
    Pause-ForUser
}

function Clean-DevToolJunk {
    Invoke-Spinner -Message "Cleaning Dev, IDE & AI tool junk" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)
        [int64]$freedBytes = 0
        $removedFiles = 0
        $skippedFiles = 0

        foreach ($target in (Get-SafeToolJunkList)) {
            if (-not [string]::IsNullOrWhiteSpace($target.BlockingProc) -and
                (Get-Process -Name $target.BlockingProc -ErrorAction SilentlyContinue)) {
                $skippedFiles++
                Write-Output ("Skipped {0}: {1}.exe is running." -f $target.Name, $target.BlockingProc)
                continue
            }

            $res = Clear-DirectoryContents -Path $target.Path -MinAgeHours $target.MinAgeHours -RemoveTargetDir:$target.RemoveDir -PreviewOnly:$IsPreview
            if ($res.Exists) {
                $freedBytes += $res.FreedBytes
                $removedFiles += $res.FileCount
                $skippedFiles += $res.SkippedCount
                if ($res.FileCount -gt 0 -or $res.FreedBytes -gt 0) {
                    Write-Output ("  {0}: {1} ({2:N0} files)" -f $target.Name, (Format-SizeBytes $res.FreedBytes), $res.FileCount)
                }
            }
        }

        $verb = if ($IsPreview) { "Estimated total" } else { "Total freed" }
        Write-Output ("{0}: {1} ({2:N0} files, {3:N0} skipped)." -f $verb, (Format-SizeBytes $freedBytes), $removedFiles, $skippedFiles)
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)
    Pause-ForUser
}

function Clean-GpuShaderCaches {
    Invoke-Spinner -Message "Cleaning GPU & DirectX shader caches" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)
        $targets = @(
            (Join-Path $env:LOCALAPPDATA "D3DSCache"),
            (Join-Path $env:LOCALAPPDATA "NVIDIA\DXCache"),
            (Join-Path $env:LOCALAPPDATA "NVIDIA\GLCache"),
            (Join-Path $env:APPDATA "NVIDIA\ComputeCache"),
            (Join-Path $env:ProgramData "NVIDIA Corporation\NV_Cache"),
            (Join-Path $env:LOCALAPPDATA "AMD\DxCache"),
            (Join-Path $env:LOCALAPPDATA "AMD\DxcCache"),
            (Join-Path $env:LOCALAPPDATA "AMD\GLCache"),
            (Join-Path $env:LOCALAPPDATA "AMD\VkCache"),
            (Join-Path $env:LOCALAPPDATA "Intel\ShaderCache")
        )

        [int64]$freedBytes = 0; $removedFiles = 0; $skippedFiles = 0
        foreach ($path in $targets) {
            $res = Clear-DirectoryContents -Path $path -PreviewOnly:$IsPreview
            if ($res.Exists) {
                $freedBytes += $res.FreedBytes
                $removedFiles += $res.FileCount
                $skippedFiles += $res.SkippedCount
            }
        }

        $verb = if ($IsPreview) { "Would free" } else { "Freed" }
        Write-Output ("GPU & DirectX shader caches: {0} {1} ({2:N0} files, {3:N0} skipped)." -f $verb, (Format-SizeBytes $freedBytes), $removedFiles, $skippedFiles)
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)
    Pause-ForUser
}

function Clean-DeveloperCaches {
    Invoke-Spinner -Message "Cleaning developer caches (NuGet, pip, npm, yarn, uv, Go, Maven, Gradle)" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)
        $hasDotnet = [bool](Get-Command dotnet -ErrorAction SilentlyContinue)
        $hasPip = [bool](Get-Command pip -ErrorAction SilentlyContinue)
        $hasNpm = [bool](Get-Command npm -ErrorAction SilentlyContinue)
        $hasYarn = [bool](Get-Command yarn -ErrorAction SilentlyContinue)

        $allPaths = @(
            (Join-Path $env:LOCALAPPDATA "NuGet\v3-cache"),
            (Join-Path $env:LOCALAPPDATA "NuGet\plugins-cache"),
            (Join-Path $env:LOCALAPPDATA "Temp\NuGetScratch"),
            (Join-Path $env:LOCALAPPDATA "pip\cache"),
            (Join-Path $env:LOCALAPPDATA "npm-cache"),
            (Join-Path $env:APPDATA "npm-cache"),
            (Join-Path $env:LOCALAPPDATA "Yarn\Cache"),
            (Join-Path $env:LOCALAPPDATA "uv\cache"),
            (Join-Path $env:LOCALAPPDATA "go-build"),
            (Join-Path $env:USERPROFILE ".m2\repository"),
            (Join-Path $env:USERPROFILE ".gradle\caches")
        )
        if ($hasDotnet) {
            $allPaths += (Join-Path $env:USERPROFILE ".nuget\packages")
        }

        $before = Measure-TargetPaths -Paths $allPaths
        if ($IsPreview) {
            Write-Output ("Estimated developer cache footprint: {0} across {1:N0} files." -f (Format-SizeBytes $before.Bytes), $before.Files)
            return
        }

        $commandsRun = 0
        if ($hasDotnet) { dotnet nuget locals all --clear *>&1 | Out-Null; $commandsRun++ }
        if ($hasPip) { pip cache purge *>&1 | Out-Null; $commandsRun++ }
        if ($hasNpm) { npm cache clean --force *>&1 | Out-Null; $commandsRun++ }
        if ($hasYarn) { yarn cache clean *>&1 | Out-Null; $commandsRun++ }

        $directPaths = @(
            (Join-Path $env:LOCALAPPDATA "uv\cache"),
            (Join-Path $env:LOCALAPPDATA "go-build"),
            (Join-Path $env:USERPROFILE ".m2\repository"),
            (Join-Path $env:USERPROFILE ".gradle\caches")
        )
        if (-not $hasDotnet) {
            $directPaths += @(
                (Join-Path $env:LOCALAPPDATA "NuGet\v3-cache"),
                (Join-Path $env:LOCALAPPDATA "NuGet\plugins-cache"),
                (Join-Path $env:LOCALAPPDATA "Temp\NuGetScratch")
            )
        }
        if (-not $hasPip) { $directPaths += (Join-Path $env:LOCALAPPDATA "pip\cache") }
        if (-not $hasNpm) {
            $directPaths += @(
                (Join-Path $env:LOCALAPPDATA "npm-cache"),
                (Join-Path $env:APPDATA "npm-cache")
            )
        }
        if (-not $hasYarn) { $directPaths += (Join-Path $env:LOCALAPPDATA "Yarn\Cache") }

        foreach ($dp in $directPaths) {
            [void](Clear-DirectoryContents -Path $dp)
        }

        $after = Measure-TargetPaths -Paths $allPaths
        [int64]$freedBytes = [Math]::Max([int64]0, $before.Bytes - $after.Bytes)
        $removedFiles = [Math]::Max(0, $before.Files - $after.Files)
        Write-Output ("Executed {0} CLI cache commands & cleaned dev folders: freed {1} ({2:N0} files removed)." -f $commandsRun, (Format-SizeBytes $freedBytes), $removedFiles)
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)
    Pause-ForUser
}

function Clean-AiModelCaches {
    if (-not $script:Preview) {
        Write-Host "Warning: This will remove downloaded HuggingFace, Playwright, PyTorch, Whisper, and PaddleX models." -ForegroundColor Yellow
        Write-Host "Tools will re-download needed models on next run." -ForegroundColor DarkGray
        $confirm = (Read-Host "Continue? (Y/N)").Trim()
        if ($confirm -notmatch '^(y|yes)$') {
            return
        }
    }

    Invoke-Spinner -Message "Cleaning AI Model & Runtime caches" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)
        $userProfile = $env:USERPROFILE
        $subDirs = @('huggingface', 'ms-playwright', 'puppeteer', 'torch', 'whisper', 'selenium', 'clip', 'paddle', 'triton', 'keras', 'nltk_data', 'transformers')
        $targets = @()
        foreach ($sd in $subDirs) {
            $targets += @{ Name = ".cache\$sd"; Path = (Join-Path $userProfile ".cache\$sd") }
        }
        $targets += @{ Name = ".paddlex\official_models"; Path = (Join-Path $userProfile ".paddlex\official_models") }

        [int64]$freedBytes = 0; $removedFiles = 0; $skippedFiles = 0
        foreach ($t in $targets) {
            $res = Clear-DirectoryContents -Path $t.Path -PreviewOnly:$IsPreview
            if ($res.Exists -and ($res.FileCount -gt 0 -or $res.FreedBytes -gt 0)) {
                $freedBytes += $res.FreedBytes
                $removedFiles += $res.FileCount
                $skippedFiles += $res.SkippedCount
                Write-Output ("  {0}: {1} ({2:N0} files)" -f $t.Name, (Format-SizeBytes $res.FreedBytes), $res.FileCount)
            }
        }

        $verb = if ($IsPreview) { "Would free" } else { "Freed" }
        Write-Output ("AI Model & Runtime caches: {0} {1} ({2:N0} files, {3:N0} skipped)." -f $verb, (Format-SizeBytes $freedBytes), $removedFiles, $skippedFiles)
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)
    Pause-ForUser
}

function Clean-WindowsServicingLogs {
    Invoke-Spinner -Message "Cleaning Windows servicing & diagnostic logs (>7d)" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)
        $targets = @(
            @{ Path = "$env:WINDIR\Logs\CBS"; Pattern = "*.cab" },
            @{ Path = "$env:WINDIR\Logs\CBS"; Pattern = "*.log" },
            @{ Path = "$env:WINDIR\Logs\DISM"; Pattern = "*.log" },
            @{ Path = "$env:WINDIR\Logs\WindowsUpdate"; Pattern = "*.etl" },
            @{ Path = "$env:WINDIR\Logs\MeasuredBoot"; Pattern = "*.log" },
            @{ Path = "$env:WINDIR\Panther"; Pattern = "*.log" },
            @{ Path = (Join-Path $env:LOCALAPPDATA "ElevatedDiagnostics"); Pattern = "*" }
        )

        [int64]$freedBytes = 0; $removedFiles = 0; $skippedFiles = 0
        foreach ($t in $targets) {
            $res = Clear-DirectoryContents -Path $t.Path -Pattern $t.Pattern -MinAgeHours 168 -PreviewOnly:$IsPreview
            if ($res.Exists) {
                $freedBytes += $res.FreedBytes
                $removedFiles += $res.FileCount
                $skippedFiles += $res.SkippedCount
            }
        }

        $verb = if ($IsPreview) { "Would free" } else { "Freed" }
        Write-Output ("Windows servicing & diagnostic logs (>7d): {0} {1} ({2:N0} files, {3:N0} skipped)." -f $verb, (Format-SizeBytes $freedBytes), $removedFiles, $skippedFiles)
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)
    Pause-ForUser
}

function Clear-EventLogs {
    Invoke-Spinner -Message "Clearing Windows Event Logs" -ScriptBlock {
        try {
            Get-WinEvent -ListLog * -ErrorAction SilentlyContinue | Where-Object { $_.RecordCount -gt 0 } | ForEach-Object {
                [System.Diagnostics.Eventing.Reader.EventLogSession]::GlobalSession.ClearLog($_.LogName)
            }
        }
        catch {
            Write-Output "Make sure you are running as Administrator to clear all event logs."
        }
    }
    Pause-ForUser
}

function Run-SFCScan {
    Invoke-Spinner -Message "Running System File Checker" -ScriptBlock {
        sfc /scannow *>&1
    }
    Pause-ForUser
}

function Restart-Explorer {
    Invoke-Spinner -Message "Restarting Windows Explorer" -ScriptBlock {
        Stop-Process -Name explorer -Force
        Start-Process explorer.exe
    }
    Pause-ForUser
}

function Flush-DNS {
    Invoke-Spinner -Message "Flushing DNS cache" -ScriptBlock {
        ipconfig /flushdns *>&1
    }
    Pause-ForUser
}

function Show-Uptime {
    Invoke-Spinner -Message "Checking system uptime" -ScriptBlock {
        $uptime = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime
        "`nSystem last booted at: $uptime"
    }
    Pause-ForUser
}

function Clear-WindowsUpdateCache {
    Invoke-Spinner -Message "Clearing Windows Update cache" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)
        $stoppedServices = @()
        if (-not $IsPreview) {
            foreach ($svc in @('wuauserv', 'bits', 'dosvc')) {
                try {
                    $service = Get-Service -Name $svc -ErrorAction SilentlyContinue
                    if ($service -and $service.Status -ne 'Stopped') {
                        Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue
                        $stoppedServices += $svc
                    }
                }
                catch {}
            }
        }

        [int64]$freedBytes = 0
        $clearedPaths = 0
        $removedFiles = 0

        $targets = @(
            "$env:WINDIR\SoftwareDistribution\Download",
            "$env:WINDIR\SoftwareDistribution\DeliveryOptimization",
            "$env:ProgramData\Microsoft\Windows\DeliveryOptimization\Cache"
        )

        foreach ($target in $targets) {
            $result = Clear-DirectoryContents -Path $target -PreviewOnly:$IsPreview
            if ($result.Exists) {
                $clearedPaths++
                $freedBytes += $result.FreedBytes
                $removedFiles += $result.FileCount
            }
        }

        $verb = if ($IsPreview) { "Would free" } else { "Freed" }
        Write-Output ("Checked {0} Windows Update cache locations: {1} {2} ({3:N0} files)." -f $clearedPaths, $verb, (Format-SizeBytes $freedBytes), $removedFiles)

        foreach ($svc in ($stoppedServices | Select-Object -Unique)) {
            try {
                Start-Service -Name $svc -ErrorAction SilentlyContinue
            }
            catch { }
        }
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)
    Pause-ForUser
}

function Clear-BrowserCache {
    Invoke-Spinner -Message "Clearing browser cache (closed browsers only)" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)
        [int64]$freedBytes = 0
        $removedFiles = 0
        $skippedBrowsers = @()

        $chromiumRoots = @(
            @{ Name = 'Edge'; Proc = 'msedge'; Root = "$env:LOCALAPPDATA\Microsoft\Edge\User Data" },
            @{ Name = 'Chrome'; Proc = 'chrome'; Root = "$env:LOCALAPPDATA\Google\Chrome\User Data" },
            @{ Name = 'Brave'; Proc = 'brave'; Root = "$env:LOCALAPPDATA\BraveSoftware\Brave-Browser\User Data" },
            @{ Name = 'Vivaldi'; Proc = 'vivaldi'; Root = "$env:LOCALAPPDATA\Vivaldi\User Data" },
            @{ Name = 'Opera'; Proc = 'opera'; Root = "$env:LOCALAPPDATA\Opera Software\Opera Stable" },
            @{ Name = 'Opera'; Proc = 'opera'; Root = "$env:APPDATA\Opera Software\Opera Stable" },
            @{ Name = 'Opera GX'; Proc = 'opera'; Root = "$env:LOCALAPPDATA\Opera Software\Opera GX Stable" },
            @{ Name = 'Opera GX'; Proc = 'opera'; Root = "$env:APPDATA\Opera Software\Opera GX Stable" }
        )

        # Preserve Service Worker storage (used by offline web apps)
        $profileCacheSubpaths = @('Cache', 'Code Cache', 'GPUCache', 'DawnCache', 'DawnGraphiteCache', 'DawnWebGPUCache', 'Media Cache')
        $rootCacheSubpaths = @('GrShaderCache', 'GraphiteDawnCache', 'ShaderCache', 'BrowserMetrics', 'Crashpad\reports')

        foreach ($browser in $chromiumRoots) {
            if (-not (Test-Path -LiteralPath $browser.Root)) { continue }
            if (Get-Process -Name $browser.Proc -ErrorAction SilentlyContinue) {
                if ($skippedBrowsers -notcontains "$($browser.Name) ($($browser.Proc).exe)") {
                    $skippedBrowsers += "$($browser.Name) ($($browser.Proc).exe)"
                }
                continue
            }

            foreach ($rootRel in $rootCacheSubpaths) {
                $res = Clear-DirectoryContents -Path (Join-Path $browser.Root $rootRel) -PreviewOnly:$IsPreview
                $freedBytes += $res.FreedBytes; $removedFiles += $res.FileCount
            }

            $profiles = @(Get-ChildItem -LiteralPath $browser.Root -Directory -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -match '^(Default|Profile \d+)$' })
            if ($profiles.Count -eq 0) {
                $profiles = @((Get-Item -LiteralPath $browser.Root))
            }

            foreach ($profile in $profiles) {
                foreach ($rel in $profileCacheSubpaths) {
                    $res = Clear-DirectoryContents -Path (Join-Path $profile.FullName $rel) -PreviewOnly:$IsPreview
                    $freedBytes += $res.FreedBytes; $removedFiles += $res.FileCount
                }
            }
        }

        # Firefox caches reside under LocalAppData
        $firefoxLocalProfiles = Join-Path $env:LOCALAPPDATA "Mozilla\Firefox\Profiles"
        if (Test-Path -LiteralPath $firefoxLocalProfiles) {
            if (Get-Process -Name 'firefox' -ErrorAction SilentlyContinue) {
                $skippedBrowsers += "Firefox (firefox.exe)"
            }
            else {
                foreach ($ffProfile in @(Get-ChildItem -LiteralPath $firefoxLocalProfiles -Directory -ErrorAction SilentlyContinue)) {
                    foreach ($ffSub in @('cache2', 'startupCache', 'jumpListCache', 'thumbnails')) {
                        $res = Clear-DirectoryContents -Path (Join-Path $ffProfile.FullName $ffSub) -PreviewOnly:$IsPreview
                        $freedBytes += $res.FreedBytes; $removedFiles += $res.FileCount
                    }
                }
            }
        }

        foreach ($sb in $skippedBrowsers) {
            Write-Output "Skipped running browser: $sb"
        }
        $verb = if ($IsPreview) { "Would free" } else { "Freed" }
        Write-Output ("Browser caches: {0} {1} ({2:N0} files)." -f $verb, (Format-SizeBytes $freedBytes), $removedFiles)
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)
    Pause-ForUser
}

function Remove-OldWindowsFiles {
    Invoke-Spinner -Message "Removing old Windows files" -ScriptBlock {
        $windowsOld = "$env:SystemDrive\Windows.old"
        if (Test-Path -LiteralPath $windowsOld) {
            try {
                Remove-Item -LiteralPath $windowsOld -Recurse -Force -ErrorAction Stop
            }
            catch {
                Write-Host "Note: Access denied or file in use; use Disk Cleanup for complete removal."
            }
        }
        else {
            Write-Host "No Windows.old found."
        }
    }
    Pause-ForUser
}

function Empty-RecycleBin {
    Invoke-Spinner -Message "Emptying Recycle Bin" -SupportsPreview -ScriptBlock {
        param([bool]$IsPreview = $false)
        $before = Get-RecycleBinStats
        if ($before.ItemCount -eq 0 -and $before.Bytes -eq 0) {
            Write-Output "Recycle Bin is already empty."
            return
        }

        if ($IsPreview) {
            Write-Output ("Recycle Bin contains {0:N0} item(s), {1}." -f $before.ItemCount, (Format-SizeBytes $before.Bytes))
            return
        }

        Clear-RecycleBin -Force -ErrorAction SilentlyContinue
        $after = Get-RecycleBinStats
        [int64]$freedBytes = [Math]::Max([int64]0, $before.Bytes - $after.Bytes)
        [int64]$removedItems = [Math]::Max([int64]0, $before.ItemCount - $after.ItemCount)
        Write-Output ("Emptied Recycle Bin: freed {0} ({1:N0} item(s) removed)." -f (Format-SizeBytes $freedBytes), $removedItems)
    } -InitializationScript (Get-DirectoryCleanupInitializationScript)
    Pause-ForUser
}

function Clear-Clipboard {
    Invoke-Spinner -Message "Clearing clipboard" -ScriptBlock {
        try {
            cmd /c "echo off | clip" | Out-Null
        }
        catch {
            if (Get-Command Set-Clipboard -ErrorAction SilentlyContinue) {
                Set-Clipboard -Value "" -ErrorAction Stop
            }
        }
    }
    Pause-ForUser
}

# Main Loop
if ($Compile) {
    Compile-UtilitiesToExe
}
else {
    do {
        Show-FullMenu
        $choice = (Read-Host "Select tool").Trim()

        if ($choice -eq '0' -or $choice -match '^[qQ]$') {
            Write-Host "`nGoodbye!" -ForegroundColor DarkGray
            break
        }

        if ($choice -match '^\d+$') {
            $toolIndex = [int]$choice - 1
            $flatItems = Get-OrderedMenuItems

            if ($toolIndex -ge 0 -and $toolIndex -lt $flatItems.Count) {
                $action = $flatItems[$toolIndex].Action
                & $action
                continue
            }
        }

        Write-Host "Invalid selection." -ForegroundColor Yellow
        Start-Sleep -Seconds 1

    } while ($true)
}
