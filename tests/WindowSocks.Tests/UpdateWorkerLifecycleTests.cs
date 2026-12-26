using System.IO.Compression;
using System.Text.Json;
using WindowSocks.Core;
using Xunit;
using Worker = WindowSocks.Updater.Program;

namespace WindowSocks.Tests;

public sealed class UpdateWorkerLifecycleTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "xa-worker-state-" + Guid.NewGuid().ToString("N"));
    public UpdateWorkerLifecycleTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, true);
    [Fact] public void ServiceStopsBeforeDownloadAndResumesAfterSuccess()
    {
        var (job, work) = Prepare(); var service = new FakeService(work, true);
        Assert.Equal(0, Worker.Execute(job, Path.Combine(work, "job.json"), service));
        Assert.True(service.Running); Assert.Equal(1, service.Starts); Assert.Equal(1, service.Stops); Assert.Equal(1, service.ReadinessChecks);
        Assert.Equal("new", File.ReadAllText(Path.Combine(job.Target, "WindowSocks.exe")));
        Assert.Equal("keep-user-settings", File.ReadAllText(Path.Combine(job.Target, "settings.dpapi")));
    }
    [Fact] public void CorruptDownloadRestoresTheOriginalServiceAndLeavesApplicationUntouched()
    {
        var (job, work) = Prepare(); job = job with { Download = job.Download! with { Release = job.Download.Release with { Portable = job.Download.Release.Portable with { Sha256 = new string('A', 64) } } } };
        var service = new FakeService(work, true);
        Assert.Equal(1, Worker.Execute(job, Path.Combine(work, "job.json"), service));
        Assert.True(service.Running); Assert.Equal(1, service.Starts);
        Assert.Equal("old", File.ReadAllText(Path.Combine(job.Target, "WindowSocks.exe")));
    }
    [Fact] public void CancelAfterStoppingServiceRestoresItWithoutStartingTheDownload()
    {
        var (job, work) = Prepare(); var service = new FakeService(work, true) { CancelAfterStop = true };
        Assert.Equal(1, Worker.Execute(job, Path.Combine(work, "job.json"), service));
        Assert.True(service.Running); Assert.Equal(1, service.Starts); Assert.False(File.Exists(Path.Combine(work, "update.zip")));
    }
    [Fact] public void AnInitiallyStoppedServiceRemainsStoppedAfterAnUpdate()
    {
        var (job, work) = Prepare(); var service = new FakeService(work, false);
        Assert.Equal(0, Worker.Execute(job, Path.Combine(work, "job.json"), service));
        Assert.False(service.Running); Assert.Equal(0, service.Starts); Assert.Equal(0, service.ReadinessChecks);
    }
    // Up to 0.1.53 the update stopped with "Access to the path is denied." whenever its own window happened to read the
    // progress at the moment it was written; the longer the download, the likelier.
    [Fact] public void ProgressThatCannotBeWrittenNeverStopsTheUpdate()
    {
        var (job, work) = Prepare(); var open = new List<FileStream>();
        var service = new FakeService(work, true) { Stopping = () => { foreach (string name in new[] { "status.json", "update.log" }) open.Add(new(Path.Combine(work, name), FileMode.Open, FileAccess.Read, FileShare.Read)); } };
        try { Assert.Equal(0, Worker.Execute(job, Path.Combine(work, "job.json"), service)); }
        finally { foreach (var file in open) file.Dispose(); }
        Assert.Equal(2, open.Count); Assert.Equal("new", File.ReadAllText(Path.Combine(job.Target, "WindowSocks.exe")));
        Assert.True(JsonSerializer.Deserialize<UpdateResult>(File.ReadAllText(Path.Combine(work, "result.json")), Json.Options)!.Success);
    }
    // Windows starts the service by itself about two minutes after the computer was switched on, also in the middle of an
    // update. Up to 0.1.54 the update then ended: "... because it is being used by another process."
    [Theory, InlineData(true), InlineData(false)] public void AServiceThatWindowsStartsDuringTheUpdateIsStoppedAgain(bool wasRunning)
    {
        var (job, work) = Prepare(); string exe = Path.Combine(job.Target, "WindowSocks.exe"); FileStream? used = null; FakeService service = null!;
        service = new(work, wasRunning) { Stopping = () => { used?.Dispose(); used = null; if (service.Stops == 1) { service.Running = true; used = new(exe, FileMode.Open, FileAccess.Read, FileShare.Read); } } };
        Assert.Equal(0, Worker.Execute(job, Path.Combine(work, "job.json"), service)); Assert.Null(used);
        Assert.Equal("new", File.ReadAllText(exe)); Assert.Equal(2, service.Stops); Assert.Equal(1, service.Starts); Assert.True(service.Running);
    }
    [Fact] public void FilesAreReplacedAndRestoredWhenTheirServiceComesBackBetweenTwoOfThem()
    {
        var (job, _) = Prepare(); string payload = Path.Combine(root, "source"), exe = Path.Combine(job.Target, "WindowSocks.exe"); object gate = new(); FileStream? used = null; int looks = 0;
        // The first look finds no service, right after it one is there; the next look ends it.
        void Hold() { lock (gate) { if (++looks == 1) used = new(exe, FileMode.Open, FileAccess.Read, FileShare.Read); else { used?.Dispose(); used = null; } } }
        var update = FileUpdateTransaction.Prepare(payload, job.Target, job.Version);
        update.Apply(payload, beforeFile: Hold); Assert.Equal("new", File.ReadAllText(exe)); Assert.True(looks > 1);
        looks = 0; update.Rollback(Hold); Assert.Equal("old", File.ReadAllText(exe)); Assert.True(looks > 1); Assert.Null(used);
    }
    [Fact] public async Task FilesAnotherProgramHasOpenForAMomentAreStillReplaced()
    {
        var (job, work) = Prepare(); string payload = Path.Combine(root, "source"), exe = Path.Combine(job.Target, "WindowSocks.exe");
        var update = FileUpdateTransaction.Prepare(payload, job.Target, job.Version);
        var open = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read); var closing = Task.Run(async () => { await Task.Delay(400); await open.DisposeAsync(); });
        update.Apply(payload); await closing; Assert.Equal("new", File.ReadAllText(exe));
        open = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read); closing = Task.Run(async () => { await Task.Delay(400); await open.DisposeAsync(); });
        update.Rollback(); await closing; Assert.Equal("old", File.ReadAllText(exe));
    }
    [Fact] public async Task AFileReplacedAgainAndAgainIsAlwaysCompleteForItsReader()
    {
        string file = Path.Combine(root, "status.json"); using var stop = new CancellationTokenSource(); int seen = 0;
        var reader = Task.Run(() => { while (!stop.IsCancellationRequested) try { string text = AtomicFile.ReadShared(file); Assert.StartsWith("{", text); Assert.EndsWith("}", text); seen++; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } finally { Thread.Sleep(1); } });
        for (int i = 0; i < 400; i++) AtomicFile.WriteAllText(file, "{" + new string('x', i) + "}");
        stop.Cancel(); await reader; Assert.True(seen > 5, $"read {seen} times"); Assert.Equal(401, File.ReadAllText(file).Length);
    }
    [Fact] public void WaitingEndsWhenAFileStaysInUse()
    {
        string file = Path.Combine(root, "used"); File.WriteAllText(file, "old"); File.WriteAllText(file + ".new", "new");
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.ThrowsAny<Exception>(() => AtomicFile.Replace(file + ".new", file, TimeSpan.FromMilliseconds(150)));
        Assert.Equal("old", File.ReadAllText(file)); var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<FileNotFoundException>(() => AtomicFile.Replace(file + ".missing", file)); Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));
    }
    private (UpdateJob Job, string Work) Prepare()
    {
        string source = Path.Combine(root, "source"), target = Path.Combine(root, "target"), work = Path.Combine(root, "work");
        Directory.CreateDirectory(source); Directory.CreateDirectory(target); Directory.CreateDirectory(work);
        foreach (string name in new[] { "WindowSocks.dll", "WindowSocks.Core.dll", "WindowSocks.Service.dll", "WindowSocks.Maintenance.dll", "WindowSocks.Updater.dll", "WindowSocks.Tools.dll" }) File.Copy(typeof(AppReleasePackage).Assembly.Location, Path.Combine(source, name));
        foreach (string name in new[] { "WindowSocks.exe", "xa sk5.exe", "WindowSocks.Service.exe", "WindowSocksNative.dll", "WindowSocks.Maintenance.exe", "WindowSocks.Updater.exe" }) File.WriteAllText(Path.Combine(source, name), "new");
        var files = Directory.EnumerateFiles(source).Select(path => new InstallFile(Path.GetFileName(path), AppReleasePackage.Hash(path))).ToArray();
        File.WriteAllText(Path.Combine(source, "install-manifest.json"), JsonSerializer.Serialize(files, Json.Options));
        File.WriteAllText(Path.Combine(target, "WindowSocks.exe"), "old"); File.WriteAllText(Path.Combine(target, "settings.dpapi"), "keep-user-settings");
        string archive = Path.Combine(root, "release.zip"); ZipFile.CreateFromDirectory(source, archive);
        var release = new AppRelease(1, AppReleasePackage.CurrentVersion, DateTimeOffset.UtcNow, "Synthetic", new("release.zip", new FileInfo(archive).Length, AppReleasePackage.Hash(archive)));
        return (new("", target, release.Version, Path.Combine(target, "xa sk5.exe"), 0, 0, false) { Download = new(release, LocalArchive: archive), PauseService = true }, work);
    }
    private sealed class FakeService(string work, bool running) : Worker.IUpdateServiceControl
    {
        public bool Running = running; public int Starts, Stops, ReadinessChecks; public bool CancelAfterStop; public Action? Stopping;
        public void Validate() { }
        public bool IsRunning => Running; public string Version => AppReleasePackage.CurrentVersion;
        public void Stop() {
            if (++Stops == 1) Assert.False(File.Exists(Path.Combine(work, "update.zip")));
            Running = false; Stopping?.Invoke();
            if (CancelAfterStop) { File.WriteAllText(Path.Combine(work, "cancel"), "cancel"); Thread.Sleep(150); }
        }
        public void Start() { Starts++; Running = true; }
        public Snapshot WaitReady(string version, Action<string> report) { ReadinessChecks++; return new([], [], [], [], [], new(true, true, true, true, version, "", [])); }
    }
}
