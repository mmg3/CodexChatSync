using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CodexChatSync.App.Models;
using CodexChatSync.Core.Models;

namespace CodexChatSync.App;

public partial class ConflictResolutionWindow : Window
{
    private readonly ObservableCollection<ConflictRow> _rows = [];

    public bool Confirmed { get; private set; }
    public Dictionary<string, ConflictResolution> Resolutions { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ConflictResolutionWindow() : this([]) { }

    public ConflictResolutionWindow(IReadOnlyList<SyncDiffItem> conflicts)
    {
        InitializeComponent();

        foreach (var c in conflicts)
        {
            var localTs = c.Local?.UpdatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm") ?? "-";
            var remoteTs = c.Remote is { UpdatedAtMs: > 0 }
                ? DateTimeOffset.FromUnixTimeMilliseconds(c.Remote.UpdatedAtMs).ToLocalTime().ToString("MM-dd HH:mm")
                : "-";

            _rows.Add(new ConflictRow
            {
                ThreadId = c.ThreadId,
                Title = c.DisplayTitle,
                LocalSummary = $"{c.Local?.Segments.Count ?? 0} seg • {ChatRowItem.FormatBytes(c.Local?.TotalSizeBytes ?? 0)} ({localTs})",
                RemoteSummary = $"{c.Remote?.SegmentCount ?? 0} seg • {ChatRowItem.FormatBytes(c.Remote?.TotalRawSizeBytes ?? 0)} ({remoteTs})",
                SelectedChoiceIndex = 0
            });
        }

        LstConflicts.ItemsSource = _rows;
    }

    private void OnAllLocalClick(object? sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.SelectedChoiceIndex = 1;
    }

    private void OnAllRemoteClick(object? sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.SelectedChoiceIndex = 2;
    }

    private void OnApplyClick(object? sender, RoutedEventArgs e)
    {
        Resolutions.Clear();
        foreach (var r in _rows)
        {
            Resolutions[r.ThreadId] = r.SelectedChoiceIndex switch
            {
                1 => ConflictResolution.KeepLocal,
                2 => ConflictResolution.UseRemote,
                _ => ConflictResolution.Skip
            };
        }
        Confirmed = true;
        Close();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();
}
