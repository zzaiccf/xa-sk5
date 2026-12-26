using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Principal;
using WindowSocks.Core;
using WindowSocks.Desktop;
using WindowSocks.Service;
using Xunit;

namespace WindowSocks.Tests;

// The global proxy as an ordinary VPN: one adapter for everything, no packet driver, no program opened.
public sealed class VpnModeTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "xa-vpn-" + Guid.NewGuid());
    private readonly ProxyProfile node = new() { Name = "線路", Host = "192.0.2.10", Port = 1080 }, other = new() { Name = "線路 2", Host = "192.0.2.11", Port = 1080 };
    private readonly List<string> log = [];
    private readonly Engine engine;
    private readonly Firewall firewall;
    public VpnModeTests()
    {
        engine = new(log); firewall = new(log);
        Directory.CreateDirectory(root); File.WriteAllText(Path.Combine(root, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value);
    }
    public void Dispose() { NativeEngine.Core_ReplacePolicy([], 0, "\0\0"); Directory.Delete(root, true); }
    private GlobalProxySettings Vpn => new() { Enabled = true, VpnMode = true, ProxyId = node.Id, ResolvedHost = node.Host };
    private Controller Start(GlobalProxySettings? global = null)
    {
        new ConfigStore(root).Save(new() { Proxies = [node, other], GlobalProxy = global ?? new() });
        return new(root, measureProxy: (p, _, _) => Task.FromResult(new ProbeResult(p.Id, true, true, true, true, "198.51.100." + p.Host[^1], "198.51.100." + p.Host[^1], 10, "", DateTimeOffset.UtcNow)),
            engineLifecycle: engine, sandboxFirewall: firewall);
    }
    private static object? Call(Controller service, string method, params object?[] arguments) => typeof(Controller).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, arguments);
    private static async Task<Snapshot> Fresh(Controller service) { await service.Dispatch(Command.Create("getLdPath", new { }), default); return Json.Read<Snapshot>((await service.Dispatch(Command.Create("snapshot", new { }), default)).Data); }
    private static async Task Set(Controller service, GlobalProxySettings settings) { var reply = await service.Dispatch(Command.Create("setGlobalProxy", settings), default); Assert.True(reply.Ok, reply.Error); }
    private string[] Taken() { var taken = log.ToArray(); log.Clear(); return taken; }

    [Fact] public async Task TheAdapterCarriesTheGlobalProxyAndTheDriverStaysUnloaded()
    {
        using (var service = Start()) {
            Assert.True((await Fresh(service)).SupportsVpnMode); Assert.False((await Fresh(service)).VpnActive);
            await Set(service, Vpn);
            Assert.Equal(["vpn", "guard", "route on lan"], Taken()); // Windows refuses the way around before programs are sent in
            Call(service, "ApplyRules"); Assert.Empty(Taken()); Assert.Contains("VPN 模式", (await Fresh(service)).GlobalProxyStatus);
            await Set(service, Vpn with { BypassLan = false }); Assert.Equal(["guard", "route on"], Taken()); // no new adapter for a changed setting
            await Set(service, Vpn with { ProxyId = other.Id, ResolvedHost = other.Host, BypassLan = false }); Assert.Empty(Taken()); // nor for another node
            await Set(service, new()); Assert.Equal(["release", "stop"], Taken()); // a remote tool that reconnects at once must not meet the block
            Assert.False((await Fresh(service)).VpnActive);
            await Set(service, Vpn); Assert.Equal(["vpn", "guard", "route on lan"], Taken());
        }
        Assert.DoesNotContain("driver", log);
    }
    [Fact] public async Task ItIsBackAfterARestartOfTheService()
    {
        firewall.Guarded = true; // the block of a run that was killed
        using var service = Start(Vpn);
        Assert.Equal(["vpn", "guard", "route on lan"], Taken()); Assert.Equal("", (await Fresh(service)).VpnBlocker);
    }
    [Fact] public async Task ARuleForOneProgramNeedsTheDriverForAsLongAsItExists()
    {
        using var service = Start(); await Set(service, Vpn); Taken();
        var rule = new AutoProxyRule { Enabled = true, Kind = "Process", Pattern = "xa-no-such-game.exe" };
        var set = await service.Dispatch(Command.Create("setAutoProxy", rule), default); Assert.True(set.Ok, set.Error);
        var state = await Fresh(service); Assert.True(state.AutoProxy.Enabled);
        Assert.Equal(["stop", "driver"], Taken().Where(l => l is not "guard")); Assert.False(state.VpnActive); Assert.Contains("自動代理規則", state.VpnBlocker); Assert.True(state.GlobalGuarded);
        Assert.Contains("VPN 模式暫停：自動代理規則", GlobalProxyDisplay.From(state with { GlobalProxyRouting = true, Diagnostics = state.Diagnostics with { EngineRunning = true } }, true).Hint);
        var running = state with { GlobalProxyRouting = true, VpnActive = true, VpnBlocker = "", Diagnostics = state.Diagnostics with { EngineRunning = true } };
        Assert.Contains("虛擬網卡「xa sk5」", GlobalProxyDisplay.From(running, true).Hint);
        await service.Dispatch(Command.Create("setAutoProxy", rule with { Enabled = false }), default); Call(service, "ApplyRules");
        Assert.Equal(["stop", "unload", "vpn", "route on lan"], Taken().Where(l => l is not "guard")); Assert.True(firewall.Guarded);
        Assert.Contains(state.Diagnostics.Logs, l => l.Contains("暫時改用原本的方式"));
    }
    [Fact] public async Task ADriverThatAnotherProgramUsesIsTakenAwayOnceItHasEnded()
    {
        using var service = Start(); await Set(service, Vpn with { VpnMode = false }); engine.DriverUser = "其他程式（accelerator.exe）" + WinDivertDriver.StillUsed; await Set(service, Vpn); Taken();
        var now = DateTimeOffset.UtcNow; Call(service, "ReleaseKeptDriver", now); Assert.Empty(Taken());
        Call(service, "ReleaseKeptDriver", now.AddSeconds(40)); Call(service, "ReleaseKeptDriver", now.AddSeconds(50)); Assert.Equal(["unload"], Taken());
        engine.DriverUser = null; Call(service, "ReleaseKeptDriver", now.AddSeconds(80)); Call(service, "ReleaseKeptDriver", now.AddSeconds(200)); Assert.Equal(["unload"], Taken());
        Assert.Single((await Fresh(service)).Diagnostics.Logs, l => l.Contains("accelerator.exe"));
        await Set(service, Vpn with { VpnMode = false }); engine.DriverUser = "x" + WinDivertDriver.StillUsed; await Set(service, Vpn); await Set(service, Vpn with { VpnMode = false }); Taken();
        Call(service, "ReleaseKeptDriver", now.AddSeconds(900)); Assert.Empty(Taken()); // in use by this program again
    }
    [Fact] public async Task AnAdapterThatIsGoneIsReplacedAndTheBlockStays()
    {
        using var service = Start(); await Set(service, Vpn); Taken();
        engine.Healthy = false; Call(service, "EnsureEngine", [null]);
        Assert.Equal(["stop", "vpn", "route on lan"], Taken()); Assert.True(firewall.Guarded);
    }
    [Fact] public async Task WhatWorkedBeforeStaysWhenTheAdapterDoesNotStart()
    {
        using var service = Start(); await Set(service, Vpn with { VpnMode = false }); Assert.Equal(["driver", "guard"], Taken());
        engine.VpnStarts = false; var reply = await service.Dispatch(Command.Create("setGlobalProxy", Vpn), default);
        Assert.False(reply.Ok); Assert.Contains("VPN 網卡啟動失敗", reply.Error);
        Assert.Equal(["stop", "unload", "vpn", "driver"], Taken()); Assert.False((await Fresh(service)).GlobalProxy.VpnMode); Assert.True(firewall.Guarded);
        engine.HasVpn = false; reply = await service.Dispatch(Command.Create("setGlobalProxy", Vpn), default); Assert.False(reply.Ok); Assert.Contains("wintun.dll", reply.Error); Assert.Empty(Taken());
    }
    [Fact] public async Task AnAdapterThatDoesNotStartAgainGivesWayToTheDriver()
    {
        firewall.Guarded = true; engine.VpnStarts = false; // after a restart of the service, for whatever reason
        using var service = Start(Vpn);
        Assert.ThrowsAny<Exception>(() => Call(service, "EnsureEngine", [null])); Assert.Equal(["vpn", "vpn"], Taken()); Assert.True(firewall.Guarded);
        Call(service, "EnsureEngine", [null]); Assert.Equal(["vpn", "driver", "guard"], Taken());
        Call(service, "ApplyRules"); Call(service, "EnsureEngine", [null]); Assert.Empty(Taken()); // not back and forth
        var state = await Fresh(service); Assert.Equal("VPN 網卡無法啟動", state.VpnBlocker); Assert.False(state.VpnActive); Assert.True(state.GlobalProxy.VpnMode); Assert.True(state.GlobalGuarded);
        var refused = await service.Dispatch(Command.Create("setGlobalProxy", Vpn), default); Assert.False(refused.Ok); // the user tries again and sees the reason
        Assert.Equal(["stop", "unload", "vpn", "driver"], Taken().Where(l => l is not "guard")); Assert.Equal("VPN 網卡無法啟動", (await Fresh(service)).VpnBlocker);
        engine.VpnStarts = true; await Set(service, Vpn);
        Assert.Equal(["stop", "unload", "vpn", "route on lan"], Taken().Where(l => l is not "guard")); Assert.Equal("", (await Fresh(service)).VpnBlocker);
    }
    [Fact] public async Task AMissingLibraryDoesNotSwitchTheProxyOff()
    {
        engine.HasVpn = false; using var service = Start(Vpn);
        Assert.Equal(["driver", "guard"], Taken()); Assert.Contains("wintun.dll", (await Fresh(service)).VpnBlocker);
    }
    [Fact] public async Task RulesAreAppliedEvenIfTheAdapterDoesNotComeBack()
    {
        using var service = Start(); await Set(service, Vpn); var rule = new AutoProxyRule { Enabled = true, Kind = "Process", Pattern = "xa-no-such-game.exe" };
        await service.Dispatch(Command.Create("setAutoProxy", rule), default); Taken(); engine.VpnStarts = false;
        var cleared = await service.Dispatch(Command.Create("setAutoProxy", rule with { Enabled = false }), default); Assert.True(cleared.Ok, cleared.Error);
        Assert.True(firewall.Guarded); for (int i = 0; i < 3 && !engine.Healthy; i++) try { Call(service, "EnsureEngine", [null]); } catch (TargetInvocationException) { }
        Assert.Contains("driver", Taken()); Assert.Equal("VPN 網卡無法啟動", (await Fresh(service)).VpnBlocker);
    }
    [Fact] public async Task TrafficStillGoesIntoTheAdapterWhenWindowsRefusesTheGuard()
    {
        firewall.Fails = true; using var service = Start(); await Set(service, Vpn);
        Assert.Equal(["vpn", "route on lan"], Taken()); firewall.Fails = false; Call(service, "ApplyRules"); Assert.Equal(["guard"], Taken());
    }
    [Fact] public void OneAdapterIsNotEnoughOnceAProgramHasItsOwnLine()
    {
        SavedConfig With(Action<SavedConfig> change) { var config = new SavedConfig { Proxies = [node], GlobalProxy = Vpn }; change(config); return config; }
        var following = SandboxInstances.Create("遊戲 A", @"C:\Synthetic\Launcher.exe", node.Id) with { ProxyId = Guid.Empty, UseLocalNetwork = true };
        Assert.Equal("", VpnModePolicy.Blocker(With(_ => { })));
        Assert.Equal("", VpnModePolicy.Blocker(With(c => { c.SandboxInstances = [following]; c.Bindings = [new() { TargetKey = following.TargetKey, Kind = "Sandbox", Name = following.Name }]; }))); // follows the global proxy
        Assert.Contains("遊戲 B", VpnModePolicy.Blocker(With(c => c.SandboxInstances = [following, SandboxInstances.Create("遊戲 B", @"C:\Synthetic\Launcher.exe", node.Id)])));
        Assert.Contains("視窗一", VpnModePolicy.Blocker(With(c => c.Bindings = [new() { TargetKey = "pid:1:1", Kind = "Process", Name = "視窗一", ProxyId = node.Id }])));
        Assert.Contains("Chrome A", VpnModePolicy.Blocker(With(c => c.BrowserInstances = [new() { Name = "Chrome A", ProxyId = node.Id }])));
        Assert.Contains("自動代理", VpnModePolicy.Blocker(With(c => c.AutoProxy = new() { Enabled = true })));
        Assert.Contains("虛擬機", VpnModePolicy.Blocker(With(c => c.Vmware = new() { Enabled = true })));
        Assert.Equal("", VpnModePolicy.Blocker(With(c => c.Vmware = new() { Machines = [new(@"C:\vm\a.vmx", "", node.Id)] }))); Assert.Contains("虛擬機", VpnModePolicy.Blocker(With(c => c.Vmware = new() { Machines = [new(@"C:\vm\a.vmx", "", node.Id)] }), true));
    }
    [Fact] public async Task ARefusedAddressNamesItsProgramWithoutOpeningIt()
    {
        using var service = Start(); await Set(service, Vpn); await Task.Delay(50);
        var ids = (Dictionary<Guid, uint>)typeof(Controller).GetField("nativeIds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!; string own = Path.GetFileName(Environment.ProcessPath!);
        void Event(uint stage, uint proxy) { var raw = new NativeEngine.FlowEvent { Sequence = 1, At = (ulong)DateTime.UtcNow.ToFileTimeUtc(), Pid = (uint)Environment.ProcessId, Proxy = proxy, Protocol = 6, Stage = stage, Error = 0x50005, DestinationPort = 5001 };
            service.NoteDisconnects([(raw, new(1, 1, DateTimeOffset.UtcNow, new(Environment.ProcessId, 0), node.Endpoint, "TCP", "172.19.0.1", 5000, "203.0.113.5", 5001, stage, "", raw.Error, 0, 0))]); }
        Event(21, 0); Event(21, 0); Assert.Empty((await Fresh(service)).Unreachable); // a remote-control program that leaves directly
        Event(21, ids[node.Id]); Event(21, ids[node.Id]);
        var shown = Assert.Single((await Fresh(service)).Unreachable); Assert.Equal(own, shown.Program, ignoreCase: true); Assert.Contains("對方拒絕連線", shown.Reason);
    }
    [Fact] public void WindowsNamesAProgramByItsNumber()
    {
        string path = NativeEngine.ProgramPath((uint)Environment.ProcessId);
        Assert.EndsWith(Path.GetFileName(Environment.ProcessPath!), path, StringComparison.OrdinalIgnoreCase); Assert.StartsWith(@"\Device\", path);
        Assert.Equal("", NativeEngine.ProgramPath(0)); Assert.Equal("", NativeEngine.ProgramPath(uint.MaxValue - 1));
    }
    [Fact] public void OwnSocketsAreLeftAloneWithoutAnAdapter()
    {
        Assert.Equal(0u, NativeEngine.VpnInterfaceFor(IPAddress.Parse("1.1.1.1"))); Assert.Equal(0, NativeEngine.Core_VpnRunning());
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        OutsideNetwork.Bind(socket, "192.0.2.1"); OutsideNetwork.Bind(socket, "node.example"); OutsideNetwork.Bind(socket, IPAddress.IPv6Loopback);
        Assert.Equal(0, socket.GetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31));
    }
    [Fact] public void NoProgramIsAskedWhileTheRecordOfStartsIsPaused()
    {
        int asked = 0; var lineage = new ProcessLineage(pid => { asked++; return new(pid, 1); }, _ => { asked++; return @"C:\a.exe"; }) { RecordingSince = 5 };
        lineage.Paused = true; Assert.Null(lineage.RecordingSince); lineage.Record(new(100, 10), "a.exe", 50); Assert.Equal(0, asked); Assert.False(lineage.Knows(new(100, 10)));
        lineage.Paused = false; Assert.True(lineage.RecordingSince > 5); lineage.Record(new(101, 10), "a.exe", 50); Assert.True(asked > 0); Assert.True(lineage.Knows(new(101, 10)));
        var never = new ProcessLineage(); never.Paused = true; never.Paused = false; Assert.Null(never.RecordingSince); // nothing recorded before, nothing now
    }

    private sealed class Engine(List<string> log) : IEngineLifecycle
    {
        public bool VpnStarts = true, HasVpn = true;
        public bool Present => true; public bool DriverPresent => true; public bool Compatible => true; public uint Error => 183;
        public bool Healthy { get; set; }
        public bool Start(string path) { log.Add("driver"); return Healthy = true; }
        public void Stop() { log.Add("stop"); Healthy = false; }
        public bool ReplaceCapture(string path) => true;
        public string? DriverUser;
        public string? ReleaseDriver() { log.Add("unload"); return DriverUser; }
        public bool VpnPresent => HasVpn;
        public bool StartVpn(string path) { log.Add("vpn"); return Healthy = VpnStarts; }
        public bool RouteVpn(bool on, bool lanDirect) { log.Add("route " + (on ? "on" : "off") + (lanDirect ? " lan" : "")); return true; }
    }
    private sealed class Firewall(List<string> log) : ISandboxFirewall
    {
        public bool Guarded, Fails;
        public void ReplaceImages(string[] images) { }
        public void WithdrawPermit() { }
        public void AllowWhileHealthy() { }
        public SandboxFirewallStatus Inspect() => new(0, 0, "");
        public void Clear() { }
        public void Dispose() { }
        public void GuardGlobal(bool lanDirect, string[] directImages) { if (Fails) throw new IOException("WFP"); Guarded = true; log.Add("guard"); }
        public void ReleaseGlobal() { if (Guarded) log.Add("release"); Guarded = false; }
        public bool GlobalGuardPresent() => Guarded;
    }
}
