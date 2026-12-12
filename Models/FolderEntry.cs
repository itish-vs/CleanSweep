using System.IO;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace CleanSweep.Models;

public sealed class FolderEntry : INotifyPropertyChanged
{
    private bool _isEnabled;

    public FolderEntry(string path, bool isDefault, string displayName, bool isEnabled = true)
    {
        Path = path;
        IsDefault = isDefault;
        DisplayName = displayName;
        _isEnabled = isEnabled;
        AvailabilityLabel = Directory.Exists(Path) ? "Available" : "Not found";
    }

    public string Path { get; }
    public string DisplayName { get; }
    public bool IsDefault { get; }
    public bool IsCustom => !IsDefault;
    public string KindLabel => IsDefault ? "DEFAULT" : "CUSTOM";
    public string AvailabilityLabel { get; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value)
            {
                return;
            }

            _isEnabled = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
