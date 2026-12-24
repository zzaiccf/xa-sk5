using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json.Nodes;
using WindowSocks.Core;
using WindowSocks.Service;
using Xunit;

namespace WindowSocks.Tests;

public sealed class BrowserInstanceTests
{
    private const string Version = "120.0.6099.1";
    private static string Temp(string name)
    {
        string path = Path.Combine(Path.GetTempPath(), "WindowSocksTests", name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path); return path;
    }
    // A fake Chrome installation: the executable, the version it runs and a leftover update folder.
    private static string FakeChrome(string root, string? executable = null)
    {
        string app = Path.Combine(root, "Google", "Chrome", "Application");
        Directory.CreateDirectory(Path.Combine(app, Version, "Locales"));
        Directory.CreateDirectory(Path.Combine(app, "119.0.6045.9"));
        if (executable is null) File.WriteAllText(Path.Combine(app, "chrome.exe"), "exe"); else File.Copy(executable, Path.Combine(app, "chrome.exe"));
        File.WriteAllText(Path.Combine(app, "chrome_proxy.exe"), "proxy");
        File.WriteAllText(Path.Combine(app, Version, "chrome.dll"), "dll");
        File.WriteAllText(Path.Combine(app, Version, "Locales", "zh-TW.pak"), "pak");
        File.WriteAllText(Path.Combine(app, "119.0.6045.9", "chrome.dll"), "old");
        return app;
    }

