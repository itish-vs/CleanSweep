using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using CleanSweep.Models;

namespace CleanSweep.Services;

public sealed class CleanupService
{
    private const int ProgressReportMilliseconds = 150;
    private const int MaxFileWorkers = 2;

    // Open directory handles without FILE_SHARE_DELETE while inspecting/deleting children.
    // This prevents normal directory renames/replacements during the guarded operation.
    private sealed class UnsafePathException(string message) : IOException(message) { }

    private sealed class DirectoryGuard : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = [];

        public DirectoryGuard(string directory)
        {
            try
            {
                var parents = new Stack<string>();
                for (string? ancestor = directory; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
                    parents.Push(ancestor);

                while (parents.TryPop(out string? current))
                {
                    SafeFileHandle handle = CreateFileW(current, 0x80, 0x3, IntPtr.Zero, 3,
                        0x02000000 | 0x00200000, IntPtr.Zero); // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
                    if (handle.IsInvalid)
                    {
                        int error = Marshal.GetLastWin32Error();
                        handle.Dispose();
                        throw new IOException($"Cannot safely open directory {current}: {new System.ComponentModel.Win32Exception(error).Message}");
                    }
                    _handles.Add(handle);
                    if (!GetFileInformationByHandle(handle, out var info))
                        throw new IOException($"Cannot inspect directory {current}: {Marshal.GetLastWin32Error()}");
                    if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
                        (info.Attributes & (uint)FileAttributes.Directory) == 0)
                        throw new UnsafePathException($"Linked or replaced directory blocked: {current}");
                    if (parents.Count == 0) VerifyCanonicalDirectory(handle, directory);
                }
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            for (int i = _handles.Count - 1; i >= 0; i--) _handles[i].Dispose();
            _handles.Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, AccessTime, WriteTime;
        public uint VolumeSerial, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flags, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetLongPathNameW(string shortPath, System.Text.StringBuilder longPath, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, System.Text.StringBuilder path, uint size, uint flags);

    private static void VerifyCanonicalDirectory(SafeFileHandle handle, string expected)
    {
        var buffer = new System.Text.StringBuilder(512);
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length >= buffer.Capacity)
        {
            buffer.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        }
        if (length == 0 || length >= buffer.Capacity)
            throw new IOException($"Cannot verify actual directory: {expected}");
        string actual = buffer.ToString();
        if (actual.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) actual = @"\\" + actual[8..];
        else if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual[4..];
        if (!string.Equals(actual.TrimEnd('\\'), expected.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new UnsafePathException($"Directory alias blocked: {expected} resolves to {actual}");
    }

    private static string ExpandLongPath(string path)
    {
        var buffer = new System.Text.StringBuilder(512);
        uint length = GetLongPathNameW(path, buffer, (uint)buffer.Capacity);
        if (length >= buffer.Capacity)
        {
            buffer.EnsureCapacity(checked((int)length + 1));
            length = GetLongPathNameW(path, buffer, (uint)buffer.Capacity);
        }
        return length > 0 && length < buffer.Capacity ? buffer.ToString() : path;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref uint flags, uint size);

    // Delete the opened object, not a subsequently replaced path. Never clear a
    // read-only attribute globally (hard links may share it with another file name).
    private static bool DeleteVerified(string path, bool directory, out bool linked)
    {
        linked = false;
        using SafeFileHandle handle = CreateFileW(path, 0x10080, 0x3, IntPtr.Zero, 3,
            0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            if (error is 2 or 3) return false;
            throw new IOException(new System.ComponentModel.Win32Exception(error).Message);
        }
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message);
        if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
        {
            linked = true;
            return false;
        }
        if (((info.Attributes & (uint)FileAttributes.Directory) != 0) != directory)
            throw new IOException("Item type changed after scanning.");
        // Ordinary disposition preserves Windows share-mode semantics. For read-only
        // files use extended disposition without mutating shared attributes.
        bool readOnly = (info.Attributes & (uint)FileAttributes.ReadOnly) != 0;
        uint flags = readOnly ? 0x1u | 0x2u | 0x10u : 1u;
        if (SetFileInformationByHandle(handle, readOnly ? 21 : 4, ref flags, readOnly ? 4u : 1u)) return true;
        int dispositionError = Marshal.GetLastWin32Error();
        throw new IOException(new System.ComponentModel.Win32Exception(dispositionError).Message);
    }

    // Fixed cache filenames only. Also exercised against disposable smoke-test fixtures.
    internal static (int Deleted, int Failed, string? Detail) DeleteIconCacheFiles(string localAppData)
    {
        if (string.IsNullOrWhiteSpace(localAppData) || !Path.IsPathFullyQualified(localAppData))
            throw new InvalidOperationException("Cannot locate the current user's LocalAppData.");
        int deleted = 0, failed = 0;
        string? detail = null;
        void DeleteOne(string file)
        {
            try
            {
                if (DeleteVerified(file, directory: false, out bool linked)) deleted++;
                else if (linked) { failed++; detail ??= $"Linked cache file skipped: {file}"; }
            }
            catch (Exception ex) when (IsRecoverable(ex)) { failed++; detail ??= ex.Message; }
        }
        using (var guard = new DirectoryGuard(localAppData))
        {
            DeleteOne(Path.Combine(localAppData, "IconCache.db"));
            string folder = Path.Combine(localAppData, "Microsoft", "Windows", "Explorer");
            try
            {
                _ = File.GetAttributes(folder);
                using var cacheGuard = new DirectoryGuard(folder);
                foreach (string file in Directory.EnumerateFiles(folder, "iconcache*.db", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(file);
                    if (name.StartsWith("iconcache", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".db", StringComparison.OrdinalIgnoreCase)) DeleteOne(file);
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (IsRecoverable(ex)) { failed++; detail ??= ex.Message; }
        }
        return (deleted, failed, detail);
    }

    private static IEnumerable<(int Start, int End)> FileBatches(List<FileItem> files)
    {
        for (int start = 0; start < files.Count;)
        {
            int end = start + 1;
            while (end < files.Count && end - start < 128 &&
                   ReferenceEquals(files[start].Parent, files[end].Parent)) end++;
            yield return (start, end);
            start = end;
        }
    }

    private sealed class ProgressThrottle(IProgress<CleanupProgress>? progress)
    {
        private long _last = -ProgressReportMilliseconds;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        public void Report(int completed, int total, string message, bool scanning = false)
        {
            if (progress is null) return;
            long now = _clock.ElapsedMilliseconds;
            long last = Interlocked.Read(ref _last);
            if (now - last < ProgressReportMilliseconds ||
                Interlocked.CompareExchange(ref _last, now, last) != last) return;
            progress.Report(new CleanupProgress(completed, total, message, scanning));
        }
    }

    public IReadOnlyList<string> ValidateAndNormalizeRoots(IEnumerable<string> requestedRoots)
    {
        ArgumentNullException.ThrowIfNull(requestedRoots);

        var candidates = requestedRoots
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path.Length)
            .ToList();

        var normalized = new List<string>();
        foreach (string fullPath in candidates)
        {
            EnsurePathIsNotProtected(fullPath);

            // Shortest paths are handled first, so a selected parent covers any selected child.
            if (normalized.Any(existing => IsSameOrDescendant(fullPath, existing)))
            {
                continue;
            }

            normalized.Add(fullPath);
        }

        if (normalized.Count == 0)
        {
            throw new InvalidOperationException("Select at least one folder before starting cleanup.");
        }

        return normalized;
    }

    public CleanupPlan Scan(
        IReadOnlyList<string> roots,
        IProgress<CleanupProgress>? progress,
        CancellationToken cancellationToken)
    {
        var plan = new CleanupPlan();
        int visited = 0;
        var throttle = new ProgressThrottle(progress);

        foreach (string root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!Directory.Exists(root))
            {
                plan.ScanErrors++;
                AddErrorSample(plan.ErrorSamples, $"Folder not found or inaccessible: {root}");
                continue;
            }

            try
            {
                FileAttributes rootAttributes = File.GetAttributes(root);
                if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
                {
                    plan.SkippedReparsePoints++;
                    continue;
                }
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                plan.ScanErrors++;
                AddErrorSample(plan.ErrorSamples, $"Cannot inspect {root}: {ex.Message}");
                continue;
            }

            var pending = new Stack<(string Path, int Depth)>();
            pending.Push((root, 0));

            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (string currentDirectory, int currentDepth) = pending.Pop();

                try
                {
                    using var guard = new DirectoryGuard(currentDirectory);
                    foreach (FileSystemInfo info in new DirectoryInfo(currentDirectory).EnumerateFileSystemInfos("*", new EnumerationOptions
                    {
                        RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0
                    }))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string entry = info.FullName;

                        try
                        {
                            FileAttributes attributes = info.Attributes;
                            bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                            bool isReparsePoint = (attributes & FileAttributes.ReparsePoint) != 0;

                            if (isDirectory)
                            {
                                if (isReparsePoint)
                                {
                                    plan.SkippedReparsePoints++;
                                    if (plan.SkippedLinks.Count < 20) AddSkippedLinkDetail(plan.SkippedLinks, DescribeLink(entry, isDirectory: true));
                                }
                                else
                                {
                                    int depth = currentDepth + 1;
                                    plan.Directories.Add(new DirectoryItem(entry, depth));
                                    pending.Push((entry, depth));
                                }
                            }
                            else if (isReparsePoint)
                            {
                                // Skip file symbolic links too, and report their target for transparency.
                                plan.SkippedReparsePoints++;
                                if (plan.SkippedLinks.Count < 20) AddSkippedLinkDetail(plan.SkippedLinks, DescribeLink(entry, isDirectory: false));
                            }
                            else
                            {
                                plan.Files.Add(new FileItem(currentDirectory, info.Name));
                            }
                        }
                        catch (Exception ex) when (IsRecoverable(ex))
                        {
                            plan.ScanErrors++;
                            AddErrorSample(plan.ErrorSamples, $"Cannot inspect {entry}: {ex.Message}");
                        }

                        visited++;
                        if (visited % 64 == 0)
                            throttle.Report(visited, 0, $"Scanning folders… {visited:N0} items checked", scanning: true);
                    }
                }
                catch (Exception ex) when (IsRecoverable(ex))
                {
                    plan.ScanErrors++;
                    AddErrorSample(plan.ErrorSamples, $"Cannot read {currentDirectory}: {ex.Message}");
                }
            }
        }

        return plan;
    }

    public async Task<CleanupResult> DeleteAsync(
        CleanupPlan plan,
        IProgress<CleanupProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var result = new CleanupResult
        {
            SkippedReparsePoints = plan.SkippedReparsePoints,
            ScanErrors = plan.ScanErrors
        };
        foreach (string sample in plan.ErrorSamples)
        {
            AddErrorSample(result.ErrorSamples, sample);
        }
        foreach (SkippedLinkDetail detail in plan.SkippedLinks)
        {
            AddSkippedLinkDetail(result.SkippedLinks, detail);
        }

        int total = plan.TotalItems;
        int completed = 0;
        int deletedFiles = 0;
        int deletedDirectories = 0;
        int failedItems = 0;
        int workerCount = Math.Clamp(Environment.ProcessorCount, 1, MaxFileWorkers);
        var throttle = new ProgressThrottle(progress);
        int skippedDuringDelete = 0;
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = workerCount
        };

        try
        {
            if (plan.Files.Count > 0)
            {
                progress?.Report(new CleanupProgress(0, total, $"Deleting files with {workerCount} workers…"));

                await Parallel.ForEachAsync(FileBatches(plan.Files), options, (batch, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    string parent = plan.Files[batch.Start].Parent;
                    DirectoryGuard guard;
                    try { guard = new DirectoryGuard(parent); }
                    catch (Exception ex) when (IsRecoverable(ex))
                    {
                        Interlocked.Add(ref failedItems, batch.End - batch.Start);
                        Interlocked.Add(ref completed, batch.End - batch.Start);
                        AddErrorSample(result.ErrorSamples, $"Cannot safely access {parent}: {ex.Message}");
                        return ValueTask.CompletedTask;
                    }
                    using (guard)
                    {
                        for (int i = batch.Start; i < batch.End; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            string file = Path.Combine(parent, plan.Files[i].Name);
                            try
                            {
                                if (DeleteVerified(file, directory: false, out bool linked))
                                    Interlocked.Increment(ref deletedFiles);
                                else if (linked)
                                    Interlocked.Increment(ref skippedDuringDelete);
                            }
                            catch (Exception ex) when (IsRecoverable(ex))
                            {
                                Interlocked.Increment(ref failedItems);
                                AddErrorSample(result.ErrorSamples, $"Could not delete {file}: {ex.Message}");
                            }
                            finally
                            {
                                int current = Interlocked.Increment(ref completed);
                                if (current % 32 == 0) throttle.Report(current, total, "Deleting files…");
                            }
                        }
                    }
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
            }

            // Scan inserts parents before children. Reverse traversal is child-first,
            // avoiding GroupBy/sorting allocations and additional parallel disk contention.
            for (int i = plan.Directories.Count - 1; i >= 0; i--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DirectoryItem directory = plan.Directories[i];
                try
                {
                    using var guard = new DirectoryGuard(Path.GetDirectoryName(directory.Path)!);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (DeleteVerified(directory.Path, directory: true, out bool linked))
                        deletedDirectories++;
                    else if (linked)
                        skippedDuringDelete++;
                }
                catch (DirectoryNotFoundException) { }
                catch (FileNotFoundException) { }
                catch (Exception ex) when (IsRecoverable(ex))
                {
                    failedItems++;
                    AddErrorSample(result.ErrorSamples, $"Could not remove folder {directory.Path}: {ex.Message}");
                }
                finally
                {
                    completed++;
                    if (completed % 32 == 0) throttle.Report(completed, total, "Removing folders…");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result.WasCancelled = true;
        }

        result.SkippedReparsePoints += skippedDuringDelete;
        result.DeletedFiles = deletedFiles;
        result.DeletedDirectories = deletedDirectories;
        result.FailedItems = failedItems;
        progress?.Report(new CleanupProgress(completed, total,
            result.WasCancelled ? "Cleanup cancelled. Completed deletions remain deleted." : "Cleanup finished."));
        return result;
    }

    private static string NormalizePath(string path)
    {
        string input = Environment.ExpandEnvironmentVariables(path.Trim());
        if (!Path.IsPathFullyQualified(input) || input.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            input.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidOperationException($"Use an ordinary absolute folder path: {path}");
        string fullPath = Path.GetFullPath(input);
        if (Directory.Exists(fullPath)) fullPath = ExpandLongPath(fullPath);
        string root = Path.GetPathRoot(fullPath) ?? string.Empty;
        return string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static void EnsurePathIsNotProtected(string path)
    {
        string? driveRoot = Path.GetPathRoot(path);
        if (!string.IsNullOrWhiteSpace(driveRoot) &&
            string.Equals(path, NormalizePath(driveRoot), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Drive root cannot be cleaned: {path}");
        }

        string windows = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        string windowsTemp = NormalizePath(Path.Combine(windows, "Temp"));
        string prefetch = NormalizePath(Path.Combine(windows, "Prefetch"));
        if (IsSameOrDescendant(windows, path) || (IsSameOrDescendant(path, windows) &&
            !IsSameOrDescendant(path, windowsTemp) &&
            !IsSameOrDescendant(path, prefetch)))
        {
            throw new InvalidOperationException("Windows system folders are protected. Only Windows Temp and Prefetch locations are allowed.");
        }

        string[] protectedTrees =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        ];

        foreach (string protectedTreeValue in protectedTrees)
        {
            if (!string.IsNullOrWhiteSpace(protectedTreeValue))
            {
                string protectedTree = NormalizePath(protectedTreeValue);
                if (IsSameOrDescendant(path, protectedTree) || IsSameOrDescendant(protectedTree, path))
                {
                    throw new InvalidOperationException($"Protected system/application folder cannot be cleaned: {protectedTree}");
                }
            }
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile) &&
            IsSameOrDescendant(NormalizePath(userProfile), path))
        {
            throw new InvalidOperationException("User profile root cannot be cleaned. Select a specific subfolder instead.");
        }

        if (!string.IsNullOrWhiteSpace(driveRoot))
        {
            string usersRoot = NormalizePath(Path.Combine(driveRoot, "Users"));
            if (string.Equals(path, usersRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("C:\\Users cannot be cleaned as a whole. Select a specific profile subfolder instead.");
            }

            if (IsSameOrDescendant(path, usersRoot))
            {
                string relative = Path.GetRelativePath(usersRoot, path);
                if (!relative.Contains(Path.DirectorySeparatorChar) &&
                    !relative.Contains(Path.AltDirectorySeparatorChar))
                {
                    throw new InvalidOperationException("A complete user profile folder is protected. Select a specific subfolder instead.");
                }
            }
        }

        if (IsSameOrDescendant(NormalizePath(AppContext.BaseDirectory), path))
            throw new InvalidOperationException("The CleanSweep application folder or its parent cannot be cleaned.");

        try
        {
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                SkippedLinkDetail detail = DescribeLink(path, isDirectory: true);
                throw new InvalidOperationException(
                    $"Selected folder is a junction or symbolic link and was blocked.{Environment.NewLine}{Environment.NewLine}" +
                    $"Folder path: {detail.Path}{Environment.NewLine}" +
                    $"Actual target path: {detail.TargetPath}{Environment.NewLine}" +
                    $"Reason: {detail.Reason}{Environment.NewLine}{Environment.NewLine}" +
                    "Select its real target folder instead.");
            }
            if (Directory.Exists(path))
            {
                using var guard = new DirectoryGuard(path);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || (ex is IOException && ex is not UnsafePathException))
        {
            // Inaccessible roots are reported during scanning; unsafe aliases still block selection.
        }
    }

    private static SkippedLinkDetail DescribeLink(string path, bool isDirectory)
    {
        string targetPath = "Target could not be resolved (link may be broken or access denied).";
        try
        {
            FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
            {
                targetPath = target.FullName;
            }
        }
        catch (Exception ex) when (IsRecoverable(ex) || ex is NotSupportedException)
        {
            targetPath = $"Target resolution failed: {ex.Message}";
        }

        string reason = isDirectory
            ? "Junction or directory symbolic link skipped to prevent traversal into another location."
            : "File symbolic link skipped to prevent deleting or affecting linked target unexpectedly.";
        return new SkippedLinkDetail(path, targetPath, reason);
    }

    private static void AddSkippedLinkDetail(List<SkippedLinkDetail> details, SkippedLinkDetail detail)
    {
        lock (details)
        {
            if (details.Count < 20)
            {
                details.Add(detail);
            }
        }
    }

    private static bool IsSameOrDescendant(string candidate, string parent)
    {
        if (string.Equals(candidate, parent, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string relative = Path.GetRelativePath(parent, candidate);
        return !Path.IsPathRooted(relative) &&
               relative != ".." &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
               !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool IsRecoverable(Exception ex)
        => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException;

    private static void AddErrorSample(List<string> samples, string message)
    {
        lock (samples)
        {
            if (samples.Count < 8)
            {
                samples.Add(message);
            }
        }
    }
}
