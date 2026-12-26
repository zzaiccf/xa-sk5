using System.Diagnostics;

namespace WindowSocks.Core;

// Replaces a file by renaming a finished copy over it. Windows refuses that while anybody has the old file open, even
// only to read it, as the update window and antivirus programs do for a moment. A refusal is therefore tried again.
public static class AtomicFile
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    public static void WriteAllText(string path, string text, TimeSpan? patience = null) =>
        Retry(() => { File.WriteAllText(path + ".tmp", text); File.Move(path + ".tmp", path, true); }, patience);
    public static void Replace(string finished, string path, TimeSpan? patience = null) => Retry(() => File.Move(finished, path, true), patience);
    public static void Retry(Action action, TimeSpan? patience = null)
    {
        var clock = Stopwatch.StartNew(); var limit = patience ?? Patience;
        for (int wait = 5; ; wait = Math.Min(wait * 2, 100)) {
            try { action(); return; }
            // Access denied, sharing violation, lock violation; anything else will not change by waiting.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && (ex.HResult & 0xffff) is 5 or 32 or 33 && clock.Elapsed < limit) { Thread.Sleep(wait); }
        }
    }
    // For a file that somebody else keeps replacing: neither side stands in the other's way longer than the read itself.
    public static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
