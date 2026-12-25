using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

public partial class MainWindow : Window
{
    private async void InspectFirewallClick(object sender,RoutedEventArgs e)
    {
        try {var state=await backend.InspectSandboxFirewall();MessageBox.Show(this,$"沙盒防直連封鎖規則：{state.Blocks} 條\n目前放行（服務正常時）：{state.Permits} 條\n{state.Detail}","沙盒連網封鎖");}
        catch(Exception ex){StatusText.Text=ex.Message;}
    }
    private async void ClearFirewallClick(object sender,RoutedEventArgs e)
    {
        if(MessageBox.Show(this,"只在停止並移除所有沙盒、或準備降版到舊版前使用（解除安裝會自動清除）。清除後沙盒副本可不經代理直接連網。是否繼續？","清除沙盒連網封鎖",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        try {await backend.ClearSandboxFirewall();StatusText.Text="已清除沙盒連網封鎖。";}catch(Exception ex){StatusText.Text=ex.Message;}
    }
    private readonly Backend backend;
    private readonly IDesktopStartupController startup;
    private readonly bool integrateShell;
    private readonly IProxyServiceSession serviceSession;
    private bool closingService, exitCleaned;
    private DateTimeOffset lastBackgroundHint = DateTimeOffset.MinValue;
    private readonly Action<string, string, int>? backgroundNotification;
    private bool startupChanging;
    private Snapshot? snapshot;
    private Snapshot? lastConnectedSnapshot;
    private TargetInstance[] targets = [];
    private VmwareDiscovered[] vmwareDiscovered = [];
    private TargetRow[] windowRows = [];
    private bool busy, quitting, picking;
    private bool ruleDialogOpen, vmwareDialogOpen;
    private bool bulkActionPending;
    private readonly Func<string, string, bool> confirmBulkAction;
    private readonly AutomaticProbeSchedule probeSchedule = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationTokenSource startupRequest;
    private Task serviceStart = Task.CompletedTask;
    private readonly Dictionary<ProbeJob, CancellationTokenSource> probeRequests = [];
    private bool probeWorkerRunning;
    private bool probeStatusPending, probeStatusIncomplete;
    private readonly System.Windows.Forms.NotifyIcon tray;
    private readonly HashSet<(Guid, DateOnly, string)> notifiedExpirations = [];
    private readonly System.Drawing.Icon trayIcon;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer durationTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTimeOffset lastDiscovery = DateTimeOffset.MinValue;
    private Task? discovery;
    private bool taskbarReading, taskbarRequesting;
    private readonly List<TargetInstance> extraTargets = [];
    private Guid[] contextProxyIds = [];
    private bool contextFromPointer, contextOnRow;
    private string? contextRuleKey;
    private string[] contextRuleKeys = [];
    private bool ruleContextFromPointer, ruleContextOnRow;
    public MainWindow() : this(new Backend(), new DesktopStartupController(), true) { }
    public MainWindow(Backend backend, IDesktopStartupController? startup = null, bool integrateShell = false, IProxyServiceSession? serviceSession = null,
        Func<string, string, bool>? confirmBulkAction = null, Action<string, string, int>? backgroundNotification = null)
    {
        this.integrateShell = integrateShell;
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        startupRequest = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        this.backgroundNotification = backgroundNotification;
        if (integrateShell) findRelease = FindRelease;
        this.confirmBulkAction = confirmBulkAction ?? ((message, title) => MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
        this.startup = startup ?? new PreviewStartupController();
        this.serviceSession = serviceSession ?? (integrateShell ? new DesktopProxySession(backend) : new PreviewProxySession());
        InitializeComponent(); InitializeExperience(); LdPath.Text = backend.ConsolePath; ProductVersionText.Text = AboutVersionText.Text = AppReleasePackage.CurrentVersion + " · 預覽版";
        RenderStartup();
        Activated += async (_, _) => { if (this.integrateShell && !taskbarRequesting) await RefreshTaskbar(); };
        IsVisibleChanged += (_, _) => NoteWindowOpened(); StateChanged += (_, _) => NoteWindowOpened();
        Activated += (_, _) => { if (pendingRecommendation is not null) Dispatcher.BeginInvoke(new Action(ShowPendingRecommendation)); };
        trayIcon = LoadTrayIcon();
        tray = new() { Icon = trayIcon, Visible = integrateShell, Text = "xa sk5" };
        var menu = new System.Windows.Forms.ContextMenuStrip();
        BuildTrayMenu(menu);
        tray.ContextMenuStrip = menu; tray.DoubleClick += (_, _) => Dispatcher.Invoke(Restore);
        Loaded += async (_, _) => {
            if (closingService || quitting) return;
            if (preferencesLoaded && preferences.LastPage is > 0 and <= 3) SelectWorkspace(preferences.LastPage);
            if (this.integrateShell) try { DesktopTaskbar.RegisterExit(DesktopExecutable); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException) { ShellHint.Text = "工作列選單未完成，仍可從右下角圖示選擇退出。"; }
            await Run("正在啟動代理元件並讀取節點…", async () => {
                serviceStart = this.serviceSession.StartAsync(startupRequest.Token); await serviceStart;
                if (!closingService && !quitting) await Refresh(false, skipDiscovery: true);
            });
            if (closingService || quitting || lifetime.IsCancellationRequested) return;
            if (!lifetime.IsCancellationRequested) { discovery = DiscoverTargets(); _ = RefreshAfterDiscovery(discovery); }
            if (this.integrateShell) {
                try {
                    WindowsShortcuts.Initialize(Registry.CurrentUser, DesktopExecutable);
                    _ = RefreshTaskbar();
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException) { ShellHint.Text = "捷徑設定未完成：" + ex.Message; }
            }
            string[] arguments = Environment.GetCommandLineArgs(); int index = Array.IndexOf(arguments, "--update-result");
            // Right after an update the result is shown instead.
            if (index < 0) _ = RecommendUpdate(UpdateReminder.IsAutostart(arguments) ? UpdateReminder.CheckDelays : UpdateReminder.OpenedDelays);
            else lastUpdateLook = DateTimeOffset.UtcNow;
            if (index >= 0 && index + 1 < arguments.Length) try {
                string path = Path.GetFullPath(arguments[index + 1]);
                if (path.StartsWith(Path.Combine(UpdatePaths.UserData, "Updates") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && new FileInfo(path).Length < 32768) {
                    var result = System.Text.Json.JsonSerializer.Deserialize<UpdateResult>(File.ReadAllText(path), Json.Options);
                    if (result is not null) { StatusText.Text = result.Message; StatusText.ToolTip = result.Message + "\n備份：\n" + string.Join("\n", result.Backups); if (!result.Success) MessageBox.Show(this, result.Message, "xa sk5 更新未完成"); }
                }
            } catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { StatusText.Text = "已重新開啟；無法讀取更新結果，請查看更新紀錄。"; }
        };
        timer.Tick += async (_, _) => { if (!busy) await Run("", () => Refresh(false), false); }; timer.Start();
        durationTimer.Tick += (_, _) => { foreach (var row in TargetGrid.Items.OfType<TargetRow>()) row.UpdateDuration(); UpdateGlobalDuration(); }; durationTimer.Start();
        Closing += OnClosing;
        StateChanged += (_, _) => {
            if (WindowState == WindowState.Minimized && !closingService && !quitting) ShowBackgroundHint();
            else if (WindowState != WindowState.Minimized) lastBackgroundHint = DateTimeOffset.MinValue;
        };
    }
    private void Restore() { Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); }
    private void RenderStartup()
    {
        if (startupChanging) return;
        var state = startup.Read(); StartWithWindows.IsChecked = state.Enabled; StartupHint.Text = state.Message;
        StartBackgroundService.Visibility = state.ServiceInstalled && !backend.Online ? Visibility.Visible : Visibility.Collapsed;
    }
    private async void StartWithWindowsClick(object sender, RoutedEventArgs e)
    {
        bool enabled = StartWithWindows.IsChecked == true;
        await Run("正在更新開機啟動設定…", async () => {
            startupChanging = true; StartWithWindows.IsEnabled = false;
            try { await startup.SetEnabledAsync(enabled); }
            finally { startupChanging = false; StartWithWindows.IsEnabled = true; RenderStartup(); }
        });
    }
    private async void StartBackgroundServiceClick(object sender, RoutedEventArgs e) => await Run("正在啟動背景服務…", async () => {
        StartBackgroundService.IsEnabled = false;
        try { await startup.StartServiceAsync(); await Refresh(false); }
        finally { StartBackgroundService.IsEnabled = true; RenderStartup(); }
    });
    private void CheckUpdatesClick(object sender, RoutedEventArgs e) => OpenUpdateWindow();
    private static string DesktopExecutable => Path.Combine(AppContext.BaseDirectory, File.Exists(Path.Combine(AppContext.BaseDirectory, "xa sk5.exe")) ? "xa sk5.exe" : "WindowSocks.exe");
    private void CreateDesktopShortcutClick(object sender, RoutedEventArgs e)
    {
        try { WindowsShortcuts.CreateDesktop(DesktopExecutable); ShellHint.Text = "已建立桌面捷徑。"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException) { ShellHint.Text = "無法建立捷徑：" + ex.Message; }
    }
    private async Task RefreshTaskbar()
    {
        if (taskbarReading || taskbarRequesting) return;
        taskbarReading = true;
        try {
            var state = await TaskbarPinning.ReadAsync();
            PinTaskbar.IsEnabled = state.Supported && state.Allowed && !state.Pinned;
            PinTaskbar.Content = state.Pinned ? "已釘選工作列" : "釘選工作列";
            ShellHint.Text = state.Pinned ? "已釘選工作列；桌面捷徑預設建立一次。" : state.Supported && state.Allowed ? "桌面捷徑預設建立；工作列釘選需在 Windows 提示中確認。" : "桌面捷徑已就緒；請在工作列圖示按右鍵，選擇「釘選到工作列」。";
        } catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or TimeoutException) {
            PinTaskbar.IsEnabled = false; ShellHint.Text = "請在工作列圖示按右鍵，選擇「釘選到工作列」。";
        }
        finally { taskbarReading = false; }
    }
    private async void PinTaskbarClick(object sender, RoutedEventArgs e)
    {
        if (taskbarRequesting) return;
        taskbarRequesting = true;
        PinTaskbar.IsEnabled = false;
        try {
            bool pinned = await TaskbarPinning.RequestAsync();
            taskbarRequesting = false;
            await RefreshTaskbar();
            if (!pinned) ShellHint.Text = "尚未釘選；可再次按下釘選，或在工作列圖示按右鍵操作。";
        } catch (Exception ex) when (ex is COMException or NotSupportedException or TimeoutException) { ShellHint.Text = "請在工作列圖示按右鍵，選擇「釘選到工作列」。"; }
        finally { taskbarRequesting = false; }
    }
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (quitting) { CleanupExit(); return; }
        e.Cancel = true;
        if (closingService) return;
        SavePlacement();
        if (preferences.CloseToTray && integrateShell) HideToTray();
        else if (WindowState != WindowState.Minimized) WindowState = WindowState.Minimized;
        else ShowBackgroundHint();
    }
    private void ShowBackgroundHint()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - lastBackgroundHint < TimeSpan.FromSeconds(3)) return;
        lastBackgroundHint = now;
        const string title = "xa sk5 已縮小，代理繼續運作";
        const string message = "可從工作列還原視窗；右鍵工作列或右下角 xa sk5 圖示，選擇「退出」才會停止代理並結束程式。";
        tray.BalloonTipTitle = title; tray.BalloonTipText = message; tray.BalloonTipIcon = System.Windows.Forms.ToolTipIcon.Info;
        if (backgroundNotification is not null) backgroundNotification(title, message, 3000);
        else if (integrateShell) tray.ShowBalloonTip(3000);
    }
    public void RequestExit()
    {
        if (quitting || closingService) return;
        SavePlacement();
        Restore();
        closingService = true; IsEnabled = false; timer.Stop(); durationTimer.Stop(); backend.StopProbes();
        startupRequest.Cancel();
        StatusText.Text = "正在停止代理與背景服務…";
        Dispatcher.BeginInvoke(new Action(async () => await CloseWithService()));
    }
    private async Task CloseWithService()
    {
        try {
            // A stop sent before an outstanding start completes can leave a new
            // background service behind after the UI exits. Settle startup first.
            try { await serviceStart; } catch (Exception) { }
            StatusText.Text = "正在停止代理與背景服務…";
            await serviceSession.StopAsync(CancellationToken.None); quitting = true; Close();
        }
        catch (Exception ex) {
            closingService = false; IsEnabled = true; timer.Start(); durationTimer.Start();
            StatusText.Text = "尚未完成關閉：" + ex.Message;
            if (integrateShell) ForceStopButton.Visibility = Visibility.Visible;
            Restore();
        }
    }
    private async void ForceStopClick(object sender, RoutedEventArgs e)
    {
        if (!integrateShell || closingService) return;
        if (MessageBox.Show(this, "將先結束最後已核驗的沙盒成員，再列出仍可能直連的程式供確認。是否繼續？", "強制停止（會失去保護）", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        closingService = true; IsEnabled = false;
        try {
            var state = lastConnectedSnapshot ?? snapshot;
            await ForceServiceStop.ExecuteAsync(state, System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value,
                report => Task.FromResult(MessageBox.Show(this, report.Warning, "確認強制停止（會失去保護）", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes),
                terminate: (ids, sid) => Task.Run(() => ManagedProcessTerminator.CloseAsync(ids, sid)));
            quitting = true; Close();
        } catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { closingService = false; IsEnabled = true; }
    }
    private void CleanupExit()
    {
        if (exitCleaned) return; exitCleaned = true;
        SavePlacement(); searchTimer.Stop();
        timer.Stop(); durationTimer.Stop(); probeSchedule.Stop(); lifetime.Cancel(); startupRequest.Dispose(); backend.StopProbes();
        tray.Visible = false; tray.Dispose(); DisposeTrayStatusIcons(); trayIcon.Dispose();
    }
    private static System.Drawing.Icon LoadTrayIcon()
    {
        var resource = Application.GetResourceStream(new Uri("pack://application:,,,/WindowSocks;component/Assets/Brand/xa-sk5.ico"));
        using var stream = resource.Stream;
        using var original = new System.Drawing.Icon(stream);
        return (System.Drawing.Icon)original.Clone();
    }
    private async Task Run(string message, Func<Task> action, bool showError = true)
    {
        if (busy) {
            if (!showError) return; // Background refresh may be skipped; a user action must not disappear.
            StatusText.Text = "正在等候上一項操作…";
            while (busy) await Task.Delay(50);
        }
        busy = true; if (message.Length > 0) StatusText.Text = message;
        try { await action(); if (message.Length > 0 && !closingService && !quitting) StatusText.Text = "完成 · " + DateTime.Now.ToString("HH:mm:ss") + (probeSchedule.ActiveCount == 0 ? "" : $" · 實際 IP 自動檢測中（{probeSchedule.ActiveCount} 條並行）"); }
        catch (Exception ex) { if (!closingService && !quitting) StatusText.Text = ex.Message; if (showError && !closingService && !quitting) MessageBox.Show(this, ex.Message, "xa sk5", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { busy = false; }
    }
    private async Task Refresh(bool discover, bool skipDiscovery = false)
    {
        if (!skipDiscovery && (discover || DateTimeOffset.Now - lastDiscovery > TimeSpan.FromSeconds(20)))
        {
            if (discovery is null || discovery.IsCompleted) {
                discovery = DiscoverTargets();
                if (!discover) _ = RefreshAfterDiscovery(discovery);
            }
            if (discover) await discovery;
        }
        var previous = snapshot;
        snapshot = await backend.Snapshot(targets);
        if (previous is not null && previous.Diagnostics.ServiceOnline == snapshot.Diagnostics.ServiceOnline) {
            var latest = previous.Probes.Concat(snapshot.Probes).GroupBy(p => p.ProxyId).ToDictionary(group => group.Key, group => group.MaxBy(p => p.At)!);
            snapshot = snapshot with { Probes = snapshot.Proxies.Where(p => latest.ContainsKey(p.Id)).Select(p => latest[p.Id]).ToArray() };
        }
        probeSchedule.ObserveResults(snapshot.Probes);
        if (probeSchedule.Synchronize(backend.Online ? "service" : "local", snapshot.Proxies.Select(p => p.Id), DateTimeOffset.UtcNow))
            foreach (var request in probeRequests.Where(pair => !probeSchedule.IsCurrent(pair.Key)).ToArray()) request.Value.Cancel();
        RenderSnapshot(); StartProbeWorker(); PaintInstanceWindows(); ReportIdleLaunchers();
    }
    private Task? idleReport;
    private void ReportIdleLaunchers()
    {
        if (idleReport is { IsCompleted: false } || snapshot is not { SupportsIdleLaunchers: true } state || !backend.Online || !state.Bindings.Any(IdleLaunchers.Candidate)) return;
        idleReport = Report();
        async Task Report()
        {
            try { await backend.Act("reportWindowless", await Task.Run(() => InstanceWindows.Windowless(state.Bindings))); }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or OperationCanceledException) { }
        }
    }
    private Task? instancePainting;
    // Frame colours of running sandbox/browser instance windows (back to normal when the option is off),
    // and unlocking browser instances stuck behind a dialog whose content never loaded.
    private void PaintInstanceWindows()
    {
        if (instancePainting is { IsCompleted: false }) return;
        instancePainting = MaintainInstanceWindows(InstanceWindows.Groups(snapshot), preferences.ColorInstanceWindows);
    }
    private async Task MaintainInstanceWindows(InstanceWindows.Group[] groups, bool paint)
    {
        var unlocked = await Task.Run(() => {
            try { InstanceWindows.Paint(paint ? groups : []); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
            try { return InstanceWindows.CloseCollapsedDialogs(groups, TimeSpan.FromSeconds(12)); } catch (Exception ex) when (ex is not OutOfMemoryException) { return []; }
        });
        if (unlocked.Length > 0) StatusText.Text = $"「{string.Join("、", unlocked)}」的瀏覽器對話框內容沒有載入、鎖住了整個視窗，已自動關閉。";
        try { InstanceWindows.UpdateFrames(groups, paint && !quitting); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }
    private async Task RefreshAfterDiscovery(Task pending)
    {
        try { await pending; if (!lifetime.IsCancellationRequested) await Run("", () => Refresh(false, skipDiscovery: true), false); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }
    private async Task DiscoverTargets()
    {
        string ldConsole = backend.ConsolePath, mumuConsole = backend.MuMuConsolePath;
        bool online = backend.Online; var extra = extraTargets.ToArray(); var ct = lifetime.Token;
        var result = await Task.Run(async () => {
            string message = "";
            TargetInstance[] ld = [];
            if (File.Exists(ldConsole))
            {
                try {
                    var output = await LdPlayer.RunAsync(ldConsole, ["list2"], ct);
                    ld = LdPlayer.Parse(output, ldConsole, LdPlayer.Identity);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested) { message = "模擬器探索未完成；繼續讀取節點與自動檢測實際 IP。"; }
            }
            TargetInstance[] mumu = [];
            if (File.Exists(mumuConsole)) {
                try { mumu = await EmulatorCatalog.DiscoverAsync("MuMu", mumuConsole, ct); }
                catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested) { message = "MuMu 清單暫時無法讀取；固定配置仍保留。"; }
            }
            var found = ld.Concat(mumu).Concat(extra.Where(t => t.Processes.All(p => LdPlayer.Identity(p.Pid) == p))).DistinctBy(t => t.Key).ToArray();
            VmwareDiscovered[] vmware;
            try { vmware = online ? await backend.DiscoverVmware(ct) : await VmwareDiscovery.Running(ct); }
            catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested) { vmware = []; }
            return (Targets: found, Vmware: vmware, Message: message);
        }, ct);
        if (ct.IsCancellationRequested) return;
        targets = result.Targets; vmwareDiscovered = result.Vmware; lastDiscovery = DateTimeOffset.Now;
        if (result.Message.Length > 0 && !ruleDialogOpen) StatusText.Text = result.Message;
    }
    private bool NodesOutOfReach => !backend.Online && snapshot?.Proxies.Length == 0 && lastConnectedSnapshot?.Proxies.Length > 0;
    private void RenderSnapshot()
    {
        if (snapshot is null) return;
        var selectedRules = RuleGrid.SelectedItems.Cast<ProxyRuleItem>().Select(r => r.Key).ToHashSet();
        SyncRows(ruleItems, ProxyRules.List(snapshot).ToArray(), r => r.Key, r => r.ToString());
        foreach (var row in ruleItems.ToArray()) if (selectedRules.Contains(row.Key) && !RuleGrid.SelectedItems.Contains(row)) RuleGrid.SelectedItems.Add(row);
        RenderStartup();
        windowRows = BuildWindowRows(snapshot);
        RenderWindowList();
        RenderProxyList();
        // The nodes are kept by the service: while it is away they are not gone, and the last known numbers stay.
        var counted = NodesOutOfReach ? lastConnectedSnapshot! : snapshot;
        ProxyCount.Text = counted.Proxies.Length.ToString();
        ReadyCount.Text = counted.Probes.Count(p => p.Ready && !ProbeTiming.IsStale(p.At, DateTimeOffset.UtcNow) && counted.Proxies.Any(profile => profile.Id == p.ProxyId)).ToString();
        ReadyCount.ToolTip = "最近 30 分鐘內 TCP 與 UDP 皆實測通過的節點數。" + (NodesOutOfReach ? "背景服務未連線，目前顯示上次的結果。" : "");
        ModeText.Text = !backend.Online ? "離線模式" : "服務已連線";
        ModeBadge.ToolTip = !backend.Online ? (lastConnectedSnapshot?.SandboxInstances.Length > 0 ? "背景服務未連線：沙盒遊戲副本目前無法連網（防直連保護）。請到「設定」啟動背景服務。" : "可匯入與檢測節點；安裝背景服務後才能代理窗口。") : snapshot.Diagnostics.EngineRunning ? "代理規則已啟用，實際出口請從目標程式內確認。" : snapshot.Diagnostics.Detail;
        ModeIndicator.Fill = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(!backend.Online ? "#D89A38" : snapshot.Diagnostics.EngineRunning ? "#218552" : "#3563E9"));
        ServiceValue.Text = backend.Online ? "已連線" : "未連線";
        CoreValue.Text = snapshot.Diagnostics.CorePresent ? "已就緒" : "未安裝";
        DriverValue.Text = snapshot.Diagnostics.DriverPresent ? "檔案就緒" : "未安裝";
        DiagnosticsText.Text = $"背景服務：{(backend.Online ? "已連線" : "未連線")}\n原生核心：{(snapshot.Diagnostics.CorePresent ? "已就緒" : "缺少檔案")}\nWinDivert：{(snapshot.Diagnostics.DriverPresent ? "檔案存在，載入結果以核心狀態為準" : "缺少官方驅動檔案")}\n{snapshot.Diagnostics.Detail}\n\nWindows x64／IPv4 TCP、UDP：雷電 NAT、一般程序與子程序、全局代理。\n不同遊戲及模擬器仍需逐一驗收。核心及驅動崩潰時不保證零直連。";
        SetLogText(Logs, string.Join(Environment.NewLine, snapshot.Diagnostics.Logs));
        SetLogText(NetworkEvents, snapshot.FlowEvents.Length == 0 ? "尚無連線事件。啟動遊戲或代理中的程式後會自動收集。" : string.Join(Environment.NewLine, snapshot.FlowEvents.TakeLast(40).Select(e => e.Label)));
        RenderOutages(); RenderUnreachable();
        BatchSandboxButton.Content = SandboxBatchLabel;
        if (MuMuPath.Text != backend.MuMuConsolePath) MuMuPath.Text = backend.MuMuConsolePath;
        AutoStatus.Text = snapshot.AutoProxy.Enabled ? "自動代理已開啟" : "手動模式";
        AutoStatus.ToolTip = snapshot.AutoProxyStatus;
        RenderGlobalProxy();
        StopProbe.IsEnabled = !probeSchedule.Paused && snapshot.Proxies.Length > 0;
        StopProbe.Visibility = probeSchedule.Paused ? Visibility.Collapsed : Visibility.Visible;
        ResumeProbe.Visibility = probeSchedule.Paused ? Visibility.Visible : Visibility.Collapsed;
        RenderWorkspaceCounters();
        ManualProbe.IsEnabled = snapshot.Proxies.Length > 0;
        RenderBulkActions();
        MainRefresh.ToolTip = Pages.SelectedIndex == 2 ? "立即檢測並更新節點" : "重新整理";
        int supplemental = snapshot.Probes.Count(p => p.UdpPending);
        ProbeStateText.Text = probeSchedule.ActiveCount > 0 || probeSchedule.PendingCount > 0 ? $"TCP 檢測中 · {probeSchedule.ActiveCount} 條並行 · 等待 {probeSchedule.PendingCount}" : supplemental > 0 ? $"TCP 已完成 · 背景補測 {supplemental} 條" : probeSchedule.Paused ? "自動檢測已暫停" : "每 30 分鐘複測";
        if (probeStatusPending) {
            if (probeSchedule.ActiveCount > 0 || probeSchedule.PendingCount > 0)
                StatusText.Text = $"TCP 檢測中 · {probeSchedule.ActiveCount} 條並行 · 等待 {probeSchedule.PendingCount} 條";
            else if (supplemental > 0) StatusText.Text = $"TCP 已完成 · 背景補測中（{supplemental} 條）";
            else {
                StatusText.Text = probeStatusIncomplete ? "檢測完成 · 部分節點未完成，可重新檢測。" : "檢測完成";
                probeStatusPending = false;
            }
        }
        ProbeStateText.ToolTip = backend.Online && !snapshot.SupportsLowFrequencyProbes
            ? "清單成功後每 30 分鐘複測、失敗後 5 分鐘重試。目前的背景服務版本較舊，健康檢查較頻繁；" + UiText.ServiceUpdateRequired("降低檢測頻率")
            : "開啟與匯入時檢測一次；成功後 30 分鐘複測，失敗後 5 分鐘重試。需要最新結果可按「立即檢測」。";
    }
    private void RenderProxyList()
    {
        if (snapshot is null) return;
        var selectedProxy = ProxyGrid.SelectedItems.Cast<ProxyRow>().Select(x => x.Profile.Id).ToHashSet();
        var query = ProxySearch.Text.Trim();
        var rows = snapshot.Proxies.Select(p => new ProxyRow(p, snapshot.Probes.FirstOrDefault(x => x.ProxyId == p.Id), snapshot.Bindings.Count(b => b.ProxyId == p.Id && !b.Idle) + windowRows.Count(r => r.Target.Kind == "VMware" && r.Target.Running && r.Node?.Id == p.Id), string.Join("、", snapshot.Bindings.Where(b => b.ProxyId == p.Id).Select(b => b.Name).Concat(windowRows.Where(r => r.Target.Kind == "VMware" && r.Target.Running && r.Node?.Id == p.Id).Select(r => r.Name))), probeSchedule.IsActive(p.Id), probeSchedule.IsQueued(p.Id)) { StaleAtBuild = snapshot.Probes.FirstOrDefault(x => x.ProxyId == p.Id) is { } built && ProbeTiming.IsStale(built.At, DateTimeOffset.UtcNow), Allocation = ProxyAllocation.For(snapshot, p.Id) }).ToArray();
        var visible = rows.Where(r => query.Length == 0 || new[] { r.Name, r.EntryIp, r.Profile.Username, r.Probe?.TcpExit, r.Probe?.UdpExit }.Any(value => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)).ToArray();
        SyncProxyRows(visible);
        foreach (ProxyRow row in proxyItems) if (selectedProxy.Contains(row.Profile.Id) && !ProxyGrid.SelectedItems.Contains(row)) ProxyGrid.SelectedItems.Add(row);
        UpdateProxyDetails();
        ProxyEmpty.Visibility = ProxyGrid.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ProxyEmptyTitle.Text = NodesOutOfReach ? "背景服務未連線" : query.Length > 0 ? "找不到符合的節點" : "匯入你的第一個節點";
        ProxyEmptyHint.Text = NodesOutOfReach ? $"{lastConnectedSnapshot!.Proxies.Length} 個節點仍保存在背景服務，恢復連線後會再列出。" : query.Length > 0 ? "試試其他 IP、帳號或名稱。" : "貼上代理資料，實際 IP 會自動檢測。";
        ProxyListSummary.Text = query.Length > 0 ? $"{ProxyGrid.Items.Count} / {rows.Length} 個節點" : $"{rows.Length} 個節點";
        remainingSummary = ProxyAllocation.TotalRemaining(snapshot, rows.Select(r => r.Allocation)) is { } free ? $" · 還可分配 {free} 個窗口" : "";
        ProxyListSummary.Text += remainingSummary;
        if (ProxyGrid.SelectedItems.Count > 0) ProxyListSummary.Text += $" · 已選 {ProxyGrid.SelectedItems.Count}";
    }
    private string remainingSummary = "";
    private void RenderBulkActions()
    {
        if (snapshot is null) return;
        bool supported = backend.Online && snapshot.SupportsBulkActions;
        ClearAllProxyIps.IsEnabled = !bulkActionPending && snapshot.Proxies.Length > 0 && (!backend.Online || supported);
        ClearAllProxyIps.ToolTip = backend.Online && !supported ? UiText.ServiceUpdateRequired("刪除全部節點") : "刪除全部節點，不受搜尋或選取影響。有節點正在使用時會整批取消。";
        CloseAllProxyProcesses.IsEnabled = !bulkActionPending && supported &&
            (snapshot.Bindings.Any(b => b.Processes.Length > 0 || b.Descendants.Length > 0) || snapshot.Vmware?.Machines.Any(m => m.Process.HasValue && m.ProxyId != Guid.Empty && !m.UseLocalNetwork) == true);
        CloseAllProxyProcesses.ToolTip = !supported ? UiText.ServiceUpdateRequired("關閉所有代理進程") : "結束所有個別綁定的程式及子程序；全局代理與僅使用全局代理的其他程式不受影響。";
    }
    private async void ClearAllProxyIpsClick(object sender, RoutedEventArgs e)
    {
        if (bulkActionPending) return;
        bulkActionPending = true; RenderBulkActions();
        try {
            await Run("", async () => {
                await Refresh(false, skipDiscovery: true);
                int count = snapshot?.Proxies.Length ?? 0;
                if (count == 0) return;
                if (!confirmBulkAction($"刪除全部 {count} 個節點？包含目前搜尋未顯示及未選取的節點，刪除後無法復原。\n\n有節點正分配給窗口或全局代理時會整批取消，請先解除分配；不會關閉程式或自動停用全局代理。", "刪除全部節點")) return;
                StatusText.Text = "正在刪除全部節點…";
                try {
                    var result = await backend.ClearProxyPool();
                    foreach (Guid id in result.RemovedIds) probeSchedule.Invalidate(id);
                    await Refresh(false, skipDiscovery: true);
                    StatusText.Text = $"已刪除全部 {result.RemovedIds.Length} 個節點。";
                } catch { await Refresh(false, skipDiscovery: true); throw; }
            });
        } finally { bulkActionPending = false; RenderBulkActions(); }
    }
    private async void CloseAllProxyProcessesClick(object sender, RoutedEventArgs e)
    {
        if (bulkActionPending) return;
        bulkActionPending = true; RenderBulkActions();
        try {
            await Run("", async () => {
                StatusText.Text = "正在確認個別綁定的程式與子程序…";
                var plan = await backend.PrepareCloseProxyProcesses();
                if (plan.ProcessCount == 0) { StatusText.Text = "目前沒有可關閉的個別代理進程；全局代理保持原設定。"; return; }
                string names = string.Join("\n", plan.Targets.Take(8).Select(t => "• " + t.Name));
                if (plan.Targets.Length > 8) names += $"\n…另 {plan.Targets.Length - 8} 組";
                string vmWarning = plan.Targets.Any(t => t.Key.StartsWith("vmware:", StringComparison.OrdinalIgnoreCase)) ? "VMware 程序會直接結束，請先保存虛擬機工作。" : "";
                if (!confirmBulkAction($"關閉 {plan.Targets.Length} 組個別代理程式及其子程序（目前共 {plan.ProcessCount} 個程序）？\n\n{names}\n\n未儲存的工作可能遺失。{vmWarning}全局代理及僅使用全局代理的其他程式保持運作；代理規則會保留。", "關閉所有代理進程")) { StatusText.Text = "已取消關閉代理進程。"; return; }
                StatusText.Text = "正在關閉個別代理程式與子程序…";
                var result = await backend.CloseProxyProcesses(plan.Token);
                await Refresh(false, skipDiscovery: true); StatusText.Text = result.Message;
                if (result.Unclosed > 0) MessageBox.Show(this, string.Join("\n", result.Processes.Where(p => p.State is "failed" or "skipped").Take(20).Select(p => $"PID {p.Identity.Pid}：{p.Message}")), "部分代理進程未關閉", MessageBoxButton.OK, MessageBoxImage.Information);
            });
        } finally { bulkActionPending = false; RenderBulkActions(); }
    }
    private void RenderGlobalProxy()
    {
        if (snapshot is null) return;
        if (backend.Online) networkReleased = false;
        var state = GlobalProxyDisplay.From(snapshot, backend.Online, lastConnectedSnapshot, !backend.Online && !networkReleased && lastConnectedSnapshot?.GlobalGuarded == true && startup.ServiceCrashed());
        if (backend.Online && snapshot.Diagnostics.ServiceOnline) lastConnectedSnapshot = snapshot;
        static System.Windows.Media.Brush Brush(string color) => new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
        var foreground = Brush(state.Foreground); var background = Brush(state.Background); var border = Brush(state.Border);
        GlobalStatus.Text = GlobalHeading.Text = state.Title;
        GlobalStatus.Foreground = GlobalHeading.Foreground = GlobalBannerIcon.Foreground = GlobalIndicator.Fill = foreground;
        GlobalBadge.Background = GlobalBanner.Background = background;
        GlobalBadge.BorderBrush = GlobalBanner.BorderBrush = border;
        GlobalBadge.ToolTip = GlobalBanner.ToolTip = state.Detail;
        GlobalBanner.Visibility = state.ShowBanner ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(GlobalBanner, state.Title + "。" + state.Hint);
        RenderExpiryNotices();
        GlobalHint.Text = state.Hint; GlobalNodeName.Text = state.NodeName;
        GlobalNodeDetails.Visibility = state.ShowNode ? Visibility.Visible : Visibility.Collapsed;
        GlobalExitLabel.Text = state.ExitLabel; GlobalExitIp.Text = state.ExitIp; GlobalExitIp.ToolTip = state.ExitHint;
        GlobalAccountPort.Text = state.AccountPort; GlobalEntryIp.Text = state.EntryIp;
        GlobalRemotePolicy.Text = state.RemotePolicy; GlobalLanPolicy.Text = state.LanPolicy;
        UpdateGlobalDuration();
        GlobalRemotePolicy.Foreground = state.RemotePolicy.Contains("待", StringComparison.Ordinal) ? Brush("#A36D14") : foreground;
        GlobalPolicies.Visibility = state.RemotePolicy.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        StopGlobal.IsEnabled = state.CanStop; StopGlobalBanner.IsEnabled = state.CanStop || state.CanRelease; canReleaseNetwork = state.CanRelease;
        StopGlobalBanner.Content = state.CanRelease ? "恢復本地網路" : "切換本地網路";
        StopGlobalBanner.ToolTip = state.CanRelease ? "解除背景服務中斷時的外網封鎖，需要管理員授權。" : "停用全局代理，指定窗口代理規則仍繼續運作。";
        ManageGlobal.IsEnabled = backend.Online && snapshot.Proxies.Length > 0;
        GlobalProxyButton.Content = snapshot.GlobalProxy.Enabled && backend.Online ? "全局設定" : "全局代理";
        TargetEmptyTitle.Text = WindowFilter.SelectedIndex == 0 ? "目前沒有執行中的窗口" : "尚無管理中的窗口";
        TargetEmptyHint.Text = snapshot.GlobalProxy.Enabled ? "全局模式會依上方狀態處理其餘程式流量。" : "已儲存設定可在「規則管理」查看；切換「全部窗口」可看未啟動項目。";
        Title = state.ShowBanner ? "xa sk5 · " + state.Title : "xa sk5";
        UpdateSummaryCards();
        ObserveProblems(state);
    }
    private void RenderExpiryNotices()
    {
        bool connected = snapshot is not null && backend.Online && snapshot.Diagnostics.ServiceOnline;
        var notices = connected ? ProxyExpiryNotice.Collect(snapshot!, DateOnly.FromDateTime(DateTime.Today)) : [];
        ExpiryText.Text = ProxyExpiryNotice.Summary(notices);
        ExpiryBanner.Visibility = notices.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!connected) return;
        notifiedExpirations.IntersectWith(notices.Select(n => (n.Id, n.Date, n.Stage)));
        var fresh = notices.Where(n => notifiedExpirations.Add((n.Id, n.Date, n.Stage))).ToArray();
        if (fresh.Length == 0) return;
        const string title = "xa sk5 節點到期提醒";
        string text = ProxyExpiryNotice.Summary(fresh);
        if (backgroundNotification is not null) backgroundNotification(title, text, 8000);
        else if (integrateShell) tray.ShowBalloonTip(8000, title, text, System.Windows.Forms.ToolTipIcon.Warning);
    }
    private void UpdateGlobalDuration() => GlobalDuration.Text = GlobalProxyDisplay.Duration(snapshot, backend.Online, DateTimeOffset.UtcNow);
    // Narrow windows drop the least important columns instead of squeezing every address beyond recognition.
    private void ListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || sender is not DataGrid grid) return;
        DataGridColumn[] expendable = grid == TargetGrid ? [TargetEntryColumn, TargetDurationColumn, TargetTrafficColumn, TargetAccountColumn] : grid == RuleGrid ? [RuleMembersColumn, RuleAllocationColumn] : [ProxyLatencyColumn];
        static double Needed(IEnumerable<DataGridColumn> columns) => columns.Sum(c => c.Width.IsAbsolute ? c.Width.Value : Math.Max(c.MinWidth, 80));
        var shown = grid.Columns.ToList();
        foreach (var column in expendable) if (Needed(shown) > grid.ActualWidth - 14) shown.Remove(column);
        if (expendable.All(c => c.Visibility == (shown.Contains(c) ? Visibility.Visible : Visibility.Collapsed))) return;
        foreach (var column in expendable) column.Visibility = shown.Contains(column) ? Visibility.Visible : Visibility.Collapsed;
        // The grid has squeezed the columns that stay before this runs; give them their widths back once it has settled.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => {
            foreach (var column in shown.Where(c => c.Width.IsAbsolute)) { double width = column.Width.Value; column.Width = DataGridLength.SizeToHeader; column.Width = new DataGridLength(width); }
        }));
    }
    private void WorkspaceSizeChanged(object sender, SizeChangedEventArgs e) { UpdateSummaryCards(); if (UnreachableBanner is not null) RenderUnreachable(); }
    private void UpdateSummaryCards()
    {
        if (SummaryCards is null || Pages is null || GlobalBanner is null) return;
        // Small screens: give the table the room instead of the subtitle and summary cards.
        PageSubtitle.Visibility = Workspace.ActualHeight is > 0 and < 600 ? Visibility.Collapsed : Visibility.Visible;
        TargetEmptyIcon.Visibility = PageSubtitle.Visibility;
        SummaryCards.Visibility = Pages.SelectedIndex == 3 || Workspace.ActualHeight is > 0 and < 560 || GlobalBanner.Visibility == Visibility.Visible && Workspace.ActualHeight is > 0 and < 650 ? Visibility.Collapsed : Visibility.Visible;
    }
    private static string Size(long n) => n >= 1048576 ? $"{n / 1048576d:F1} MB" : $"{n / 1024d:F1} KB";
    private void WindowFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TargetGrid is null || RuleGrid is null || RuntimePicker is null || TargetCountLabel is null) return;
        RenderWindowList(); RenderWorkspaceCounters();
    }
    private void RenderWindowList()
    {
        var selected = TargetGrid.SelectedItems.Cast<TargetRow>().Select(r => r.Target.Key).ToHashSet();
        SyncRows(targetItems, windowRows.Where(r => WindowFilter.SelectedIndex == 1 || r.Target.Running && !r.Idle).ToArray(), r => r.Target.Key, TargetSignature);
        foreach (TargetRow row in targetItems) if (selected.Contains(row.Target.Key) && !TargetGrid.SelectedItems.Contains(row)) TargetGrid.SelectedItems.Add(row);
        TargetEmpty.Visibility = TargetGrid.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TargetSelectionChanged(this, null!);
    }
    private void RenderWorkspaceCounters()
    {
        bool rules = Pages.SelectedIndex == 1;
        RuleEmpty.Visibility = RuleGrid.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TargetCountLabel.Text = rules ? "已儲存規則" : WindowFilter.SelectedIndex == 0 ? "執行中窗口" : "全部窗口";
        TargetCount.Text = (rules ? RuleGrid.Items.Count : TargetGrid.Items.Count).ToString();
        RuleListSummary.Text = $"共 {RuleGrid.Items.Count} 條規則 · 右鍵可啟動沙盒、編輯或刪除規則";
        int idle = windowRows.Count(r => r.Idle);
        AutoStatus.Text = $"{TargetGrid.Items.Count} 個窗口 ·{(idle > 0 && WindowFilter.SelectedIndex == 0 ? $" 另有 {idle} 個遊戲已關閉、仍在背景的登入器（不佔名額）·" : "")} 每 5 秒更新 · 虛擬機顯示目前分配的節點，客體內實際 IP 仍需核對 · 右鍵或按兩下可分配節點";
    }
    private void TargetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EnableTargetAction is null) return;
        var selected = TargetGrid.SelectedItems.Cast<TargetRow>().ToArray();
        EnableTargetAction.IsEnabled = PauseTargetAction.IsEnabled = UnbindTargetAction.IsEnabled = selected.Length > 0 && selected.All(r => r.Target.Kind is not ("VMware" or "Sandbox" or "Browser"));
        RuntimeBind.IsEnabled = selected.Length > 0 && (selected.All(r => r.Target.Kind == "VMware") || selected.All(r => r.Target.Kind != "VMware"));
        RuntimeBind.Content = selected.Length > 0 && selected.All(r => r.Target.Kind == "VMware") ? "調整 VM 節點" : "分配節點";
    }
    private TargetRow[] BuildWindowRows(Snapshot state)
    {
        var colors = InstanceWindows.KeyColors(state);
        return WindowInventory.List(state, vmwareDiscovered).Select(item => {
        var target = item.Target; var binding = state.Bindings.FirstOrDefault(b => b.TargetKey == target.Key);
        var profile = state.Proxies.FirstOrDefault(p => p.Id == item.ProxyId); var probe = state.Probes.FirstOrDefault(p => p.ProxyId == item.ProxyId);
        string line = item.UseLocalNetwork ? "本地網路" : profile is null ? item.Rule == "未設定規則" ? "未納管" : "尚未分配" : profile.Name.Length > 0 ? profile.Name : profile.Endpoint;
        if (target.Kind == "VMware" && item.State.Contains("未代理") && (profile is not null || item.UseLocalNetwork)) line = "預定 · " + line;
        return new TargetRow(target, target.Name + (EmulatorCatalog.IsEmulator(target.Kind) ? $"  #{target.Index}" : target.Kind == "GameGroup" ? $"（{target.Processes.Length} 個成員）" : binding is { IncludeChildren: true, Descendants.Length: > 0 } ? $"（含 {binding.Descendants.Length} 個子程序）" : ""), line,
            item.UseLocalNetwork ? "本地出口待核對" : probe?.ExitLabel ?? "未驗證", item.State, item.Sent is { } sent && item.Received is { } received ? $"{Size(sent)} / {Size(received)}" : "—", probe is null ? "未檢測" : $"{(probe.Tcp ? "通過" : "失敗")} / {(probe.Udp ? "通過" : "失敗")}") {
            ConnectedAt = item.State.Contains("未代理") || item.State.Contains("封鎖") ? null : item.ConnectedAt,
            Connections = item.TcpConnections.HasValue ? $"{item.TcpConnections} / {item.UdpAssociations}" : "—", Members = item.Detail + "\n規則：" + item.Rule,
            Node = profile is null ? null : new ProxyNodeDisplay(profile, probe), AccountPort = profile is null ? "—" : new ProxyNodeDisplay(profile, probe).AccountPort, EntryIp = profile?.Host ?? "—", InstanceDetail = item.InstanceDetail,
            Color = colors.GetValueOrDefault(target.Key), Idle = binding?.Idle == true
        };
    }).ToArray();
    }

    private void EditRuleClick(object sender, RoutedEventArgs e)
    {
        if (RuleGrid.SelectedItems.Count != 1 || RuleGrid.SelectedItem is not ProxyRuleItem rule) return;
        if (BrowserIdFromKey(rule.Key) is { } browserId) { _ = OpenBrowsersGuarded(browserId); return; }
        if (rule.Key == "vmware") VmwareClick(sender, e);
        else if (rule.Key.StartsWith("sandbox:", StringComparison.Ordinal)) _ = OpenSandboxGuarded(rule.Key);
        else if (rule.Key == "automatic") AutoProxyClick(sender, e);
        else {
            WindowFilter.SelectedIndex = 1; SelectWorkspace(0); TargetGrid.UnselectAll();
            TargetGrid.SelectedItem = TargetGrid.Items.Cast<TargetRow>().FirstOrDefault(r => rule.Key == "binding:" + r.Target.Key);
            BindClick(sender, e);
        }
    }
    private void RuleGridRightMouseDown(object sender, MouseButtonEventArgs e)
    {
        ruleContextFromPointer = true; ruleContextOnRow = false;
        for (var source = e.OriginalSource as DependencyObject; source is not null && source != RuleGrid;) {
            if (source is DataGridRow row && row.Item is ProxyRuleItem item) {
                ruleContextOnRow = true;
                if (!RuleGrid.SelectedItems.Contains(item)) { RuleGrid.UnselectAll(); RuleGrid.SelectedItem = item; }
                // Prevent DataGrid's default right-button handling from collapsing
                // an existing Ctrl/Shift selection after our preview handler.
                e.Handled = true; break;
            }
            source = source is FrameworkContentElement content ? content.Parent :
                source is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D ? System.Windows.Media.VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
    }
    private void RuleGridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Apps || e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift) ruleContextFromPointer = false;
        if (e.Key == Key.Delete && !busy && RuleGrid.SelectedItem is ProxyRuleItem item) { contextRuleKey = item.Key; DeleteRuleClick(sender, e); e.Handled = true; }
        if (e.Key == Key.Enter && RuleGrid.SelectedItem is ProxyRuleItem) { EditRuleClick(sender, e); e.Handled = true; }
    }
    private void RuleContextOpening(object sender, ContextMenuEventArgs e)
    {
        if (ruleContextFromPointer && !ruleContextOnRow || RuleGrid.SelectedItem is not ProxyRuleItem item) { contextRuleKey = null; contextRuleKeys = []; e.Handled = true; }
        else {
            contextRuleKeys = RuleGrid.Items.Cast<ProxyRuleItem>().Where(RuleGrid.SelectedItems.Contains).Select(r => r.Key).ToArray();
            bool single = contextRuleKeys.Length == 1;
            contextRuleKey = single ? item.Key : null;
            ContextEditRule.IsEnabled = single && !busy;
            bool sandbox = contextRuleKeys.Length > 0 && contextRuleKeys.All(key => snapshot?.SandboxInstances.Any(p => p.TargetKey == key) == true);
            bool browser = contextRuleKeys.Length > 0 && contextRuleKeys.All(key => snapshot?.BrowserInstances.Any(p => p.TargetKey == key) == true);
            ContextDeleteRule.IsEnabled = !busy && (single || sandbox || browser); // several instances can be removed together
            ContextDeleteRule.Header = sandbox ? "移除實例／清理資料…" : browser ? "移除瀏覽器實例…" : "刪除此規則";
            ContextStartSandbox.Visibility = ContextStopSandbox.Visibility = sandbox || browser ? Visibility.Visible : Visibility.Collapsed;
            ContextStartSandbox.Header = browser ? (single ? "啟動此瀏覽器實例" : $"啟動選取的 {contextRuleKeys.Length} 個瀏覽器實例")
                : single ? "啟動此實例" : $"啟動選取的 {contextRuleKeys.Length} 個實例（間隔 {SandboxLaunchIntervalSeconds} 秒）";
            ContextStopSandbox.Header = browser ? (single ? "關閉此瀏覽器實例" : $"關閉選取的 {contextRuleKeys.Length} 個瀏覽器實例")
                : single ? "停止此實例" : $"停止選取的 {contextRuleKeys.Length} 個實例";
            ContextStartSandbox.IsEnabled = ContextStopSandbox.IsEnabled = !backend.SandboxLaunchBusy && !busy;
        }
        ruleContextFromPointer = false;
    }
    private void RuleSelectionChanged(object sender, SelectionChangedEventArgs e)
    { if (EditSelectedRule is not null) EditSelectedRule.IsEnabled = RuleGrid.SelectedItems.Count == 1; }
    private async void DeleteRuleClick(object sender, RoutedEventArgs e)
    {
        string? key = contextRuleKey; if (key is null) return;
        // Several sandbox or browser instances: open their removal window with all of them selected.
        var keys = contextRuleKeys.Length > 1 ? contextRuleKeys : [key];
        if (keys.Length > 1) {
            var boxes = keys.Select(k => k.StartsWith("sandbox:", StringComparison.Ordinal) && Guid.TryParseExact(k[8..], "N", out var g) ? g : (Guid?)null).ToArray();
            if (boxes.All(g => g is not null)) { var many = new SandboxStorageWindow(backend, null, boxes.Select(g => g!.Value)) { Owner = this }; many.ShowDialog(); await Run("", () => Refresh(false, skipDiscovery: true), showError: false); return; }
            var browsers = keys.Select(BrowserIdFromKey).ToArray();
            if (browsers.All(g => g is not null)) { await OpenBrowsersGuarded(null, browsers.Select(g => g!.Value).ToArray()); return; }
            return;
        }
        if (RuleGrid.SelectedItems.Count != 1 || (RuleGrid.SelectedItem as ProxyRuleItem)?.Key != key) return;
        if (key.StartsWith("sandbox:", StringComparison.Ordinal) && Guid.TryParseExact(key[8..], "N", out var id)) {
            var dialog = new SandboxStorageWindow(backend, id) { Owner = this }; dialog.ShowDialog(); await Run("", () => Refresh(false, skipDiscovery: true), showError: false); return;
        }
        if (BrowserIdFromKey(key) is { } browserId) { _ = OpenBrowsersGuarded(browserId); return; } // removal deletes files first, in the browser window
        if (!ConfirmRuleDelete(key)) return;
        await Run("正在刪除規則…", async () => { await backend.DeleteRule(key); await Refresh(false, skipDiscovery: true); StatusText.Text = "規則已刪除。"; });
    }
    private void Navigate(object sender, RoutedEventArgs e)
    {
        SelectWorkspace(int.Parse((string)((Button)sender).Tag));
    }
    private void SelectWorkspace(int index)
    {
        Pages.SelectedIndex = index;
        foreach (var button in SidebarNavigation.Children.OfType<Button>()) {
            bool active = int.Parse((string)button.Tag) == index;
            button.Background = active ? (System.Windows.Media.Brush)FindResource("SoftBlue") : System.Windows.Media.Brushes.Transparent;
            button.Foreground = (System.Windows.Media.Brush)FindResource(active ? "Accent" : "Muted");
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
        preferences.LastPage = index;
        PageTitle.Text = new[] { "窗口列表", "規則管理", "代理與檢測", "設定" }[index];
        PageSubtitle.Text = new[] { "正在執行的窗口、虛擬機與目前使用的節點。", "已儲存的分配規則、網路準備與啟用狀態。", "節點、實際 IP 與連線狀態。", "服務、模擬器與資料。" }[index];
        RenderWorkspaceCounters();
        UpdateSummaryCards();
        MainRefresh.ToolTip = index == 2 ? "立即檢測並更新節點" : "重新整理";
    }
    private async void RefreshClick(object sender, RoutedEventArgs e)
    {
        bool probe = Pages.SelectedIndex == 2;
        await Run("正在重新整理…", () => Refresh(!probe));
        if (probe) RequestManualProbe();
    }
    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        if (ShowImportDialog() is { } inspection) await Run("正在匯入…", () => ImportInspected(inspection));
    }
    private async void ImportFileClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "代理清單|*.txt;*.csv|所有檔案|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        ImportInspection inspection;
        try {
            if (new FileInfo(dialog.FileName).Length > 1024 * 1024) { MessageBox.Show(this, "檔案超過 1 MB，請分批匯入。", "匯入節點", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            inspection = ProxyImport.Inspect(await File.ReadAllTextAsync(dialog.FileName));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            MessageBox.Show(this, "無法讀取檔案：" + ex.Message + "\n若檔案正在 Excel 等程式中開啟，請先關閉再匯入。", "匯入節點", MessageBoxButton.OK, MessageBoxImage.Warning); return;
        }
        if (inspection.Valid.Count == 0) { MessageBox.Show(this, inspection.InvalidRows.Length == 0 ? "檔案中沒有節點資料。" : $"沒有可匯入的節點：第 {RowList(inspection.InvalidRows)} 行格式不正確。", "匯入節點", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (inspection.InvalidRows.Length > 0 && !confirmBulkAction($"第 {RowList(inspection.InvalidRows)} 行格式不正確，會略過。\n\n要匯入其餘 {inspection.Valid.Count} 個有效節點嗎？", "匯入節點")) return;
        await Run("正在匯入…", () => ImportInspected(inspection));
    }
    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "CSV|*.csv", FileName = "xa-sk5-proxies.csv" };
        if (dialog.ShowDialog(this) == true) await Run("正在匯出…", async () => await File.WriteAllTextAsync(dialog.FileName, await backend.Export()));
    }
    private async void DeleteClick(object sender, RoutedEventArgs e) => await DeleteProxies(ProxyGrid.SelectedItems.Cast<ProxyRow>().Select(row => row.Profile.Id).ToArray());
    private Task DeleteProxies(Guid[] ids) => !ConfirmProxyDelete(ids) ? Task.CompletedTask : Run("正在刪除…", async () => {
        try { foreach (var id in ids) await backend.Delete(id); }
        finally { await Refresh(false, skipDiscovery: true); }
    });
    private async void ContextDeleteProxyClick(object sender, RoutedEventArgs e) => await DeleteProxies(contextProxyIds.ToArray());
    private void ContextProbeProxyClick(object sender, RoutedEventArgs e)
    {
        probeSchedule.Request(contextProxyIds); RenderSnapshot(); StartProbeWorker();
    }
    private async void ContextEditProxyClick(object sender, RoutedEventArgs e)
    {
        if (contextProxyIds.Length != 1 || snapshot?.Proxies.FirstOrDefault(p => p.Id == contextProxyIds[0]) is not { } profile) return;
        var dialog = new ProxyEditWindow(profile) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Request is not { } request) return;
        await Run("正在儲存節點…", async () => {
            bool changed = await backend.Edit(request);
            if (changed) {
                foreach (var pair in probeRequests.Where(pair => pair.Key.ProxyId == profile.Id).ToArray()) pair.Value.Cancel();
                probeSchedule.Invalidate(profile.Id);
                if (snapshot is not null) snapshot = snapshot with { Probes = snapshot.Probes.Where(p => p.ProxyId != profile.Id).ToArray() };
            }
            await Refresh(false, skipDiscovery: true);
            if (changed) { probeSchedule.Request([profile.Id]); RenderSnapshot(); StartProbeWorker(); }
            StatusText.Text = changed ? "節點已儲存，正在重新檢測。" : "節點已儲存。";
        });
    }
    private void StartProbeWorker()
    {
        if (probeWorkerRunning || lifetime.IsCancellationRequested || probeSchedule.PendingCount == 0) return;
        probeWorkerRunning = true;
        _ = ProcessProbeQueue();
    }
    private async Task ProcessProbeQueue()
    {
        var running = new HashSet<Task>();
        try {
            while (!lifetime.IsCancellationRequested) {
                while (running.Count < probeSchedule.MaxConcurrent && probeSchedule.TryStart(out var job)) running.Add(CheckProxy(job));
                if (running.Count == 0) break;
                var completed = await Task.WhenAny(running); running.Remove(completed); await completed;
                await Task.Yield();
            }
        }
        finally {
            await Task.WhenAll(running);
            probeWorkerRunning = false;
            StopProbe.IsEnabled = !probeSchedule.Paused && snapshot?.Proxies.Length > 0;
            if (!lifetime.IsCancellationRequested && probeSchedule.PendingCount > 0) StartProbeWorker();
        }
    }
    private async Task CheckProxy(ProbeJob job)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        probeRequests.Add(job, request);
        bool ready = false, serviceBusy = false;
        ProbeResult? measured = null;
        try {
            StopProbe.IsEnabled = true;
            if (!probeStatusPending) probeStatusIncomplete = false;
            probeStatusPending = true;
            RenderSnapshot();
            var result = await backend.Probe(job.ProxyId, request.Token);
            measured = result;
            request.Token.ThrowIfCancellationRequested();
            ready = result.UdpPending ? result.Tcp : result.Ready;
            if (probeSchedule.IsCurrent(job) && snapshot is not null) {
                snapshot = snapshot with { Probes = snapshot.Probes.Where(p => p.ProxyId != job.ProxyId).Append(result).ToArray() };
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (ServiceBusyException) { serviceBusy = true; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { probeStatusIncomplete = true; }
        finally {
            probeRequests.Remove(job);
            probeSchedule.Complete(job, ready, DateTimeOffset.UtcNow, measured?.CheckId ?? Guid.Empty, measured?.UdpPending ?? false);
        }
        if (serviceBusy && !lifetime.IsCancellationRequested) _ = RetryProbeSoon(job.ProxyId);
        if (!lifetime.IsCancellationRequested) RenderSnapshot();
    }
    // The service turned the check away because many checks were already running: that is not a
    // failed node, so ask again shortly instead of waiting for the 5-minute failure interval.
    private async Task RetryProbeSoon(Guid id)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(3), lifetime.Token); } catch (OperationCanceledException) { return; }
        probeSchedule.Request([id]); StartProbeWorker();
    }
    private void StopProbeClick(object sender, RoutedEventArgs e) { probeSchedule.Stop(); RenderSnapshot(); StatusText.Text = "自動檢測已暫停；目前檢測完成後停止，仍可按「立即檢測」。"; }
    private void ResumeProbeClick(object sender, RoutedEventArgs e)
    {
        probeSchedule.Resume();
        if (snapshot is not null) probeSchedule.Synchronize(backend.Online ? "service" : "local", snapshot.Proxies.Select(p => p.Id), DateTimeOffset.UtcNow);
        RenderSnapshot(); StartProbeWorker(); StatusText.Text = "已恢復自動檢測；成功節點每 30 分鐘複測。";
    }
    private void ProxySearchChanged(object sender, TextChangedEventArgs e) { if (ProxyGrid is null) return; searchTimer.Stop(); searchTimer.Start(); }
    private void ProxyPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Keep a usable table above the expanded details at the minimum window size.
        if (ProxyDetailScroll is not null) ProxyDetailScroll.MaxHeight = Math.Clamp((e.NewSize.Height - 280) / 2, 60, 180);
    }
    private void ProxySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateProxyDetails();
        if (ProxyListSummary is not null && snapshot is not null) {
            ProxyListSummary.Text = ProxySearch.Text.Trim().Length > 0 ? $"{ProxyGrid.Items.Count} / {snapshot.Proxies.Length} 個節點" : $"{snapshot.Proxies.Length} 個節點";
            ProxyListSummary.Text += remainingSummary;
            if (ProxyGrid.SelectedItems.Count > 0) ProxyListSummary.Text += $" · 已選 {ProxyGrid.SelectedItems.Count}";
        }
    }
    private void ProxyGridMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Keep WPF's Ctrl/Shift multi-selection, column sorting and scrollbar input intact.
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        DataGridRow? row = null;
        for (var source = e.OriginalSource as DependencyObject; source is not null && source != ProxyGrid;) {
            if (source is System.Windows.Controls.Primitives.ScrollBar or System.Windows.Controls.Primitives.Thumb or
                System.Windows.Controls.Primitives.DataGridColumnHeader or System.Windows.Controls.Primitives.DataGridColumnHeadersPresenter) return;
            if (source is DataGridRow found) { row = found; break; }
            source = source is FrameworkContentElement content ? content.Parent :
                source is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D ? System.Windows.Media.VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        if (row is null && ProxyGrid.SelectedItems.Count > 0) { ProxyGrid.UnselectAll(); e.Handled = true; }
        else if (row?.IsSelected == true) { ProxyGrid.SelectedItems.Remove(row.Item); e.Handled = true; }
    }
    private void ProxyGridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Apps || e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift) contextFromPointer = false;
        if (e.Key == Key.Escape && ProxyGrid.SelectedItems.Count > 0) { ProxyGrid.UnselectAll(); e.Handled = true; }
        if (e.Key == Key.Delete && !busy && ProxyGrid.SelectedItems.Count > 0) { DeleteClick(sender, e); e.Handled = true; }
    }
    private void ProxyGridRightMouseDown(object sender, MouseButtonEventArgs e)
    {
        contextFromPointer = true; contextOnRow = false;
        for (var source = e.OriginalSource as DependencyObject; source is not null && source != ProxyGrid;) {
            if (source is DataGridRow row && row.Item is ProxyRow item) {
                contextOnRow = true;
                if (!row.IsSelected) { ProxyGrid.UnselectAll(); ProxyGrid.SelectedItem = item; }
                row.Focus(); break;
            }
            source = source is FrameworkContentElement content ? content.Parent :
                source is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D ? System.Windows.Media.VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
    }
    private void ProxyContextOpening(object sender, ContextMenuEventArgs e)
    {
        if (busy || contextFromPointer && !contextOnRow || ProxyGrid.SelectedItems.Count == 0) { contextProxyIds = []; e.Handled = true; contextFromPointer = false; return; }
        contextProxyIds = ProxyGrid.SelectedItems.Cast<ProxyRow>().Select(row => row.Profile.Id).ToArray();
        ContextDeleteProxy.IsEnabled = ContextProbeProxy.IsEnabled = true;
        ContextEditProxy.IsEnabled = contextProxyIds.Length == 1;
        ContextEditProxy.ToolTip = contextProxyIds.Length == 1 ? "修改連入 IP、端口、帳密與到期時間" : "一次選取一個節點進行修改";
        contextFromPointer = false;
    }
    private void ClearProxySelectionClick(object sender, RoutedEventArgs e) => ProxyGrid.UnselectAll();
    private void UpdateProxyDetails()
    {
        if (ClearProxySelection is not null) ClearProxySelection.Visibility = ProxyGrid.SelectedItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (ProxyDetails is null || ProxyDetailCard is null) return;
        ProbeSelected.IsEnabled = DeleteSelected.IsEnabled = ProxyGrid.SelectedItems.Count > 0;
        if (ProxyGrid.SelectedItem is not ProxyRow row) { ProxyDetailCard.Visibility = Visibility.Collapsed; return; }
        ProxyDetailCard.Visibility = Visibility.Visible;
        ProxyDetailTitle.Text = $"節點詳情 · {(row.Profile.Username.Length == 0 ? row.Name : row.Profile.Username)}";
        var p = row.Probe;
        ProxyFacts.ItemsSource = new[] {
            new DetailFact("TCP 實際 IP", p?.TcpExit ?? "未驗證"), new DetailFact("UDP 實際 IP", row.UdpExit), new DetailFact("連接帳號／端口", row.AccountPort),
            new DetailFact("連入 IP", row.EntryIp), new DetailFact("到期時間", row.Expiration), new DetailFact("檢測時間", row.CheckedAt.Length == 0 ? "—" : row.CheckedAt),
            new DetailFact("連線／驗證", $"{row.Reachable} / {row.Auth}"), new DetailFact("TCP / UDP", $"{row.Tcp} / {row.Udp}"),
            new DetailFact("入口 TCP 連線", Ms(p?.ConnectLatencyMs)), new DetailFact("TCP 檢測耗時", Ms(p?.LatencyMs)), new DetailFact("UDP 往返", Ms(p?.UdpLatencyMs)),
            new DetailFact("名稱", row.Name), new DetailFact("所在地／業者", p?.Location is { } location ? $"{location.Label} · {location.Isp}" : "—"), new DetailFact("已分配窗口", row.Count == 0 ? "—" : row.Owners), new DetailFact("剩餘分配", row.Allocation.Detail)
        };
        ProxyDetails.Text = p?.Message ?? "尚未檢測；此節點已加入自動檢測佇列。";
        ProxyDetails.ToolTip = p?.LocationMessage;
    }
    private static string Ms(long? value) => value.HasValue ? $"{value} ms" : "—";
    public sealed record DetailFact(string Label, string Value);
    private void RequireProcessHandoffSupport()
    {
        if (snapshot?.SupportsProcessHandoffs != true) throw new InvalidOperationException(UiText.ServiceUpdateRequired("接續遊戲與子程序"));
    }
    private void RequireServiceVersion(Version minimum, string feature)
    {
        if (!backend.Online || !Version.TryParse(snapshot?.Diagnostics.Version.Split(' ')[0], out var version) || version < minimum)
            throw new InvalidOperationException(UiText.ServiceVersionRequired(feature, minimum, backend.Online ? snapshot?.Diagnostics.Version : null));
    }
    private async void GlobalProxyClick(object sender, RoutedEventArgs e) {
        var state = snapshot ?? backend.EditorState;
        if (state.Proxies.Length == 0) { StatusText.Text = "請先匯入代理。"; return; }
        var dialog = new GlobalProxyWindow(state.Proxies, state.GlobalProxy, state.Probes, serviceVersion: backend.Online ? state.Diagnostics.Version : null, remoteBypassSupported: backend.Online ? state.SupportsRemoteControlBypass : null, state: state) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Settings is null) return;
        await Run("正在套用全局代理…", async () => {
            await Refresh(false, skipDiscovery: true); RequireServiceVersion(new(0, 1, 9), "全局代理");
            try { await backend.Act("setGlobalProxy", dialog.Settings); }
            finally { await Refresh(false, skipDiscovery: true); }
        });
    }
    // The block a dead service left behind was lifted here; the banner says so until the service is back.
    private bool networkReleased, canReleaseNetwork;
    private async void StopGlobalClick(object sender, RoutedEventArgs e)
    {
        if (!canReleaseNetwork) {
            if (!confirmBulkAction("停用全局代理？其餘程式會改用這台電腦的真實 IP，請先關閉遊戲。\n\n指定窗口的代理規則不受影響。", "切換本地網路")) return;
            await Run("正在停用全局代理…", async () => {
                if (snapshot is null) return;
                await backend.Act("setGlobalProxy", snapshot.GlobalProxy with { Enabled = false }); await Refresh(false);
            });
            return;
        }
        if (!confirmBulkAction("恢復本地網路？所有程式會改用這台電腦的真實 IP，請先關閉遊戲。\n\n背景服務重新啟動後，全局代理會再次生效。", "恢復本地網路")) return;
        await Run("正在恢復本地網路…", async () => { await startup.ReleaseNetworkAsync(); networkReleased = true; await Refresh(false, skipDiscovery: true); });
    }
    // Programs of the rule with a window that were running before it applied; a rule that already covered them changes nothing.
    private static int OpenBeforeRule(AutoProxyRule rule, Snapshot state)
    {
        var managed = state.Bindings.SelectMany(b => b.Processes.Concat(b.Descendants)).ToHashSet();
        var open = ProcessCatalog.List(Path.GetFileName(rule.Pattern)).Where(t => AutoProxyPlanner.Matches(t, rule) && !t.Processes.Any(managed.Contains)).ToArray();
        return open.Count(t => InstanceWindows.HasWindow(ProcessCatalog.WithChildren(t.Processes)));
    }
    private async void AutoProxyClick(object sender, RoutedEventArgs e)
    {
        if (ruleDialogOpen || closingService || quitting) return;
        ruleDialogOpen = true;
        try {
            // Opening an editor uses the last rendered state. Discovery and service health checks
            // can take seconds; neither may hold the editor behind the main-window work queue.
            var state = snapshot ?? backend.EditorState;
            var dialog = new AutoProxyWindow(state.AutoProxy, backend.ConsolePath, state.Proxies.Length,
                state.Proxies, state.Probes, state.Targets, backend.MuMuConsolePath, state.Bindings) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            if (dialog.VmwareRequested) { await OpenVmware(); return; }
            if (dialog.SandboxRequested) { await OpenSandbox(dialog.SandboxLauncherPath); return; }
            if (dialog.Rule is null) return;
            await Run("正在儲存自動分配規則…", async () => {
            // Refresh capabilities before applying, without waiting for emulator/VM discovery.
            await Refresh(false, skipDiscovery: true);
            if (dialog.Rule.Kind is "Emulator" or "EmulatorSequence") {
                backend.MuMuConsolePath = dialog.MuMuConsolePath;
                backend.ConsolePath = dialog.LdConsolePath;
                targets = dialog.DiscoveredTargets.Concat(targets).DistinctBy(t => t.Key).ToArray();
                snapshot = await backend.Snapshot(targets);
                bool applied = await backend.ConfigureAutomatic(dialog.Rule);
                await Refresh(false, skipDiscovery: true);
                SelectWorkspace(1);
                if (!applied) MessageBox.Show(this, "模擬器配置已儲存在本機。" + UiText.ServiceUpdateRequired("套用此模擬器配置") + "更新後開啟「自動代理規則」按「儲存配置」即可；現有代理繼續執行。", "配置已儲存", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (dialog.Rule.IncludeChildren) RequireProcessHandoffSupport();
            string serviceVersionText = snapshot?.Diagnostics.Version.Split(' ')[0] ?? "";
            if (dialog.Rule.Kind == "GameGroup") RequireServiceVersion(new(0, 1, 6), "遊戲組");
            RequireServiceVersion(new(0, 1, 3), "自動代理規則");
            var alreadyOpen = dialog.Rule.Kind == "Process" ? await Task.Run(() => OpenBeforeRule(dialog.Rule, state)) : 0;
            await backend.ConfigureAutomatic(dialog.Rule); await Refresh(false, skipDiscovery: true); SelectWorkspace(1);
            if (alreadyOpen > 0) MessageBox.Show(this, $"規則已啟用。\n\n「{Path.GetFileName(dialog.Rule.Pattern)}」在儲存規則前就已經開著（{alreadyOpen} 個），原本的連線會中斷。\n請關閉遊戲與登入器，再重新開啟，就會從登入開始使用節點 IP。", "請重新開啟遊戲", MessageBoxButton.OK, MessageBoxImage.Information);
            });
        }
        catch (Exception ex) { StatusText.Text = ex.Message; MessageBox.Show(this, ex.Message, "自動代理規則", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { ruleDialogOpen = false; }
    }
    private async void VmwareClick(object sender, RoutedEventArgs e) {
        if (closingService || quitting) return;
        try { await OpenVmware(); } catch (Exception ex) { StatusText.Text = ex.Message; }
    }
    private async Task OpenVmware() {
        if (vmwareDialogOpen) return;
        vmwareDialogOpen = true;
        try {
        var state = snapshot ?? backend.EditorState;
        var dialog = new VmwareWindow(backend, state, [], loadAdapters: ct => state.SupportsVmware ? backend.VmwareAdapters(ct) : Task.Run(VmwareDiscovery.Adapters, ct)) { Owner = this }; dialog.ShowDialog();
        if (dialog.ConfigurationSaved) await Run("", async () => { await Refresh(false, skipDiscovery: true); SelectWorkspace(1); RuleGrid.SelectedItem = RuleGrid.Items.Cast<ProxyRuleItem>().FirstOrDefault(r => r.Key == "vmware"); });
        } finally { vmwareDialogOpen = false; }
    }
    private async void PauseAutoClick(object sender, RoutedEventArgs e) => await Run("正在暫停自動分配…", async () => {
        if (snapshot is null) return;
        if (snapshot.HasPendingEmulatorConfiguration) throw new InvalidOperationException("模擬器配置尚未套用。請先更新背景服務並儲存配置；目前服務的既有規則不會變更。");
        await backend.Act("setAutoProxy", snapshot.AutoProxy with { Enabled = false }); await Refresh(false);
    });
    private async void AssignFromProxyClick(object sender, RoutedEventArgs e)
    {
        var state = snapshot ?? backend.EditorState;
        if (state.Proxies.Length == 0) { StatusText.Text = "請先匯入代理。"; return; }
        var dialog = new AssignmentWindow(state.Proxies, state.Targets, backend.Online, probes: state.Probes,
            loadCandidates: ct => Task.Run(() => ProcessCatalog.List(), ct)) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Request is null) return;
        await Run("正在分配窗口與程序…", async () => {
            await Refresh(false, skipDiscovery: true);
            if (dialog.Request.Items.Any(i => i.IncludeChildren) && backend.Online) RequireProcessHandoffSupport();
            try {
                await backend.Assign(dialog.Request);
                foreach (var item in dialog.Request.Items) if (item.Target.Kind == "Process") extraTargets.Add(item.Target);
                if (dialog.EnableImmediately) foreach (var item in dialog.Request.Items) {
                    StatusText.Text = "正在檢測並啟用：" + item.Target.Name;
                    await backend.Act("enable", new TargetRequest(item.Target.Key));
                }
            } finally { await Refresh(true); }
        });
    }
    private void ProbeClick(object sender, RoutedEventArgs e) { probeSchedule.Request(ProxyGrid.SelectedItems.Cast<ProxyRow>().Select(r => r.Profile.Id).ToArray()); RenderSnapshot(); StartProbeWorker(); }
    private void ProbeAllClick(object sender, RoutedEventArgs e) { probeSchedule.Request(snapshot?.Proxies.Select(p => p.Id) ?? []); RenderSnapshot(); StartProbeWorker(); }
    private void ManualProbeClick(object sender, RoutedEventArgs e) => RequestManualProbe();
    private void RequestManualProbe()
    {
        var ids = ProxyGrid.SelectedItems.Cast<ProxyRow>().Select(row => row.Profile.Id).ToArray();
        if (ids.Length == 0) ids = snapshot?.Proxies.Select(p => p.Id).ToArray() ?? [];
        probeSchedule.Request(ids); RenderSnapshot(); StartProbeWorker();
    }
    private async void BindClick(object sender, RoutedEventArgs e)
    {
        var selected = TargetGrid.SelectedItems.Cast<TargetRow>().Select(r => r.Target).ToArray();
        if (selected.FirstOrDefault(t => t.Kind == "Sandbox") is { } sandboxTarget) { _ = OpenSandboxGuarded(sandboxTarget.Key); return; }
        if (selected.FirstOrDefault(t => t.Kind == "Browser") is { } browserTarget) { _ = OpenBrowsersGuarded(BrowserIdFromKey(browserTarget.Key)); return; }
        if (selected.Any(t => t.Kind == "VMware")) { VmwareClick(sender, e); return; }
        if (selected.Length == 0) { MessageBox.Show(this, "請先在清單中選取窗口，或用「自動代理規則」設定持續套用的規則。", "xa sk5"); return; }
        var state = snapshot ?? backend.EditorState;
        if (state.Proxies.Length == 0) { StatusText.Text = "請先匯入代理。"; return; }
        var dialog = new AssignmentWindow(state.Proxies, selected, backend.Online, true, state.AutoProxy.PerProxy, state.Probes) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Request is null) return;
        await Run("正在依數量分配並啟用…", async () => {
            await Refresh(false, skipDiscovery: true);
            if (dialog.Request.Items.Any(i => i.IncludeChildren) && backend.Online) RequireProcessHandoffSupport();
            try {
                await backend.Assign(dialog.Request);
                if (dialog.EnableImmediately) foreach (var item in dialog.Request.Items) await backend.Act("enable", new TargetRequest(item.Target.Key));
            } finally { await Refresh(true); }
        });
    }
    private async void EnableClick(object sender, RoutedEventArgs e) => await Run("啟用前正在檢測代理…", async () => {
        var selected = TargetGrid.SelectedItems.Cast<TargetRow>().ToArray();
        foreach (var row in selected)
        {
            await backend.Act("enable", new TargetRequest(row.Target.Key));
            if (row.Target.Kind == "LDPlayer")
            {
                bool restart = row.Target.Running && MessageBox.Show(this, $"「{row.Name}」已在執行。現在重啟以建立新的代理連線？這會中斷目前遊戲。", "重新建立連線", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
                if (restart) {
                    await LdPlayer.RunAsync(row.Target.Path, ["quit", "--index", row.Target.Index.ToString()], CancellationToken.None);
                    var deadline = DateTimeOffset.Now.AddSeconds(30);
                    while (true) {
                        var output = await LdPlayer.RunAsync(row.Target.Path, ["list2"], CancellationToken.None);
                        if (!LdPlayer.Parse(output, row.Target.Path, LdPlayer.Identity).Any(t => t.Index == row.Target.Index && t.Running)) break;
                        if (DateTimeOffset.Now >= deadline) throw new InvalidOperationException("實例尚未結束，請稍後再次啟用。代理規則仍保留。");
                        await Task.Delay(500);
                    }
                }
                if (!row.Target.Running || restart) await LdPlayer.RunAsync(row.Target.Path, ["launch", "--index", row.Target.Index.ToString()], CancellationToken.None);
            }
            else if (row.Target.Kind == "MuMu" && !row.Target.Running) {
                await EmulatorCatalog.RunAsync(row.Target.Path, ["control", "-v", row.Target.Index.ToString(), "launch"], lifetime.Token);
            }
        }
        await Refresh(true);
    });
    private async void PauseClick(object sender, RoutedEventArgs e) => await Run("正在暫停…", async () => { foreach (var row in TargetGrid.SelectedItems.Cast<TargetRow>().ToArray()) await backend.Act("pause", new TargetRequest(row.Target.Key)); await Refresh(false); });
    private async void UnbindClick(object sender, RoutedEventArgs e)
    {
        if (TargetGrid.SelectedItems.Count == 0) return;
        if (MessageBox.Show(this, snapshot?.GlobalProxy.Enabled == true ? "解除後這些實例會改依全局代理規則連線。" : "解除後這些實例可使用原有網路直接連線。", "解除綁定", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        await Run("正在解除…", async () => { foreach (var row in TargetGrid.SelectedItems.Cast<TargetRow>().ToArray()) await backend.Act("unbind", new TargetRequest(row.Target.Key)); await Refresh(false); });
    }
    private async void ProcessClick(object sender, RoutedEventArgs e)
    {
        if (PickProcess() is { } target) await AddProcessAndAssign(target);
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    private void PickDown(object sender, MouseButtonEventArgs e) { picking = true; Mouse.Capture((Button)sender); Mouse.OverrideCursor = Cursors.Cross; e.Handled = true; }
    private async void PickUp(object sender, MouseButtonEventArgs e)
    {
        if (!picking) return; picking = false; Mouse.Capture(null); Mouse.OverrideCursor = null; GetCursorPos(out var point); GetWindowThreadProcessId(WindowFromPoint(point), out var pid);
        TargetInstance? target = null;
        await Run("正在辨識窗口…", async () => { target = (await Task.Run(() => ProcessCatalog.List())).FirstOrDefault(t => t.Processes.Any(p => p.Pid == pid)); if (target is null) throw new InvalidOperationException("無法辨識此窗口，請改用「更多 → 加入一般程序」。"); });
        if (target is not null) await AddProcessAndAssign(target);
    }
    private async void BrowseLdClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "雷電命令列|ldconsole.exe;dnconsole.exe" };
        if (dialog.ShowDialog(this) == true) await Run("正在設定路徑…", async () => { if (backend.Online) await backend.Act("setLdPath", dialog.FileName); backend.ConsolePath = dialog.FileName; LdPath.Text = dialog.FileName; await Refresh(true); });
    }
    private async void MigrateClick(object sender, RoutedEventArgs e) => await Run("正在移交設定…", async () => { await backend.Migrate(); await Refresh(true); });
    private async void RepairComponentsClick(object sender, RoutedEventArgs e)
    {
        string helper = Path.Combine(AppContext.BaseDirectory, "WindowSocks.Maintenance.exe");
        if (!File.Exists(helper)) { MessageBox.Show(this, "缺少安裝元件（WindowSocks.Maintenance.exe）。請解壓縮完整的可攜版全部檔案，或改用安裝包。", "xa sk5"); return; }
        if (MessageBox.Show(this, "將要求 Windows 管理員授權，安裝／修復背景服務，並從官方 GitHub 下載 WinDivert。\n\n請先關閉受管遊戲／模擬器，修復時會重新啟動服務。\n\nWindows 安全性若阻擋驅動，流程會停止並顯示原因；管理員授權不會解除該攔截。", "安裝／修復代理元件", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
        DateTime? failedAttempt = null;
        await Run("請在 Windows 授權視窗按「是」，完成後關閉元件安裝視窗…", async () => {
            var start = new ProcessStartInfo(helper) { UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory };
            start.ArgumentList.Add("--install-components"); start.ArgumentList.Add("--owner-sid"); start.ArgumentList.Add(System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value);
            Process? installer;
            var startedUtc = DateTime.UtcNow;
            try { installer = Process.Start(start); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { throw new InvalidOperationException(ComponentPackage.DriverError(1223)); }
            using (installer) {
                if (installer is null) throw new IOException("無法啟動元件安裝程式。");
                await installer.WaitForExitAsync();
                if (installer.ExitCode != 0) { failedAttempt = startedUtc; return; }
                await Refresh(true);
                for (int retry = 0; retry < 5 && !backend.Online; retry++) { await Task.Delay(1000); await Refresh(false); }
                if (!backend.Online) throw new InvalidOperationException("驅動載入測試通過，但尚未連上服務。請稍後重新整理並查看診斷。");
                if (backend.HasLocalProxies) { await backend.Migrate(); await Refresh(false); }
            }
        });
        if (failedAttempt.HasValue) {
            StatusText.Text = "元件安裝未完成";
            ShowComponentLog(failedAttempt);
        }
    }
    private void ComponentLogClick(object sender, RoutedEventArgs e) => ShowComponentLog(null);

    private sealed record LogOwner(nint Handle) : System.Windows.Forms.IWin32Window;
    private void ShowComponentLog(DateTime? failedAttempt)
    {
        using var dialog = new WindowSocks.Recovery.InstallLogDialog(failedAttempt.HasValue ? "元件安裝未完成" : "元件安裝紀錄",
            ComponentPackage.ReadInstallLog(failedAttempt));
        dialog.ShowDialog(new LogOwner(new System.Windows.Interop.WindowInteropHelper(this).Handle));
    }
    private void HelpClick(object sender, RoutedEventArgs e)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "操作說明.html"); if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); else MessageBox.Show(this, "找不到操作說明。請開啟安裝或解壓縮資料夾內的 docs／操作說明.html。", "xa sk5");
    }
    private async void DiagnosticsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "連線診斷 JSON|*.json", FileName = "xa-sk5-diagnostics.json" };
        if (dialog.ShowDialog(this) == true) await Run("正在擷取程序、窗口與代理連線診斷…", async () => {
            var report = await backend.Diagnose();
            await File.WriteAllTextAsync(dialog.FileName, System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions(Json.Options) { WriteIndented = true }));
        });
    }
    private async void BackupClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "DPAPI 加密備份|*.dpapi", FileName = backend.Online ? "xa-sk5-service.dpapi" : "xa-sk5-local.dpapi" };
        if (dialog.ShowDialog(this) == true) await Run("正在備份加密設定…", async () => await File.WriteAllBytesAsync(dialog.FileName, await backend.Backup()));
    }
    public sealed record TargetRow(TargetInstance Target, string Name, string Proxy, string Exit, string State, string Traffic, string Protocols) : INotifyPropertyChanged
    {
        public DateTimeOffset? ConnectedAt { get; init; }
        public string ConnectionDuration => ProxySessionTracker.Duration(ConnectedAt, DateTimeOffset.UtcNow);
        public string ConnectionHint => (ConnectedAt is null ? "尚未連入代理，或背景服務尚未提供計時。" : $"本次代理自 {ConnectedAt.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss} 啟用；暫停、換 IP 或重開窗口會重新計時。") + $"\n連線 TCP / UDP：{Connections}";
        public event PropertyChangedEventHandler? PropertyChanged;
        public void UpdateDuration() => PropertyChanged?.Invoke(this, new(nameof(ConnectionDuration)));
        public string Uploaded => Traffic.Contains('/') ? "↑ " + Traffic.Split('/')[0].Trim() : "—";
        public string Downloaded => Traffic.Contains('/') ? "↓ " + Traffic.Split('/')[1].Trim() : "";
        public string StateLabel => State.Contains("電腦網路中斷") ? "電腦斷網" : State.Contains("線路中斷") ? "線路中斷" : State.Contains("UDP 異常") ? "UDP 異常" : State.Contains("網路恢復中") ? "網路恢復中" : State == "正在驗證出口" ? "驗證出口中" : State == "正在啟動" ? "正在啟動" : State == "尚未建立" ? "未啟動" : State is "需要處理" or "等待防火牆保護" ? State : State.Contains("名額已滿") ? "名額已滿" : State.Contains("沒有節點") ? "沒有節點" : State.StartsWith("接續遊戲中", StringComparison.Ordinal) ? "接續中" : State.Contains("待命") ? "待命" : State.Contains("封鎖") ? "已封鎖" : State.Contains("準備未完成") ? "準備未完成" : State.Contains("等待網路準備") ? "等待準備" : State.Contains("待確認") ? "待確認" : State.Contains("本地網路已套用") ? "本地網路" : State.Contains("代理執行中") || State.Contains("代理規則已套用") ? "代理中" : State.Contains("全局") ? "全局規則" : State.Contains("等待") ? "等待啟動" : State.Contains("未啟動") ? "未啟動" : State.Contains("核心") ? "核心未啟用" : "未代理";
        public string Tone => WaitsForLine(State) ? "danger" : State.Contains("UDP 異常") || State.Contains("網路恢復中") || State.Contains("使用本機網路") ? "warning" : State.Contains("封鎖") || State.Contains("異常") || State.Contains("準備未完成") ? "danger" : State.Contains("代理執行中") || State.Contains("代理規則已套用") || State.Contains("本地網路已套用") ? "success" : State.Contains("等待") || State.Contains("待確認") || State == "正在驗證出口" || State == "正在啟動" ? "warning" : "neutral";
        public string Connections { get; init; } = "—";
        public string Members { get; init; } = "";
        public ProxyNodeDisplay? Node { get; init; }
        public string AccountPort { get; init; } = "—";
        public string EntryIp { get; init; } = "—";
        public string InstanceDetail { get; init; } = "";
        public string? Color { get; init; }
        // Launcher left in the background after its game was closed.
        public bool Idle { get; init; }
    }
    public sealed record ProxyRow(ProxyProfile Profile, ProbeResult? Probe, int Count, string Owners, bool Probing, bool Queued = false)
    {
        // Captured when the row is built so a result that merely ages into "待複測" still changes the row.
        public bool StaleAtBuild { get; init; }
        public ProxyAllocation Allocation { get; init; } = new(0, null);
        public override string ToString() => Name;
        public string Name => Profile.Name;
        public string Endpoint => Profile.Endpoint;
        public ProxyNodeDisplay Node => new(Profile, Probe);
        public string AccountPort => Node.AccountPort;
        public string EntryIp => Node.EntryIp;
        public string Expiration => ProxyExpiryNotice.DateLabel(Profile.ExpiresOn, DateOnly.FromDateTime(DateTime.Today));
        public string Reachable => Probe is null ? "—" : Probe.Reachable ? "通過" : "失敗";
        public string Auth => Probe is null ? "—" : Probe.Authenticated ? "通過" : "未通過";
        public string UdpExit => Probe?.UdpExit ?? "未驗證";
        public string CheckedAt => Probe?.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "";
        public string Message => Probe?.Message ?? "尚未檢測";
        public string Status => Probing ? "檢測中…" : Queued ? "檢測中…（等待空位）" : Probe is null ? "未檢測" : ProbeTiming.IsStale(Probe.At, DateTimeOffset.UtcNow) ? "待自動複測" : Probe.StatusLabel;
        public string StateLabel => Probing || Queued ? "檢測中" : Probe is null ? "未檢測" : ProbeTiming.IsStale(Probe.At, DateTimeOffset.UtcNow) ? "待複測" : Probe.UdpPending ? "TCP 通過" : Probe.Ready ? "可用" : Probe.Tcp ? "僅 TCP" : !Probe.Reachable ? "無法連線" : !Probe.Authenticated ? "驗證失敗" : "檢測失敗";
        public string Tone => Probing || Queued || Probe?.UdpPending == true ? "busy" : Probe is null ? "neutral" : ProbeTiming.IsStale(Probe.At, DateTimeOffset.UtcNow) ? "warning" : Probe.Ready ? "success" : Probe.Tcp ? "warning" : "danger";
        public string ProtocolSummary => Probe is null ? "TCP —   UDP —" : $"TCP {(Probe.Tcp ? "✓" : "×")}   UDP {(Probe.UdpPending ? "待測" : !Probe.UdpChecked ? "—" : Probe.Udp ? "✓" : "×")}";
        public string Tcp => Probe is null ? "—" : Probe.Tcp ? "通過" : "失敗";
        public string Udp => Probe is null ? "—" : Probe.UdpPending ? "背景檢測中" : !Probe.UdpChecked ? "未檢測" : Probe.Udp ? "通過" : "失敗";
        public string Exit => Probe?.TcpExit ?? "—";
        public string Location => Probe?.Location?.Label ?? "";
        public string Latency => Probing || Queued ? "—" : Probe?.LatencyLabel ?? "—";
    }
}
