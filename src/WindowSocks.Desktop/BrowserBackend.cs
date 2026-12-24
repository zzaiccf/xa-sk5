using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

public partial class Backend
{
    private static readonly Version BrowserServiceVersion = new(0, 1, 40);
    public virtual async Task<Snapshot> BrowserSnapshot(CancellationToken ct = default)
    {
        if (!Online) throw new InvalidOperationException("背景服務未連線，無法使用瀏覽器多開。請到「設定」啟動背景服務。");
        var state = await Call<Snapshot>(Command.Create("snapshot", new { }), ct).ConfigureAwait(false);
        if (!state.SupportsBrowserInstances) throw new InvalidOperationException(UiText.ServiceVersionRequired("瀏覽器多開", BrowserServiceVersion, state.Diagnostics.Version));
        return state;
    }
    // Browsers installed for this user (detected here, not by the service).
    public virtual async Task<BrowserInstall[]> DetectBrowsers(CancellationToken ct = default)
    {
        await BrowserSnapshot(ct).ConfigureAwait(false);
        return await Task.Run(() => BrowserCatalog.Detect(), ct).ConfigureAwait(false);
    }
    public virtual async Task<BrowserInstanceProfile> SaveBrowser(BrowserSaveRequest request, CancellationToken ct = default)
    {
        BrowserInstances.ValidateName(request.Name);
        await BrowserSnapshot(ct).ConfigureAwait(false);
        return await Call<BrowserInstanceProfile>(Command.Create("saveBrowser", request), ct).ConfigureAwait(false);
    }
    public virtual Task<BrowserInstanceStatus[]> RefreshBrowsers(CancellationToken ct = default) => Call<BrowserInstanceStatus[]>(Command.Create("refreshBrowsers", new { }), ct);
    // Used by a desktop-shortcut launch, which runs without the main window.
    public async Task<bool> ConnectService(CancellationToken ct = default)
    {
        try { await Call<Snapshot>(Command.Create("snapshot", new { }), ct).ConfigureAwait(false); Online = true; }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException) { Online = false; }
        return Online;
    }

    private static void RequireOwnFolder(BrowserInstanceProfile profile)
    {
        if (!BrowserInstances.Within(profile.MirrorDirectory, BrowserInstances.CurrentUserRoot))
            throw new InvalidOperationException("此瀏覽器實例屬於另一個 Windows 使用者，請以安裝 xa sk5 的帳戶開啟。");
    }
    // Windows reports resolved image paths, so a junctioned profile is matched through its final folder too.
    private static Process[] RunningMembers(BrowserInstanceProfile profile) =>
        BrowserInstances.Members(BrowserInstances.UnderMirror(BrowserProcesses.Scan(), Path.GetDirectoryName(profile.MirrorDirectory)!, BrowserInstances.FinalDirectory(Path.GetDirectoryName(profile.MirrorDirectory)!)), Path.GetDirectoryName(profile.MirrorDirectory)!)
            .Select(p => { try { var process = Process.GetProcessById(p.Identity.Pid); if (LdPlayer.Identity(process.Id) == p.Identity) return process; process.Dispose(); } catch (ArgumentException) { } return null; })
            .OfType<Process>().ToArray();

    // Builds (or rebuilds after a browser update) the instance folder as this user, then lets the
    // service verify it and put its executables under the persistent block.
    public virtual async Task PrepareBrowserFolder(BrowserInstanceProfile profile, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        RequireOwnFolder(profile);
        var install = (await Task.Run(() => BrowserCatalog.Detect(), ct).ConfigureAwait(false)).FirstOrDefault(i => i.Browser == profile.Browser)
            ?? throw new InvalidOperationException($"找不到 {BrowserCatalog.DisplayName(profile.Browser)}，請先安裝瀏覽器。");
        bool running = RunningMembers(profile) is { Length: > 0 } members && members.All(m => { m.Dispose(); return true; });
        string version = install.Version;
        if (!BrowserMirror.IsCurrent(profile.MirrorDirectory, profile.Browser, install.Version)) {
            if (running && profile.MirroredVersion.Length > 0) version = profile.MirroredVersion; // keeps running from the current folder
            else {
                if (running) throw new InvalidOperationException("此瀏覽器實例仍在執行，請先關閉後再啟動。");
                progress?.Report($"正在建立「{profile.Name}」的專用資料夾（第一次或瀏覽器更新後才需要）…");
                await Task.Run(() => {
                    BrowserMirror.CleanLeftovers(profile.MirrorDirectory);
                    BrowserMirror.Build(profile.Browser, install.Directory, install.Version, profile.MirrorDirectory, BrowserInstances.CurrentUserRoot, progress, ct);
                }, ct).ConfigureAwait(false);
            }
        }
        if (profile.MirroredVersion != version || !BrowserMirror.IsCurrent(profile.MirrorDirectory, profile.Browser, version))
            await Call<BrowserInstanceStatus>(Command.Create("browserMirrorReady", new BrowserMirrorReport(profile.Id, version, install.Directory)), ct).ConfigureAwait(false);
    }

    // Folder (if needed) → node check → start the browser as this user → bind at once. The whole
    // Browsers folder is guarded, so even packets sent before binding are blocked, never direct.
    // Returns what the user should know about the opened pages (empty: nothing).
    public virtual async Task<string> LaunchBrowser(Guid id, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        // One launch per instance at a time (main window, shortcut, double-click): concurrent builds
        // would delete each other's in-progress folder.
        using var gate = new Semaphore(1, 1, @"Local\xa-sk5-browser-" + id.ToString("N"));
        if (!gate.WaitOne(0)) throw new InvalidOperationException("此瀏覽器實例正在啟動中，請稍候。");
        try { return await LaunchBrowserCore(id, progress, ct).ConfigureAwait(false); } finally { gate.Release(); }
    }
    // The IP page turns some addresses away; its tab would then show an error instead of the instance's IP.
    private async Task<string[]> StartPagesThrough(Guid proxyId, CancellationToken ct)
    {
        string[] opened = StartPages.Opened(UiPreferences.Current.BrowserStartPages);
        if (!opened.Contains(StartPages.IpPage)) return opened;
        try { return await Call<bool>(Command.Create("checkIpPage", new ProxyRequest(proxyId)), ct).ConfigureAwait(false) ? opened : StartPages.WithBackup(opened); }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested) { return opened; } // not checked (older service): open it as chosen
    }
    private async Task<string> LaunchBrowserCore(Guid id, IProgress<string>? progress, CancellationToken ct)
    {
        var state = await BrowserSnapshot(ct).ConfigureAwait(false);
        var profile = state.BrowserInstances.SingleOrDefault(p => p.Id == id) ?? throw new InvalidOperationException("找不到瀏覽器實例。");
        RequireOwnFolder(profile);
        bool running = state.BrowserStatuses.FirstOrDefault(s => s.Id == id) is { Running: true };
        string? exit = state.Probes.FirstOrDefault(r => r.ProxyId == profile.ProxyId)?.TcpExit;
        var startPages = StartPagesThrough(profile.ProxyId, ct); // runs next to the preparation and the node check
        if (running) progress?.Report($"「{profile.Name}」已在執行，開啟新視窗…");
        else {
            progress?.Report($"正在準備「{profile.Name}」…");
            await PrepareBrowserFolder(profile, progress, ct).ConfigureAwait(false);
            state = await BrowserSnapshot(ct).ConfigureAwait(false);
            profile = state.BrowserInstances.Single(p => p.Id == id);
            var status = state.BrowserStatuses.FirstOrDefault(s => s.Id == id);
            if (status is not { MirrorReady: true }) throw new InvalidOperationException(status?.Detail is { Length: > 0 } detail ? detail : "瀏覽器實例尚未受防火牆保護，未啟動。");
            progress?.Report($"正在檢測「{profile.Name}」的節點…");
            var probe = await Call<ProbeResult>(Command.Create("probe", new ProxyRequest(profile.ProxyId)), ct).ConfigureAwait(false);
            if (!probe.Ready) throw new InvalidOperationException("節點未通過 TCP／UDP 檢測，未啟動瀏覽器：" + probe.Message);
            exit = probe.TcpExit;
        }
        if (!running)
            try { BrowserInstances.EnsureSecureDns(BrowserInstances.ProfileDirectory(id)); } // Chrome rewrites Local State while running
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { progress?.Report("加密 DNS 預設值未寫入：" + ex.Message); }
        string[] pages = await startPages.ConfigureAwait(false);
        using (Process.Start(new ProcessStartInfo(profile.ExecutablePath) { Arguments = BrowserInstances.LaunchArguments(id, pages), WorkingDirectory = profile.MirrorDirectory, UseShellExecute = false })) { }
        progress?.Report($"已啟動「{profile.Name}」，正在綁定節點…");
        // The service must see and bind the instance; otherwise close it rather than leave it unconfirmed.
        bool bound = false;
        try {
            for (int i = 0; i <= 12 && !bound; i++) {
                bound = (await RefreshBrowsers(ct).ConfigureAwait(false)).FirstOrDefault(s => s.Id == id) is { Bound: true };
                if (!bound) await Task.Delay(500, ct).ConfigureAwait(false);
            }
        } catch (Exception ex) when (ex is not OutOfMemoryException) { bound = false; }
        if (!bound) {
            try { await StopBrowser(id, CancellationToken.None).ConfigureAwait(false); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
            throw new InvalidOperationException($"無法確認「{profile.Name}」已受 xa sk5 保護，已關閉。請確認背景服務正常後再試。");
        }
        bool backup = pages.Contains(StartPages.BackupIpPage);
        return (string.IsNullOrEmpty(exit) || !backup && !pages.Contains(StartPages.IpPage) ? "" : $"網頁上顯示的 IP 應該是 {exit}。") +
            (backup && StartPages.Opened(UiPreferences.Current.BrowserStartPages).Contains(StartPages.IpPage) ? $"{new Uri(StartPages.IpPage).Host} 不接受這個節點的連線，已改開 {new Uri(StartPages.BackupIpPage).Host}。" : "");
    }

    // Closes only this instance's own processes: windows first, then the remaining members one by one.
    public virtual async Task StopBrowser(Guid id, CancellationToken ct = default)
    {
        var state = await BrowserSnapshot(ct).ConfigureAwait(false);
        var profile = state.BrowserInstances.SingleOrDefault(p => p.Id == id) ?? throw new InvalidOperationException("找不到瀏覽器實例。");
        await Task.Run(async () => {
            foreach (var process in RunningMembers(profile)) using (process) { try { if (process.MainWindowHandle != 0) process.CloseMainWindow(); } catch (InvalidOperationException) { } }
            for (int i = 0; i < 20; i++) {
                var left = RunningMembers(profile); bool any = left.Length > 0; foreach (var p in left) p.Dispose();
                if (!any) break; await Task.Delay(250, ct);
            }
            foreach (var process in RunningMembers(profile)) using (process) { try { process.Kill(entireProcessTree: false); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } }
        }, ct).ConfigureAwait(false);
        await RefreshBrowsers(ct).ConfigureAwait(false);
    }

    // Files first (guard and WFP block stay until nothing of the instance remains), then the shortcut,
    // then the service releases the instance and its node.
    public virtual async Task RemoveBrowser(Guid id, bool deleteData, CancellationToken ct = default)
    {
        var state = await BrowserSnapshot(ct).ConfigureAwait(false);
        var profile = state.BrowserInstances.SingleOrDefault(p => p.Id == id) ?? throw new InvalidOperationException("找不到瀏覽器實例。");
        RequireOwnFolder(profile);
        var running = RunningMembers(profile); bool isRunning = running.Length > 0; foreach (var p in running) p.Dispose();
        if (isRunning) throw new InvalidOperationException("此瀏覽器實例仍在執行，請先關閉所有視窗再移除。");
        await Task.Run(() => BrowserMirror.DeleteInstance(profile.MirrorDirectory, BrowserInstances.CurrentUserRoot, deleteData), ct).ConfigureAwait(false);
        DeleteBrowserShortcut(profile);
        await Call<bool>(Command.Create("removeBrowser", new BrowserRequest(id)), ct).ConfigureAwait(false);
    }

    private static string ShortcutPath(BrowserInstanceProfile profile)
    {
        string name = string.Concat(profile.Name.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).Trim();
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{name}（xa sk5）.lnk");
    }
    public const string LaunchBrowserArgument = "--launch-browser";
    // The shortcut opens xa sk5, which rebuilds the folder after browser updates, checks the node
    // and confirms binding before the browser starts.
    public static string CreateBrowserShortcut(BrowserInstanceProfile profile)
    {
        RequireOwnFolder(profile);
        string shortcut = ShortcutPath(profile), launcher = Environment.ProcessPath ?? throw new InvalidOperationException("找不到 xa sk5 主程式。");
        object? shell = null, link = null;
        try {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!);
            link = ((dynamic)shell!).CreateShortcut(shortcut);
            dynamic value = link; value.TargetPath = launcher; value.Arguments = $"{LaunchBrowserArgument} {profile.Id:N}";
            value.WorkingDirectory = Path.GetDirectoryName(launcher); value.Description = $"{profile.Name} · xa sk5 瀏覽器實例";
            value.IconLocation = (File.Exists(profile.ExecutablePath) ? profile.ExecutablePath : launcher) + ",0"; value.Save();
        } finally { if (link is not null) Marshal.FinalReleaseComObject(link); if (shell is not null) Marshal.FinalReleaseComObject(shell); }
        Directory.CreateDirectory(BrowserInstances.ProfileDirectory(profile.Id));
        return shortcut;
    }
    // Removes only a shortcut this feature created for the instance (same target).
    private static void DeleteBrowserShortcut(BrowserInstanceProfile profile)
    {
        string shortcut = ShortcutPath(profile);
        try {
            if (!File.Exists(shortcut)) return;
            string target = WindowsShortcuts.Target(shortcut), file = Path.GetFileName(target);
            if (target.Equals(profile.ExecutablePath, StringComparison.OrdinalIgnoreCase) || file.Equals("xa sk5.exe", StringComparison.OrdinalIgnoreCase) || file.Equals("WindowSocks.exe", StringComparison.OrdinalIgnoreCase)) File.Delete(shortcut);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException) { }
    }
}
