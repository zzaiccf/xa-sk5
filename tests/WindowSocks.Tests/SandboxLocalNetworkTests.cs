using System.Text.Json;
using WindowSocks.Core;
using Xunit;

namespace WindowSocks.Tests;

public sealed class SandboxLocalNetworkTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "xa-local-tests-" + Guid.NewGuid());
    private static SandboxInstanceProfile Local(string name = "A") => SandboxInstances.Create(name, @"C:\Synthetic\Launcher.exe", Guid.Empty) with { UseLocalNetwork = true };
    [Fact] public void ExplicitLocalNeedsNoProxyAndMultipleLocalsDoNotConflict()
    {
        SandboxPreparation.ValidateBatch([Local(), Local("B"), SandboxInstances.Create("C", @"C:\Synthetic\Launcher.exe", Guid.NewGuid())]);
    }
    [Fact] public void MissingProxyNeverImplicitlyMeansLocalAndLegacyProfilesRemainProxied()
    {
        var missing = Local() with { UseLocalNetwork = false };
        Assert.Throws<InvalidOperationException>(() => SandboxInstances.Validate(missing));
        var legacy = JsonSerializer.Deserialize<SandboxInstanceProfile>("{\"proxyId\":\"11111111-1111-1111-1111-111111111111\"}", Json.Options)!;
        Assert.False(legacy.UseLocalNetwork);
        Assert.Throws<InvalidOperationException>(() => SandboxInstances.Validate(Local() with { ProxyId = Guid.NewGuid() }));
    }
    [Fact] public void ResumeMixedModesRetainsIdentitiesAndReleasesLocalProxyReservation()
    {
        var a = SandboxInstances.Create("A", @"C:\Synthetic\Launcher.exe", Guid.NewGuid());
        var b = SandboxInstances.Create("B", a.SourceLauncherPath, Guid.NewGuid());
        var profiles = SandboxPreparation.ResumeNetwork(a.SourceLauncherPath, [new SandboxNetworkChoice(Guid.Empty, true), new(b.ProxyId)], [b, a], root);
        Assert.Equal(a.Id, profiles[0].Id); Assert.True(profiles[0].UseLocalNetwork); Assert.Equal(Guid.Empty, profiles[0].ProxyId);
        Assert.Equal(b.Id, profiles[1].Id); Assert.False(profiles[1].UseLocalNetwork); Assert.Equal(b.ProxyId, profiles[1].ProxyId);
        var config = new SavedConfig { SandboxInstances = profiles.ToList() };
        Assert.DoesNotContain(ProxyOwnershipLedger.From(config).Entries, p => p.TargetKey == a.TargetKey);
        var restored = SandboxPreparation.ResumeNetwork(a.SourceLauncherPath, [new SandboxNetworkChoice(a.ProxyId), new(b.ProxyId)], profiles, root);
        Assert.False(restored[0].UseLocalNetwork); Assert.Equal(a.Id, restored[0].Id); Assert.Equal(a.ProxyId, restored[0].ProxyId);
    }
    // Without its own node a sandbox follows the global proxy (3); with the global proxy off that is the local network.
    [Fact] public void NoNodeRuleFollowsTheGlobalProxyAndRetainsBirthAndSandboxGuardFlags()
    {
        var rule = SandboxNetworkRules.Build(Local(), new(123, 456), 0, true, false, false);
        Assert.Equal(3u, rule.Blocked); Assert.Equal(0u, rule.Proxy); Assert.Equal(13u, rule.Reserved);
        Assert.Equal(123u, rule.Pid); Assert.Equal(456ul, rule.Created);
        Assert.Equal(1u, SandboxNetworkRules.Build(Local(), new(123, 456), 0, false, false, false).Blocked);
        Assert.Equal(1u, SandboxNetworkRules.Build(Local(), new(123, 456), 0, true, true, false).Blocked);
    }
    [Fact] public void NoNodeSandboxUsesTheGlobalProxyOnlyWhileItIsOn()
    {
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe")) { Arguments = "-n 30 127.0.0.1", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try {
            var id = LdPlayer.Identity(child.Id)!.Value;
            var rule = SandboxNetworkRules.Build(Local(), id, 0, true, false, false);
            Assert.Equal(1, NativeEngine.Core_SetProxy(311, "127.0.0.1", 1080, "", ""));
            Assert.Equal(1, NativeEngine.Core_ReplacePolicyEx([rule], 1, "\0\0", 0, 0, 1));
            Assert.Equal(0, NativeEngine.Core_RouteForTest((uint)id.Pid, (ulong)id.CreatedFileTime, 0, out _)); // global off: local network
            Assert.Equal(1, NativeEngine.Core_ReplacePolicyEx([rule], 1, "\0\0", 311, 1, 1));
            Assert.Equal(1, NativeEngine.Core_RouteForTest((uint)id.Pid, (ulong)id.CreatedFileTime, 0, out uint proxy)); Assert.Equal(311u, proxy); // global on: its node
            Assert.Equal(1, NativeEngine.Core_ReplacePolicyEx([rule], 1, "\0\0", 311, 2, 1));
            Assert.Equal(2, NativeEngine.Core_RouteForTest((uint)id.Pid, (ulong)id.CreatedFileTime, 0, out _)); // global node unhealthy: blocked, never direct
        } finally { NativeEngine.Core_ReplacePolicyEx([], 0, "\0\0", 0, 0, 1); if (!child.HasExited) child.Kill(); child.WaitForExit(); }
    }
    [Fact] public void TheWindowListNamesTheGlobalNodeOnlyWhileTheSandboxFollowsIt()
    {
        var node = new ProxyProfile { Name = "全局", Host = "192.0.2.10", Port = 1080 }; var profile = Local();
        var state = new Snapshot([node], [], [new(profile.TargetKey, "A", "Sandbox", profile.LauncherPath, -1, true, [])], [], [], new(true, true, true, true, "", "", [])) { SandboxInstances = [profile], GlobalProxy = new() { Enabled = true, ProxyId = node.Id } };
        var row = Assert.Single(WindowInventory.List(state));
        Assert.False(row.UseLocalNetwork); Assert.Equal(node.Id, row.ProxyId); Assert.Equal("沙盒跟隨全局代理", row.Rule);
        row = Assert.Single(WindowInventory.List(state with { GlobalProxy = new() { ProxyId = node.Id } }));
        Assert.True(row.UseLocalNetwork); Assert.Equal(Guid.Empty, row.ProxyId); Assert.Equal("沙盒本地網路", row.Rule);
    }
    [Fact] public void ProxyFailureNeverFallsBackToLocal()
    {
        var proxy = Local() with { UseLocalNetwork = false, ProxyId = Guid.NewGuid() };
        Assert.Equal(1u, SandboxNetworkRules.Build(proxy, new(123, 456), 7, true, false, false).Blocked);
        Assert.Equal(0u, SandboxNetworkRules.Build(proxy, new(123, 456), 7, true, false, true).Blocked);
    }
    [Fact] public void LocalLauncherAcknowledgementIsNotLabeledAsProxy()
    {
        var profile = Local(); var status = new SandboxInstanceStatus(profile.Id, "本地網路執行中", "", []) { LauncherStarted = true };
        Assert.True(SandboxLauncherState.IsStarted(status, profile, _ => "", _ => null));
        Assert.False(SandboxLauncherState.IsStarted(status with { State = "已暫停 · 已封鎖" }, profile, _ => "", _ => null));
        var snapshot = new Snapshot([], [], [], [], [], new(false, false, false, false, "fixture", "", [])) { SandboxInstances = [profile] };
        var row = Assert.Single(ProxyRules.List(snapshot)); Assert.Contains("跟隨全局代理", row.Allocation); Assert.DoesNotContain("專用 IP", row.Capacity);
        Assert.True(SandboxLauncherState.IsStarted(status with { State = SandboxLauncherState.FollowGlobalRunning }, profile, _ => "", _ => null));
        Assert.False(SandboxLauncherState.IsStarted(status with { State = "代理執行中" }, profile, _ => "", _ => null));
    }
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
