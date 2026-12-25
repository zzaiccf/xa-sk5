using Microsoft.Win32;
using WindowSocks.Core;

namespace WindowSocks.Service;

// Browser multi-instance. The desktop builds each instance's browser folder as the user, inside the
// user's own profile; this LocalSystem service never touches browser files. The service only:
// guards the whole Browsers folder in the engine (anything started there is blocked until bound),
// keeps the instance executables in the persistent WFP block set (permitted only while capture is
// healthy), and binds each instance's browser root processes to its dedicated node.
public sealed partial class Controller
{
    private Func<BrowserProcessInfo[]> scanBrowserProcesses = BrowserProcesses.Scan;
    private Func<string?> ownerLocalAppData;
    private string? cachedOwnerLocalAppData;
    private readonly Dictionary<Guid, string> browserErrors = [];
    private readonly Dictionary<Guid, string[]> browserImages = [];
    private readonly HashSet<Guid> browserRunning = [];
    private string[] sandboxFirewallImages = [], browserFirewallImages = [];
    private string? browserFinalRoot;
    private long browserImageRevision;

    // Test seam: process scan and the owner's LocalAppData without touching the real profile.
    internal void UseBrowserEnvironment(Func<BrowserProcessInfo[]> scan, Func<string?> localAppData)
    { scanBrowserProcesses = scan; ownerLocalAppData = localAppData; cachedOwnerLocalAppData = null; }

    private string? ResolveOwnerLocalAppData()
    {
        try {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + OwnerSid);
            return key?.GetValue("ProfileImagePath") is string profile ? Path.Combine(Environment.ExpandEnvironmentVariables(profile), "AppData", "Local") : null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }
    private string OwnerLocalAppData => cachedOwnerLocalAppData ??= ownerLocalAppData() ?? throw new InvalidOperationException("找不到安裝使用者的本機資料夾，無法使用瀏覽器多開。");
    private string? BrowserRootOrNull { get { try { return BrowserInstances.MirrorRoot(OwnerLocalAppData); } catch (InvalidOperationException) { return null; } } }

    private BrowserInstanceProfile BrowserProfile(Guid id) => config.BrowserInstances.SingleOrDefault(p => p.Id == id) ?? throw new InvalidOperationException("找不到瀏覽器實例。");
    private static bool IsBrowserTarget(string key) => key.StartsWith(BrowserInstances.KeyPrefix, StringComparison.Ordinal);

