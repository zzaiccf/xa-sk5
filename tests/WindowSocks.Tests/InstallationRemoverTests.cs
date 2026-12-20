using System.Runtime.InteropServices;
using WindowSocks.Core;
using Xunit;

namespace WindowSocks.Tests;

public sealed class InstallationRemoverTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "xa-remover-" + Guid.NewGuid().ToString("N"));
    private string Install => Path.Combine(root, "WindowSocks");
    private string Trash => Path.Combine(root, "data", "uninstall-test");

    public InstallationRemoverTests() => Directory.CreateDirectory(Install);

    [Fact]
    public void LoadedRuntimeFilesAreMovedOutSoTheFolderIsGone()
    {
        // The uninstaller maps its own runtime from the folder; Windows refuses to delete such files.
        string loaded = Path.Combine(Install, "WindowSocksNative.dll");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "WindowSocksNative.dll"), loaded);
        File.WriteAllText(Path.Combine(Install, "install-manifest.json"), "{}");
        Directory.CreateDirectory(Path.Combine(Install, "runtimes", "win"));
        File.WriteAllText(Path.Combine(Install, "runtimes", "win", "a.txt"), "a");
        File.WriteAllText(Path.Combine(Install, "readonly.txt"), "r");
        File.SetAttributes(Path.Combine(Install, "readonly.txt"), FileAttributes.ReadOnly);
        nint module = NativeLibrary.Load(loaded);
        try {
            Assert.ThrowsAny<UnauthorizedAccessException>(() => File.Delete(loaded));
            var result = InstallationRemover.Remove(Install, Trash);
            Assert.False(Directory.Exists(Install));
            Assert.Empty(result.Left);
            Assert.Equal(1, result.Moved);
            Assert.Equal(3, result.Deleted);
            Assert.Single(Directory.GetFiles(Trash));
        }
        finally { NativeLibrary.Free(module); }
    }

    [Fact]
    public void FileHeldWithoutShareDeleteIsReportedAndEverythingElseIsRemoved()
    {
        string held = Path.Combine(Install, "held.log");
        File.WriteAllText(Path.Combine(Install, "other.txt"), "o");
        using (var handle = new FileStream(held, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite)) {
            var result = InstallationRemover.Remove(Install, Trash);
            Assert.Equal([held], result.Left);
            Assert.False(File.Exists(Path.Combine(Install, "other.txt")));
            Assert.Equal(0, result.Moved);
        }
        Assert.False(Directory.Exists(Trash));
    }

    [Fact]
    public void LinkInsideTheFolderIsRemovedWithoutTouchingItsTarget()
    {
        string outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "k");
        // A junction needs no elevation, unlike a directory symbolic link.
        using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{Path.Combine(Install, "link")}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!) {
            mklink.StandardOutput.ReadToEnd(); mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }
        var result = InstallationRemover.Remove(Install, Trash);
        Assert.False(Directory.Exists(Install));
        Assert.Empty(result.Left);
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
    }

    [Fact]
    public void MissingFolderIsNothingToDoAndTrashInsideTheFolderIsRefused()
    {
        Directory.Delete(Install);
        Assert.Equal(0, InstallationRemover.Remove(Install, Trash).Deleted);
        Directory.CreateDirectory(Install);
        Assert.Throws<ArgumentException>(() => InstallationRemover.Remove(Install, Path.Combine(Install, "trash")));
    }

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
