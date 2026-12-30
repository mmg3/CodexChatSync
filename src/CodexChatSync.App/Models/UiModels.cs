using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using CodexChatSync.Core.Models;

namespace CodexChatSync.App.Models;

public sealed class ChatRowItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private readonly Action<ChatRowItem>? _onSelectionChanged;

    public ChatRowItem(SyncDiffItem item, bool isSelected, Action<ChatRowItem>? onSelectionChanged = null)
    {
        Item = item;
        _isSelected = isSelected;
        _onSelectionChanged = onSelectionChanged;
    }

    public SyncDiffItem Item { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
            _onSelectionChanged?.Invoke(this);
        }
    }

    public string ThreadId => Item.ThreadId;
    public string StatusLabel => Item.StatusLabel;
    public string Title => (Item.Archived ? "[Arch] " : string.Empty) + Item.DisplayTitle;
    public string Project => Item.DisplayProject;
    public int Segments => Item.Local?.Segments.Count ?? Item.Remote?.SegmentCount ?? 0;
    public string SizeText => FormatBytes(Item.SizeBytes);
    public string UpdatedText => Item.LatestTimestampUtc > DateTimeOffset.MinValue
        ? Item.LatestTimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
        : "-";
    public string Cwd => Item.Cwd;

    public IBrush StatusBackground => new SolidColorBrush(Color.Parse(Item.Status switch
    {
        SyncItemStatus.UpToDate => "#DCFCE7",
        SyncItemStatus.LocalOnly => "#DBEAFE",
        SyncItemStatus.LocalNewer => "#E0E7FF",
        SyncItemStatus.RemoteOnly => "#F3E8FF",
        SyncItemStatus.RemoteNewer => "#EDE9FE",
        SyncItemStatus.Conflict => "#FEF3C7",
        _ => "#F1F5F9"
    }));

    public IBrush StatusForeground => new SolidColorBrush(Color.Parse(Item.Status switch
    {
        SyncItemStatus.UpToDate => "#166534",
        SyncItemStatus.LocalOnly => "#1D4ED8",
        SyncItemStatus.LocalNewer => "#3730A3",
        SyncItemStatus.RemoteOnly => "#6B21A8",
        SyncItemStatus.RemoteNewer => "#5B21B6",
        SyncItemStatus.Conflict => "#92400E",
        _ => "#334155"
    }));

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:N1} KB";
        return $"{bytes / (1024.0 * 1024.0):N1} MB";
    }
}

public sealed class PathMappingRow : INotifyPropertyChanged
{
    private bool _enabled = true;
    private string _sourcePrefix = string.Empty;
    private string _targetPrefix = string.Empty;

    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; OnPropertyChanged(); }
    }

    public string SourcePrefix
    {
        get => _sourcePrefix;
        set { _sourcePrefix = value; OnPropertyChanged(); }
    }

    public string TargetPrefix
    {
        get => _targetPrefix;
        set { _targetPrefix = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ZipEntryRow : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public required string ThreadId { get; init; }
    public required string Title { get; init; }
    public required string Project { get; init; }
    public required int Segments { get; init; }
    public required string Cwd { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class BackupRow
{
    public required string Id { get; init; }
    public required int FileCount { get; init; }
    public required string SizeText { get; init; }
    public required string DateText { get; init; }
}

public sealed class ConflictRow : INotifyPropertyChanged
{
    private int _selectedChoiceIndex;

    public required string ThreadId { get; init; }
    public required string Title { get; init; }
    public required string LocalSummary { get; init; }
    public required string RemoteSummary { get; init; }
    public string[] Choices { get; } = ["Omitir", "Conservar local", "Usar remoto"];

    public int SelectedChoiceIndex
    {
        get => _selectedChoiceIndex;
        set { _selectedChoiceIndex = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
