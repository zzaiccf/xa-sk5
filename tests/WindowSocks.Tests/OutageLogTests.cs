using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using WindowSocks.Core;
using WindowSocks.Service;
using Xunit;

namespace WindowSocks.Tests;

// The log that tells a line, the whole computer, sleep, the program itself and a game server apart.
public sealed class OutageLogTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 8, 0, 0, TimeSpan.Zero);
    private readonly string root = Path.Combine(Path.GetTempPath(), "xa-outage-" + Guid.NewGuid().ToString("N"));
    private readonly ProxyProfile a = new() { Name = "A", Host = "127.0.0.1", Port = 1080 }, b = new() { Name = "B", Host = "127.0.0.1", Port = 1081 };
    private readonly HashSet<Guid> down = [];
    private readonly List<Process> started = [];
    private DateTimeOffset now = T0;
    private bool internet = true, gateway = true;
    private int looks;
    private Controller? service;

    private static LineSample Up(Guid id, params string[] games) => new(id, "line", true, "", games);
    private static LineSample Down(Guid id, params string[] games) => new(id, "line", false, "no answer", games);
    [Fact] public void OneMissedLookIsNoOutageAndTwoAreDatedToTheFirst()
    {
        var log = new OutageTracker(); var id = Guid.NewGuid();
        Assert.Empty(log.Observe([Down(id, "g")], true, T0)); Assert.Empty(log.Observe([Up(id, "g")], null, T0.AddSeconds(5)));
        Assert.Empty(log.Observe([Down(id, "g")], true, T0.AddSeconds(10))); Assert.False(log.LineDown(id));
        var opened = Assert.Single(log.Observe([Down(id, "g")], true, T0.AddSeconds(15)));
        Assert.Equal((OutageKind.Line, T0.AddSeconds(10), (DateTimeOffset?)null), (opened.Kind, opened.Start, opened.End)); Assert.True(log.LineDown(id));
        Assert.Empty(log.Observe([Down(id, "g")], true, T0.AddSeconds(20)));
        var closed = Assert.Single(log.Observe([Up(id, "g", "late")], null, T0.AddSeconds(75)));
        Assert.Equal(opened.Id, closed.Id); Assert.Equal("1 分 5 秒", closed.DurationLabel); Assert.Equal(["g", "late"], closed.Games); Assert.False(log.LineDown(id));
    }
    [Fact] public void ALostComputerNetworkIsOneOutageAndNotOnePerLine()
    {
        var log = new OutageTracker(); Guid x = Guid.NewGuid(), y = Guid.NewGuid();
        Assert.Empty(log.Observe([Down(x, "1"), Down(y, "2")], false, T0));
        var opened = Assert.Single(log.Observe([Down(x, "1"), Down(y, "2")], false, T0.AddSeconds(5)));
        Assert.Equal(OutageKind.Computer, opened.Kind); Assert.Equal(["1", "2"], opened.Games); Assert.True(log.ComputerDown); Assert.False(log.LineDown(x));
        // The network is back, one line is not: that is the line's own outage now.
        Assert.Equal(OutageKind.Computer, Assert.Single(log.Observe([Up(x, "1"), Down(y, "2")], true, T0.AddSeconds(30))).Kind); Assert.False(log.ComputerDown);
        Assert.Equal((OutageKind.Line, T0.AddSeconds(30)), log.Observe([Up(x, "1"), Down(y, "2")], true, T0.AddSeconds(35)).Select(r => (r.Kind, r.Start)).Single());
        // Any line that answers proves the computer is online, whatever the public addresses say.
        Assert.Empty(log.Observe([Up(x, "1"), Down(y, "2")], false, T0.AddSeconds(40))); Assert.False(log.ComputerDown);
        var left = Assert.Single(log.Observe([Up(x, "1")], null, T0.AddSeconds(45))); Assert.True(left.Unresolved); Assert.StartsWith("至少", left.DurationLabel);
    }
    private static NetworkFlowEvent Flow(ulong id, uint stage, DateTimeOffset at, int port = 7000, string protocol = "TCP") =>
        new(at.Ticks > 0 ? id * 10 + stage : 0, id, at, new(10, 20), "node", protocol, "10.0.0.2", 50000, "203.0.113.5", port, stage, "", 0, 0, 0);
    [Fact] public void OnlyConnectionsTheGameDidNotEndItselfAreNoted()
    {
        var log = new GameDisconnectTracker(); var end = T0.AddMinutes(12);
        void Play(ulong id, uint last, DateTimeOffset at, int port = 7000, bool running = true, string protocol = "TCP") { log.Note(Flow(id, 2, T0, port, protocol), "k", "Game", true); log.Note(Flow(id, last, at, port, protocol), "k", "Game", running); }
        Play(1, 3, end); log.Note(Flow(1, 4, end), "k", "Game", true); // the game said goodbye first
        Play(2, 7, end); Play(3, 23, end); Play(4, 8, end);            // its socket is gone, or nothing was sent any more
        Play(5, 24, end, running: false);                              // it was closed
        Play(6, 24, T0.AddSeconds(20)); Play(7, 4, end, 443);          // too short, a finished web request
        Play(8, 4, end, protocol: "UDP");                              // the association is renewed for the same socket
        log.Note(Flow(9, 24, end), "k", "Game", true);                 // never connected
        Assert.Empty(log.Take(end.AddHours(1)));
        Play(10, 24, end); Play(11, 25, end.AddSeconds(2)); Play(12, 4, end.AddSeconds(3));
        Assert.Empty(log.Take(end.AddSeconds(5))); // more may belong to it
        var record = Assert.Single(log.Take(end.AddSeconds(10)));
        Assert.Equal((OutageKind.Game, "Game", end), (record.Kind, record.Subject, record.Start));
        Assert.Contains("線路傳輸中斷；3 條連線，最長已維持 12 分", record.Detail); Assert.Empty(log.Take(end.AddHours(1)));
        Play(13, 4, end); Assert.Contains("遊戲伺服器或線路主動結束", Assert.Single(log.Take(end, all: true)).Detail);
        Play(14, 6, end); Assert.Contains("變更了規則", Assert.Single(log.Take(end, all: true)).Detail);
    }
    [Fact] public async Task ANodeThatAnswersIsUpAndEveryOtherAnswerNamesItsReason()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        async Task<string?> Ask(byte[]? answer, string user = "")
        {
            var check = LineCheck.RunAsync(new() { Host = "127.0.0.1", Port = port, Username = user, Password = "p" }, default);
            using var client = await listener.AcceptTcpClientAsync(); var hello = new byte[3]; await client.GetStream().ReadExactlyAsync(hello);
            Assert.Equal([5, 1, user.Length > 0 ? (byte)2 : (byte)0], hello);
            if (answer is not null) { if (answer.Length > 0) await client.GetStream().WriteAsync(answer); else client.Close(); }
            return await check;
        }
        Assert.Null(await Ask([5, 0])); Assert.Null(await Ask([5, 2], "user"));
        Assert.Contains("不是 SOCKS5", await Ask([72, 84])); Assert.Contains("立即關閉", await Ask([])); Assert.Contains("沒有回應", await Ask(null));
        listener.Stop();
        Assert.Contains("拒絕", await LineCheck.RunAsync(new() { Host = "127.0.0.1", Port = port }, default));
    }

    private Process Game()
    {
        var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 90 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        started.Add(p); return p;
    }
    private Controller Start(params (Process Game, string Name, ProxyProfile Node)[] games)
    {
        Directory.CreateDirectory(root); File.WriteAllText(Path.Combine(root, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value);
        new ConfigStore(root).Save(new() { Proxies = [a, b], Bindings = [.. games.Select(g => { var id = LdPlayer.Identity(g.Game.Id)!.Value;
            return new InstanceBinding { TargetKey = $"pid:{id.Pid}:{id.CreatedFileTime}", Name = g.Name, Kind = "Process", Path = Path.Combine(Environment.SystemDirectory, "ping.exe"), Processes = [id], ProxyId = g.Node.Id, Enabled = true }; })] });
        return service = new(root, (p, _, _) => Task.FromResult(new ProbeResult(p.Id, true, true, true, true, "203.0.113." + p.Port % 100, "203.0.113." + p.Port % 100, 1, "fixture", now)), handoffClock: () => now, healthClock: () => now, engineLifecycle: new ReadyEngine(),
            checkLine: (p, _) => { Interlocked.Increment(ref looks); return Task.FromResult(down.Contains(p.Id) || !internet ? "no answer" : null); }, checkInternet: _ => Task.FromResult(internet), hasGateway: () => gateway);
    }
    private async Task Watch(int seconds, int times = 1) { for (int i = 0; i < times; i++) { now += TimeSpan.FromSeconds(seconds); await service!.WatchConnections(default); } }
    private async Task<Snapshot> State()
    {
        Assert.True((await service!.Dispatch(Command.Create("getLdPath", new { }), default)).Ok);
        return Json.Read<Snapshot>((await service.Dispatch(Command.Create("snapshot", new { }), default)).Data);
    }
    [Fact] public async Task TheServiceRecordsWhichLineWasAwayForWhichGameAndWhenTheWholeComputerWas()
    {
        Start((Game(), "遊戲一", a), (Game(), "遊戲二", b)); await Watch(0); Assert.Equal(2, looks);
        await Watch(5); Assert.Equal(2, looks); await Watch(15); Assert.Equal(4, looks); // A quiet line is asked every 20 s.
        down.Add(a.Id); await Watch(20); Assert.Empty((await State()).Outages);
        var first = now; await Watch(5); var state = await State(); var record = Assert.Single(state.Outages);
        Assert.Equal((OutageKind.Line, "A", first, null), (record.Kind, record.Subject, record.Start, record.End)); Assert.Equal(["遊戲一"], record.Games);
        Assert.True(state.ProxyHealthStatuses.Single(h => h.ProxyId == a.Id).LineDown); Assert.False(state.ProxyHealthStatuses.Single(h => h.ProxyId == b.Id).LineDown);
        down.Clear(); await Watch(5, 2); Assert.Equal(first.AddSeconds(10), Assert.Single((await State()).Outages).End);
        internet = false; await Watch(20, 2); state = await State();
        Assert.True(state.ComputerOffline); Assert.Equal(OutageKind.Computer, state.Outages[^1].Kind); Assert.Equal(2, state.Outages.Length); Assert.Equal(["遊戲一", "遊戲二"], state.Outages[^1].Games);
        internet = true; await Watch(5); state = await State(); Assert.False(state.ComputerOffline); Assert.NotNull(state.Outages[^1].End);
        Assert.Contains(state.Diagnostics.Logs, l => l.Contains("線路「A」中斷", StringComparison.Ordinal)); Assert.Contains(state.Diagnostics.Logs, l => l.Contains("整台電腦斷網", StringComparison.Ordinal));
        // Asleep: the watch did not run at all.
        var slept = now; await Watch(3600); state = await State();
        Assert.Equal((OutageKind.Sleep, slept, (DateTimeOffset?)now), (state.Outages[^1].Kind, state.Outages[^1].Start, state.Outages[^1].End));
    }
    [Fact] public async Task WithoutGamesNothingIsAskedUntilTheComputerItselfLosesItsNetwork()
    {
        Start(); await Watch(5, 10); Assert.Equal(0, looks); Assert.Empty((await State()).Outages);
        gateway = internet = false; await Watch(5, 2); Assert.True((await State()).ComputerOffline);
        gateway = internet = true; await Watch(5); Assert.False((await State()).ComputerOffline); Assert.Equal(0, looks);
    }
    [Fact] public async Task ALineThatDoesNotAnswerNeverHoldsUpTheService()
    {
        Start((Game(), "遊戲一", a)); service!.Dispose(); var answer = new TaskCompletionSource<string?>();
        service = new(root, (p, _, _) => Task.FromResult(new ProbeResult(p.Id, true, true, true, true, "203.0.113.1", "203.0.113.1", 1, "fixture", now)), handoffClock: () => now, healthClock: () => now, engineLifecycle: new ReadyEngine(),
            checkLine: (_, _) => answer.Task, checkInternet: _ => Task.FromResult(true), hasGateway: () => true);
        var watching = service.WatchConnections(default);
        Assert.Empty((await State().WaitAsync(TimeSpan.FromSeconds(3))).Outages); await service.Tick(default).WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(watching.IsCompleted);
        answer.SetResult(null); await watching.WaitAsync(TimeSpan.FromSeconds(3));
    }
    [Fact] public async Task ANetworkThatBlocksThePublicAddressesIsNotTakenForAnOfflineComputer()
    {
        Start((Game(), "遊戲一", a)); internet = false; int asked = 0; service!.Dispose();
        service = new(root, (p, _, _) => Task.FromResult(new ProbeResult(p.Id, true, true, true, true, "203.0.113.1", "203.0.113.1", 1, "fixture", now)), handoffClock: () => now, healthClock: () => now, engineLifecycle: new ReadyEngine(),
            checkLine: (p, _) => Task.FromResult(down.Contains(p.Id) ? "no answer" : null), checkInternet: _ => { asked++; return Task.FromResult(false); }, hasGateway: () => true);
        await Watch(5); down.Add(a.Id); await Watch(20, 3);
        Assert.True(asked > 0); Assert.Equal(OutageKind.Line, Assert.Single((await State()).Outages).Kind);
    }
    [Fact] public async Task TheLogSurvivesARestartAndTellsANormalStopFromACrash()
    {
        Start((Game(), "遊戲一", a)); await Watch(0); down.Add(a.Id); await Watch(20, 2); Assert.Single((await State()).Outages);
        string alive = File.ReadAllText(Path.Combine(root, "service-alive.json")); var seen = now;
        service!.Dispose(); Assert.Contains("\"clean\":true", File.ReadAllText(Path.Combine(root, "service-alive.json")));
        // The same files as after a crash: no clean stop, and a last line that was cut off.
        File.WriteAllText(Path.Combine(root, "service-alive.json"), alive); File.AppendAllText(Path.Combine(root, "outages.jsonl"), "{\"id\":\"cut");
        now += TimeSpan.FromMinutes(3); down.Clear(); Start((started[0], "遊戲一", a)); await Watch(0); var records = (await State()).Outages;
        Assert.True(records[0].Unresolved); Assert.Equal(OutageKind.Line, records[0].Kind);
        Assert.Equal((OutageKind.Stopped, (DateTimeOffset?)now), (records[1].Kind, records[1].End)); Assert.Contains("意外結束", records[1].Detail); Assert.Equal(["遊戲一"], records[1].Games); Assert.Equal(2, records.Length);
        // A computer that restarted counts its ticks from the beginning again.
        service.Dispose();
        File.WriteAllText(Path.Combine(root, "service-alive.json"), JsonSerializer.Serialize(new { at = now, tickCount = Environment.TickCount64 + 86_400_000, clean = false, games = Array.Empty<string>() }));
        now += TimeSpan.FromMinutes(1); Start((started[0], "遊戲一", a)); await Watch(0); Assert.Contains("未正常關機", (await State()).Outages[^1].Detail);
    }
    [Fact] public async Task ACrashIsDatedToTheLastLookAndEndsWithTheNextStart()
    {
        Start((Game(), "遊戲一", a)); await Watch(0); await Watch(5, 7); var crashed = now;
        string alive = File.ReadAllText(Path.Combine(root, "service-alive.json")); service!.Dispose(); File.WriteAllText(Path.Combine(root, "service-alive.json"), alive);
        now += TimeSpan.FromSeconds(6); var back = now; Start((started[0], "遊戲一", a)); await Watch(5);
        var record = Assert.Single((await State()).Outages);
        Assert.Equal((OutageKind.Stopped, crashed, (DateTimeOffset?)back), (record.Kind, record.Start, record.End));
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
