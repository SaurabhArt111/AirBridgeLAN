namespace AirBridge.Core.Transfer;

/// <summary>What all ways of receiving have in common: a safe, free file name, and turning the partial file into the real one.</summary>
internal static class IncomingFiles
{
    /// <param name="used">Names already given out in this transfer: several "image.jpg" in one go are normal on phones.</param>
    /// <returns>Null if no safe name can be made.</returns>
    public static string? Allocate(string root, string name, bool sort, HashSet<string> used)
    {
        name = SafePath.Clean(name);
        if (sort) name = ReceivedFolder.Sorted(name);
        if (SafePath.Resolve(root, name) is not { } wanted) return null;
        string path = SafePath.UniqueName(wanted);
        for (int i = 1; !used.Add(path); i++) path = SafePath.UniqueName(Numbered(wanted, i));
        return path;
    }

    private static string Numbered(string path, int i) => Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)} ({i}){Path.GetExtension(path)}");

    /// <summary>Gives a complete partial file its real name. Returns the name it finally got.</summary>
    public static string Finish(string part, string path, bool mark, DateTime? modified)
    {
        if (mark) DownloadMark.Set(part);
        string final = path;
        for (int i = 1; File.Exists(final) || Directory.Exists(final); i++) final = Numbered(path, i);
        File.Move(part, final, overwrite: false);
        if (modified is { } t) try { File.SetLastWriteTimeUtc(final, t); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return final;
    }

    public static bool HasRoom(string root, long bytes)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace >= bytes + 64L * 1024 * 1024; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return true; }       // network share: find out while writing
    }
}
