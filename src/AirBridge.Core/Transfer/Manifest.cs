namespace AirBridge.Core.Transfer;

/// <summary>Turns the selected files and folders into the list of files to send.</summary>
internal static class Manifest
{
    public static (List<FileProgress> Files, long Total, string Title) Build(IReadOnlyList<string> paths, Action<int>? progress = null, CancellationToken ct = default)
    {
        var files = new List<FileProgress>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;

        void Add(FileInfo fi, string rel)
        {
            long size; long time;
            // A folder in use changes while it is being read; a file that has just disappeared is simply not there.
            try { size = fi.Length; time = fi.LastWriteTimeUtc.Ticks; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && paths.Count + files.Count > 1) { return; }
            // Two selected files with the same name from different folders must not collide at the receiver.
            string unique = rel;
            for (int n = 1; !used.Add(unique); n++)
                unique = Path.Combine(Path.GetDirectoryName(rel) ?? "", $"{Path.GetFileNameWithoutExtension(rel)} ({n}){Path.GetExtension(rel)}").Replace('\\', '/');
            files.Add(new FileProgress { Id = files.Count, Path = unique, Size = size, FullPath = fi.FullName, MTimeTicks = time });
            total += size;
            if (files.Count % 2000 == 0) { ct.ThrowIfCancellationRequested(); progress?.Invoke(files.Count); }
            if (files.Count > Proto.MaxFiles) throw new InvalidOperationException("Too many files in one transfer.");
        }

        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        foreach (var p in paths)
        {
            if (File.Exists(p)) Add(new FileInfo(p), Path.GetFileName(p));
            else if (Directory.Exists(p))
            {
                string root = Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar);
                string top = Path.GetFileName(root);
                if (string.IsNullOrEmpty(top)) top = root.Replace(":", "").Replace("\\", "");   // e.g. "D:\" -> "D"
                // EnumerateFiles on DirectoryInfo brings size and time along: no extra question to the disk for every single file.
                foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", opts))
                    Add(f, top + "/" + Path.GetRelativePath(root, f.FullName).Replace('\\', '/'));
            }
            else throw new FileNotFoundException("Not found: " + p);
        }
        if (files.Count == 0) throw new InvalidOperationException("There is nothing to send (empty selection or empty folder).");

        string title = files.Count == 1 ? files[0].Path : $"{files.Count:N0} files";
        if (paths.Count == 1 && Directory.Exists(paths[0])) title = Path.GetFileName(Path.GetFullPath(paths[0]).TrimEnd(Path.DirectorySeparatorChar)) + $" ({files.Count:N0} file{(files.Count == 1 ? "" : "s")})";
        return (files, total, title);
    }
}
