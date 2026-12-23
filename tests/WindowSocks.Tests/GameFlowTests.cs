using System.Diagnostics;
using System.Security.Principal;
using WindowSocks.Core;
using WindowSocks.Service;
using Xunit;

namespace WindowSocks.Tests;

// The automatic rule from the first launcher to the next game, with real processes and the real routing table.
public sealed class GameFlowTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "xa-game-flow-" + Guid.NewGuid().ToString("N"));
    private readonly ProxyProfile node = new() { Name = "node", Host = "127.0.0.1", Port = 1080 };
    private readonly List<Process> started = [];
    private readonly Dictionary<int, string> orders = [];
    private DateTimeOffset now = DateTimeOffset.UtcNow;
    private Controller? service;
    private string Launcher => Path.Combine(root, "Login.exe");

    private Controller Start(AutoProxyRule? rule = null)
    {
        Directory.CreateDirectory(root); File.Copy(Path.Combine(Environment.SystemDirectory, "wscript.exe"), Launcher);
        // A launcher without a console window (a console brings a helper process of its own); a file tells it what to do.
        File.WriteAllText(Path.Combine(root, "launcher.vbs"), """
            Set files = CreateObject("Scripting.FileSystemObject"): order = WScript.Arguments(0)
            Do
              If files.FileExists(order & ".play") Then files.DeleteFile order & ".play": CreateObject("WScript.Shell").Run "ping.exe -n 90 127.0.0.1", 0, False
              If files.FileExists(order & ".web") Then files.DeleteFile order & ".web": q = Chr(34): CreateObject("WScript.Shell").Run q & files.GetParentFolderName(order) & "\msedgewebview2.exe" & q & " //B //Nologo " & q & WScript.ScriptFullName & q & " " & q & order & "-page" & q, 0, False
              If files.FileExists(order & ".exit") Then WScript.Quit
              WScript.Sleep 20
            Loop
            """);
        File.WriteAllText(Path.Combine(root, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value);
        new ConfigStore(root).Save(new() { Proxies = [node], AutoProxy = rule ?? new() { Enabled = true, Configured = true, Kind = "Process", Match = TargetMatch.ExecutablePath, Pattern = Launcher, PerProxy = 1 } });
        Task<ProbeResult> Passed(ProxyProfile p) => Task.FromResult(new ProbeResult(p.Id, true, true, true, true, "203.0.113.9", "203.0.113.9", 1, "fixture", DateTimeOffset.UtcNow));
        return service = new(root, (p, _, _) => Passed(p), (p, _, _) => Passed(p), (p, _, _, _) => Passed(p), () => now, () => [], new NoSandbox(), new ReadyEngine());
    }
    private Process Open()
    {
        string order = Path.Combine(root, "order" + orders.Count);
        var p = Process.Start(new ProcessStartInfo(Launcher, $"//B //Nologo \"{Path.Combine(root, "launcher.vbs")}\" \"{order}\"") { UseShellExecute = false })!;
        orders[p.Id] = order;
        started.Add(p); return p;
    }
    // The page inside the launcher window, a program of its own that launchers opened later use as well.
    private Task<Process> ShowPage(Process launcher)
    {
        File.Copy(Path.Combine(Environment.SystemDirectory, "wscript.exe"), Path.Combine(root, "msedgewebview2.exe"));
        return Child(launcher, ".web", "msedgewebview2.exe", false);
    }
    private Task<Process> Play(Process launcher, bool launcherExits = false) => Child(launcher, ".play", "ping.exe", launcherExits);
    private async Task<Process> Child(Process launcher, string order, string image, bool launcherExits)
    {
        File.WriteAllText(orders[launcher.Id] + order, "");
        for (int i = 0; i < 200; i++) {
            int pid = ProcessCatalog.Parents().Where(p => p.Value == launcher.Id && ProcessCatalog.ImagePath(p.Key).EndsWith("\\" + image, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).FirstOrDefault();
            if (pid != 0) {
                var game = Process.GetProcessById(pid); started.Add(game);
                if (launcherExits) { File.WriteAllText(orders[launcher.Id] + ".exit", ""); await launcher.WaitForExitAsync(); }
                return game;
            }
            await Task.Delay(20);
        }
        throw new TimeoutException(image + " did not start");
    }
    private async Task<Snapshot> Tick(double seconds = 0)
    {
        now += TimeSpan.FromSeconds(seconds); await service!.Tick(default);
        // The first check of a node finishes just after the tick that asked for it.
        for (int i = 0; i < 50 && (await State()).Probes.Length == 0; i++) await Task.Delay(20);
        await service.Tick(default); return await State();
    }
    private async Task<Snapshot> State() => Json.Read<Snapshot>((await service!.Dispatch(Command.Create("snapshot", new { }), default)).Data);
    private static string Key(Process p) { var id = LdPlayer.Identity(p.Id)!.Value; return $"pid:{id.Pid}:{id.CreatedFileTime}"; }
    // 0 = the computer's own network, 1 = through the node, 2 = blocked.
    private static int Route(Process p) { var id = LdPlayer.Identity(p.Id)!.Value; return NativeEngine.Core_RouteForTest((uint)id.Pid, (ulong)id.CreatedFileTime, 0, out _); }
    private static void Close(Process p) { p.Kill(); p.WaitForExit(); }

    [Fact] public async Task GameWithoutAPlaceStaysBlockedAndConnectsWhenOneIsFree()
    {
        Start(); var first = Open(); var firstGame = await Play(first); await Tick();
        Assert.Equal(1, Route(first)); Assert.Equal(1, Route(firstGame));

        var second = Open(); string key = Key(second);
        Assert.Equal(2, Route(second));   // Blocked from its first packet, before the service has looked at it.
        var state = await Tick();
        Assert.Equal("名額已滿 · 已封鎖", state.Statuses.Single(s => s.TargetKey == key).State); Assert.Equal(2, Route(second));
        // This launcher hands over to the game and exits; the game must not fall back to the real address.
        var secondGame = await Play(second, launcherExits: true); Assert.Equal(2, Route(secondGame));
        state = await Tick(); Assert.Equal(2, Route(secondGame));
        var row = Assert.Single(WindowInventory.List(state), w => w.Target.Key == key);
        Assert.Equal("名額已滿 · 已封鎖", row.State); Assert.Contains(row.Target.Processes, p => p.Pid == secondGame.Id);
        Assert.Single(state.Bindings); Assert.Equal(1, Route(firstGame));

        Close(firstGame); Close(first); await Tick(); state = await Tick(11);
        var binding = Assert.Single(state.Bindings); Assert.Equal(key, binding.TargetKey); Assert.True(binding.Enabled);
        Assert.Contains(binding.Descendants, p => p.Pid == secondGame.Id); Assert.Equal(1, Route(secondGame));
        Close(secondGame); await Tick(); state = await Tick(11);
        Assert.Empty(state.Bindings); Assert.DoesNotContain(WindowInventory.List(state), w => w.Target.Key == key);
    }
    [Fact] public async Task OwnNetworkIsUsedOnlyWhenTheUserChoseIt()
    {
        Start(new() { Enabled = true, Configured = true, Kind = "Process", Match = TargetMatch.ExecutablePath, Pattern = Launcher, PerProxy = 1, OverflowToLocal = true });
        var first = Open(); await Tick(); var second = Open(); var state = await Tick();
        Assert.Equal(1, Route(first)); Assert.Equal(0, Route(second));
        Assert.Equal("名額已滿 · 使用本機網路", state.Statuses.Single(s => s.TargetKey == Key(second)).State);
    }
    [Fact] public async Task LauncherLeftBehindGivesItsPlaceToTheNextGameButStaysProxied()
    {
        Start(); var first = Open(); var game = await Play(first); await Tick(); string key = Key(first);
        async Task<Snapshot> Report() { Assert.True((await service!.Dispatch(Command.Create("reportWindowless", new[] { key }), default)).Ok); return await State(); }
        Assert.False((await Report()).Bindings.Single().Idle);   // A running game is never idle, whatever is reported.
        now += TimeSpan.FromSeconds(40); Close(game); await Tick(); await Tick(6);
        Assert.False((await State()).Bindings.Single().Idle);    // Not without knowing that it shows no window.
        Assert.True((await Report()).Bindings.Single().Idle);
        Assert.Equal(1, ProxyAllocation.For(await State(), node.Id).Remaining);

        var next = Open(); var state = await Tick();
        Assert.Equal(2, state.Bindings.Length); Assert.Equal(1, Route(next)); Assert.Equal(1, Route(first));
        Assert.Equal("登入器待命 · 不佔名額", WindowInventory.List(state).Single(w => w.Target.Key == key).State);
        // An old report is not enough to keep giving the place away.
        Assert.False((await Tick(31)).Bindings.Single(b => b.TargetKey == key).Idle);
    }
    [Fact] public async Task PageSharedWithLaterLaunchersDoesNotKeepThePlaceOfAClosedGame()
    {
        Start(); var first = Open(); var page = await ShowPage(first); await Tick(); string key = Key(first);
        async Task<InstanceBinding> Report() { await service!.Dispatch(Command.Create("reportWindowless", new[] { key }), default); return (await State()).Bindings.Single(b => b.TargetKey == key); }
        Assert.False((await Report()).Idle);   // The launcher was only just opened; its game may still come.
        var game = await Play(first); await Tick(); Assert.False((await Report()).Idle);
        now += TimeSpan.FromSeconds(40); Close(game); await Tick(); await Tick(6);
        var left = await Report(); Assert.True(left.Idle); Assert.Contains(left.Descendants, p => p.Pid == page.Id);
        // The next game gets the place, and the page it shares with the first launcher stays on the node.
        var next = Open(); var state = await Tick();
        Assert.Equal(1, Route(next)); Assert.Equal(1, Route(page)); Assert.Equal(1, Route(first)); Assert.Equal(2, state.Bindings.Length);
        // Playing from the first launcher again makes it a window again.
        await Play(first); await Tick(); Assert.False((await Report()).Idle);
    }
    [Fact] public async Task RuleWithoutAnyNodeBlocksInsteadOfUsingTheRealAddress()
    {
        Start(); await service!.Dispatch(Command.Create("deleteProxy", new ProxyRequest(node.Id)), default);
        var launcher = Open(); now += TimeSpan.FromSeconds(1); await service.Tick(default); await service.Tick(default);
        Assert.Equal(2, Route(launcher)); Assert.Equal("沒有節點 · 已封鎖", (await State()).Statuses.Single().State);
    }
    [Fact] public void IdleNeedsALongRunningGameOrALongWait()
    {
        var at = DateTimeOffset.UtcNow; ProcessIdentity Born(double secondsAgo) => new(10, at.AddSeconds(-secondsAgo).UtcDateTime.ToFileTimeUtc());
        InstanceBinding Group(double age) => new() { AutoManaged = true, Kind = "Process", IncludeChildren = true, Processes = [Born(age)] };
        Assert.False(IdleLaunchers.IsIdle(Group(60), true, null, at)); Assert.True(IdleLaunchers.IsIdle(Group(181), true, null, at));
        Assert.False(IdleLaunchers.IsIdle(Group(600), false, at.AddMinutes(-1), at)); Assert.False(IdleLaunchers.IsIdle(Group(600), true, at.AddSeconds(-2), at));
        Assert.True(IdleLaunchers.IsIdle(Group(60), true, at.AddSeconds(-5), at));
        Assert.False(IdleLaunchers.WasGame([Born(5)], at)); Assert.True(IdleLaunchers.WasGame([Born(5), Born(31)], at));
        var manual = Group(600); manual.AutoManaged = false; Assert.False(IdleLaunchers.IsIdle(manual, true, null, at));
    }
    public void Dispose()
    {
        foreach (var p in started) { try { if (!p.HasExited) p.Kill(); p.WaitForExit(); } catch (InvalidOperationException) { } p.Dispose(); }
        service?.Dispose(); NativeEngine.Core_ReplacePolicy([], 0, "\0\0");
        try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    private sealed class ReadyEngine : IEngineLifecycle
    {
        public bool Present => true; public bool DriverPresent => true; public bool Compatible => true; public bool Healthy { get; private set; } public uint Error => 0;
        public bool Start(string path) => Healthy = true; public void Stop() => Healthy = false; public bool ReplaceCapture(string path) => true;
    }
    private sealed class NoSandbox : ISandboxRuntime
    {
        public bool IdentityAvailable => true; public void VerifyCompatibility() { } public SandboxProcess[] Processes(string box) => []; public SandboxProcess? Query(int pid) => null;
        public void ValidateSettings(SandboxInstanceProfile profile) { } public void TerminateOwned(SandboxInstanceProfile profile, string ownerSid) { } public void Dispose() { }
    }
}