    // Under Gate. Creates or edits an instance (name, browser, node). Paths are derived here, never sent by the desktop.
    private BrowserInstanceProfile SaveBrowser(BrowserSaveRequest request)
    {
        BrowserInstances.ValidateName(request.Name);
        if (!BrowserCatalog.Kinds.Contains(request.Browser)) throw new InvalidOperationException("不支援的瀏覽器。");
        if (config.Proxies.All(p => p.Id != request.ProxyId)) throw new InvalidOperationException("請選擇節點。");
        var existing = request.Id is { } id ? BrowserProfile(id) : null;
        if (config.BrowserInstances.Any(p => p.Id != existing?.Id && p.Name.Equals(request.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("已有同名的瀏覽器實例。");
        if (existing is null && config.BrowserInstances.Count >= BrowserInstances.MaximumInstances)
            throw new InvalidOperationException($"瀏覽器實例最多 {BrowserInstances.MaximumInstances} 個。");
        var profile = existing is null
            ? new BrowserInstanceProfile { Name = request.Name.Trim(), Browser = request.Browser, ProxyId = request.ProxyId, ColorIndex = InstanceColors.Next(InstanceColors.For(config.SandboxInstances, config.BrowserInstances).Values) }
            : existing with { Name = request.Name.Trim(), ProxyId = request.ProxyId };
        if (existing is not null && existing.Browser != request.Browser) {
            if (browserRunning.Contains(existing.Id)) throw new InvalidOperationException("請先關閉此瀏覽器實例，再更換瀏覽器。");
            profile = profile with { Browser = request.Browser, MirroredVersion = "", SourceDirectory = "" };
        }
        profile = profile with { MirrorDirectory = BrowserInstances.MirrorFor(OwnerLocalAppData, profile.Id) };
        BrowserInstances.Validate(profile, OwnerLocalAppData);
        ProxyOwnershipLedger.From(config, vmwareRuntime).Require(profile.ProxyId, profile.TargetKey, "Browser");
        config.BrowserInstances = config.BrowserInstances.Where(p => p.Id != profile.Id).Append(profile).OrderBy(p => p.Name, StringComparer.CurrentCulture).ToList();
        SyncBrowserBinding(profile);
        store.Save(config); ApplyRules();
        Log($"已保存瀏覽器實例「{profile.Name}」。");
        return profile;
    }
    private InstanceBinding SyncBrowserBinding(BrowserInstanceProfile profile)
    {
        var binding = config.Bindings.FirstOrDefault(b => b.TargetKey == profile.TargetKey);
        if (binding is null) { binding = new() { TargetKey = profile.TargetKey, Kind = "Browser" }; config.Bindings.Add(binding); }
        // The instance profile is the only source of truth for its binding.
        binding.Kind = "Browser"; binding.Name = profile.Name; binding.Path = profile.ExecutablePath; binding.ProxyId = profile.ProxyId;
        binding.Enabled = profile.Enabled; binding.IncludeChildren = true; binding.AutoManaged = false; binding.SharedProxy = false;
        return binding;
    }

    // The desktop finished building the folder. Verify it, put its executables under the persistent
    // block, and only then mark the instance ready to launch.
    private async Task<BrowserInstanceStatus> BrowserMirrorReadyOutsideGate(BrowserMirrorReport report, CancellationToken ct)
    {
        BrowserInstanceProfile profile;
        await Gate.WaitAsync(ct);
        try { profile = BrowserProfile(report.Id); } finally { Gate.Release(); }
        if (!BrowserCatalog.IsVersionFolder(report.Version)) throw new InvalidOperationException("瀏覽器版本無效。");
        string[] images = await Task.Run(() => {
            var found = BrowserInstances.FirewallImages(profile.MirrorDirectory);
            if (BrowserMirror.Version(profile.MirrorDirectory) != report.Version) throw new IOException("瀏覽器實例資料夾未完成，請重新啟動此實例。");
            return found;
        }, ct);
        if (!images.Contains(profile.ExecutablePath, StringComparer.OrdinalIgnoreCase)) throw new IOException("瀏覽器實例資料夾缺少主程式，請重新啟動此實例。");
        await Gate.WaitAsync(ct);
        try {
            var current = BrowserProfile(report.Id);
            if (stopping) throw new InvalidOperationException("代理服務正在結束。");
            if (current.MirrorDirectory != profile.MirrorDirectory || current.Browser != profile.Browser) throw new InvalidOperationException("實例設定已變更，請重試。");
            if (!sandboxFirewallReady) throw new InvalidOperationException("防火牆保護仍在初始化，請稍候幾秒再啟動。");
            var next = new Dictionary<Guid, string[]>(browserImages) { [current.Id] = images };
            ApplyFirewallImages(sandboxFirewallImages, next);   // throws without changing state on failure
            browserImageRevision++;
            config.BrowserInstances = config.BrowserInstances.Select(p => p.Id == current.Id ? p with { MirroredVersion = report.Version, SourceDirectory = Path.IsPathFullyQualified(report.SourceDirectory) ? report.SourceDirectory : "" } : p).ToList();
            browserErrors.Remove(current.Id);
            store.Save(config); ApplyRules();
            Log($"瀏覽器實例「{current.Name}」資料夾已就緒（{current.Browser} {report.Version}）。");
            return BrowserStatus(BrowserProfile(current.Id));
        } catch (Exception ex) when (ex is not OutOfMemoryException and not InvalidOperationException) {
            browserErrors[report.Id] = "防火牆保護未完成：" + ex.Message; Log(browserErrors[report.Id]); throw;
        } finally { try { PublishSnapshot(); } finally { Gate.Release(); } }
    }

    // The desktop deletes the folder first (guard and WFP block still in place); the instance is
    // released here only when nothing of it is left running or on disk.
    private async Task RemoveBrowserOutsideGate(Guid id, CancellationToken ct)
    {
        BrowserInstanceProfile profile;
        await Gate.WaitAsync(ct);
        try { profile = BrowserProfile(id); } finally { Gate.Release(); }
        bool running = await Task.Run(() => scanBrowserProcesses().Any(p => BrowserInstances.Within(p.ImagePath, Path.GetDirectoryName(profile.MirrorDirectory)!)), ct);
        if (running) throw new InvalidOperationException("此瀏覽器實例仍在執行，請先關閉所有視窗再移除。");
        if (Directory.Exists(profile.MirrorDirectory)) throw new InvalidOperationException("請先刪除瀏覽器實例資料夾（由 xa sk5 視窗移除會自動處理）。");
        await Gate.WaitAsync(ct);
        try {
            if (stopping) throw new InvalidOperationException("代理服務正在結束。");
            if (Directory.Exists(profile.MirrorDirectory)) throw new InvalidOperationException("請先刪除瀏覽器實例資料夾（由 xa sk5 視窗移除會自動處理）。");
            DiscoverBrowsers(); // fresh: the last tick may predate closing the browser
            if (browserRunning.Contains(id)) throw new InvalidOperationException("此瀏覽器實例仍在執行，請先關閉所有視窗再移除。");
            var next = new Dictionary<Guid, string[]>(browserImages); next.Remove(id);
            if (sandboxFirewallReady) ApplyFirewallImages(sandboxFirewallImages, next); else browserImages.Remove(id);
            browserImageRevision++;
            config.BrowserInstances = config.BrowserInstances.Where(p => p.Id != id).ToList();
            config.Bindings.RemoveAll(b => b.TargetKey == profile.TargetKey);
            targets.Remove(profile.TargetKey); browserErrors.Remove(id); browserRunning.Remove(id);
            store.Save(config); ApplyRules();
            Log($"已移除瀏覽器實例「{profile.Name}」。");
        } finally { try { PublishSnapshot(); } finally { Gate.Release(); } }
    }

    // Under Gate. Binds each instance's browser root processes; children follow the process-tree rule.
    private bool DiscoverBrowsers(BrowserProcessInfo[]? scanned = null)
    {
        if (config.BrowserInstances.Count == 0) { browserRunning.Clear(); bool hadRoot = browserFinalRoot is not null; browserFinalRoot = null; return hadRoot; }
        var all = scanned ?? scanBrowserProcesses();
        bool changed = false;
        // Windows reports resolved image paths; a junctioned or moved profile must still guard and bind.
        string? root = BrowserRootOrNull, finalRoot = root is null ? null : BrowserInstances.FinalDirectory(root);
        if (finalRoot is not null && root is not null && finalRoot.Equals(root, StringComparison.OrdinalIgnoreCase)) finalRoot = null;
        if (browserFinalRoot != finalRoot) { browserFinalRoot = finalRoot; changed = true; }
        foreach (var profile in config.BrowserInstances) {
            string? finalMirror = finalRoot is null || root is null ? null : Path.Combine(finalRoot, Path.GetRelativePath(root, profile.MirrorDirectory));
            var members = BrowserInstances.Members(BrowserInstances.UnderMirror(all, profile.MirrorDirectory, finalMirror), profile.MirrorDirectory).Where(p => IsOwned(p.Identity.Pid)).ToArray();
            var roots = BrowserInstances.Roots(members, profile.MirrorDirectory);
            if (members.Length > 0) browserRunning.Add(profile.Id); else browserRunning.Remove(profile.Id);
            var binding = SyncBrowserBinding(profile);
            targets[profile.TargetKey] = new TargetInstance(profile.TargetKey, profile.Name, "Browser", profile.ExecutablePath, -1, roots.Length > 0, roots, BrowserCatalog.DisplayName(profile.Browser));
            if (!binding.Processes.SequenceEqual(roots)) { binding.Processes = roots; changed = true; }
        }
        return changed;
    }
    // Before the first rule update: a junctioned profile's resolved folder must be guarded from the start.
    // Instances created before identification colours get a fixed one once, in the order the lists show them, and a
    // browser that wears a sandbox's colour (0.1.49 and older) gets one of its own.
    private void AssignInstanceColors()
    {
        var colors = InstanceColors.Separate(config.SandboxInstances, config.BrowserInstances);
        if (config.SandboxInstances.All(p => p.ColorIndex == colors[p.Id]) && config.BrowserInstances.All(p => p.ColorIndex == colors[p.Id])) return;
        config.SandboxInstances = config.SandboxInstances.Select(p => p with { ColorIndex = colors[p.Id] }).ToList();
        config.BrowserInstances = config.BrowserInstances.Select(p => p with { ColorIndex = colors[p.Id] }).ToList();
        try { store.Save(config); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // kept in memory; saved with the next change
    }
    private void InitializeBrowserRoot()
    {
        if (config.BrowserInstances.Count == 0 || BrowserRootOrNull is not { } root) return;
        try { string? final = BrowserInstances.FinalDirectory(root); browserFinalRoot = final is not null && !final.Equals(root, StringComparison.OrdinalIgnoreCase) ? final : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    private BrowserInstanceStatus[] RefreshBrowsersNow()
    {
        if (DiscoverBrowsers()) ApplyRules();
        return BrowserStatuses();
    }

    // Sandbox images need verified Sandboxie identity; browser images only healthy capture. Fields
    // change only after the firewall accepted the complete set.
    private void ApplyFirewallImages(string[] sandbox, IReadOnlyDictionary<Guid, string[]> browsers)
    {
        var browser = browsers.Values.SelectMany(x => x).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        // Bound programs share the identity-independent set: permitted whenever capture is healthy.
        var independent = browser.Concat(bindingFirewallImages ?? []).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        sandboxFirewall?.ReplaceImages(sandbox, independent);
        sandboxFirewallImages = sandbox; browserFirewallImages = browser;
        if (!ReferenceEquals(browsers, browserImages)) { browserImages.Clear(); foreach (var (key, value) in browsers) browserImages[key] = value; }
        if (started && engineLifecycle.Healthy) sandboxFirewall?.AllowWhileHealthy();
    }
    // Startup: re-read the executables of ready instances. An instance whose folder cannot be
    // verified must be rebuilt before it may launch (it stays guarded meanwhile).
    private (Dictionary<Guid, string[]> Images, Dictionary<Guid, string> Errors) ReadBrowserImages(BrowserInstanceProfile[] ready)
    {
        var images = new Dictionary<Guid, string[]>(); var errors = new Dictionary<Guid, string>();
        foreach (var profile in ready)
            try {
                var found = BrowserInstances.FirewallImages(profile.MirrorDirectory);
                if (found.Contains(profile.ExecutablePath, StringComparer.OrdinalIgnoreCase)) images[profile.Id] = found;
                else errors[profile.Id] = "瀏覽器實例資料夾不完整，下次啟動時會重建。";
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors[profile.Id] = "瀏覽器實例資料夾無法驗證：" + ex.Message; }
        return (images, errors);
    }

    private BrowserInstanceStatus[] BrowserStatuses() => config.BrowserInstances.Select(BrowserStatus).ToArray();
    private BrowserInstanceStatus BrowserStatus(BrowserInstanceProfile profile)
    {
        bool protectedImages = browserImages.ContainsKey(profile.Id);
        bool ready = profile.MirroredVersion.Length > 0 && protectedImages;
        bool running = browserRunning.Contains(profile.Id);
        var binding = config.Bindings.FirstOrDefault(b => b.TargetKey == profile.TargetKey);
        browserErrors.TryGetValue(profile.Id, out var error);
        bool bound = binding is { Processes.Length: > 0 };
        string state = error is not null ? "需要處理"
            : running ? (!bound ? "正在綁定節點" : conflicts.Contains(profile.TargetKey) ? "與其他規則共用程序，已封鎖" : binding!.Enabled && BindingNetworkReady(binding) ? "代理執行中" : ExitTwinName(profile.TargetKey, profile.ProxyId) is { } twin ? $"出口 IP 和{twin}相同，已封鎖" : NodeUnchecked(profile.ProxyId) ? CheckingNode : "節點未通過檢測，已封鎖")
            : profile.MirroredVersion.Length == 0 ? "尚未建立"
            : !protectedImages ? "等待防火牆保護"
            : "未啟動";
        string detail = error ?? (ready ? $"{BrowserCatalog.DisplayName(profile.Browser)} {profile.MirroredVersion} · {profile.MirrorDirectory}" : "第一次啟動前會建立專用資料夾。");
        return new(profile.Id, running, false, ready, profile.MirroredVersion, state, detail) { Bound = running && bound };
    }
}
