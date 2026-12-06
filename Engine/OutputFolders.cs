namespace UTestGen.Engine;

internal static class OutputFolders
{
    static readonly EnumerationOptions Children = new()
    {
        IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static string SearchRoot(string entry)
    {
        var directory = Path.GetDirectoryName(entry)!;
        if (!entry.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return directory;
        for (var parent = new DirectoryInfo(directory); parent != null; parent = parent.Parent)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(parent.FullName, "*.sln*", Children))
                    if ((Path.GetExtension(file).ToLowerInvariant() is ".sln" or ".slnx") &&
                        SourceWorkspace.Entries(file).Contains(entry, StringComparer.OrdinalIgnoreCase))
                        return parent.FullName;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
        }
        return directory;
    }

    public static IEnumerable<string> Discover(IEnumerable<string> roots, CancellationToken token)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(roots.Distinct(StringComparer.OrdinalIgnoreCase));
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add(directory) || !Directory.Exists(directory)) continue;
            if (Path.GetFileName(directory).Equals("bin", StringComparison.OrdinalIgnoreCase))
            {
                yield return directory;
                continue;
            }
            string[] children;
            try { children = Directory.GetDirectories(directory, "*", Children); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }
            foreach (var child in children)
            {
                if (Path.GetFileName(child) is ".git" or ".vs" or "obj" or "node_modules" or "packages") continue;
                pending.Push(child);
            }
        }
    }
}
