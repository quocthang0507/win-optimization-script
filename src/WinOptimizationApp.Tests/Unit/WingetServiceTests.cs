using WinOptimizationApp.Models;
using WinOptimizationApp.Services;

namespace WinOptimizationApp.Tests.Unit;

public sealed class WingetServiceTests
{
    [Fact]
    public void BuildUpgradeAllArguments_DisablesInteractiveAgreementPrompts()
    {
        var arguments = WingetService.BuildUpgradeAllArguments();

        Assert.Contains("--all", arguments);
        Assert.Contains("--silent", arguments);
        Assert.Contains("--accept-package-agreements", arguments);
        Assert.Contains("--accept-source-agreements", arguments);
        Assert.Contains("--disable-interactivity", arguments);
    }

    [Fact]
    public void BuildUpgradeArguments_TargetsSinglePackageAndDisablesInteractiveAgreementPrompts()
    {
        var package = new WingetPackage(
            "Example App",
            "Vendor.Example",
            "1.0.0",
            "2.0.0",
            "winget");

        var arguments = WingetService.BuildUpgradeArguments(package);

        Assert.Contains("upgrade --id \"Vendor.Example\" --exact", arguments);
        Assert.Contains("--source \"winget\"", arguments);
        Assert.Contains("--silent", arguments);
        Assert.Contains("--accept-package-agreements", arguments);
        Assert.Contains("--accept-source-agreements", arguments);
        Assert.Contains("--disable-interactivity", arguments);
    }

    [Fact]
    public void BuildInstallArguments_TargetsSinglePackageAndDisablesInteractiveAgreementPrompts()
    {
        var packageId = "Google.Chrome";

        var arguments = WingetService.BuildInstallArguments(packageId);

        Assert.Contains("install --id \"Google.Chrome\" --exact", arguments);
        Assert.Contains("--silent", arguments);
        Assert.Contains("--accept-package-agreements", arguments);
        Assert.Contains("--accept-source-agreements", arguments);
        Assert.Contains("--disable-interactivity", arguments);
    }

    [Fact]
    public void BuildDownloadArguments_TargetsPackageAndQuotesDownloadDirectory()
    {
        var package = new WingetPackage("Example App", "Vendor.Example", "1.0.0", "2.0.0", "winget");

        var arguments = WingetService.BuildDownloadArguments(package, @"C:\Users\Example User\Downloads\Updates");

        Assert.Contains("download --id \"Vendor.Example\" --exact", arguments);
        Assert.Contains("--source \"winget\"", arguments);
        Assert.Contains("--download-directory \"C:\\Users\\Example User\\Downloads\\Updates\"", arguments);
        Assert.Contains("--disable-interactivity", arguments);
    }

    [Theory]
    [InlineData("manifest.yaml", true)]
    [InlineData("manifest.YML", true)]
    [InlineData("installer.yaml.exe", false)]
    [InlineData("setup.exe", false)]
    public void IsWingetManifestFile_RecognizesOnlyYamlExtensions(string fileName, bool expected)
    {
        Assert.Equal(expected, WingetService.IsWingetManifestFile(fileName));
    }

    [Fact]
    public void PromoteDownloadedArtifacts_SavesInstallersButSkipsYamlFiles()
    {
        var testRoot = Path.Combine(Path.GetTempPath(), "WinOptimizationAppTests", Guid.NewGuid().ToString("N"));
        var staging = Path.Combine(testRoot, "staging");
        var target = Path.Combine(testRoot, "target");
        try
        {
            Directory.CreateDirectory(Path.Combine(staging, "dependency"));
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "UserNotes.yaml"), "keep: true");
            File.WriteAllText(Path.Combine(staging, "Example.yaml"), "PackageIdentifier: Vendor.Example");
            File.WriteAllText(Path.Combine(staging, "Example.yml"), "PackageVersion: 2.0");
            File.WriteAllText(Path.Combine(staging, "Example.msix"), "installer");
            File.WriteAllText(Path.Combine(staging, "dependency", "Runtime.exe"), "dependency");

            var saved = WingetService.PromoteDownloadedArtifacts(staging, target);

