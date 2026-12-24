using System.Diagnostics;
using System.Reflection;
using System.Security.Principal;
using WindowSocks.Core;
using WindowSocks.Service;
using Xunit;

namespace WindowSocks.Tests;

// Sandbox and browser instances used to compete for the same places, nodes, exits and colours.
public sealed class InstanceSharingTests
{
    private static ProxyProfile Node(int i) => new() { Name = "節點 " + i, Host = "127.0.0.1", Port = 31200 + i };
    private static ProbeResult Probe(Guid id, string exit) => new(id, true, true, true, true, exit, exit, 1, "fixture", DateTimeOffset.UtcNow);
    private static InstanceBinding Use(string key, string kind, Guid node, bool shared = false) => new() { TargetKey = key, Kind = kind, Name = key, ProxyId = node, SharedProxy = shared };
    private static Snapshot State(ProxyProfile[] nodes, params InstanceBinding[] bindings) => new(nodes, bindings, [], [], [], new(true, true, true, true, "0.1.50", "", []));

    [Fact] public void ABrowserMaySitNextToOneSandboxOrTheGlobalProxyAndNothingElse()
    {
        Guid x = Guid.NewGuid();
        void Allowed(InstanceBinding holder, string kind) => new ProxyOwnershipLedger([holder]).Require(x, "new", kind);
        void Refused(InstanceBinding holder, string kind, bool shared = false) => Assert.Throws<InvalidOperationException>(() => new ProxyOwnershipLedger([holder]).Require(x, "new", kind, shared));
        Allowed(Use("s", "Sandbox", x), "Browser"); Allowed(Use("b", "Browser", x), "Sandbox");
        Allowed(Use("global", "Global", x), "Browser"); Allowed(Use("b", "Browser", x), "Global");
        Refused(Use("b", "Browser", x), "Browser"); Refused(Use("s", "Sandbox", x), "Sandbox");
        Refused(Use("p", "Process", x, true), "Browser", true); Refused(Use("b", "Browser", x), "Process", true);
        Refused(Use("global", "Global", x), "Sandbox"); Refused(Use("vm", "VMware", x, true), "Browser");
        Assert.False(new ProxyOwnershipLedger([Use("s", "Sandbox", x), Use("b", "Browser", x)]).Conflicted(x));
        Assert.True(new ProxyOwnershipLedger([Use("s", "Sandbox", x), Use("b", "Browser", x), Use("c", "Browser", x)]).Conflicted(x));
        Assert.True(new ProxyOwnershipLedger([Use("s", "Sandbox", x), Use("t", "Sandbox", x)]).Conflicted(x));
    }
    [Fact] public void TheSameExitStopsTwoGamesOrTwoBrowsersButNotAGameAndABrowser()
    {
        Guid x = Guid.NewGuid(), y = Guid.NewGuid();
        var probes = new Dictionary<Guid, ProbeResult> { [x] = Probe(x, "192.0.2.5"), [y] = Probe(y, "192.0.2.5") };
        bool Repeated(string kind, string other) => new ProxyOwnershipLedger([Use("a", kind, x), Use("b", other, y)]).DuplicateExit(x, probes, "a");
        Assert.True(Repeated("Sandbox", "Sandbox")); Assert.True(Repeated("Browser", "Browser")); Assert.True(Repeated("Process", "Sandbox"));
        Assert.False(Repeated("Sandbox", "Browser")); Assert.False(Repeated("Browser", "Sandbox")); Assert.False(Repeated("Browser", "Global")); Assert.False(Repeated("Process", "Browser"));
        // A browser next to a game on one node is judged for itself, not for the game.
        var shared = new ProxyOwnershipLedger([Use("s", "Sandbox", x), Use("c", "Browser", x), Use("t", "Sandbox", y)]);
        Assert.False(shared.DuplicateExit(x, probes, "c")); Assert.True(shared.DuplicateExit(x, probes, "s")); Assert.Equal("t", shared.ExitTwin(x, probes, "s")!.TargetKey);
    }
    [Fact] public void BrowsersTakeNoPlaceOfTheTenGames()
    {
        var nodes = Enumerable.Range(0, 12).Select(Node).ToArray();
        var browsers = Enumerable.Range(0, 10).Select(i => Use("browser:" + i, "Browser", nodes[i].Id)).ToArray();
        var game = new TargetInstance("pid:1", "遊戲", "Process", @"C:\fixture\game.exe", -1, true, [new(4242, 100)]);
        Assert.Equal(11, AssignmentPlanner.Prepare(browsers, nodes, new([new(game, nodes[10].Id, false)])).Count);
        // Automatic rules still leave the browsers' own nodes alone.
        Assert.Equal(nodes[10].Id, Assert.Single(AutoProxyPlanner.Additions([game], browsers, nodes, 1, [])).ProxyId);
        Assert.Throws<InvalidOperationException>(() => AssignmentPlanner.Prepare(browsers, nodes, new([new(game, nodes[0].Id, true)])));
        var state = State(nodes, browsers) with { AutoProxy = new() { Enabled = true, Kind = "Process", PerProxy = 1 } };
        Assert.Equal(2, ProxyAllocation.TotalRemaining(state, nodes.Select(n => ProxyAllocation.For(state, n.Id))));
    }
    [Fact] public void AssigningAGameIsNotRefusedBecauseASandboxAndABrowserShareANode()
    {
        ProxyProfile[] nodes = [Node(1), Node(2)];
        var game = new TargetInstance("pid:1", "遊戲", "Process", @"C:\fixture\game.exe", -1, true, [new(4242, 100)]);
        Assert.Equal(3, AssignmentPlanner.Prepare([Use("s", "Sandbox", nodes[0].Id), Use("b", "Browser", nodes[0].Id)], nodes, new([new(game, nodes[1].Id, false)])).Count);
    }
    [Fact] public void PickersNameWhoHoldsANodeAndWhoSharesIt()
    {
        ProxyProfile[] nodes = [Node(0), Node(1), Node(2), Node(3), Node(4)];
        var box = SandboxInstances.Create("遊戲 A", @"C:\Game\Launcher.exe", nodes[0].Id); var browser = new BrowserInstanceProfile { Name = "Chrome A", ProxyId = nodes[1].Id };
        var state = State(nodes, Use("pid:1", "Process", nodes[3].Id)) with { SandboxInstances = [box], BrowserInstances = [browser], GlobalProxy = new() { Enabled = true, ProxyId = nodes[2].Id } };
        var holders = NodeUse.Holders(state);
        NodeUse For(int node, string kind, params string[] own) => NodeUse.For(holders, nodes[node].Id, kind, own.ToHashSet());
        Assert.Equal((true, " · 與沙盒「遊戲 A」共用同一個 IP"), (For(0, "Browser").Usable, For(0, "Browser").Note));
        Assert.Equal((false, " · 已被瀏覽器實例「Chrome A」使用"), (For(1, "Browser").Usable, For(1, "Browser").Note));
        Assert.Equal((true, ""), (For(1, "Browser", browser.TargetKey).Usable, For(1, "Browser", browser.TargetKey).Note));
        Assert.Equal((true, " · 與全局代理共用同一個 IP"), (For(2, "Browser").Usable, For(2, "Browser").Note));
        Assert.True(For(1, "Sandbox").Usable); Assert.False(For(0, "Sandbox").Usable); Assert.False(For(2, "Sandbox").Usable);
        Assert.False(For(3, "Browser").Usable); Assert.False(For(3, "Sandbox").Usable); Assert.Equal("", For(4, "Browser").Note);
        var both = state with { BrowserInstances = [browser with { ProxyId = nodes[0].Id }] };
        Assert.Contains("遊戲 A", ProxyAllocation.For(both, nodes[0].Id).Detail); Assert.Contains("Chrome A", ProxyAllocation.For(both, nodes[0].Id).Detail);
    }
    [Fact] public void AClosedBrowserReadsTheSameInTheWindowListAsInItsOwnWindow()
    {
        var node = Node(1); var browser = new BrowserInstanceProfile { Name = "Chrome A", ProxyId = node.Id };
        var target = new TargetInstance(browser.TargetKey, browser.Name, "Browser", @"C:\x\chrome.exe", -1, false, []);
        var state = State([node], Use(browser.TargetKey, "Browser", node.Id)) with { Targets = [target], Statuses = [new(browser.TargetKey, "等待實例", "", 0, 0)], BrowserInstances = [browser], BrowserStatuses = [new(browser.Id, false, false, true, "120", "未啟動", "")] };
        Assert.Equal("未啟動", Assert.Single(WindowInventory.List(state)).State);
        var running = state with { Targets = [target with { Running = true }], Statuses = [new(browser.TargetKey, "代理執行中 · UDP 異常", "", 0, 0)] };
        Assert.Equal("代理執行中 · UDP 異常", Assert.Single(WindowInventory.List(running)).State);
    }
    [Fact] public void SandboxAndBrowserColoursDoNotRepeatWhileThereAreFreeOnes()
    {
        var boxes = Enumerable.Range(0, 3).Select(i => SandboxInstances.Create("遊戲 " + (char)('A' + i), @"C:\Game\Launcher.exe", Guid.NewGuid()) with { ColorIndex = i }).ToArray();
        var browsers = Enumerable.Range(0, 4).Select(i => new BrowserInstanceProfile { Name = "Chrome " + (char)('A' + i), ColorIndex = i }).ToArray();
        var colors = InstanceColors.Separate(boxes, browsers);
        Assert.Equal(7, colors.Values.Distinct().Count());
        Assert.All(boxes, b => Assert.Equal(b.ColorIndex, colors[b.Id])); // Sandboxie's own border keeps matching
        Assert.Equal(3, colors[browsers[3].Id]);                             // was unique already
        // More instances than colours: nothing is shuffled for no gain.
        var many = Enumerable.Range(0, 10).Select(i => browsers[0] with { Id = Guid.NewGuid(), Name = "B" + i, ColorIndex = i }).ToArray();
        Assert.All(many, b => Assert.Equal(b.ColorIndex, InstanceColors.Separate(boxes, many)[b.Id]));
        Assert.Equal(4, InstanceColors.Next([0, 1, 2, 3, 5, 6, 7, 8, 9, 0, 1]));
        Assert.Equal(2, InstanceColors.Next(Enumerable.Range(0, 10).Concat([0, 1])));
        var added = SandboxPreparation.ResumeNetwork(@"C:\Other\Launcher.exe", [new SandboxNetworkChoice(Guid.NewGuid())], [], Path.Combine(Path.GetTempPath(), "xa-color-" + Guid.NewGuid()), boxes, browsers);
        Assert.Equal(4, added[0].ColorIndex);
    }

