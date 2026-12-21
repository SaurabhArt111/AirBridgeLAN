using System.Collections.ObjectModel;
using AirBridge.App.Services;

namespace AirBridge.App.ViewModels;

public enum Level { Ok, Warning, Error }

public sealed class AuditEntryViewModel
{
    public AuditEntry Model { get; }
    public string Title { get; }
    public string Detail { get; }
    public string PeerLine { get; }
    public string TimeText { get; }
    public string DateText { get; }
    public string Category { get; }
    public string Glyph { get; }
    public Level Level { get; }

    public AuditEntryViewModel(AuditEntry e)
    {
        Model = e;
        Title = e.Summary;
        Category = e.Category;
        var local = e.TimestampUtc.ToLocalTime();
        TimeText = local.ToString("HH:mm:ss");
        DateText = local.ToString("d MMM yyyy");
        Level = e.Status switch { "Error" => Level.Error, "Warning" => Level.Warning, _ => Level.Ok };

        var parts = new List<string>();
        if (!string.IsNullOrEmpty(e.Before) || !string.IsNullOrEmpty(e.After))
            parts.Add($"{e.Before ?? "-"}  →  {e.After ?? "-"}");
        if (e.SizeBytes is { } sz && e.FileName != null) parts.Add(Fmt.Bytes(sz));
        if (e.SpeedMBps is { } sp && sp > 0) parts.Add($"{sp:0.0} MB/s");
        if (e.DurationMs is { } ms && e.FileName != null) parts.Add(Fmt.Duration(TimeSpan.FromMilliseconds(ms)));
        if (e.HashStatus != null) parts.Add("SHA-256 " + e.HashStatus.ToLowerInvariant());
        Detail = string.Join("  ·  ", parts);

        PeerLine = e.PeerName == null ? "" :
            $"{e.PeerName}  ·  {e.PeerIp}" + (string.IsNullOrEmpty(e.PeerMac) ? "" : $"  ·  {e.PeerMac}");

        Glyph = e.Category switch
        {
            AuditCategory.System => "",      // settings-ish
            AuditCategory.Peer => "",
            AuditCategory.Transfer => e.Direction == "Receive" ? "" : "",
            AuditCategory.Security => "",
            _ => "",
        };
    }
}

public sealed partial class AuditLogViewModel : ObservableObject
{
    private readonly AuditDatabase _db;
    private readonly IUiDispatcher _ui;
    private Timer? _auto;
    private int _refreshToken;
    private Timer? _debounce;

    public ShellViewModel Shell { get; }
    public ObservableCollection<AuditEntryViewModel> Entries { get; } = new();
    public string[] Categories { get; } = new[] { "All" }.Concat(AuditCategory.All).ToArray();

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _selectedCategory = "All";
    [ObservableProperty] private string _countText = "";
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private string _exportMessage = "";

    public AuditLogViewModel(AuditDatabase db, ShellViewModel shell, IUiDispatcher ui)
    {
        _db = db; Shell = shell; _ui = ui;
    }

    partial void OnSearchTextChanged(string value) => ScheduleRefresh();
    partial void OnSelectedCategoryChanged(string value) => ScheduleRefresh();

    private void ScheduleRefresh()
    {
        _debounce?.Dispose();
        _debounce = new Timer(tick => _ui.Post(() => _ = RefreshAsync()), null, 250, Timeout.Infinite);   // debounce typing
    }

    /// <summary>Live-tail while the page is visible.</summary>
    public void StartAutoRefresh()
    {
        _auto?.Dispose();
        _auto = new Timer(tick => _ui.Post(() => _ = RefreshAsync()), null, 0, 3000);
    }

    public void StopAutoRefresh() { _auto?.Dispose(); _auto = null; }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        int token = Interlocked.Increment(ref _refreshToken);
        string? search = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText;
        string? cat = SelectedCategory == "All" ? null : SelectedCategory;
        var rows = await Task.Run(() => _db.Query(search, cat, 1000)).ConfigureAwait(true);
        if (token != _refreshToken) return;                  // a newer refresh is already running

        // Replace only when something changed, so the list does not jump while the user reads it.
        if (Entries.Count == rows.Count && rows.Count > 0 && Entries[0].Model.Id == rows[0].Id && Entries[^1].Model.Id == rows[^1].Id) return;
        Entries.Clear();
        foreach (var r in rows) Entries.Add(new AuditEntryViewModel(r));
        IsEmpty = Entries.Count == 0;
        CountText = Entries.Count == 0 ? "No matching entries" : $"{Entries.Count:N0} entr{(Entries.Count == 1 ? "y" : "ies")}";
    }

    /// <summary>Exports everything that matches the current search/category (not just the visible 1000 rows).</summary>
    public async Task ExportAsync(string path, bool csv)
    {
        try
        {
            string? search = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText;
            string? cat = SelectedCategory == "All" ? null : SelectedCategory;
            await Task.Run(() =>
            {
                var rows = _db.Query(search, cat, 1_000_000);
                if (csv) AuditDatabase.ExportCsv(path, rows); else AuditDatabase.ExportJson(path, rows);
            }).ConfigureAwait(true);
            ExportMessage = $"Exported to {path}";
        }
        catch (Exception ex) { ExportMessage = "Export failed: " + ex.Message; }
    }
}