            Assert.Equal(2, saved.Count);
            Assert.True(File.Exists(Path.Combine(target, "Example.msix")));
            Assert.True(File.Exists(Path.Combine(target, "dependency", "Runtime.exe")));
            Assert.False(File.Exists(Path.Combine(target, "Example.yaml")));
            Assert.Equal("keep: true", File.ReadAllText(Path.Combine(target, "UserNotes.yaml")));
            Assert.Single(Directory.EnumerateFiles(target, "*.yaml", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(target, "*.yml", SearchOption.AllDirectories));
        }
        finally
        {
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("Google.Chrome", true)]
    [InlineData("Vendor.Package-Preview_1", true)]
    [InlineData("Vendor.Package\" --scope machine", false)]
    [InlineData("", false)]
    public void IsValidPackageId_RejectsCommandLineMetacharacters(string packageId, bool expected)
    {
        Assert.Equal(expected, WingetService.IsValidPackageId(packageId));
    }

    [Fact]
    public void IsSafeDownloadDirectory_BlocksDriveAndWindowsRoots()
    {
        Assert.False(WingetService.IsSafeDownloadDirectory(Path.GetPathRoot(Environment.SystemDirectory)!));
        Assert.False(WingetService.IsSafeDownloadDirectory(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        Assert.True(WingetService.IsSafeDownloadDirectory(Path.Combine(Path.GetTempPath(), "WinOptimizationDownloads")));
    }

    [Fact]
    public void ParseShowOutput_ParsesStandardManifestCorrectly()
    {
        var yamlOutput = @"PackageIdentifier: Git.Git
PackageVersion: 2.55.0.3
Moniker: git
Description: 'Git is a free and open source distributed version control system designed
  to handle everything from small to very large projects with speed and efficiency.

  Git for Windows focuses on offering a lightweight, native set of tools that bring
  the full feature set of the Git SCM to Windows while providing appropriate user
  interfaces for experienced Git users and novices alike.'
ShortDescription: A free and open source distributed version control system
License: GPL-2.0
LicenseUrl: https://github.com/git-for-windows/build-extra/blob/HEAD/LICENSE.txt
PackageName: Git
PackageUrl: https://gitforwindows.org/
Publisher: The Git Development Community
PublisherSupportUrl: https://github.com/git-for-windows/git/issues
PublisherUrl: https://gitforwindows.org/
ReleaseNotes: 'Changes since Git for Windows v2.55.0(2) (July 2nd 2026)

  New Features

  - Comes with Git Credential Manager v2.9.0.

  Bug Fixes

  - Fixes heap overflows in the credential helper wincred, see GHSA-rxqw-wxqg-g7hw
  for full details.'
ReleaseNotesUrl: https://github.com/git-for-windows/git/releases/tag/v2.55.0.windows.3";

        // Use reflection to call the private static method ParseShowOutput
        var method = typeof(WingetService).GetMethod("ParseShowOutput", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);

        var details = (WingetPackageDetails)method.Invoke(null, new object[] { "Git.Git", yamlOutput })!;

        Assert.NotNull(details);
        Assert.Equal("Git.Git", details.Id);
        Assert.Equal("Git", details.Name);
        Assert.Equal("2.55.0.3", details.Version);
        Assert.Equal("The Git Development Community", details.Publisher);
        Assert.Equal("https://gitforwindows.org/", details.PublisherUrl);
        Assert.Equal("https://gitforwindows.org/", details.Homepage);
        Assert.Equal("GPL-2.0", details.License);
        Assert.Equal("https://github.com/git-for-windows/build-extra/blob/HEAD/LICENSE.txt", details.LicenseUrl);
        Assert.Equal("https://github.com/git-for-windows/git/releases/tag/v2.55.0.windows.3", details.ReleaseNotesUrl);
        Assert.Contains("Git is a free and open source", details.Description);
        Assert.Contains("Comes with Git Credential Manager", details.ReleaseNotes);
    }

    [Fact]
    public void FilterPinnedPackages_AndTogglePinnedPackage_WorkCorrectly()
    {
        WingetPackage[] packages =
        [
            new("Git", "Git.Git", "2.40", "2.41", "winget"),
            new("Docker Desktop", "Docker.DockerDesktop", "4.30", "4.31", "winget"),
            new("PowerToys", "Microsoft.PowerToys", "0.80", "0.81", "winget")
        ];

        var pinned = WingetService.TogglePinnedPackage([], "Docker.DockerDesktop", out var isNowPinned);
        Assert.True(isNowPinned);
        Assert.True(WingetService.IsPackagePinned("docker.dockerdesktop", pinned));

        var unpinnedOnly = WingetService.FilterPinnedPackages(packages, pinned, includePinned: false);
        Assert.Equal(2, unpinnedOnly.Count);
        Assert.DoesNotContain(unpinnedOnly, p => p.Id == "Docker.DockerDesktop");

        var allPackages = WingetService.FilterPinnedPackages(packages, pinned, includePinned: true);
        Assert.Equal(3, allPackages.Count);

        var afterUnpin = WingetService.TogglePinnedPackage(pinned, "DOCKER.DOCKERDESKTOP", out isNowPinned);
        Assert.False(isNowPinned);
        Assert.Empty(afterUnpin);
    }

    [Fact]
    public void Parse_HandlesAnyDeskSpaceInVersion_AndTightSingleSpaceColumns()
    {
        const string output = """
            Name                               Id                                  Version      Available    Source
            --------------------------------------------------------------------------------------------------------
            AnyDesk                            AnyDesk.AnyDesk                     ad 9.8.3     9.8.5        winget
            Docker Desktop                     XP8CBJ40XLBWKX                      4.84.0       4.101.0      msstore
            FilmCraft                          ArtCraft.FilmCraft                  0.20.1       0.21.1       winget
            Grammarly for Windows              Grammarly.Grammarly                 1.2.315.2011 1.2.320.2019 winget
            17 upgrades available.
            """;

        var packages = WingetService.Parse(output);

        Assert.Equal(4, packages.Count);
        Assert.Equal(new WingetPackage("AnyDesk", "AnyDesk.AnyDesk", "ad 9.8.3", "9.8.5", "winget"), packages[0]);
        Assert.Equal(new WingetPackage("Docker Desktop", "XP8CBJ40XLBWKX", "4.84.0", "4.101.0", "msstore"), packages[1]);
        Assert.Equal(new WingetPackage("FilmCraft", "ArtCraft.FilmCraft", "0.20.1", "0.21.1", "winget"), packages[2]);
        Assert.Equal(new WingetPackage("Grammarly for Windows", "Grammarly.Grammarly", "1.2.315.2011", "1.2.320.2019", "winget"), packages[3]);
    }

    [Fact]
    public void Parse_HandlesLessThanVersion_CarriageReturnSpinners_AndIgnoresProseFooters()
    {
        var output =
            "   - \r   \\ \r   | \rName                               Id                                  Version      Available    Source\r\n" +
            "--------------------------------------------------------------------------------------------------------\r\n" +
            "   / \rLegacy Tool                        Vendor.LegacyTool                   < 1.0.2      1.2.0        winget\r\n" +
            "1 package(s) have version numbers that cannot be determined. Use --include-unknown to see all results.\r\n" +
            "1 upgrades available.\r\n";

        var packages = WingetService.Parse(output);

        var package = Assert.Single(packages);
        Assert.Equal("Legacy Tool", package.Name);
        Assert.Equal("Vendor.LegacyTool", package.Id);
        Assert.Equal("< 1.0.2", package.InstalledVersion);
        Assert.Equal("1.2.0", package.AvailableVersion);
        Assert.Equal("winget", package.Source);
    }

    [Fact]
    public void Parse_HandlesWideCjkCharactersInPackageName()
    {
        const string output = """
            Name                Id                  Version   Available Source
            ------------------------------------------------------------------
            中文应用 App        Vendor.CjkApp       1.0.0     1.1.0     winget
            """;

        var packages = WingetService.Parse(output);

        var package = Assert.Single(packages);
        Assert.Equal("中文应用 App", package.Name);
        Assert.Equal("Vendor.CjkApp", package.Id);
        Assert.Equal("1.0.0", package.InstalledVersion);
        Assert.Equal("1.1.0", package.AvailableVersion);
        Assert.Equal("winget", package.Source);
    }

    [Fact]
    public void ParseSearchResults_ExtractsWingetEquivalentFromTagSearch()
    {
        const string output = """
            Name           Id                   Version Match
            ---------------------------------------------------------------
            Docker Desktop Docker.DockerDesktop 4.101.0 Tag: xp8cbj40xlbwkx
            """;

        var results = WingetService.ParseSearchResults(output);

        var entry = Assert.Single(results);
        Assert.Equal("Docker Desktop", entry.Name);
        Assert.Equal("Docker.DockerDesktop", entry.Id);
        Assert.Equal("4.101.0", entry.Version);
        Assert.Equal("Tag: xp8cbj40xlbwkx", entry.Match);
    }

    [Fact]
    public void BuildUpgradeArguments_WithCustomArguments_IncludesCustomFlag()
    {
        var package = new WingetPackage("FilmCraft", "ArtCraft.FilmCraft", "0.20.1", "0.21.1", "winget");

        var arguments = WingetService.BuildUpgradeArguments(package, "ALLUSERS=1");

        Assert.Contains("upgrade --id \"ArtCraft.FilmCraft\" --exact --silent --source \"winget\"", arguments);
        Assert.Contains("--custom \"ALLUSERS=1\"", arguments);
    }

    [Fact]
    public void BuildShowArguments_IncludesSourceAndAgreementFlags()
    {
        var arguments = WingetService.BuildShowArguments("XP8CBJ40XLBWKX", "msstore");

        Assert.Contains("show --id \"XP8CBJ40XLBWKX\" --exact", arguments);
        Assert.Contains("--source \"msstore\"", arguments);
        Assert.Contains("--accept-source-agreements", arguments);
        Assert.Contains("--disable-interactivity", arguments);
    }

    [Fact]
    public void GetPackageWebUrl_SelectsStoreOrWingetRunBySource()
    {
        var storePkg = new WingetPackage("Docker Desktop", "XP8CBJ40XLBWKX", "4.84.0", "4.101.0", "msstore");
        var wingetPkg = new WingetPackage("AnyDesk", "AnyDesk.AnyDesk", "ad 9.8.3", "9.8.5", "winget");

        Assert.Equal("https://apps.microsoft.com/detail/XP8CBJ40XLBWKX", WingetService.GetPackageWebUrl(storePkg));
        Assert.Equal("https://winget.run/pkg/AnyDesk.AnyDesk", WingetService.GetPackageWebUrl(wingetPkg));
    }

    [Fact]
    public void SummarizeFailure_SkipsInstallerLogPathAndProgressNoise()
    {
        var package = new WingetPackage("FilmCraft", "ArtCraft.FilmCraft", "0.20.1", "0.21.1", "winget");
        var output =
            "Found FilmCraft [ArtCraft.FilmCraft]\n" +
            "Downloading https://example.com/filmcraft.msi\n" +
            "  ██████████████████████████████  45.0 MB / 45.0 MB\n" +
            "Successfully verified installer hash\n" +
            "Starting package install...\n" +
            "Installer failed with exit code: 1603\n" +
            "Installer log is available at: C:\\nonexistent\\missing-filmcraft.log";
        var result = new WingetPackageUpgradeResult(package, false, WingetService.ExitCodeInstallInstallerFailed, output, string.Empty);

        var summary = WingetService.SummarizeFailure(result);

        Assert.Equal("Installer failed with exit code: 1603", summary);
    }

    [Fact]
    public void SummarizeFailure_AndNeedsAllUsersMsiRetry_ExtractReasonFromMsiLog()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinOptimizationAppTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var logPath = Path.Combine(tempDir, "filmcraft-install.log");
        try
        {
            const string msiReasonLine = "MSI (s) (84:E0) [21:40:08:466]: Product: FilmCraft -- This app is already installed for everyone. Choose Everyone to update it, or pass ALLUSERS=1 to msiexec. Uninstall that copy before changing who it is installed for.";
            File.WriteAllText(
                logPath,
                $"""
                === Logging started: 07/12/2026  21:40:08 ===
                {msiReasonLine}
                Property(S): MSIINSTALLPERUSER = 1
                MSI (s) (84:E0) [21:40:08:494]: Product: FilmCraft -- Installation failed.
                """);

            var package = new WingetPackage("FilmCraft", "ArtCraft.FilmCraft", "0.20.1", "0.21.1", "winget");
            var output =
                "Starting package install...\n" +
                "Installer failed with exit code: 1603\n" +
                $"Installer log is available at: {logPath}";
            var result = new WingetPackageUpgradeResult(package, false, WingetService.ExitCodeInstallInstallerFailed, output, string.Empty);

            var summary = WingetService.SummarizeFailure(result);

            Assert.Contains("Installer failed with exit code: 1603", summary);
            Assert.Contains("already installed for everyone", summary);
            Assert.True(WingetService.NeedsAllUsersMsiRetry(WingetService.ExitCodeInstallInstallerFailed, output));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void IsUpdateNotApplicable_DetectsExitCodeAndMessage()
    {
        Assert.True(WingetService.IsUpdateNotApplicable(WingetService.ExitCodeUpdateNotApplicable, string.Empty, string.Empty));
        Assert.True(WingetService.IsUpdateNotApplicable(1, "A newer package version is available in a configured source, but it does not apply to your system or requirements.", string.Empty));
        Assert.False(WingetService.IsUpdateNotApplicable(0, string.Empty, string.Empty));
    }
}
