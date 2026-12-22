using System.Collections.ObjectModel;
using AirBridge.App.Services;

namespace AirBridge.App.ViewModels;

public sealed partial class ReceivedItemViewModel : ObservableObject
{
    public ReceivedEntry Model { get; private set; }

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private string _sizeText = "";
    [ObservableProperty] private string _dateText = "";
    [ObservableProperty] private string _glyph = "";
    /// <summary>False while a file is still being received.</summary>
    [ObservableProperty] private bool _isReady = true;

    public ReceivedItemViewModel(ReceivedEntry e, bool showPath) { Model = e; Update(e, showPath); }

    public void Update(ReceivedEntry e, bool showPath)
    {
        Model = e;
        Name = e.Name;
        IsReady = !e.IsPartial;
        SizeText = e.IsFolder ? $"{e.ItemCount:N0}{(e.ItemCount >= 1000 ? "+" : "")} item{(e.ItemCount == 1 ? "" : "s")}" : e.IsPartial ? "" : Fmt.Bytes(e.Size);
        DateText = e.ArrivedUtc.ToLocalTime().ToString("d MMM yyyy, HH:mm");
        Glyph = e.IsFolder ? "\uE8B7" : GlyphFor(Path.GetExtension(e.Name));
        Detail = e.IsPartial ? "Incomplete - send it again to finish it"
               : showPath ? Path.GetDirectoryName(e.RelativePath) ?? "" : "";
    }

    private static string GlyphFor(string ext) => ext.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".heic" or ".gif" or ".webp" or ".bmp" or ".tif" or ".tiff" or ".raw" or ".dng" => "\uEB9F",
        ".mov" or ".mp4" or ".mkv" or ".avi" or ".webm" or ".m4v" => "\uE714",
        ".mp3" or ".wav" or ".flac" or ".m4a" or ".aac" or ".ogg" => "\uE8D6",
        ".zip" or ".7z" or ".rar" or ".gz" or ".tar" => "\uF012",
        _ => "\uE8A5",
    };
}

/// <summary>"Received files": everything in the download folder (Downloads\AirBridge unless changed in Settings).</summary>
public sealed partial class ReceivedFilesViewModel : ObservableObject
{
    private readonly SettingsStore _settings;
    private readonly IUiDispatcher _ui;
    private FileSystemWatcher? _watcher;
    private Timer? _debounce;
    private int _pending, _token;
    private string _root = "", _folder = "";

    public ObservableCollection<ReceivedItemViewModel> Items { get; } = new();
    public string[] SortNames { get; } = { "Newest first", "Name", "Largest first" };

    [ObservableProperty] private string _pathText = "";
    [ObservableProperty] private string _countText = "";
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private int _sortIndex;
    [ObservableProperty] private bool _canGoUp;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string _emptyText = "";

    public string Folder => _folder;

    public ReceivedFilesViewModel(SettingsStore settings, IUiDispatcher ui) { _settings = settings; _ui = ui; }

    partial void OnSearchTextChanged(string value) => Schedule(250);
    partial void OnSortIndexChanged(int value) => _ = RefreshAsync();

    // ------------------------------------------------------------------------------------ live updates while the page is visible

    public void Start()
    {
        string root = Path.GetFullPath(_settings.Current.DownloadFolder);
        if (!string.Equals(root, _root, StringComparison.OrdinalIgnoreCase)) { _root = _folder = root; }
        if (!Directory.Exists(_folder)) _folder = _root;
        try
        {
            Directory.CreateDirectory(_root);
            _watcher = new FileSystemWatcher(_root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size };
            _watcher.Created += (_, _) => Schedule(800);
            _watcher.Deleted += (_, _) => Schedule(800);
            _watcher.Renamed += (_, _) => Schedule(800);
            _watcher.Changed += (_, _) => Schedule(800);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { /* no live updates; Refresh still works */ }
        _ = RefreshAsync();
    }

    public void Stop() { _watcher?.Dispose(); _watcher = null; }

    /// <summary>At most one refresh per interval, however many files arrive.</summary>
    private void Schedule(int ms)
    {
        if (Interlocked.Exchange(ref _pending, 1) == 1) return;
        _debounce?.Dispose();
        _debounce = new Timer(tick => { Interlocked.Exchange(ref _pending, 0); _ui.Post(() => _ = RefreshAsync()); }, null, ms, Timeout.Infinite);
    }

    // ------------------------------------------------------------------------------------ navigation

    public void OpenFolder(string path)
    {
        if (!ReceivedFolder.IsInside(_root, path) || !Directory.Exists(path)) return;
        _folder = Path.GetFullPath(path);
        SearchText = "";
        _ = RefreshAsync();
    }

    [RelayCommand]
    private void Up()
    {
        if (CanGoUp && Path.GetDirectoryName(_folder) is { } parent) OpenFolder(parent);
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        int token = Interlocked.Increment(ref _token);
        string root = _root, folder = _folder, search = SearchText;
        if (root.Length == 0) return;
        var sort = SortIndex switch { 1 => ReceivedSort.Name, 2 => ReceivedSort.Largest, _ => ReceivedSort.Newest };
        List<ReceivedEntry> list;
        try { list = await Task.Run(() => ReceivedFolder.List(root, folder, search, sort)).ConfigureAwait(true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { list = new(); }
        if (token != _token) return;                       // a newer refresh is already running

        // Same files in the same order: update the rows in place, so the list neither jumps nor loses its selection.
        bool searching = !string.IsNullOrWhiteSpace(search);
        if (list.Count == Items.Count && list.Select(e => e.FullPath).SequenceEqual(Items.Select(i => i.Model.FullPath)))
            for (int i = 0; i < list.Count; i++) Items[i].Update(list[i], searching);
        else
        {
            Items.Clear();
            foreach (var e in list) Items.Add(new ReceivedItemViewModel(e, searching));
        }

        bool atRoot = string.Equals(Path.TrimEndingDirectorySeparator(folder), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase);
        CanGoUp = !atRoot;
        PathText = folder;
        IsEmpty = Items.Count == 0;
        EmptyText = searching ? "Nothing matches your search in this folder." : atRoot ? "Nothing received yet. Files other PCs send you appear here." : "This folder is empty.";
        int folders = list.Count(e => e.IsFolder), files = list.Count - folders;
        long bytes = list.Where(e => !e.IsPartial).Sum(e => e.Size);
        CountText = Items.Count == 0 ? "" :
            string.Join("  ·  ", new[]
            {
                folders > 0 ? $"{folders:N0} folder{(folders == 1 ? "" : "s")}" : "",
                files > 0 ? $"{files:N0} file{(files == 1 ? "" : "s")}, {Fmt.Bytes(bytes)}" : "",
                list.Count >= ReceivedFolder.MaxEntries ? $"only the first {ReceivedFolder.MaxEntries:N0} are shown" : "",
            }.Where(s => s.Length > 0));
    }
}
