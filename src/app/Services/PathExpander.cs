using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WinOptimizationApp.Services;

public static class PathExpander
{
    public static string Expand(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;

        var expanded = path;
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppDataLow = string.IsNullOrWhiteSpace(userProfile)
            ? string.Empty
            : Path.Combine(userProfile, "AppData", "LocalLow");
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\', '/') ?? "C:";

        (string Token, string Value)[] replacements =
        [
            ("%Documents%", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            ("%CommonAppData%", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)),
            ("%ProgramData%", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)),
            ("%LocalAppDataLow%", localAppDataLow),
            ("%ProgramFiles%", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)),
            ("%ProgramFiles(x86)%", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)),
            ("%CommonProgramFiles%", Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles)),
            ("%Pictures%", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            ("%Music%", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)),
            ("%Video%", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)),
            ("%Public%", Environment.GetEnvironmentVariable("PUBLIC") ?? @"C:\Users\Public"),
            ("%AppData%", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)),
            ("%LocalAppData%", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
            ("%UserProfile%", userProfile),
            ("%WinDir%", Environment.GetFolderPath(Environment.SpecialFolder.Windows)),
            ("%SystemDrive%", systemDrive)
        ];

        foreach (var (token, value) in replacements)
        {
            if (!string.IsNullOrEmpty(value) &&
                expanded.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                expanded = expanded.Replace(token, value, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Standard Windows environment variables for any remaining tokens
        return Environment.ExpandEnvironmentVariables(expanded);
    }

    public static bool Exists(string path)
    {
        var expanded = Expand(path);
        if (string.IsNullOrWhiteSpace(expanded)) return false;

        try
        {
            var fullPath = Path.GetFullPath(expanded);
            if (!fullPath.Contains('*') && !fullPath.Contains('?'))
            {
                return File.Exists(fullPath) || Directory.Exists(fullPath);
            }

            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root)) return false;
            var segments = fullPath[root.Length..]
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            IEnumerable<string> current = [root];

            for (var index = 0; index < segments.Length; index++)
            {
                var segment = segments[index];
                var isLast = index == segments.Length - 1;
                var hasWildcard = segment.Contains('*') || segment.Contains('?');
                current = hasWildcard
                    ? current.SelectMany(directory => Directory.Exists(directory)
                        ? Directory.EnumerateFileSystemEntries(directory, segment, SearchOption.TopDirectoryOnly)
                        : [])
                    : current.Select(item => Path.Combine(item, segment));
                if (!isLast) current = current.Where(Directory.Exists);
            }

            return current.Any(item => File.Exists(item) || Directory.Exists(item));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
