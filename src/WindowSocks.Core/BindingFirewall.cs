namespace WindowSocks.Core;

// Executables of bound programs join the persistent WFP block used for sandbox and browser
// instances. The block is permitted only while capture is healthy, so a crashed or killed
// service never lets a bound program reach the internet directly. The block matches the
// executable path, so while the service is down every copy of that program is blocked.
public static class BindingFirewall
{
    // Windows components are never blocked: svchost, explorer or system tools must keep the
    // network when the service is down. xa sk5's own programs are never bound.
    public static string[] Images(IEnumerable<string?> paths, string windowsDirectory, string applicationDirectory)
    {
        string windows = Folder(windowsDirectory), application = Folder(applicationDirectory);
        var result = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? raw in paths) {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string path;
            try {
                if (!Path.IsPathFullyQualified(raw) || raw.StartsWith(@"\\", StringComparison.Ordinal)) continue;
                path = Path.GetFullPath(raw);
            } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (path.StartsWith(windows, StringComparison.OrdinalIgnoreCase) || path.StartsWith(application, StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(path);
        }
        return [.. result];
    }
    private static string Folder(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
}
