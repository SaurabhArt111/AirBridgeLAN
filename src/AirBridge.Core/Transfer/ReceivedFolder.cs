namespace AirBridge.Core.Transfer;

public sealed class ReceivedEntry
{
    public string Name { get; init; } = "";
    public string FullPath { get; init; } = "";
    /// <summary>Path below the download folder ("Lounge\IMG_1.MOV"); shown in search results.</summary>
    public string RelativePath { get; init; } = "";
    public bool IsFolder { get; init; }
    public long Size { get; init; }
    public int ItemCount { get; init; }
    public DateTime ArrivedUtc { get; init; }
    /// <summary>Still being received: "name.ext.abpart".</summary>
    public bool IsPartial { get; init; }
}

public enum ReceivedSort { Newest, Name, Largest }

/// <summary>Read-only view of the download folder for the "Received files" page. Never leaves the root folder.</summary>
public static class ReceivedFolder
{
    public const int MaxEntries = 5000;

    private static readonly EnumerationOptions TopOnly = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.Hidden };
    private static readonly EnumerationOptions Deep = new()
    { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReparsePoint };

    /// <summary>"holiday.jpg" becomes "Pictures/holiday.jpg". Files inside a sent folder stay where they are.</summary>
    public static string Sorted(string relative) => relative.Contains('/') ? relative : FolderFor(relative) + "/" + relative;

    public static string FolderFor(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".heic" or ".heif" or ".gif" or ".webp" or ".avif" or ".bmp" or ".tif" or ".tiff" or ".dng" or ".raw" or ".svg" => "Pictures",
        ".mov" or ".mp4" or ".m4v" or ".mkv" or ".avi" or ".webm" or ".3gp" => "Videos",
        ".mp3" or ".wav" or ".flac" or ".m4a" or ".aac" or ".ogg" or ".opus" or ".wma" => "Music",
        ".pdf" or ".txt" or ".md" or ".rtf" or ".csv" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".odt" or ".ods" or ".odp" or ".epub" or ".pages" or ".numbers" or ".key" => "Documents",
        ".zip" or ".7z" or ".rar" or ".gz" or ".tar" or ".xz" or ".iso" => "Archives",
        ".exe" or ".msi" or ".msix" or ".appx" or ".apk" or ".dmg" => "Programs",
        _ => "Other",
    };

    public static bool IsInside(string root, string path)
    {
        string r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return p.Equals(r, StringComparison.OrdinalIgnoreCase) || p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>One folder level, or - when <paramref name="search"/> is set - every match below <paramref name="folder"/>.</summary>
    public static List<ReceivedEntry> List(string root, string folder, string? search = null, ReceivedSort sort = ReceivedSort.Newest)
    {
        var result = new List<ReceivedEntry>();
        if (!Directory.Exists(folder) || !IsInside(root, folder)) return result;
        bool searching = !string.IsNullOrWhiteSpace(search);
        string term = search?.Trim() ?? "";

        foreach (var info in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", searching ? Deep : TopOnly))
        {
            string name = info.Name;
            if (name.EndsWith(".abstate", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".abstate.tmp", StringComparison.OrdinalIgnoreCase)) continue;
            bool partial = name.EndsWith(".abpart", StringComparison.OrdinalIgnoreCase);
            if (partial) name = name[..^".abpart".Length];
            if (searching && !name.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                bool dir = info is DirectoryInfo;
                result.Add(new ReceivedEntry
                {
                    Name = name, FullPath = info.FullName, RelativePath = Path.GetRelativePath(root, info.FullName), IsFolder = dir, IsPartial = partial,
                    Size = info is FileInfo fi ? fi.Length : 0,
                    ItemCount = dir ? Directory.EnumerateFileSystemEntries(info.FullName, "*", TopOnly).Take(1000).Count() : 0,
                    // A received file keeps the date of the original, so "newest" goes by when it arrived here.
                    ArrivedUtc = info.CreationTimeUtc,
                });
            }
            catch (IOException) { }                      // deleted or renamed while we were looking
            catch (UnauthorizedAccessException) { }
            if (result.Count >= MaxEntries) break;
        }

        IEnumerable<ReceivedEntry> sorted = result.OrderByDescending(e => e.IsFolder);
        sorted = sort switch
        {
            ReceivedSort.Name => ((IOrderedEnumerable<ReceivedEntry>)sorted).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase),
            ReceivedSort.Largest => ((IOrderedEnumerable<ReceivedEntry>)sorted).ThenByDescending(e => e.Size),
            _ => ((IOrderedEnumerable<ReceivedEntry>)sorted).ThenByDescending(e => e.ArrivedUtc),
        };
        return sorted.ToList();
    }
}
