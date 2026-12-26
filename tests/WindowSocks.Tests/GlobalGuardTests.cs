using System.Reflection;
using System.Security.Principal;
using WindowSocks.Core;
using WindowSocks.Desktop;
using WindowSocks.Service;
using Xunit;

namespace WindowSocks.Tests;

// While the global proxy is on, a service that dies must leave programs without a network, never on the real address.
public sealed class GlobalGuardTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "xa-guard-" + Guid.NewGuid());
    private readonly ProxyProfile node = new() { Name = "線路", Host = "192.0.2.10", Port = 1080 };
    private readonly Firewall firewall = new();
    private readonly Engine engine = new();
    public GlobalGuardTests() { Directory.CreateDirectory(root); File.WriteAllText(Path.Combine(root, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value); }
    public void Dispose() { NativeEngine.Core_ReplacePolicy([], 0, "\0\0"); Directory.Delete(root, true); }

    private Controller Start(GlobalProxySettings? global = null)
    {
        new ConfigStore(root).Save(new() { Proxies = [node], GlobalProxy = global ?? new() });
        return new(root, measureProxy: (p, _, _) => Task.FromResult(new ProbeResult(p.Id, true, true, true, true, "198.51.100.1", "198.51.100.1", 10, "", DateTimeOffset.UtcNow)),
            engineLifecycle: engine, sandboxFirewall: firewall);
    }
    private static void Apply(Controller service) => typeof(Controller).GetMethod("ApplyRules", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, []);
    private static async Task<Snapshot> Fresh(Controller service) { await service.Dispatch(Command.Create("getLdPath", new { }), default); return Json.Read<Snapshot>((await service.Dispatch(Command.Create("snapshot", new { }), default)).Data); }
    private GlobalProxySettings On => new() { Enabled = true, ProxyId = node.Id, ResolvedHost = node.Host };

    [Fact] public async Task TheBlockComesAndGoesWithTheGlobalProxy()
    {
        using (var service = Start()) {
            Assert.False(firewall.Guarded); Assert.False((await Fresh(service)).GlobalGuarded);
            var on = await service.Dispatch(Command.Create("setGlobalProxy", On with { RemoteControlExecutables = [@"D:\Remote\Tool.exe"] }), default);
            Assert.True(on.Ok, on.Error);
            Assert.True(firewall.Guarded); Assert.True(firewall.Lan); Assert.True((await Fresh(service)).GlobalGuarded);
            // The service itself has to reach the node, and the programs the user excluded keep their connection.
            Assert.Contains(Environment.ProcessPath!, firewall.Direct, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(@"D:\Remote\Tool.exe", firewall.Direct, StringComparer.OrdinalIgnoreCase);
            int changes = firewall.Changes; Apply(service); Apply(service);
            Assert.Equal(changes, firewall.Changes); // every change makes Windows look at all connections again

            Assert.True((await service.Dispatch(Command.Create("setGlobalProxy", On with { BypassLan = false, BypassRemoteControl = false, BypassRdHost = false }), default)).Ok);
            Assert.False(firewall.Lan); Assert.Equal([Environment.ProcessPath!], firewall.Direct);

            Assert.True((await service.Dispatch(Command.Create("setGlobalProxy", new GlobalProxySettings()), default)).Ok);
            Assert.False(firewall.Guarded); Assert.False((await Fresh(service)).GlobalGuarded);
            Assert.True((await service.Dispatch(Command.Create("setGlobalProxy", On), default)).Ok);
            Assert.True(firewall.Guarded);
        }
        Assert.False(firewall.Guarded); // closing xa sk5 is the user's decision
    }
    [Fact] public void ABlockLeftByACrashIsTakenOverOnlyOnceCaptureRuns()
    {
        firewall.Guarded = true; engine.Starts = false;
        var service = Start(On);
        Assert.True(firewall.Guarded); Assert.Equal(0, firewall.Changes); // still no capture: nothing may leave directly
        engine.Starts = true; typeof(Controller).GetMethod("EnsureEngine", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [null]);
        Assert.True(firewall.Guarded); Assert.Equal(1, firewall.Changes);
        service.Dispose(); Assert.False(firewall.Guarded);
    }
    [Fact] public void ABlockLeftByACrashIsLiftedWhenTheGlobalProxyIsOff()
    {
        firewall.Guarded = true;
        using var service = Start();
        Assert.False(firewall.Guarded);
    }
    [Fact] public void AComputerWhoseDriverNeverStartedIsNotCutOff()
    {
        engine.Starts = false;
        using var service = Start(On); Apply(service);
        Assert.False(firewall.Guarded);
    }
    [Fact] public async Task AFirewallErrorKeepsTheProxyRunningAndIsRetried()
    {
        firewall.Fails = true;
        using var service = Start();
        Assert.True((await service.Dispatch(Command.Create("setGlobalProxy", On), default)).Ok);
        Assert.False((await Fresh(service)).GlobalGuarded);
        firewall.Fails = false; Apply(service);
        Assert.True(firewall.Guarded);
    }
    [Fact] public void OnlyExcludedProgramsKeepADirectConnection()
    {
        (int, string)[] running = [(1, "rustdesk.exe"), (2, "Game.exe"), (3, "RDXAOMAOHOST.EXE"), (4, "AnyDesk.exe"), (5, "ToDesk.exe")];
        string Image(int pid) => pid switch { 1 => @"C:\R\rustdesk.exe", 2 => @"C:\G\Game.exe", 3 => @"C:\H\RDxaomaoHost.exe", 4 => "", _ => @"C:\T\ToDesk.exe" };
        var all = RemoteControlBypass.RunningImages(new() { RemoteControlExecutables = [@"D:\Mine\Tool.exe"] }, running, Image);
        Assert.Contains(@"C:\R\rustdesk.exe", all); Assert.Contains(@"C:\T\ToDesk.exe", all); Assert.Contains(@"C:\H\RDxaomaoHost.exe", all); Assert.Contains(@"D:\Mine\Tool.exe", all);
        Assert.DoesNotContain(@"C:\G\Game.exe", all); Assert.DoesNotContain("", all);
        var host = RemoteControlBypass.RunningImages(new() { BypassRemoteControl = false, BypassRdHost = true }, running, Image);
        Assert.Contains(@"C:\H\RDxaomaoHost.exe", host); Assert.DoesNotContain(@"C:\R\rustdesk.exe", host);
        Assert.Empty(RemoteControlBypass.RunningImages(new() { BypassRemoteControl = false }, running, Image));
    }
    [Fact] public void TheWindowSaysThatTheNetworkIsHeldOnlyAfterACrash()
    {
        Snapshot last = new([node], [], [], [], [], new(true, true, true, true, "", "", [])) { GlobalProxy = On, GlobalGuarded = true, GlobalProxyRouting = true };
        var gone = new Snapshot([], [], [], [], [], new(false, false, false, false, "", "", []));
        var held = GlobalProxyDisplay.From(gone, false, last, heldBlock: true);
        Assert.Equal("服務中斷，外網已擋住", held.Title); Assert.True(held.CanRelease); Assert.False(held.CanStop); Assert.Contains("恢復本地網路", held.Hint);
        // Stopped on request, an older service, or already lifted by the user: no claim about a block.
        Assert.Equal("全局狀態未確認", GlobalProxyDisplay.From(gone, false, last).Title);
        Assert.Equal("全局狀態未確認", GlobalProxyDisplay.From(gone, false, last with { GlobalGuarded = false }, true).Title);
        Assert.Equal("全局代理中", GlobalProxyDisplay.From(last, true, last, true).Title);
    }

    private sealed class Engine : IEngineLifecycle
    {
        public bool Starts = true;
        public bool Present => true; public bool DriverPresent => true; public bool Compatible => true; public uint Error => 0;
        public bool Healthy { get; private set; }
        public bool Start(string path) => Healthy = Starts;
        public void Stop() => Healthy = false;
        public bool ReplaceCapture(string path) => true;
    }
    private sealed class Firewall : ISandboxFirewall
    {
        public bool Guarded, Lan, Fails; public string[] Direct = []; public int Changes;
        public void ReplaceImages(string[] images) { }
        public void WithdrawPermit() { }
        public void AllowWhileHealthy() { }
        public SandboxFirewallStatus Inspect() => new(0, 0, "");
        public void Clear() { }
        public void Dispose() { }
        public void GuardGlobal(bool lanDirect, string[] directImages) { if (Fails) throw new IOException("WFP"); Guarded = true; Lan = lanDirect; Direct = directImages; Changes++; }
        public void ReleaseGlobal() { if (Fails) throw new IOException("WFP"); Guarded = false; Direct = []; }
        public bool GlobalGuardPresent() => Guarded;
    }
}
