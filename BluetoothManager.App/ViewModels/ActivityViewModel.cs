using System.Collections.ObjectModel;
using BluetoothManager.Core.Enums;
using BluetoothManager.Core.Interfaces;
using BluetoothManager.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BluetoothManager.App.ViewModels;

public sealed partial class ActivityViewModel : ObservableObject
{
    private readonly IConnectionHistoryRepository _historyRepository;
    private readonly List<ConnectionHistoryEntry> _allEntries = [];

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedEventFilter = "All Events";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private int _totalCount;

    public ObservableCollection<ConnectionHistoryEntry> FilteredEntries { get; } = [];

    public IReadOnlyList<string> EventFilterOptions { get; } =
    [
        "All Events",
        "Connections",
        "Failures & Timeouts",
        "Disconnections",
        "Retries",
        "Radio & Power"
    ];

    public bool IsEmpty => FilteredEntries.Count == 0;

    public ActivityViewModel(IConnectionHistoryRepository historyRepository)
    {
        _historyRepository = historyRepository;
    }

    public async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var items = await _historyRepository.GetRecentAsync(limit: 400);
            _allEntries.Clear();
            _allEntries.AddRange(items);
            ApplyFilter();
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void PrependEntry(ConnectionHistoryEntry entry)
    {
        _allEntries.Insert(0, entry);
        if (_allEntries.Count > 500)
        {
            _allEntries.RemoveAt(_allEntries.Count - 1);
        }
        ApplyFilter();
    }

    partial void OnSearchQueryChanged(string value) => ApplyFilter();
    partial void OnSelectedEventFilterChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        IEnumerable<ConnectionHistoryEntry> query = _allEntries;

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var term = SearchQuery.Trim();
            query = query.Where(e =>
                (e.DeviceDisplayName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || e.DeviceId.Contains(term, StringComparison.OrdinalIgnoreCase)
                || e.Result.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (e.ErrorMessage?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        query = SelectedEventFilter switch
        {
            "Connections" => query.Where(e => e.EventType == ConnectionEventType.Connected),
            "Failures & Timeouts" => query.Where(e =>
                e.EventType is ConnectionEventType.RetryExhausted or ConnectionEventType.UnsupportedMechanism
                || e.Result is "TimedOut" or "DeviceUnreachable" or "Failed" or "PermissionDenied" or "VerificationFailed" or "RadioUnavailable"),
            "Disconnections" => query.Where(e => e.EventType is ConnectionEventType.Disconnected or ConnectionEventType.UnexpectedDisconnection),
            "Retries" => query.Where(e => e.EventType is ConnectionEventType.RetryAttempt or ConnectionEventType.AutoReconnectScheduled or ConnectionEventType.RetryExhausted),
            "Radio & Power" => query.Where(e => e.EventType is ConnectionEventType.RadioStateChanged or ConnectionEventType.SystemPowerEvent),
            _ => query
        };

        var results = query.ToList();
        FilteredEntries.Clear();
        foreach (var item in results)
        {
            FilteredEntries.Add(item);
        }

        TotalCount = results.Count;
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        await _historyRepository.ClearAllAsync();
        _allEntries.Clear();
        ApplyFilter();
    }
}