    [Fact]
    public void VersionFolderFallsBackToTheNewestFolderThatContainsTheBrowserLibrary()
    {
        string root = Temp("browser-version");
        try {
            string app = FakeChrome(root);
            Directory.CreateDirectory(Path.Combine(app, "121.0.0.0")); // no chrome.dll: not a usable version
            Assert.Equal(Version, BrowserCatalog.CurrentVersion(app, "Chrome"));
            Assert.Equal("", BrowserCatalog.CurrentVersion(Path.Combine(root, "missing"), "Chrome"));
        } finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void MirrorLinksTheRunningVersionOnlyAndCleanupNeverTouchesTheLiveFolder()
    {
        string root = Temp("browser-mirror");
        try {
            string app = FakeChrome(Path.Combine(root, "source"));
            string mirrorRoot = Path.Combine(root, "Browsers"), mirror = Path.Combine(mirrorRoot, "a", "Application");
            var (linked, copied) = BrowserMirror.Build("Chrome", app, Version, mirror, mirrorRoot);
            Assert.Equal(4, linked + copied);
            Assert.True(File.Exists(Path.Combine(mirror, "chrome.exe")));
            Assert.True(File.Exists(Path.Combine(mirror, Version, "Locales", "zh-TW.pak")));
            Assert.False(Directory.Exists(Path.Combine(mirror, "119.0.6045.9")));
            Assert.True(BrowserMirror.IsCurrent(mirror, "Chrome", Version));
            Assert.False(BrowserMirror.IsCurrent(mirror, "Chrome", "121.0.0.0"));
            Assert.Equal(new[] { Path.Combine(mirror, "chrome.exe"), Path.Combine(mirror, "chrome_proxy.exe") }.Order(StringComparer.OrdinalIgnoreCase), BrowserInstances.Images(mirror));
            Directory.CreateDirectory(mirror + ".building-dead"); Directory.CreateDirectory(mirror + ".old-dead");
            BrowserMirror.CleanLeftovers(mirror);
            Assert.True(BrowserMirror.IsCurrent(mirror, "Chrome", Version)); // "Application.*" also matches "Application": must not delete it
            Assert.False(Directory.Exists(mirror + ".building-dead")); Assert.False(Directory.Exists(mirror + ".old-dead"));
            BrowserMirror.Build("Chrome", app, Version, mirror, mirrorRoot);
            Assert.True(BrowserMirror.IsCurrent(mirror, "Chrome", Version));
            Assert.Throws<InvalidOperationException>(() => BrowserMirror.Build("Chrome", app, Version, Path.Combine(root, "elsewhere"), mirrorRoot));
            string profile = Path.Combine(mirrorRoot, "a", "Profile"); Directory.CreateDirectory(profile);
            BrowserMirror.DeleteInstance(mirror, mirrorRoot, deleteData: false);
            Assert.False(Directory.Exists(mirror)); Assert.True(Directory.Exists(profile));
            BrowserMirror.DeleteInstance(mirror, mirrorRoot, deleteData: true);
            Assert.False(Directory.Exists(Path.GetDirectoryName(mirror)));
        } finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void RootsAreMembersWhoseParentIsNotPartOfTheSameInstance()
    {
        string mirror = @"C:\Users\u\AppData\Local\WindowSocks\Browsers\a\Application";
        string exe = Path.Combine(mirror, "chrome.exe");
        BrowserProcessInfo[] processes = [
            new(new(10, 100), 4, exe),                         // browser started by explorer: root
            new(new(11, 110), 10, exe),                        // renderer
            new(new(12, 120), 11, Path.Combine(mirror, "120.0.0.1", "notification_helper.exe")),
            new(new(20, 200), 4, @"C:\Program Files\Google\Chrome\Application\chrome.exe"), // the user's own Chrome
            new(new(30, 50), 10, exe),                         // created before PID 10 existed: reused parent PID, so a root
        ];
        Assert.Equal(new ProcessIdentity[] { new(10, 100), new(30, 50) }, BrowserInstances.Roots(processes, mirror));
        Assert.Equal(4, BrowserInstances.Members(processes, mirror).Length);
        Assert.Empty(BrowserInstances.Roots(processes, mirror + "-sibling"));
    }

    [Fact]
    public void ProfilesAreConfinedToTheOwnersBrowsersFolderAndNamesStayPrintable()
    {
        string local = @"C:\Users\u\AppData\Local";
        var profile = new BrowserInstanceProfile { Name = "Chrome A", ProxyId = Guid.NewGuid() };
        profile = profile with { MirrorDirectory = BrowserInstances.MirrorFor(local, profile.Id) };
        BrowserInstances.Validate(profile, local);
        Assert.StartsWith(Path.Combine(local, "WindowSocks", "Browsers"), profile.MirrorDirectory);
        Assert.Throws<InvalidOperationException>(() => BrowserInstances.Validate(profile with { MirrorDirectory = @"C:\Program Files\Google\Chrome\Application" }, local));
        Assert.Throws<InvalidOperationException>(() => BrowserInstances.Validate(profile, @"C:\Users\other\AppData\Local"));
        Assert.Throws<InvalidOperationException>(() => BrowserInstances.Validate(profile with { Name = "A\nB" }, local));
        Assert.Throws<InvalidOperationException>(() => BrowserInstances.Validate(profile with { Browser = "Firefox" }, local));
        Assert.Equal("Chrome C", BrowserInstances.NextName("Chrome", ["Chrome A", "chrome b"]));
        Assert.Contains("--user-data-dir=", BrowserInstances.LaunchArguments(profile.Id));
        var roundTrip = System.Text.Json.JsonSerializer.Deserialize<BrowserInstanceProfile>(System.Text.Json.JsonSerializer.Serialize(profile, Json.Options), Json.Options)!;
        Assert.Equal(profile, roundTrip);
    }

    [Fact]
    public void JunctionedProfilesAreRecognisedByTheirResolvedPath()
    {
        string root = Temp("browser-junction");
        try {
            string real = Path.Combine(root, "real"), link = Path.Combine(root, "link");
            Directory.CreateDirectory(Path.Combine(real, "Browsers", "a", "Application"));
            using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{real}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!) mklink.WaitForExit();
            Assert.True(Directory.Exists(link));
            string mirror = Path.Combine(link, "Browsers", "a", "Application");
            string finalMirror = BrowserInstances.FinalDirectory(mirror)!;
            Assert.Equal(Path.Combine(real, "Browsers", "a", "Application"), finalMirror, ignoreCase: true);
            BrowserProcessInfo[] seen = [new(new(10, 100), 4, Path.Combine(finalMirror, "chrome.exe"))];
            Assert.Empty(BrowserInstances.Roots(seen, mirror));                                   // lexical path alone misses it
            Assert.Single(BrowserInstances.Roots(BrowserInstances.UnderMirror(seen, mirror, finalMirror), mirror));
            Assert.Null(BrowserInstances.FinalDirectory(Path.Combine(root, "missing")));
            Directory.Delete(link); // removes the junction only
        } finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void NewInstancesDefaultToSecureDnsWithoutOverridingAnExistingChoice()
    {
        string root = Temp("browser-dns");
        try {
            string fresh = Path.Combine(root, "fresh");
            Assert.True(BrowserInstances.EnsureSecureDns(fresh));
            var state = JsonNode.Parse(File.ReadAllText(Path.Combine(fresh, "Local State")))!;
            Assert.Equal("secure", (string?)state["dns_over_https"]!["mode"]);
            Assert.Equal(BrowserInstances.SecureDnsTemplate, (string?)state["dns_over_https"]!["templates"]);
            string chosen = Path.Combine(root, "chosen"); Directory.CreateDirectory(chosen);
            File.WriteAllText(Path.Combine(chosen, "Local State"), "{\"dns_over_https\":{\"mode\":\"off\"},\"browser\":{\"x\":1}}");
            Assert.False(BrowserInstances.EnsureSecureDns(chosen));
            Assert.Contains("\"off\"", File.ReadAllText(Path.Combine(chosen, "Local State")));
            string other = Path.Combine(root, "other"); Directory.CreateDirectory(other);
            File.WriteAllText(Path.Combine(other, "Local State"), "{\"browser\":{\"x\":1}}");
            Assert.True(BrowserInstances.EnsureSecureDns(other));
            var merged = JsonNode.Parse(File.ReadAllText(Path.Combine(other, "Local State")))!;
            Assert.Equal(1, (int)merged["browser"]!["x"]!); Assert.Equal("secure", (string?)merged["dns_over_https"]!["mode"]);
            string broken = Path.Combine(root, "broken"); Directory.CreateDirectory(broken);
            File.WriteAllText(Path.Combine(broken, "Local State"), "{ not json");
            Assert.False(BrowserInstances.EnsureSecureDns(broken));
            Assert.Equal("{ not json", File.ReadAllText(Path.Combine(broken, "Local State")));
        } finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void BrowserInstancesAppearAsRulesAndReserveTheirNode()
    {
        var node = new ProxyProfile { Name = "東京", Host = "192.0.2.10", Port = 1080 };
        var profile = new BrowserInstanceProfile { Name = "Chrome A", ProxyId = node.Id, MirrorDirectory = @"C:\x\Application" };
        var state = new Snapshot([node], [], [], [], [], new(true, true, true, true, "0.1.40", "", [])) {
            BrowserInstances = [profile], BrowserStatuses = [new(profile.Id, true, false, true, "120", "代理執行中", "")] };
        var row = Assert.Single(ProxyRules.List(state));
        Assert.Equal((profile.TargetKey, "瀏覽器多開", "出口未驗證（東京）", "代理執行中"), (row.Key, row.Type, row.Capacity, row.State));
        var probed = state with { Probes = [new ProbeResult(node.Id, true, true, true, true, "198.51.100.7", "198.51.100.7", 5, "ok", DateTimeOffset.UtcNow)] };
        Assert.Equal("198.51.100.7（東京）", Assert.Single(ProxyRules.List(probed)).Capacity);
        Assert.Throws<InvalidOperationException>(() => ProxyPoolUsage.RequireUnused(new SavedConfig { Proxies = [node], BrowserInstances = [profile] }));
    }

    private sealed class RecordingFirewall : ISandboxFirewall
    {
        public string[] Identity = [], Independent = [];
        public void ReplaceImages(string[] images) { Identity = images; Independent = []; }
        public void ReplaceImages(string[] identityImages, string[] independentImages) { Identity = identityImages; Independent = independentImages; }
        public void AllowIndependentOnly() { }
        public void WithdrawPermit() { }
        public void AllowWhileHealthy() { }
        public SandboxFirewallStatus Inspect() => new(0, 0, "");
        public void Clear() { }
        public void Dispose() { }
    }
    private static ProbeResult Ready(Guid id) => new(id, true, true, true, true, "198.51.100.20", "198.51.100.20", 5, "ok", DateTimeOffset.UtcNow);
    private static async Task Until(Func<Task<bool>> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!await condition()) await Task.Delay(50, deadline.Token);
    }
    private static async Task<Snapshot> Fresh(Controller service)
    {
        Assert.True((await service.Dispatch(Command.Create("getLdPath", new { }), default)).Ok);
        return Json.Read<Snapshot>((await service.Dispatch(Command.Create("snapshot", new { }), default)).Data);
    }
    private static Process Start(string exe) => Process.Start(new ProcessStartInfo(exe, "-n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
    private static int Route(Process p, int ipv6 = 0) { var id = LdPlayer.Identity(p.Id)!.Value; return NativeEngine.Core_RoutePacketForTest((uint)p.Id, (ulong)id.CreatedFileTime, ipv6, 50000, out _); }

    [Fact]
    public async Task InstanceFolderIsGuardedUntilItsBrowserIsBoundThenRoutesThroughItsOwnNode()
    {
        string directory = Temp("browser-service"), local = Path.Combine(directory, "Local");
        File.WriteAllText(Path.Combine(directory, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value);
        var a = new ProxyProfile { Name = "A", Host = "127.0.0.1", Port = 31080 };
        new ConfigStore(directory).Save(new SavedConfig { Proxies = [a, new() { Name = "B", Host = "127.0.0.1", Port = 31081 }] });
        string app = FakeChrome(Path.Combine(directory, "install"), Path.Combine(Environment.SystemDirectory, "ping.exe"));
        var firewall = new RecordingFirewall();
        Process? browser = null, stray = null;
        try {
            using var service = new Controller(directory, measureProxy: (p, _, _) => Task.FromResult(Ready(p.Id)), sandboxFirewall: firewall);
            service.UseBrowserEnvironment(BrowserProcesses.Scan, () => local);

            var saved = await service.Dispatch(Command.Create("saveBrowser", new BrowserSaveRequest(null, "Chrome A", "Chrome", a.Id)), default);
            Assert.True(saved.Ok, saved.Error);
            var profile = Json.Read<BrowserInstanceProfile>(saved.Data);
            Assert.Equal(BrowserInstances.MirrorFor(local, profile.Id), profile.MirrorDirectory); // derived by the service, not sent by the desktop
            var duplicate = await service.Dispatch(Command.Create("saveBrowser", new BrowserSaveRequest(null, "Chrome B", "Chrome", a.Id)), default);
            Assert.False(duplicate.Ok); Assert.Contains("Chrome A", duplicate.Error);

            // The desktop builds the folder as the user, then reports it.
            string root = BrowserInstances.MirrorRoot(local);
            var notBuilt = await service.Dispatch(Command.Create("browserMirrorReady", new BrowserMirrorReport(profile.Id, Version, app)), default);
            Assert.False(notBuilt.Ok);
            BrowserMirror.Build("Chrome", app, Version, profile.MirrorDirectory, root);
            var ready = await service.Dispatch(Command.Create("browserMirrorReady", new BrowserMirrorReport(profile.Id, Version, app)), default);
            Assert.True(ready.Ok, ready.Error);
            var state = await Fresh(service);
            Assert.True(state.BrowserStatuses.Single().MirrorReady);
            Assert.Contains(profile.ExecutablePath, firewall.Independent, StringComparer.OrdinalIgnoreCase);
            Assert.Empty(firewall.Identity);

            // Started from the instance folder but not yet bound: blocked, never direct.
            browser = Start(profile.ExecutablePath);
            Assert.Equal(2, Route(browser));
            // A copy elsewhere under the Browsers folder (build leftover, removed folder) is never bound.
            string strayDir = Path.Combine(root, "leftover"); Directory.CreateDirectory(strayDir);
            File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), Path.Combine(strayDir, "chrome.exe"));
            stray = Start(Path.Combine(strayDir, "chrome.exe"));

            Assert.True((await service.Dispatch(Command.Create("refreshBrowsers", new { }), default)).Ok);
            await service.Tick(default);
            await Until(async () => (await Fresh(service)).ProxyHealthStatuses.Any(h => h.Routing));
            Assert.True((await service.Dispatch(Command.Create("refreshBrowsers", new { }), default)).Ok);
            state = await Fresh(service);
            var binding = state.Bindings.Single(x => x.TargetKey == profile.TargetKey);
            Assert.Equal(("Browser", true), (binding.Kind, binding.IncludeChildren));
            Assert.Equal(new[] { LdPlayer.Identity(browser.Id)!.Value }, binding.Processes);
            Assert.Equal(1, Route(browser));
            Assert.Equal(2, Route(browser, ipv6: 1)); // IPv6 stays blocked
            Assert.Equal(2, Route(stray));
            Assert.True(state.BrowserStatuses.Single().Running);

            // Other windows may not take or release the instance's binding.
            Assert.False((await service.Dispatch(Command.Create("unbind", new TargetRequest(profile.TargetKey)), default)).Ok);
            Assert.False((await service.Dispatch(Command.Create("deleteProxy", new ProxyRequest(a.Id)), default)).Ok);

            var refused = await service.Dispatch(Command.Create("removeBrowser", new BrowserRequest(profile.Id)), default);
            Assert.False(refused.Ok); Assert.Contains("仍在執行", refused.Error);
            browser.Kill(); browser.WaitForExit(); browser.Dispose(); browser = null;
            stray.Kill(); stray.WaitForExit(); stray.Dispose(); stray = null;
            var filesLeft = await service.Dispatch(Command.Create("removeBrowser", new BrowserRequest(profile.Id)), default);
            Assert.False(filesLeft.Ok); // the folder must be gone before the guard and WFP block are released
            BrowserMirror.DeleteInstance(profile.MirrorDirectory, root, deleteData: true);
            var removed = await service.Dispatch(Command.Create("removeBrowser", new BrowserRequest(profile.Id)), default);
            Assert.True(removed.Ok, removed.Error);
            state = await Fresh(service);
            Assert.Empty(state.BrowserInstances);
            Assert.DoesNotContain(state.Bindings, x => x.TargetKey == profile.TargetKey);
            Assert.Empty(firewall.Independent);
        } finally {
            foreach (var p in new[] { browser, stray }) { if (p is { HasExited: false }) p.Kill(); p?.Dispose(); }
            NativeEngine.Core_ReplacePolicy([], 0, "\0\0");
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task UnhealthyNodeKeepsTheBoundBrowserBlocked()
    {
        string directory = Temp("browser-blocked"), local = Path.Combine(directory, "Local");
        File.WriteAllText(Path.Combine(directory, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value);
        var a = new ProxyProfile { Name = "A", Host = "127.0.0.1", Port = 31090 };
        new ConfigStore(directory).Save(new SavedConfig { Proxies = [a] });
        string app = FakeChrome(Path.Combine(directory, "install"), Path.Combine(Environment.SystemDirectory, "ping.exe"));
        Process? browser = null;
        try {
            using var service = new Controller(directory, measureProxy: (p, _, _) => Task.FromResult(new ProbeResult(p.Id, false, false, false, false, null, null, 0, "down", DateTimeOffset.UtcNow)), sandboxFirewall: new RecordingFirewall());
            service.UseBrowserEnvironment(BrowserProcesses.Scan, () => local);
            var profile = Json.Read<BrowserInstanceProfile>((await service.Dispatch(Command.Create("saveBrowser", new BrowserSaveRequest(null, "Chrome A", "Chrome", a.Id)), default)).Data);
            BrowserMirror.Build("Chrome", app, Version, profile.MirrorDirectory, BrowserInstances.MirrorRoot(local));
            Assert.True((await service.Dispatch(Command.Create("browserMirrorReady", new BrowserMirrorReport(profile.Id, Version, app)), default)).Ok);
            browser = Start(profile.ExecutablePath);
            Assert.True((await service.Dispatch(Command.Create("refreshBrowsers", new { }), default)).Ok);
            await service.Tick(default);
            Assert.Equal(2, Route(browser));
            Assert.Contains("封鎖", (await Fresh(service)).BrowserStatuses.Single().State);
        } finally {
            if (browser is { HasExited: false }) browser.Kill();
            browser?.Dispose();
            NativeEngine.Core_ReplacePolicy([], 0, "\0\0");
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }
}
