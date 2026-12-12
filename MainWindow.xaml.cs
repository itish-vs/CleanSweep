using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Text.Json;
using System.Windows.Threading;
using CleanSweep.Models;
using CleanSweep.Services;
using Microsoft.Win32;

namespace CleanSweep;

public partial class MainWindow : Window
{
    private readonly CleanupService _cleanupService = new();
    private readonly SettingsService _settingsService = new();
    private CancellationTokenSource? _cleanupCancellation;
    private bool _closeAfterCleanup;
    private bool _isBulkUpdatingSelection;
    private bool _settingsValid = true;
    private bool _maintenanceBusy;
    private bool _ramRefreshRunning;
    private bool _windowClosed;
    private readonly DispatcherTimer _ramTimer = new() { Interval = TimeSpan.FromSeconds(3) };

    private sealed class LatestProgress : IProgress<CleanupProgress>
    {
        private CleanupProgress? _latest;
        public void Report(CleanupProgress value) => Interlocked.Exchange(ref _latest, value);
        public CleanupProgress? Take() => Interlocked.Exchange(ref _latest, null);
    }

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        try { LoadFolders(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or System.Security.SecurityException or NotSupportedException)
        {
            _settingsValid = false;
            SetBusyState(false);
            StatusText.Text = "Configuration invalid. Repair localsetting.json and restart.";
            Loaded += (_, _) => MessageBox.Show(this, ex.Message, "Settings could not be loaded", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        UpdateLocationsCount();
        _ramTimer.Tick += async (_, _) => await RefreshRamAsync();
        Loaded += async (_, _) => { _ramTimer.Start(); await RefreshRamAsync(); };
    }

    public ObservableCollection<FolderEntry> Folders { get; } = [];

    private void LoadFolders()
    {
        UserSettings settings = _settingsService.Load();

        foreach (FolderSetting folder in settings.Folders)
        {
            AddFolderEntry(
                folder.Path,
                isDefault: folder.IsDefault,
                displayName: string.IsNullOrWhiteSpace(folder.DisplayName) ? "Custom folder" : folder.DisplayName,
                isEnabled: folder.IsEnabled);
        }
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose folder to clean",
            Multiselect = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ShowHiddenItems = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        foreach (string path in dialog.FolderNames)
        {
            AddFolderEntry(path, isDefault: false, displayName: "Custom folder");
        }

        SaveFolderSettings();
        UpdateLocationsCount();
    }

    private void RemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: FolderEntry entry } || entry.IsDefault)
        {
            return;
        }

        entry.PropertyChanged -= Folder_PropertyChanged;
        Folders.Remove(entry);
        SaveFolderSettings();
        UpdateLocationsCount();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        _isBulkUpdatingSelection = true;
        try
        {
            foreach (FolderEntry folder in Folders)
            {
                folder.IsEnabled = true;
            }
        }
        finally
        {
            _isBulkUpdatingSelection = false;
        }

        SaveFolderSettings();
        UpdateLocationsCount();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        _isBulkUpdatingSelection = true;
        try
        {
            foreach (FolderEntry folder in Folders)
            {
                folder.IsEnabled = false;
            }
        }
        finally
        {
            _isBulkUpdatingSelection = false;
        }