    private static object Private(Controller service, string field) => typeof(Controller).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
    private static async Task<Reply> Send(Controller service, string action, object data) => await service.Dispatch(Command.Create(action, data), default);
    private static async Task<Snapshot> Fresh(Controller service) { await Send(service, "getLdPath", new { }); return Json.Read<Snapshot>((await Send(service, "snapshot", new { })).Data); }
    private static int Route(Process p) { var id = LdPlayer.Identity(p.Id)!.Value; return NativeEngine.Core_RoutePacketForTest((uint)p.Id, (ulong)id.CreatedFileTime, 0, 50000, out _); }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task ASandboxStartsWhileABrowserUsesTheSameNodeOrTheSameExit(bool sameNode)
    {
        string root = Path.Combine(Path.GetTempPath(), "xa-sharing-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        string sid = WindowsIdentity.GetCurrent().User!.Value; File.WriteAllText(Path.Combine(root, "owner.sid"), sid);
        ProxyProfile[] nodes = [Node(1), Node(2), Node(3)];
        var box = SandboxInstances.Create("遊戲 A", @"C:\Synthetic\Launcher.exe", nodes[0].Id) with { ColorIndex = 0 };
        string folder = Path.Combine(root, box.Id.ToString("N"));
        box = box with { WorkingDirectory = Path.Combine(folder, "Game"), FileRoot = Path.Combine(folder, "Box"), LauncherPath = Path.Combine(folder, "Game", "Launcher.exe") };
        Directory.CreateDirectory(box.WorkingDirectory); File.WriteAllText(box.LauncherPath, "synthetic; never executed");
        new ConfigStore(root).Save(new() { Proxies = [.. nodes], SandboxInstances = [box] });
        Controller? service = null;
        try {
            // Nodes 1 and 2 leave from one address, node 3 from another.
            service = new(root, measureProxy: (p, _, _) => Task.FromResult(Probe(p.Id, p.Id == nodes[2].Id ? "198.51.100.3" : "198.51.100.1")), sandboxRuntime: new Runtime(),
                engineLifecycle: new Engine(), sandboxFirewall: new Firewall(), discoverSandboxImages: p => p.Select(x => x.LauncherPath).ToArray(),
                openIpPage: (line, _) => Task.FromResult(line.Id == nodes[0].Id));
            service.UseBrowserEnvironment(() => [], () => Path.Combine(root, "Local"));
            await (Task)Private(service, "sandboxInitialization");
            var saved = await Send(service, "saveBrowser", new BrowserSaveRequest(null, "Chrome A", "Chrome", sameNode ? nodes[0].Id : nodes[1].Id));
            Assert.True(saved.Ok, saved.Error);
            Assert.NotEqual(0, Json.Read<BrowserInstanceProfile>(saved.Data).ColorIndex); // red is the sandbox's
            foreach (var node in nodes) Assert.True((await Send(service, "probe", new ProxyRequest(node.Id))).Ok);
            var armed = await Send(service, "armSandbox", new SandboxRequest(box.Id));
            Assert.True(armed.Ok, armed.Error);

            // A second browser on the node is refused by name; saving the sandbox again is not.
            var second = await Send(service, "saveBrowser", new BrowserSaveRequest(null, "Chrome B", "Chrome", sameNode ? nodes[0].Id : nodes[1].Id));
            Assert.False(second.Ok); Assert.Contains("Chrome A", second.Error);
            // The browser's node may also become the global one; a sandbox's may not.
            Assert.Equal(sameNode, Json.Read<bool>((await Send(service, "checkIpPage", new ProxyRequest(sameNode ? nodes[0].Id : nodes[1].Id))).Data));
            Assert.False((await Send(service, "setGlobalProxy", new GlobalProxySettings { Enabled = true, ProxyId = nodes[0].Id })).Ok);
        } finally { service?.Dispose(); NativeEngine.Core_ReplacePolicy([], 0, "\0\0"); Directory.Delete(root, true); }
    }
    [Fact] public async Task TheOriginalGameFollowsTheGlobalProxyAndIsHeldWithoutIt()
    {
        string root = Path.Combine(Path.GetTempPath(), "xa-original-" + Guid.NewGuid()), source = Path.Combine(root, "Original"); Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(root, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value);
        string exe = Path.Combine(source, "Launcher.exe"); File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe);
        var node = Node(1); var box = SandboxInstances.Create("遊戲 A", exe, Guid.Empty) with { UseLocalNetwork = true };
        new ConfigStore(root).Save(new() { Proxies = [node], SandboxInstances = [box] });
        Controller? service = null; Process? game = null;
        try {
            service = new(root, measureProxy: (p, _, _) => Task.FromResult(Probe(p.Id, "198.51.100.1")), sandboxRuntime: new Runtime(), engineLifecycle: new Engine());
            game = Process.Start(new ProcessStartInfo(exe, "-n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
            void Apply() => typeof(Controller).GetMethod("ApplyRules", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, []);
            Apply(); Assert.Equal(2, Route(game)); // held: never from the computer's own address
            var on = await Send(service, "setGlobalProxy", new GlobalProxySettings { Enabled = true, ProxyId = node.Id });
            Assert.True(on.Ok, on.Error); Assert.Equal(1, Route(game));
            Assert.True((await Send(service, "setGlobalProxy", new GlobalProxySettings())).Ok); Assert.Equal(2, Route(game));
        } finally { if (game is { HasExited: false }) game.Kill(); game?.WaitForExit(); game?.Dispose(); service?.Dispose(); NativeEngine.Core_ReplacePolicy([], 0, "\0\0"); Directory.Delete(root, true); }
    }
    [Fact] public async Task ColoursFromOlderVersionsAreSeparatedOnceAndSaved()
    {
        string root = Path.Combine(Path.GetTempPath(), "xa-colors-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value);
        var node = Node(1); var box = SandboxInstances.Create("遊戲 A", @"C:\Synthetic\Launcher.exe", node.Id) with { ColorIndex = 0 };
        new ConfigStore(root).Save(new() { Proxies = [node, Node(2)], SandboxInstances = [box], BrowserInstances = [new() { Name = "Chrome A", ProxyId = node.Id, ColorIndex = 0, MirrorDirectory = @"C:\x\Application" }] });
        try {
            using (var service = new Controller(root, sandboxRuntime: new Runtime(), engineLifecycle: new Engine())) {
                service.UseBrowserEnvironment(() => [], () => Path.Combine(root, "Local"));
                var state = await Fresh(service);
                Assert.Equal((0, 1), (state.SandboxInstances.Single().ColorIndex, state.BrowserInstances.Single().ColorIndex));
            }
            Assert.Equal(1, new ConfigStore(root).Load().BrowserInstances.Single().ColorIndex);
        } finally { NativeEngine.Core_ReplacePolicy([], 0, "\0\0"); Directory.Delete(root, true); }
    }
    [Fact] public async Task AnIpPageThatDoesNotAnswerThroughTheNodeCountsAsClosed()
    {
        await using var fixture = new SocksFixture(closeAfterConnect: true);
        Assert.False(await ProxyProbe.PageOpensAsync(fixture.Profile, StartPages.IpPage, TimeSpan.FromSeconds(3)));
    }

    private sealed class Runtime : ISandboxRuntime
    {
        public bool IdentityAvailable => true;
        public void VerifyCompatibility() { }
        public void ValidateSettings(SandboxInstanceProfile p) => SandboxInstances.Validate(p);
        public SandboxProcess[] Processes(string box) => [];
        public SandboxProcess? Query(int pid) => null;
        public void TerminateOwned(SandboxInstanceProfile p, string owner) { }
        public void Dispose() { }
    }
    private sealed class Engine : IEngineLifecycle
    {
        public bool Present => true; public bool DriverPresent => true; public bool Compatible => true; public bool Healthy => true;
        public uint Error => 0; public bool Start(string path) => true; public bool ReplaceCapture(string path) => true; public void Stop() { }
    }
    private sealed class Firewall : ISandboxFirewall
    {
        public void ReplaceImages(string[] images) { }
        public void WithdrawPermit() { }
        public void AllowWhileHealthy() { }
        public SandboxFirewallStatus Inspect() => new(0, 0, ""); public void Clear() { } public void Dispose() { }
    }
}
