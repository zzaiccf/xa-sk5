namespace WindowSocks.Core;

/// <summary>Removes an installation folder whose runtime is still loaded by the running uninstaller.</summary>
public static class InstallationRemover
{
    public sealed record Result(int Deleted, int Moved, IReadOnlyList<string> Left);

    // Windows refuses to delete an image a live process has mapped (the uninstaller runs from the
    // folder it removes), but lets it be renamed on the same volume. Such files move to a private
    // trash folder that is emptied once the process has exited.
    public static Result Remove(string installDirectory, string trashDirectory)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        var state = new State(Path.GetFullPath(trashDirectory));
        if (state.Trash.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("暫存位置不可在安裝目錄內。", nameof(trashDirectory));
        if (!Directory.Exists(root)) return state.Result();
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new IOException("安裝目錄不可為重新解析點或符號連結。");
        RemoveTree(root, state);
        if (state.Moved == 0 && Directory.Exists(state.Trash)) try { Directory.Delete(state.Trash); } catch (IOException) { }
        return state.Result();
    }

    private static void RemoveTree(string directory, State state)
    {
        string[] entries;
        try { entries = Directory.GetFileSystemEntries(directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { state.Left.Add(directory); return; }
        foreach (string entry in entries) {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(entry); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { state.Left.Add(entry); continue; }
            bool folder = (attributes & FileAttributes.Directory) != 0, link = (attributes & FileAttributes.ReparsePoint) != 0;
            // A link is removed itself; what it points to is outside the installation and stays.
            if (folder && !link) RemoveTree(entry, state);
            else if (folder) RemoveDirectory(entry, state);
            else RemoveFile(entry, state);
        }
        RemoveDirectory(directory, state);
    }

    private static void RemoveFile(string file, State state)
    {
        try {
            if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file); state.Deleted++; return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try {
            Directory.CreateDirectory(state.Trash);
            File.Move(file, Path.Combine(state.Trash, $"{state.Moved:D4}-{Path.GetFileName(file)}"));
            state.Moved++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { state.Left.Add(file); }
    }

    private static void RemoveDirectory(string directory, State state)
    {
        try { Directory.Delete(directory, recursive: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // A folder still holding a file that is already listed adds nothing for the user.
            try { if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) state.Left.Add(directory); }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { state.Left.Add(directory); }
        }
    }

    private sealed class State(string trash)
    {
        public string Trash { get; } = trash;
        public int Deleted { get; set; }
        public int Moved { get; set; }
        public List<string> Left { get; } = [];
        public Result Result() => new(Deleted, Moved, Left);
    }
}
