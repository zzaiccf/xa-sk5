using WindowSocks.Core;
using Xunit;

namespace WindowSocks.Tests;

// The game's own updater changes the original; the instances' copies have to follow without losing anything.
public sealed class SandboxGameUpdateTests : IDisposable
{
    private static readonly DateTime Old = new(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc), New = new(2026, 12, 25, 9, 52, 0, DateTimeKind.Utc);
    private readonly string root = Path.Combine(Path.GetTempPath(), "xa-game-update-" + Guid.NewGuid().ToString("N"));
    private readonly SandboxInstanceProfile profile;
    private string Source => Path.Combine(root, "Original");
    private string Storage => Path.Combine(root, "Storage");
    public SandboxGameUpdateTests()
    {
        var created = SandboxInstances.Create("遊戲 A", Path.Combine(Source, "Launcher.exe"), Guid.NewGuid()); string own = Path.Combine(Storage, created.Id.ToString("N"));
        profile = created with { WorkingDirectory = Path.Combine(own, "Game"), LauncherPath = Path.Combine(own, "Game", "Launcher.exe"), FileRoot = Path.Combine(own, "Box") };
        Write(Source, "Launcher.exe", "launcher", Old); Write(profile.WorkingDirectory, "Launcher.exe", "launcher", Old); File.WriteAllText(Path.Combine(own, "prepared.json"), "{}");
    }
    private static void Write(string folder, string name, string text, DateTime at) { string file = Path.Combine(folder, name); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, text); File.SetLastWriteTimeUtc(file, at); }
    private string Copy(string name) => File.ReadAllText(Path.Combine(profile.WorkingDirectory, name));
    private Task<SandboxGameUpdate> Update(CancellationToken ct = default, IProgress<string>? progress = null) => SandboxPreparation.UpdateGame(profile, progress, ct, Storage);

    [Fact] public async Task NewerAndMissingFilesFollowAndEverythingElseStays()
    {
        Assert.Empty(SandboxPreparation.GameUpdate(profile, default).Files);
        Write(Source, "gameclient.exe", "new client", New); Write(profile.WorkingDirectory, "gameclient.exe", "old client", Old); // same length, other time
        Write(Source, @"data\map2.pak", "added", New);
        Write(Source, "keep.dat", "original", Old); Write(profile.WorkingDirectory, "keep.dat", "changed in the copy", New);
        Write(profile.WorkingDirectory, "only-copy.dat", "mine", Old); Write(profile.FileRoot, @"user\current\save.dat", "saved game", Old);
        var update = SandboxPreparation.GameUpdate(profile, default);
        Assert.Equal([@"data\map2.pak", "gameclient.exe"], update.Files.Order()); Assert.Equal(15, update.Bytes); Assert.True(update.NewVersion); Assert.Equal("0.1 MB", update.Size);
        Assert.Equal(2, (await Update()).Files.Length);
        Assert.Equal(("new client", "added", "changed in the copy", "mine"), (Copy("gameclient.exe"), Copy(@"data\map2.pak"), Copy("keep.dat"), Copy("only-copy.dat")));
        Assert.Equal(New, File.GetLastWriteTimeUtc(Path.Combine(profile.WorkingDirectory, "gameclient.exe"))); Assert.Equal("saved game", File.ReadAllText(Path.Combine(profile.FileRoot, @"user\current\save.dat")));
        Assert.Empty(SandboxPreparation.GameUpdate(profile, default).Files); Assert.Equal("new client", File.ReadAllText(Path.Combine(Source, "gameclient.exe")));
        Assert.Empty(Directory.GetFiles(profile.WorkingDirectory, "*.xa-copying", SearchOption.AllDirectories));
    }
    [Fact] public void LogsAndSettingsOfTheOriginalAreNoNewVersion()
    {
        Write(Source, "launcherError.txt", "x", New); Write(Source, "param.ini", "x", New); Write(Source, @"shot\1.png", "x", New);
        var update = SandboxPreparation.GameUpdate(profile, default); Assert.Equal(3, update.Files.Length); Assert.False(update.NewVersion);
        Write(Source, "gameclient.exe", "x", New); Assert.True(SandboxPreparation.GameUpdate(profile, default).NewVersion);
        File.Delete(Path.Combine(Path.GetDirectoryName(profile.WorkingDirectory)!, "prepared.json")); Assert.Empty(SandboxPreparation.GameUpdate(profile, default).Files); // not prepared yet: ④ copies everything anyway
    }
    [Fact] public async Task ACancelledSyncIsCompletedByTheNextOne()
    {
        for (int i = 0; i < 6; i++) { Write(Source, $"{i}.pak", new string('n', 1000), New); Write(profile.WorkingDirectory, $"{i}.pak", "old", Old); }
        using var cancel = new CancellationTokenSource(); int reports = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Update(cancel.Token, new Now(_ => { if (++reports == 3) cancel.Cancel(); })));
        int left = SandboxPreparation.GameUpdate(profile, default).Files.Length; Assert.InRange(left, 1, 5);
        Assert.All(Enumerable.Range(0, 6), i => Assert.Contains(Copy($"{i}.pak"), new[] { "old", new string('n', 1000) })); // never half a file
        Assert.Equal(left, (await Update()).Files.Length); Assert.Empty(SandboxPreparation.GameUpdate(profile, default).Files);
    }
    [Fact] public async Task AnOldProgramInsideTheSandboxIsNamed()
    {
        Write(Source, "gameclient.exe", "new", New); Write(profile.WorkingDirectory, "gameclient.exe", "old", Old); Write(Source, "param.ini", "new", New);
        string game = Path.GetFullPath(profile.WorkingDirectory), layer = Path.Combine(profile.FileRoot, "drive", game[..1], game[3..]);
        Write(layer, "gameclient.exe", "patched inside", Old); Write(layer, "param.ini", "own settings", Old);
        Assert.Equal(["gameclient.exe"], (await Update()).Kept); Assert.Equal("patched inside", File.ReadAllText(Path.Combine(layer, "gameclient.exe")));
    }
    [Fact] public async Task FilesOutsideTheInstancesOwnFolderAreRefused()
    {
        Write(Source, "gameclient.exe", "new", New);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SandboxPreparation.UpdateGame(profile, null, default)); // not below the folder of xa sk5
        string elsewhere = Path.Combine(root, "Elsewhere"), link = Path.Combine(profile.WorkingDirectory, "data"); Directory.CreateDirectory(elsewhere); Write(Source, @"data\map.pak", "new", New);
        using (var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{elsewhere}\"") { CreateNoWindow = true, UseShellExecute = false })!) junction.WaitForExit();
        await Assert.ThrowsAnyAsync<IOException>(() => Update()); Assert.Empty(Directory.GetFiles(elsewhere)); Directory.Delete(link);
        // The original's own links are not followed.
        string outside = Path.Combine(Source, "linked"); Write(elsewhere, "secret.pak", "x", New);
        using (var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{outside}\" \"{elsewhere}\"") { CreateNoWindow = true, UseShellExecute = false })!) junction.WaitForExit();
        await Update(); Assert.False(Directory.Exists(Path.Combine(profile.WorkingDirectory, "linked"))); Directory.Delete(outside);
    }
    private sealed class Now(Action<string> report) : IProgress<string> { public void Report(string value) => report(value); }
    public void Dispose() => Directory.Delete(root, true);
}
