using System.IO;
using System.Text.Json;
using CleanSweep.Models;

namespace CleanSweep.Services;

/// <summary>
/// Reads and writes localsetting.json beside CleanSweep.exe.
/// The file is intentionally kept outside the single-file executable so users can edit it.
/// </summary>
public sealed class SettingsService
{
    private readonly string _settingsFile = Path.Combine(AppContext.BaseDirectory, "localsetting.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public UserSettings Load()
    {
        if (!File.Exists(_settingsFile))
        {
            throw new FileNotFoundException(
                $"Settings file was not found: {_settingsFile}. Restore localsetting.json beside CleanSweep.exe.",
                _settingsFile);
        }

        string json = File.ReadAllText(_settingsFile);
        UserSettings settings = JsonSerializer.Deserialize<UserSettings>(json, JsonOptions)
            ?? throw new JsonException("localsetting.json does not contain a valid settings object.");

        settings.Folders ??= [];

        bool pathsExpanded = false;
        foreach (FolderSetting folder in settings.Folders)
        {
            if (folder is null || string.IsNullOrWhiteSpace(folder.Path))
                throw new JsonException("A folder entry has a missing path. Repair localsetting.json before cleaning.");

            string expandedPath = Environment.ExpandEnvironmentVariables(folder.Path.Trim());
            if (!Path.IsPathFullyQualified(expandedPath))
                throw new JsonException($"Folder path must be absolute or use a valid environment variable: {folder.Path}");
            string fullPath = Path.GetFullPath(expandedPath);
            if (!string.Equals(folder.Path, fullPath, StringComparison.Ordinal))
            {
                folder.Path = fullPath;
                pathsExpanded = true;
            }
        }

        // Persist resolved absolute paths on first launch when app folder is writable.
        // If app is in a read-only location, keep the portable environment-variable paths
        // in JSON and allow app to start; later save attempts show a clear permission warning.
        if (pathsExpanded)
        {
            try
            {
                Save(settings);
            }
            catch (IOException)
            {
                // Settings remain usable in memory even when installation folder is read-only.
            }
            catch (UnauthorizedAccessException)
            {
                // Settings remain usable in memory even when installation folder is read-only.
            }
            catch (System.Security.SecurityException)
            {
                // Settings remain usable in memory when file-system permissions block writes.
            }
        }

        return settings;
    }

    public void Save(UserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string json = JsonSerializer.Serialize(settings, JsonOptions);
        string temporaryFile = _settingsFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporaryFile, json);
            File.Move(temporaryFile, _settingsFile, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporaryFile); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
        }
    }
}
