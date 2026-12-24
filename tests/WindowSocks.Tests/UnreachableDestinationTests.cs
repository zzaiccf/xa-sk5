using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Principal;
using WindowSocks.Core;
using WindowSocks.Service;
using Xunit;

namespace WindowSocks.Tests;

// "Proxying" with a line that works, and still a game that does not get to its server.
public sealed class UnreachableDestinationTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
    private readonly string root = Path.Combine(Path.GetTempPath(), "xa-unreachable-" + Guid.NewGuid().ToString("N"));
    private readonly ProxyProfile a = new() { Name = "線路 A", Host = "127.0.0.1", Port = 1080 }, b = new() { Name = "線路 B", Host = "127.0.0.1", Port = 1081 };
    private readonly HashSet<Guid> down = [];
    private DateTimeOffset now = T0;
    private bool internet = true;
    private ulong sequence;
    private Process? game;
    private Controller? service;

    [Fact] public void TwoFailuresInARowAreShownUntilTheAddressAnswersOrIsNotAskedAnyMore()
    {
        var log = new UnreachableTracker(); Guid x = Guid.NewGuid(), y = Guid.NewGuid();
        Assert.False(log.Failed(x, "203.0.113.5", 80, "Update.exe", T0)); Assert.Empty(log.Current(T0, _ => "x"));
        Assert.False(log.Failed(y, "203.0.113.5", 80, "Update.exe", T0)); Assert.False(log.Failed(x, "203.0.113.5", 81, "Update.exe", T0)); // another line, another port
        Assert.True(log.Failed(x, "203.0.113.5", 80, "Game.exe", T0.AddMinutes(1))); Assert.False(log.Failed(x, "203.0.113.5", 80, "Game.exe", T0.AddMinutes(2)));
        var shown = Assert.Single(log.Current(T0.AddMinutes(2), _ => "線路"));
        Assert.Equal(("線路", "Game.exe", "203.0.113.5", 80, 3, T0, T0.AddMinutes(2)), (shown.Node, shown.Program, shown.Address, shown.Port, shown.Attempts, shown.First, shown.Last));
        Assert.Contains("Game.exe → 203.0.113.5:80（節點「線路」，連續失敗 3 次", shown.Label);
        Assert.Empty(log.Current(T0.AddMinutes(2), id => id == x ? null : "線路")); Assert.Single(log.Current(T0.AddMinutes(2), _ => "線路")); // the line itself is away: hidden, not forgotten
        log.Reached(x, "203.0.113.5", 80); Assert.Empty(log.Current(T0.AddMinutes(2), _ => "線路"));
        Assert.False(log.Failed(x, "203.0.113.5", 80, "Game.exe", T0.AddMinutes(3))); // counts from the beginning
        Assert.True(log.Failed(x, "203.0.113.5", 80, "Game.exe", T0.AddMinutes(4))); Assert.Single(log.Current(T0.AddMinutes(14), _ => "線路")); Assert.Empty(log.Current(T0.AddMinutes(14).AddSeconds(1), _ => "線路"));
        // Failures far apart are not in a row.
        Assert.False(log.Failed(x, "203.0.113.6", 80, "Game.exe", T0)); Assert.False(log.Failed(x, "203.0.113.6", 80, "Game.exe", T0.AddMinutes(11)));
        Assert.True(log.Failed(x, "203.0.113.6", 80, "Game.exe", T0.AddMinutes(12))); log.Forget(y); Assert.Single(log.Current(T0.AddMinutes(12), _ => "線路")); log.Forget(x); Assert.Empty(log.Current(T0.AddMinutes(12), _ => "線路"));
    }
    [Fact] public void ManyAddressesStayBoundedAndTheSummaryShort()
    {
        var log = new UnreachableTracker(); var x = Guid.NewGuid();
        for (int i = 0; i < 1000; i++) { log.Failed(x, "203.0.113.5", 1000 + i, "Game.exe", T0.AddMilliseconds(i)); log.Failed(x, "203.0.113.5", 1000 + i, "Game.exe", T0.AddMilliseconds(i)); }
        var current = log.Current(T0.AddSeconds(1), _ => "線路"); Assert.Equal(256, current.Length); Assert.Equal(1999, current[0].Port);
        string text = UnreachableDestination.Summary(current); Assert.Equal(6, text.Split(Environment.NewLine).Length); Assert.Contains("另有 253 個位址", text);
        Assert.Equal("Game.exe → 203.0.113.5:1999 等 256 個位址 連不到，節點有回應。游標停在這裡看詳情。", UnreachableDestination.Brief(current)); Assert.DoesNotContain("等 ", UnreachableDestination.Brief(current[..1])); Assert.Equal("", UnreachableDestination.Brief([]));
        Assert.Equal("", UnreachableDestination.Summary([])); Assert.DoesNotContain("另有", UnreachableDestination.Summary(current[..3]));
    }
    [Fact] public void BrowsersAndPartsOfWindowsAreNotTheUsersGame()
    {
        string windows = Path.Combine(Environment.SystemDirectory, "svchost.exe");
        Assert.True(UnreachableTracker.Concerns(@"D:\Yong\YongOrigin.EXE", false)); Assert.False(UnreachableTracker.Concerns("", true));
        Assert.False(UnreachableTracker.Concerns(windows, false)); Assert.True(UnreachableTracker.Concerns(windows, true));
        Assert.False(UnreachableTracker.Concerns(@"C:\Program Files\Google\Chrome\Application\CHROME.exe", false)); Assert.False(UnreachableTracker.Concerns(@"C:\X\msedge.exe", true));
    }

    private void Start()
    {
        Directory.CreateDirectory(root); File.WriteAllText(Path.Combine(root, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value);
        string ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
        game = Process.Start(new ProcessStartInfo(ping, "-n 90 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        var id = LdPlayer.Identity(game.Id)!.Value;
        new ConfigStore(root).Save(new() { Proxies = [a, b], Bindings = [new InstanceBinding { TargetKey = $"pid:{id.Pid}:{id.CreatedFileTime}", Name = "遊戲一", Kind = "Process", Path = ping, Processes = [id], ProxyId = a.Id, Enabled = true }] });
        service = new(root, (p, _, _) => Task.FromResult(new ProbeResult(p.Id, true, true, true, true, "203.0.113." + p.Port % 100, "203.0.113." + p.Port % 100, 1, "fixture", now)), handoffClock: () => now, healthClock: () => now, engineLifecycle: new ReadyEngine(),
            checkLine: (p, _) => Task.FromResult(down.Contains(p.Id) || !internet ? "no answer" : null), checkInternet: _ => Task.FromResult(internet), hasGateway: () => true);
    }
    private void Event(ProxyProfile node, uint stage, int port = 5001, uint protocol = 6, ProcessIdentity? process = null)
    {
        var ids = (Dictionary<Guid, uint>)typeof(Controller).GetField("nativeIds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        var who = process ?? LdPlayer.Identity(game!.Id)!.Value; sequence++;
        var raw = new NativeEngine.FlowEvent { Sequence = sequence, Flow = sequence, At = (ulong)now.ToFileTime(), Pid = (uint)who.Pid, Created = (ulong)who.CreatedFileTime, Proxy = ids[node.Id], Destination = BitConverter.ToUInt32(IPAddress.Parse("203.0.113.5").GetAddressBytes()), DestinationPort = (uint)port, Protocol = protocol, Stage = stage };
        service!.NoteDisconnects([(raw, new(sequence, sequence, now, who, node.Endpoint, protocol == 6 ? "TCP" : "UDP", "10.0.0.2", 50000, "203.0.113.5", port, stage, "", 0, 0, 0))]);
    }
    private async Task<Snapshot> State()
    {
        Assert.True((await service!.Dispatch(Command.Create("getLdPath", new { }), default)).Ok);
        return Json.Read<Snapshot>((await service.Dispatch(Command.Create("snapshot", new { }), default)).Data);
    }
    private async Task Ready()
    {
        for (int i = 0; i < 100; i++) { await service!.Tick(default); if ((await State()).ProxyHealthStatuses.Any(h => h.ProxyId == a.Id && h.Routing)) return; await Task.Delay(50); }
        Assert.Fail("The node was never ready: " + string.Join("|", (await State()).ProxyHealthStatuses.Select(h => h.ToString())));
    }
    private async Task Watch(int seconds, int times = 1) { for (int i = 0; i < times; i++) { now += TimeSpan.FromSeconds(seconds); await service!.WatchConnections(default); } }

    [Fact] public async Task TheServiceNamesTheProgramAndTheAddressWhileItsLineWorks()
    {
        Start(); await Ready();
        Event(a, 1); Event(a, 21); Assert.Empty((await State()).Unreachable);
        Event(a, 21, 53); Event(a, 21, 53); Event(a, 21, 6000, 17); Event(a, 21, 6000, 17); Event(a, 20, 7000); Event(a, 20, 7000); // DNS, UDP and a line that cannot be dialled are other stories
        Event(b, 21, 8000); Event(b, 21, 8000); // nothing uses this node any more
        Event(a, 21); var state = await State(); var shown = Assert.Single(state.Unreachable);
        Assert.Equal((a.Id, "線路 A", "ping.exe", "203.0.113.5", 5001, 2), (shown.ProxyId, shown.Node, shown.Program.ToLowerInvariant(), shown.Address, shown.Port, shown.Attempts));
        Event(a, 21); Assert.Equal(3, Assert.Single((await State()).Unreachable).Attempts);
        Assert.Single((await State()).Diagnostics.Logs, l => l.Contains("連不到 203.0.113.5:5001", StringComparison.Ordinal) && l.Contains("未改走直連", StringComparison.Ordinal));
        state = await State(); Assert.True(Assert.Single(state.Bindings).Enabled); Assert.True(state.ProxyHealthStatuses.Single(h => h.ProxyId == a.Id).Routing); // only told, nothing is cut
        Event(a, 2); Assert.Empty((await State()).Unreachable);
    }
    [Fact] public async Task ALineOrComputerThatWasAwayLeavesNoAddressBehind()
    {
        Start(); await Ready(); await Watch(0);
        Event(a, 21); Event(a, 21); Assert.Single((await State()).Unreachable);
        down.Add(a.Id); await Watch(20, 2); Assert.Empty((await State()).Unreachable); Event(a, 21); Event(a, 21); Assert.Empty((await State()).Unreachable);
        down.Clear(); await Watch(5, 2); Assert.Empty((await State()).Unreachable);
        Event(a, 21); Event(a, 21); Assert.Single((await State()).Unreachable);
        internet = false; await Watch(20, 2); Assert.True((await State()).ComputerOffline); Event(a, 21); Event(a, 21); Assert.Empty((await State()).Unreachable);
        internet = true; await Watch(5, 2); Assert.Empty((await State()).Unreachable);
    }
    public void Dispose()
    {
        service?.Dispose(); NativeEngine.Core_ReplacePolicy([], 0, "\0\0");
        if (game is not null) { if (!game.HasExited) game.Kill(true); game.WaitForExit(); game.Dispose(); }
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
    private sealed class ReadyEngine : IEngineLifecycle
    {
        public bool Present => true; public bool DriverPresent => true; public bool Compatible => true; public bool Healthy => true; public uint Error => 0;
        public bool Start(string path) => true; public void Stop() { } public bool ReplaceCapture(string path) => true;
    }
}
