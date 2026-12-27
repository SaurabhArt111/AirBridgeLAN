namespace AirBridge.Core.Transfer;

/// <summary>Turns the selected files and folders into the list of files to send.</summary>
internal static class Manifest
{
    public static (List<FileProgress> Files, long Total, string Title) Build(IReadOnlyList<string> paths)
    {
        var files = new List<FileProgress>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;

        void Add(string full, string rel)
        {
            // Two selected files with the same name from different folders must not collide at the receiver.
            string unique = rel;
            for (int n = 1; !used.Add(unique); n++)
                unique = Path.Combine(Path.GetDirectoryName(rel) ?? "", $"{Path.GetFileNameWithoutExtension(rel)} ({n}){Path.GetExtension(rel)}").Replace('\\', '/');
            var fi = new FileInfo(full);
            files.Add(new FileProgress { Id = files.Count, Path = unique, Size = fi.Length, FullPath = full, MTimeTicks = fi.LastWriteTimeUtc.Ticks });
            total += fi.Length;
        }

        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        foreach (var p in paths)
        {
            if (File.Exists(p)) Add(p, Path.GetFileName(p));
            else if (Directory.Exists(p))
            {
                string root = Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar);
                string top = Path.GetFileName(root);
                if (string.IsNullOrEmpty(top)) top = root.Replace(":", "").Replace("\\", "");   // e.g. "D:\" -> "D"
                foreach (var f in Directory.EnumerateFiles(root, "*", opts))
                    Add(f, top + "/" + Path.GetRelativePath(root, f).Replace('\\', '/'));
            }
            else throw new FileNotFoundException("Not found: " + p);
            if (files.Count > Proto.MaxFiles) throw new InvalidOperationException("Too many files in one transfer.");
        }
        if (files.Count == 0) throw new InvalidOperationException("There is nothing to send (empty selection or empty folder).");

        string title = files.Count == 1 ? files[0].Path : $"{files.Count:N0} files";
        if (paths.Count == 1 && Directory.Exists(paths[0])) title = Path.GetFileName(Path.GetFullPath(paths[0]).TrimEnd(Path.DirectorySeparatorChar)) + $" ({files.Count:N0} files)";
        return (files, total, title);
    }
}
