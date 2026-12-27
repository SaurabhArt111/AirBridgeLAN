namespace AirBridge.Core.Infrastructure;

/// <summary>
/// "This file came from another computer." The same mark browsers set: Windows then lets SmartScreen check programs before they
/// start, and Office opens documents in Protected View. Needs NTFS; on other drives nothing happens.
/// </summary>
public static class DownloadMark
{
    public static void Set(string file)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { File.WriteAllText(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
    }
}

/// <summary>Pasted text and screenshots wait here as files until they are sent.</summary>
public static class Outbox
{
    private static string NewFile(string prefix, string extension)
    {
        Directory.CreateDirectory(AppPaths.OutboxDir);
        string stem = Path.Combine(AppPaths.OutboxDir, $"{prefix} {DateTime.Now:yyyy-MM-dd HH.mm.ss}"), path = stem + extension;
        for (int i = 2; File.Exists(path); i++) path = $"{stem} ({i}){extension}";
        return path;
    }

    public static string WriteText(string text) { string f = NewFile("Text", ".txt"); File.WriteAllText(f, text); return f; }
    public static string NewPicture() => NewFile("Screenshot", ".png");

    /// <summary>Called at start: what was pasted yesterday is not kept.</summary>
    public static void Clean()
    {
        try
        {
            foreach (var f in new DirectoryInfo(AppPaths.OutboxDir).EnumerateFiles())
                if (f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)) f.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
