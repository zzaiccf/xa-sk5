using System.Reflection;
using System.Security.Principal;
using WindowSocks.Core;
using WindowSocks.Service;
using Xunit;

namespace WindowSocks.Tests;

// With nothing configured the capture closes and the driver is released, so other programs see no
// interception; anything configured keeps it (paused rules block, guards hold new processes).
public sealed class IdleEngineTests
{
    [Fact] public void NothingConfiguredStopsCaptureAfterGraceAndReleasesDriver()
    {
        using var fixture = new Fixture(new());
        var t0 = DateTimeOffset.UtcNow;
        fixture.Started = true;
        fixture.Controller.StopIdleEngine(t0);
        fixture.Controller.StopIdleEngine(t0 + TimeSpan.FromSeconds(9));
        Assert.Empty(fixture.Engine.Calls);
        fixture.Controller.StopIdleEngine(t0 + Controller.EngineIdleGrace);
        Assert.Equal(new[] { "close", "release" }, fixture.Engine.Calls);
        Assert.False(fixture.Started);
        Assert.Equal(Controller.EngineIdleText, fixture.EngineError);
    }

    [Fact] public void LiveProxiedConnectionsKeepCaptureUntilTheyEnd()
    {
        using var fixture = new Fixture(new());
        var t0 = DateTimeOffset.UtcNow;
        fixture.Started = true; fixture.Engine.Live = 3;
        fixture.Controller.StopIdleEngine(t0);
        fixture.Controller.StopIdleEngine(t0 + TimeSpan.FromMinutes(1));
        Assert.Empty(fixture.Engine.Calls);
        Assert.True(fixture.Started);
        Assert.Contains("3 條既有代理連線", fixture.EngineError);
        fixture.Engine.Live = 0;
        fixture.Controller.StopIdleEngine(t0 + TimeSpan.FromMinutes(2));
        Assert.Equal(new[] { "close", "release" }, fixture.Engine.Calls);
    }

    [Fact] public void FailedStopKeepsEngineMarkedRunning()
    {
        using var fixture = new Fixture(new());
        var t0 = DateTimeOffset.UtcNow;
        fixture.Started = true; fixture.Engine.StopFails = true;
        fixture.Controller.StopIdleEngine(t0);
        fixture.Controller.StopIdleEngine(t0 + Controller.EngineIdleGrace);
        Assert.Equal(new[] { "close" }, fixture.Engine.Calls);
        Assert.True(fixture.Started);
    }

    [Fact] public void AnyRuleOrInstanceKeepsEngineNeeded()
    {
        var proxy = Guid.NewGuid();
        using (var none = new Fixture(new())) Assert.False(none.EngineNeeded);
        using (var paused = new Fixture(new() { Proxies = [new() { Id = proxy, Host = "127.0.0.1", Port = 1080 }], Bindings = [new() { Kind = "Process", TargetKey = "p", ProxyId = proxy, Enabled = false }] }))
            Assert.True(paused.EngineNeeded);
        using (var global = new Fixture(new() { Proxies = [new() { Id = proxy, Host = "127.0.0.1", Port = 1080 }], GlobalProxy = new() { Enabled = true, ProxyId = proxy } }))
            Assert.True(global.EngineNeeded);
    }

    [Theory]
    [InlineData(@"\??\C:\Program Files\WindowSocks\WinDivert64.sys", @"C:\Program Files\WindowSocks\WinDivert64.sys", true)]
    [InlineData(@"""C:\Program Files\WindowSocks\WinDivert64.sys""", @"c:\program files\windowsocks\windivert64.sys", true)]
    [InlineData(@"\??\C:\Other\WinDivert64.sys", @"C:\Program Files\WindowSocks\WinDivert64.sys", false)]
    public void DriverIsReleasedOnlyFromThisInstall(string image, string own, bool same) => Assert.Equal(same, WinDivertDriver.SameFile(image, own));

    [Fact]
    public void ADriverThatOthersUseStaysAndTheyAreNamed()
    {
        Assert.Null(WinDivertDriver.InUse([], _ => throw new InvalidOperationException()));
        string Path(uint pid) => pid switch { 7 => @"\Device\HarddiskVolume3\Tools\Zeta.exe", 9 => "", _ => @"\Device\HarddiskVolume3\A\accelerator.exe" };
        Assert.Equal("其他程式（accelerator.exe、PID 9、Zeta.exe）仍在使用 WinDivert，保留驅動。", WinDivertDriver.InUse([7, 8, 9, 10], Path));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "xa-idle-engine-" + Guid.NewGuid());
        public readonly Engine Engine = new();
        public readonly Controller Controller;
        public Fixture(SavedConfig config)
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value);
            new ConfigStore(root).Save(config);
            Controller = new Controller(root, sandboxRuntime: new Runtime(), engineLifecycle: Engine);
            Engine.Calls.Clear();
        }
        private static FieldInfo Field(string name) => typeof(Controller).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        public bool Started { get => (bool)Field("started").GetValue(Controller)!; set => Field("started").SetValue(Controller, value); }
        public string EngineError => (string)Field("engineError").GetValue(Controller)!;
        public bool EngineNeeded => (bool)typeof(Controller).GetProperty("EngineNeeded", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Controller)!;
        public void Dispose() { Started = false; Controller.Dispose(); try { Directory.Delete(root, true); } catch (IOException) { } }
    }
    private sealed class Engine : IEngineLifecycle
    {
        public List<string> Calls = [];
        public uint Live; public bool StopFails, running;
        public bool Present => true; public bool DriverPresent => true; public bool Compatible => true; public bool Healthy => running; public uint Error => 0;
        public bool Start(string path) { Calls.Add("start"); running = true; return true; }
        public void Stop() { Calls.Add("close"); running = StopFails; }
        public bool ReplaceCapture(string path) => true;
        public uint LiveFlows => Live;
        public string? ReleaseDriver() { Calls.Add("release"); return "released"; }
    }
    private sealed class Runtime : ISandboxRuntime
    {
        public bool IdentityAvailable => true;
        public void VerifyCompatibility() { }
        public SandboxProcess[] Processes(string box) => [];
        public SandboxProcess? Query(int pid) => null;
        public void ValidateSettings(SandboxInstanceProfile profile) { }
        public void TerminateOwned(SandboxInstanceProfile profile, string ownerSid) { }
        public void Dispose() { }
    }
}