        SaveFolderSettings();
        UpdateLocationsCount();
    }

    private async void CleanButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_settingsValid || _maintenanceBusy) return;
        if (_cleanupCancellation is not null)
        {
            _cleanupCancellation.Cancel();
            StatusText.Text = "Cancellation requested. Finishing current file operations…";
            CleanButton.Content = "Cancelling…";
            CleanButton.IsEnabled = false;
            return;
        }

        string[] selectedPaths = Folders
            .Where(folder => folder.IsEnabled)
            .Select(folder => folder.Path)
            .ToArray();

        if (selectedPaths.Length == 0)
        {
            MessageBox.Show(this, "Select at least one folder.", "CleanSweep", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        IReadOnlyList<string> roots;
        try
        {
            roots = _cleanupService.ValidateAndNormalizeRoots(selectedPaths);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            MessageBox.Show(this, ex.Message, "Folder selection blocked", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string confirmation =
            $"This will permanently delete all files and nested folders inside {roots.Count} selected location(s).\n\n" +
            string.Join("\n", roots.Take(8)) + (roots.Count > 8 ? $"\n...and {roots.Count - 8} more" : "") + "\n\n" +
            "The selected root folders will remain. Locked or protected items may be skipped.\n\n" +
            "Deleted items cannot be restored from Recycle Bin. Continue?";

        MessageBoxResult confirm = MessageBox.Show(
            this,
            confirmation,
            "Confirm permanent cleanup",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        _cleanupCancellation = new CancellationTokenSource();
        CancellationToken cancellationToken = _cleanupCancellation.Token;
        SetBusyState(isBusy: true);
        CleanupProgressBar.Value = 0;
        CleanupProgressBar.IsIndeterminate = true;
        ProgressText.Text = string.Empty;
        StatusText.Text = "Scanning selected folders…";

        var progress = new LatestProgress();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) =>
        {
            if (!cancellationToken.IsCancellationRequested && progress.Take() is { } update)
                UpdateProgress(update);
        };
        timer.Start();

        try
        {
            CleanupPlan plan = await Task.Run(
                () => _cleanupService.Scan(roots, progress, cancellationToken),
                cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            progress.Take();
            CleanupProgressBar.IsIndeterminate = false;
            CleanupProgressBar.Maximum = Math.Max(1, plan.TotalItems);
            CleanupProgressBar.Value = 0;
            StatusText.Text = $"Found {plan.Files.Count:N0} files and {plan.Directories.Count:N0} folders. Starting cleanup…";

            CleanupResult result = await Task.Run(() => _cleanupService.DeleteAsync(plan, progress, cancellationToken));
            timer.Stop();
            if (progress.Take() is { } finalProgress) UpdateProgress(finalProgress);
            ShowCleanupResult(result, plan.TotalItems);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Scan cancelled. No deletion was started.";
            ProgressText.Text = string.Empty;
            if (!_closeAfterCleanup) MessageBox.Show(this,
                "Cleanup was cancelled during scanning. No files or folders were deleted.",
                "Cleanup cancelled", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Cleanup stopped because of an unexpected error.";
            MessageBox.Show(this, ex.ToString(), "CleanSweep error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            timer.Stop();
            _cleanupCancellation.Dispose();
            _cleanupCancellation = null;
            SetBusyState(isBusy: false);
            if (_closeAfterCleanup)
            {
                _closeAfterCleanup = false;
                Close();
            }
        }
    }

    private static string FormatRam(ulong bytes) => $"{bytes / 1073741824d:N2} GiB";
    private static string FormatDelta(long bytes) => $"{(bytes > 0 ? "+" : bytes < 0 ? "−" : "")}{Math.Abs(bytes / 1048576d):N1} MiB";

    private void ShowRam(MemorySnapshot snapshot)
    {
        RamTotalText.Text = FormatRam(snapshot.Total);
        RamUsedText.Text = FormatRam(snapshot.Used);
        RamAvailableText.Text = FormatRam(snapshot.Available);
        RamStandbyText.Text = snapshot.Standby is ulong standby ? FormatRam(standby) : "Unavailable";
        RamUsageBar.Value = snapshot.Total == 0 ? 0 : Math.Clamp(snapshot.Used * 100d / snapshot.Total, 0, 100);
        RamUsageBar.ToolTip = $"{RamUsageBar.Value:N0}% of usable physical RAM in use";
    }

    private async Task RefreshRamAsync()
    {
        if (_windowClosed || _maintenanceBusy || _ramRefreshRunning) return;
        _ramRefreshRunning = true;
        try
        {
            MemorySnapshot snapshot = await Task.Run(() => MemoryService.Read(includeLists: true));
            if (!_windowClosed && !_maintenanceBusy) ShowRam(snapshot);
        }
        catch (Exception)
        {
            if (!_windowClosed && !_maintenanceBusy)
            {
                RamTotalText.Text = RamUsedText.Text = RamAvailableText.Text = RamStandbyText.Text = "Unavailable";
                RamUsageBar.Value = 0;
            }
        }
        finally { _ramRefreshRunning = false; }
    }

    private async void IconRepair_Click(object sender, RoutedEventArgs e)
    {
        if (_maintenanceBusy || _cleanupCancellation is not null) return;
        if (MessageBox.Show(this,
            "Explorer will be stopped and restarted. Desktop, taskbar and File Explorer windows may disappear temporarily. Finish any file transfers first. Only icon cache database files will be targeted. Continue?",
            "Rebuild icon cache", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunMaintenanceAsync("Rebuilding icon cache…", async () => await IconCacheService.RebuildAsync());
    }

    private async void ClearRam_Click(object sender, RoutedEventArgs e) => await RunMemoryAsync(MemoryAction.TrimWorkingSets);
    private async void ClearStandby_Click(object sender, RoutedEventArgs e) => await RunMemoryAsync(MemoryAction.PurgeStandby);

    private async Task RunMemoryAsync(MemoryAction action)
    {
        if (_maintenanceBusy || _cleanupCancellation is not null) return;
        bool trim = action == MemoryAction.TrimWorkingSets;
        string title = trim ? "Clear RAM" : "Empty standby list";
        string warning = trim
            ? "This trims working sets system-wide, including running apps. No apps are closed, but Windows may need to reload pages, temporarily slowing apps or games. Use only when troubleshooting memory pressure. Administrator approval is required. Continue?"
            : "This discards reusable Windows standby cache. Standby memory is already available to apps. Clearing it may temporarily increase disk activity and reduce performance. Administrator approval is required. Continue?";
        if (MessageBox.Show(this, warning, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        MemorySnapshot before = default, after = default;
        RamResultText.Text = "Measuring memory before operation…";
        await RunMaintenanceAsync(title + "…", async () =>
        {
            before = MemoryService.Read(includeLists: true);
            await MemoryService.RunElevatedAsync(action).ConfigureAwait(false);
            await Task.Delay(350).ConfigureAwait(false);
            after = MemoryService.Read(includeLists: true);
            return title + " completed.";
        }, () =>
        {
            ShowRam(after);
            long availableDelta = MemorySnapshot.Delta(before.Available, after.Available);
            var parts = new List<string> { $"Available: {FormatRam(before.Available)} → {FormatRam(after.Available)} ({FormatDelta(availableDelta)} change)" };
            if (before.Standby is ulong standbyBefore && after.Standby is ulong standbyAfter)
                parts.Add($"Standby: {FormatRam(standbyBefore)} → {FormatRam(standbyAfter)} ({FormatDelta(MemorySnapshot.Delta(standbyBefore, standbyAfter))})");
            if (before.Free is ulong freeBefore && after.Free is ulong freeAfter)
                parts.Add($"Free/zeroed: {FormatRam(freeBefore)} → {FormatRam(freeAfter)} ({FormatDelta(MemorySnapshot.Delta(freeBefore, freeAfter))})");
            RamResultText.Text = string.Join("  |  ", parts) + "  •  Observed change, not guaranteed savings.";
        }, () => RamResultText.Text = "Memory operation did not complete or could not be measured; no savings claimed.");
    }

    private async Task RunMaintenanceAsync(string busyMessage, Func<Task<string>> work, Action? onSuccess = null, Action? onFailure = null)
    {
        _maintenanceBusy = true;
        SetBusyState(true);
        CleanupProgressBar.IsIndeterminate = true;
        ProgressText.Text = string.Empty;
        StatusText.Text = busyMessage;
        try
        {
            string result = await Task.Run(work);
            onSuccess?.Invoke();
            StatusText.Text = result;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            onFailure?.Invoke();
            StatusText.Text = "Administrator approval cancelled. No memory command was run.";
        }
        catch (Exception ex)
        {
            onFailure?.Invoke();
            StatusText.Text = "Maintenance did not complete: " + ex.Message;
            MessageBox.Show(this, StatusText.Text, "Maintenance", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _maintenanceBusy = false;
            CleanupProgressBar.IsIndeterminate = false;
            CleanupProgressBar.Value = 0;
            SetBusyState(false);
            await RefreshRamAsync();
        }
    }

    private void UpdateProgress(CleanupProgress update)
    {
        StatusText.Text = update.Message;

        if (update.IsScanning)
        {
            CleanupProgressBar.IsIndeterminate = true;
            ProgressText.Text = string.Empty;
            return;
        }

        CleanupProgressBar.IsIndeterminate = false;
        CleanupProgressBar.Maximum = Math.Max(1, update.Total);
        CleanupProgressBar.Value = Math.Max(CleanupProgressBar.Value, Math.Min(update.Completed, CleanupProgressBar.Maximum));
        ProgressText.Text = update.Total == 0
            ? string.Empty
            : $"{update.Completed:N0} / {update.Total:N0}";
    }

    private void ShowCleanupResult(CleanupResult result, int plannedItems)
    {
        string outcome = result.WasCancelled ? "Cleanup cancelled." : "Cleanup completed.";
        StatusText.Text = result.WasCancelled
            ? $"Cancelled. Deleted {result.TotalDeleted:N0} items before cancellation."
            : $"Done. Deleted {result.TotalDeleted:N0} items.";

        if (plannedItems == 0)
        {
            StatusText.Text = result.ScanErrors == 0
                ? "No files or nested folders found. Selected root folders were kept."
                : "No items found. Some locations could not be scanned.";
        }

        var lines = new List<string>
        {
            outcome,
            string.Empty,
            $"Files deleted: {result.DeletedFiles:N0}",
            $"Folders removed: {result.DeletedDirectories:N0}",
            $"Items that could not be deleted: {result.FailedItems:N0}",
            $"Scan errors or missing folders: {result.ScanErrors:N0}",
            $"Junctions / linked items skipped: {result.SkippedReparsePoints:N0}",
            string.Empty,
            "Selected root folders were kept."
        };

        if (result.SkippedLinks.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add($"Skipped junctions / symbolic links (details, up to {result.SkippedLinks.Count} shown):");
            foreach (SkippedLinkDetail link in result.SkippedLinks)
            {
                lines.Add(string.Empty);
                lines.Add($"Folder path: {link.Path}");
                lines.Add($"Actual target path: {link.TargetPath}");
                lines.Add($"Reason: {link.Reason}");
            }
            if (result.SkippedReparsePoints > result.SkippedLinks.Count)
            {
                lines.Add($"Additional linked items skipped: {result.SkippedReparsePoints - result.SkippedLinks.Count}");
            }
        }

        if (result.ErrorSamples.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Some details:");
            lines.AddRange(result.ErrorSamples.Take(5).Select(item => "• " + item));
        }

        if (_closeAfterCleanup) return;
        var report = new System.Windows.Controls.TextBox
        {
            Text = string.Join(Environment.NewLine, lines), IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            Padding = new Thickness(12), FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), FontSize = 14
        };
        var dialog = new Window
        {
            Owner = this, Title = result.WasCancelled ? "Cleanup cancelled" : "Cleanup report",
            Width = 680, Height = 500, MinWidth = 420, MinHeight = 260, Content = report,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Background = (System.Windows.Media.Brush)FindResource("CardBrush")
        };
        dialog.ShowDialog();
    }

    private void AddFolderEntry(string path, bool isDefault, string displayName, bool isEnabled = true)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (Folders.Any(folder => string.Equals(folder.Path.TrimEnd('\\'), fullPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var entry = new FolderEntry(fullPath, isDefault, displayName, isEnabled);
        entry.PropertyChanged += Folder_PropertyChanged;
        Folders.Add(entry);

        UpdateLocationsCount();
    }

    private void Folder_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FolderEntry.IsEnabled))
        {
            if (!_isBulkUpdatingSelection)
            {
                SaveFolderSettings();
                UpdateLocationsCount();
            }
        }
    }

    private void SaveFolderSettings()
    {
        if (!_settingsValid) return;
        try
        {
            _settingsService.Save(new UserSettings
            {
                Version = 1,
                Folders = Folders
                    .GroupBy(folder => folder.Path, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .Select(folder => new FolderSetting
                    {
                        Path = folder.Path,
                        DisplayName = folder.DisplayName,
                        IsDefault = folder.IsDefault,
                        IsEnabled = folder.IsEnabled
                    })
                    .ToList()
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            MessageBox.Show(this,
                $"Could not save folder settings to localsetting.json beside CleanSweep.exe.\n\n{ex.Message}\n\nMove CleanSweep to a folder where your Windows account has write permission.",
                "Settings could not be saved", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateLocationsCount()
    {
        int selected = Folders.Count(folder => folder.IsEnabled);
        LocationsCountText.Text = $"{Folders.Count} locations  ·  {selected} selected";
    }

    private void SetBusyState(bool isBusy)
    {
        FolderListCard.IsEnabled = !isBusy && _settingsValid;
        AddFolderButton.IsEnabled = !isBusy && _settingsValid;
        SelectAllButton.IsEnabled = !isBusy && _settingsValid;
        ClearSelectionButton.IsEnabled = !isBusy && _settingsValid;
        MaintenanceButtons.IsEnabled = !isBusy;
        CleanButton.IsEnabled = _settingsValid && !_maintenanceBusy;
        CleanButton.Content = _maintenanceBusy ? "Maintenance running…" : isBusy ? "Cancel cleanup" : "Clean selected folders";
        CleanButton.Background = isBusy ? System.Windows.Media.Brushes.IndianRed :
            (System.Windows.Media.Brush)FindResource("AccentBrush");
        CleanButton.MinWidth = 190;
    }

    protected override void OnClosed(EventArgs e)
    {
        _windowClosed = true;
        _ramTimer.Stop();
        base.OnClosed(e);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_maintenanceBusy)
        {
            e.Cancel = true;
            StatusText.Text = "Maintenance is running. Close after the operation finishes.";
            return;
        }
        if (_cleanupCancellation is not null)
        {
            e.Cancel = true;
            _closeAfterCleanup = true;
            _cleanupCancellation.Cancel();
            StatusText.Text = "Cancelling cleanup before closing…";
            return;
        }

        base.OnClosing(e);
    }
}
