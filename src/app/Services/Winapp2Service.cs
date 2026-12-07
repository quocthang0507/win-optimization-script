using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using WinOptimizationApp.Models;

namespace WinOptimizationApp.Services;

public class Winapp2Service
{
    private readonly Winapp2Parser _parser;
    private readonly IRegistryAccessor _registry;
    private List<CleanerEntry>? _cachedEntries;
    private string? _cachedDatabasePath;
    private DateTime _cachedDatabaseWriteTimeUtc;
    private long _cachedDatabaseLength;

    public Winapp2Service(IRegistryAccessor? registry = null)
    {
        _parser = new Winapp2Parser();
        _registry = registry ?? new WindowsRegistryAccessor();
    }

    public async Task<List<CleanerEntry>> GetDetectedEntriesAsync(string? customDatabasePath = null)
    {
        var bundledPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Database", "Winapp2.ini");
        var dbPath = !string.IsNullOrWhiteSpace(customDatabasePath) && File.Exists(customDatabasePath)
            ? Path.GetFullPath(customDatabasePath)
            : bundledPath;

        var databaseInfo = new FileInfo(dbPath);
        var databaseWriteTimeUtc = databaseInfo.LastWriteTimeUtc;
        var databaseLength = databaseInfo.Length;
        if (_cachedEntries != null &&
            string.Equals(_cachedDatabasePath, dbPath, StringComparison.OrdinalIgnoreCase) &&
            _cachedDatabaseWriteTimeUtc == databaseWriteTimeUtc &&
            _cachedDatabaseLength == databaseLength)
        {
            return _cachedEntries;
        }

        var allEntries = await _parser.ParseFileAsync(dbPath);

        var detected = new List<CleanerEntry>();

        await Task.Run(() =>
        {
            foreach (var entry in allEntries)
            {
                if (IsDetected(entry))
                {
                    detected.Add(entry);
                }
            }
        });

        _cachedEntries = detected.OrderBy(e => e.Name).ToList();
        _cachedDatabasePath = dbPath;
        _cachedDatabaseWriteTimeUtc = databaseWriteTimeUtc;
        _cachedDatabaseLength = databaseLength;
        return _cachedEntries;
    }

    internal bool IsDetected(CleanerEntry entry)
    {
        foreach (var detectFile in entry.DetectFiles)
        {
            if (PathExpander.Exists(detectFile))
            {
                return true;
            }
        }

        foreach (var detectKey in entry.DetectKeys)
        {
            if (RegistryDetectKeyExists(detectKey))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.SpecialDetect) && SpecialDetectExists(entry.SpecialDetect))
        {
            return true;
        }

        // Only fall back to FileKeys when the entry declares no explicit detection rules.
        if (entry.DetectFiles.Count == 0 && entry.DetectKeys.Count == 0 && string.IsNullOrWhiteSpace(entry.SpecialDetect))
        {
            foreach (var fileKey in entry.FileKeys)
            {
                if (PathExpander.Exists(fileKey.Path))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool RegistryDetectKeyExists(string detectKey)
    {
        if (string.IsNullOrWhiteSpace(detectKey))
        {
            return false;
        }

        var separator = detectKey.IndexOf('\\');
        if (separator <= 0 || separator >= detectKey.Length - 1)
        {
            return false;
        }

        var hive = detectKey[..separator].Trim();
        var subKey = detectKey[(separator + 1)..].Trim();
        if (string.IsNullOrWhiteSpace(subKey))
        {
            return false;
        }

        try
        {
            return _registry.KeyExists(hive, subKey);
        }
        catch
        {
            return false;
        }
    }

    private static bool SpecialDetectExists(string specialDetect)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        return specialDetect.Trim().ToUpperInvariant() switch
        {
            "DET_CHROME" =>
                Directory.Exists(Path.Combine(localAppData, "Google", "Chrome", "User Data")) ||
                Directory.Exists(Path.Combine(localAppData, "Microsoft", "Edge", "User Data")) ||
                Directory.Exists(Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data")) ||
                Directory.Exists(Path.Combine(localAppData, "Vivaldi", "User Data")),
            "DET_MOZILLA" =>
                Directory.Exists(Path.Combine(appData, "Mozilla", "Firefox", "Profiles")) ||
                Directory.Exists(Path.Combine(localAppData, "Mozilla", "Firefox", "Profiles")),
            "DET_OPERA" =>
                Directory.Exists(Path.Combine(appData, "Opera Software")) ||
                Directory.Exists(Path.Combine(localAppData, "Opera Software")),
            "DET_THUNDERBIRD" =>
                Directory.Exists(Path.Combine(appData, "Thunderbird", "Profiles")),
            _ => false
        };
    }
}
