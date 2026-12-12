namespace CleanSweep.Models;

public sealed class CleanupPlan
{
    public List<FileItem> Files { get; } = [];
    public List<DirectoryItem> Directories { get; } = [];
    public int SkippedReparsePoints { get; set; }
    public List<SkippedLinkDetail> SkippedLinks { get; } = [];
    public int ScanErrors { get; set; }
    public List<string> ErrorSamples { get; } = [];
    public int TotalItems => Files.Count + Directories.Count;
}

public readonly record struct FileItem(string Parent, string Name);

public sealed record DirectoryItem(string Path, int Depth);

public sealed record SkippedLinkDetail(string Path, string TargetPath, string Reason);

public sealed record CleanupProgress(
    int Completed,
    int Total,
    string Message,
    bool IsScanning = false);

public sealed class CleanupResult
{
    public int DeletedFiles { get; set; }
    public int DeletedDirectories { get; set; }
    public int FailedItems { get; set; }
    public int SkippedReparsePoints { get; set; }
    public List<SkippedLinkDetail> SkippedLinks { get; } = [];
    public int ScanErrors { get; set; }
    public bool WasCancelled { get; set; }
    public List<string> ErrorSamples { get; } = [];
    public int TotalDeleted => DeletedFiles + DeletedDirectories;
}

public sealed class UserSettings
{
    public int Version { get; set; } = 1;
    public List<FolderSetting> Folders { get; set; } = [];
}

public sealed class FolderSetting
{
    public string Path { get; set; } = string.Empty;
    public string DisplayName { get; set; } = "Custom folder";
    public bool IsDefault { get; set; }
    public bool IsEnabled { get; set; } = true;
}
