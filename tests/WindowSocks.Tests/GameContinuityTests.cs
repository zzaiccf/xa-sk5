using System.Diagnostics;
using System.Security.Principal;
using WindowSocks.Core;
using WindowSocks.Service;
using Xunit;

namespace WindowSocks.Tests;

// A game that is being played keeps its connection for as long as the line itself carries it: nothing the program
// notices on its own (failed checks, equal exits, a hiccup while looking up programs) may cut it.
public sealed class GameContinuityTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 8, 0, 0, TimeSpan.Zero);
    private readonly string root = Path.Combine(Path.GetTempPath(), "xa-continuity-" + Guid.NewGuid().ToString("N"));
    private readonly List<Process> started = [];
    private readonly Dictionary<Guid, string?> exits = []; // null: the node cannot be reached
    private readonly ProxyProfile a = new() { Name = "A", Host = "127.0.0.1", Port = 1080 }, b = new() { Name = "B", Host = "127.0.0.1", Port = 1081 };
    private DateTimeOffset now = T0;
    private int measured;
    private Controller? service;

    private Process Game()
    {
        var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 90 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        started.Add(p); return p;
    }
    private static ProcessIdentity Id(Process p) => LdPlayer.Identity(p.Id)!.Value;
    private static string Key(Process p) => $"pid:{Id(p).Pid}:{Id(p).CreatedFileTime}";
    // 0 = the computer's own network, 1 = through the node, 2 = blocked.
    private static int Route(Process p) => NativeEngine.Core_RouteForTest((uint)Id(p).Pid, (ulong)Id(p).CreatedFileTime, 0, out _);
    private static InstanceBinding Bind(Process p, ProxyProfile node) => new() { TargetKey = Key(p), Name = "game", Kind = "Process",
        Path = Path.Combine(Environment.SystemDirectory, "ping.exe"), Processes = [Id(p)], ProxyId = node.Id, Enabled = true };
    private Controller Start(params InstanceBinding[] bindings)
    {
        Directory.CreateDirectory(root); File.WriteAllText(Path.Combine(root, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value);
        exits.TryAdd(a.Id, "203.0.113.1"); exits.TryAdd(b.Id, "203.0.113.2");
        new ConfigStore(root).Save(new() { Proxies = [a, b], Bindings = [.. bindings] });
        return service = new(root, (p, _, _) => { Interlocked.Increment(ref measured); return Task.FromResult(Check(p.Id)); }, healthClock: () => now, engineLifecycle: new ReadyEngine());
    }
    private ProbeResult Check(Guid id) => exits[id] is { } exit ? new(id, true, true, true, true, exit, exit, 1, "fixture", now)
        : new(id, false, false, false, false, null, null, 1, "fixture unreachable", now) { TcpFailure = ProbeFailureKind.Hard };
    // One round: whatever check is due runs and its result reaches the routing table.
    private async Task Round(int seconds, bool expectCheck = true)
    {
        now += TimeSpan.FromSeconds(seconds); int before = Volatile.Read(ref measured);
        await service!.Tick(default);
        for (int i = 0; expectCheck && i < 250 && Volatile.Read(ref measured) == before; i++) await Task.Delay(20);
        for (int i = 0; i < 250 && (await State()).ProxyHealthStatuses.Any(h => h.NextCheck <= now); i++) await Task.Delay(20);
        await service.Tick(default);
    }
    private async Task<Snapshot> State()
    {
        Assert.True((await service!.Dispatch(Command.Create("getLdPath", new { }), default)).Ok);
        return Json.Read<Snapshot>((await service.Dispatch(Command.Create("snapshot", new { }), default)).Data);
    }

    [Fact] public async Task FailedChecksNeverCutAGameThatIsPlaying()
    {
        var game = Game(); Start(Bind(game, a));
        Assert.Equal(2, Route(game)); // Not before the node has passed once.
        await Round(0); Assert.Equal(1, Route(game));
        exits[a.Id] = null; now += ProbeTiming.RefreshInterval;
        for (int i = 0; i < 6; i++) { await Round(31); Assert.Equal(1, Route(game)); }
        var health = (await State()).ProxyHealthStatuses.Single(h => h.ProxyId == a.Id);
        Assert.True(health.Routing); Assert.Contains("線路中斷", health.State);
        Assert.True(health.LineDown);
        exits[a.Id] = "203.0.113.1"; await Round(31);
        Assert.False((await State()).ProxyHealthStatuses.Single(h => h.ProxyId == a.Id).LineDown); Assert.Equal(1, Route(game));
    }
    [Fact] public async Task ANodeThatStartsToShareAnExitDoesNotCutTheGameAlreadyPlaying()
    {
        Game(); var first = Game(); var second = Game(); exits[b.Id] = null;
        Start(Bind(first, a), Bind(second, b));
        await Round(0); Assert.Equal(1, Route(first)); Assert.Equal(2, Route(second));
        exits[b.Id] = "203.0.113.1"; await Round(31);
        Assert.Equal(1, Route(first)); Assert.Equal(2, Route(second)); // The later one waits; it never started playing.
        exits[b.Id] = "203.0.113.2"; await Round(1801);
        Assert.Equal(1, Route(first)); Assert.Equal(1, Route(second));
        exits[b.Id] = "203.0.113.1"; await Round(1801);
        Assert.Equal(1, Route(first)); Assert.Equal(1, Route(second));
    }
    [Fact] public async Task PausingStillStopsAtOnceAndResumingAfterAnOutageNeedsAFreshCheck()
    {
        var game = Game(); Start(Bind(game, a)); await Round(0); Assert.Equal(1, Route(game));
        Assert.True((await service!.Dispatch(Command.Create("pause", new TargetRequest(Key(game))), default)).Ok);
        Assert.Equal(2, Route(game));
        exits[a.Id] = null;
        Assert.False((await service.Dispatch(Command.Create("enable", new TargetRequest(Key(game))), default)).Ok);
        Assert.Equal(2, Route(game));
    }
    [Fact] public async Task CheckingOrAssigningTheSameNodeAgainLeavesARunningGameAlone()
    {
        var game = Game(); Start(Bind(game, a)); await Round(0); Assert.Equal(1, Route(game));
        exits[a.Id] = null; // Even when that check happens to fail.
        var reply = await service!.Dispatch(Command.Create("enable", new TargetRequest(Key(game))), default);
        Assert.False(reply.Ok); Assert.Contains("既有連線保留", reply.Error); Assert.Equal(1, Route(game));
        var target = new TargetInstance(Key(game), "game", "Process", Path.Combine(Environment.SystemDirectory, "ping.exe"), -1, true, [Id(game)]);
        var again = await service.Dispatch(Command.Create("bindBatch", new BatchBindRequest([new(target, a.Id)])), default);
        Assert.True(again.Ok, again.Error); Assert.Equal(1, Route(game));
        // Another node is a real change and waits for its own check.
        Assert.True((await service.Dispatch(Command.Create("bindBatch", new BatchBindRequest([new(target, b.Id)])), default)).Ok);
        Assert.Equal(2, Route(game));
    }
    public void Dispose()
    {
        service?.Dispose(); NativeEngine.Core_ReplacePolicy([], 0, "\0\0");
        foreach (var p in started) { if (!p.HasExited) p.Kill(true); p.WaitForExit(); p.Dispose(); }
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
    private sealed class ReadyEngine : IEngineLifecycle
    {
        public bool Present => true; public bool DriverPresent => true; public bool Compatible => true; public bool Healthy => true; public uint Error => 0;
        public bool Start(string path) => true; public void Stop() { } public bool ReplaceCapture(string path) => true;
    }
}
